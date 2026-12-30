// Stage 3: snapshot view — loading a stored trace for the (node, mode)
// selected by the user. No new UI strings: the existing view-rebuild panel
// is reused as the delayed shroud, and results appear in the current view.
using GlassUIStudio.Services;
using GlassUIStudio.Services.Project;

namespace GlassUIStudio;

public sealed partial class MainWindow
{
    // Поколение загрузки снапшота: смена выбора во время чтения/построения
    // делает результат устаревшим, он молча отбрасывается.
    private int _snapshotLoadGeneration;

    // Черновик, соответствующий показанному дереву (этап 3: только свободный
    // анализ; режим проекта — этап 5). Индекс перестраивается при захвате
    // цели и после каждого сохранения (черновики малы, проход дешёвый).
    private string? _draftViewDir;
    private ProjectIndex? _draftViewIndex;

    // Target identity of the shown tree: stamp for offline stub elements
    // (WindowElement for a dead HWND with stored traces).
    private string _draftViewExe = "";
    private string _draftViewArch = "";
    private uint _draftViewPid;

    private void ResetDraftViewDir(WindowElement info)
    {
        _draftViewExe = info.ExeName;
        _draftViewArch = info.ProcessArch;
        _draftViewPid = info.ProcessId;
        // Этап 5: захват цели проекта привязывает вид к оверлею
        // (baseline project\ + черновик draft\), чужой цели в режиме
        // проекта не бывает — зонд её не даёт захватить.
        _draftViewIsOverlay = IsProjectTarget(info.ExeName);
        _draftViewDir = ResolveContentDir(info.ExeName, info.ProcessArch);
        RefreshDraftViewIndex();
    }

    private void RefreshDraftViewIndex()
    {
        var dir = _draftViewDir;
        if (dir is null)
        {
            _draftViewIndex = null;
            return;
        }
        ProjectIndex? index;
        string error;
        bool ok;
        if (_draftViewIsOverlay && _workspace is not null)
            ok = ProjectIndex.TryBuildOverlay(_workspace.ProjectDir, dir, out index, out error);
        else
            ok = ProjectIndex.TryBuild(dir, out index, out error);
        if (!ok)
        {
            StudioLog.Warn("draft index rebuild failed: " + error);
            _draftViewIndex = null;
            _draftViewMap = null;
            return;
        }
        _draftViewIndex = index;
        // The working window map (format v2) travels with the view index:
        // lock-time id resolution mutates it, saves serialize it whole.
        _draftViewMap = index?.Map;
    }

    // Точка входа — только пользовательские клики по узлам (ItemInvoked).
    // Программный выбор при захвате цели сюда не попадает: сразу после
    // захвата вид принадлежит сбору (или пуст по дизайну без авто-зонда),
    // а не черновику. Смена режима стимула тоже не перезагружает: иначе
    // переключение режима для нового захвата стирало бы только что
    // собранную трассу текущего режима.
    // Привязка — WindowId карты окон (формат v2): node передаётся для
    // офлайн-узлов (их Hwnd нулевой у всего поддерева, поиск по HWND
    // неотличим), иначе id ищется по цели в показанном дереве.
    private void LoadStoredTraceForNode(WindowElement info, WindowNode? node = null)
    {
        if (_traceAnalysisRunning || _customCapturing)
            return;
        _ = LoadStoredTraceAsync(info, node);
    }

    private async Task LoadStoredTraceAsync(WindowElement info, WindowNode? node = null)
    {
        var generation = ++_snapshotLoadGeneration;
        try
        {
            var index = _draftViewIndex;
            if (index is null)
                return;
            var mode = _traceStimulusMode;
            var windowId = node?.MapId.Length > 0
                ? node!.MapId
                : MapIdForTarget(info);
            if (windowId is null)
            {
                StudioLog.Info(
                    $"no stored {mode} trace: node is not bound to the window map.");
                return;
            }
            if (!index.TryGetTraceFile(windowId, (int)mode, out var filePath))
            {
                // Трассы для (узел, режим) нет — показываем пустой список,
                // как требует спецификация, а не прошлую трассу.
                if (generation != _snapshotLoadGeneration)
                    return;
                StudioLog.Info(
                    $"no stored {mode} trace for {DisplayPathOrId(windowId)}; showing empty list.");
                ReplaceTraceStore(Array.Empty<TraceRawEntry>());
                _traceLogTimeAnchor = null;
                if (_traceView == TraceViewKind.Tree)
                    await BuildTreeFromTracesAsync().ConfigureAwait(true);
                else
                    await RebuildFlatRowsAsync().ConfigureAwait(true);
                return;
            }
            // Чтение файла — на пуле; шторка — только если чтение заняло
            // больше ~150 мс (мелкие трассы подменяются мгновенно, без мигания).
            // Панель перестройки вида идемпотентна: параллельные показы
            // безопасны, каждый Hide парный (в отличие от счётчика шторки сбора).
            var loadTask = Task.Run(() =>
            {
                try
                {
                    using var stream = new FileStream(
                        filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                    if (!TraceDocument.TryLoad(stream, out var header, out var entries, out var error) ||
                        header is null || entries is null)
                        return (Header: (TraceDocumentHeader?)null, Entries: (List<TraceRawEntry>?)null, Error: error);
                    return (Header: (TraceDocumentHeader?)header, Entries: (List<TraceRawEntry>?)entries, Error: "");
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    return (Header: (TraceDocumentHeader?)null, Entries: (List<TraceRawEntry>?)null, Error: ex.Message);
                }
            });
            if (await Task.WhenAny(loadTask, Task.Delay(150)).ConfigureAwait(true) != loadTask &&
                generation == _snapshotLoadGeneration)
                ShowTraceViewBuildPanel(T("Trace_ViewRebuilding"));
            var (header, entries, error) = await loadTask.ConfigureAwait(true);
            HideTraceViewBuildPanel();
            if (generation != _snapshotLoadGeneration)
                return;
            if (header is null || entries is null)
            {
                // Битый файл: текущий вид не трогаем, только в лог.
                StudioLog.Warn($"stored trace unreadable ({filePath}): {error}");
                return;
            }
            var anchor = new TraceLogTimeAnchor(header.CapturedUtc, header.CaptureTick64);
            ReplaceTraceStore(entries);
            _traceLogTimeAnchor = anchor;
            StudioLog.Info(
                $"loaded stored {mode} trace for {DisplayPathOrId(windowId)}: {entries.Count} entries.");
            if (_traceView == TraceViewKind.Tree)
                await BuildTreeFromTracesAsync(timeAnchor: anchor).ConfigureAwait(true);
            else
                await RebuildFlatRowsAsync(timeAnchor: anchor).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            HideTraceViewBuildPanel();
            App.LogCrash("MainWindow.LoadStoredTraceAsync", ex);
            StudioLog.Warn("stored trace load failed: " + ex.Message);
        }
    }
}
