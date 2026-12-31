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
        // Другая цель — другой лес: захваченные группы прошлого процесса в
        // новом жить не могут (та же цель, наоборот, копит окна).
        if (!string.Equals(_draftViewExe, info.ExeName, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(_draftViewArch, info.ProcessArch, StringComparison.OrdinalIgnoreCase))
            ClearWindowGroups();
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

    // Программная установка комбобокса режима (синхронизация с выбором узла
    // или с пунктом меню узла): SelectionChanged не должен запускать вторую
    // загрузку — вызывающая сторона грузит трассу сама.
    private bool _syncingStimulusMode;

    // Режим трассы, который соответствует выбору узла: текущий режим, если
    // у узла есть его трасса, иначе самый свежий по заголовку. null — у узла
    // нет сохранённых трасс (или он не привязан к карте окон), тогда режим
    // пользователя не трогаем.
    private int? PickStoredTraceMode(WindowNode? node, WindowElement info)
    {
        var index = _draftViewIndex;
        if (index is null)
        {
            return null;
        }
        var windowId = node is not null && node.MapId.Length > 0
            ? node.MapId
            : MapIdForTarget(info);
        if (string.IsNullOrEmpty(windowId))
        {
            return null;
        }
        var modes = index.GetModes(windowId);
        if (modes.Count == 0)
        {
            return null;
        }
        var current = (int)_traceStimulusMode;
        if (modes.Contains(current))
        {
            return current;
        }
        // Индекс хранит только пути: свежесть берём из заголовков (пять
        // файлов максимум, чтение заголовка дешёвое).
        var best = -1;
        var bestUtc = DateTime.MinValue;
        foreach (var mode in modes.OrderBy(m => m))
        {
            if (!index.TryGetTraceFile(windowId, mode, out var filePath) ||
                !TryReadTraceCapturedUtc(filePath, out var capturedUtc))
            {
                continue;
            }
            if (best >= 0 && capturedUtc <= bestUtc)
            {
                continue;
            }
            best = mode;
            bestUtc = capturedUtc;
        }
        return best >= 0 ? best : modes.OrderBy(m => m).First();
    }

    // Комбобокс режима следует за сохранённой трассой выбранного узла.
    private void SyncStimulusModeToStoredTrace(WindowNode? node, WindowElement info)
    {
        if (PickStoredTraceMode(node, info) is not { } mode || mode == (int)_traceStimulusMode)
        {
            return;
        }
        StudioLog.Info($"stimulus mode follows stored trace: {(TraceStimulusMode)mode}");
        SelectStimulusMode(mode);
    }

    // Программный выбор режима: подсказка, тонировка и состояние авто-трассы
    // обновляются обычным обработчиком, повторная загрузка вида — нет.
    private void SelectStimulusMode(int mode)
    {
        if (mode < 0 || mode >= TraceStimulusCombo.Items.Count ||
            TraceStimulusCombo.SelectedIndex == mode)
        {
            return;
        }
        _syncingStimulusMode = true;
        try
        {
            TraceStimulusCombo.SelectedIndex = mode;
        }
        finally
        {
            _syncingStimulusMode = false;
        }
    }

    private static bool TryReadTraceCapturedUtc(string filePath, out DateTime capturedUtc)
    {
        capturedUtc = default;
        try
        {
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (!TraceDocument.TryReadHeader(stream, out var header, out _) || header is null)
            {
                return false;
            }
            capturedUtc = header.CapturedUtc;
            return true;
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            return false;
        }
    }

    // Точка входа — только пользовательские клики по узлам (ItemInvoked).
    // Программный выбор при захвате цели сюда не попадает: сразу после
    // захвата вид принадлежит сбору (или пуст по дизайну без авто-зонда),
    // а не черновику. Выбор режима стимула пользователем вид перезагружает:
    // комбобокс и клик по узлу — два равноправных способа выбрать (узел,
    // режим), и оба показывают трассу именно этого режима.
    // Привязка — WindowId карты окон (формат v2): node передаётся для
    // офлайн-узлов (их Hwnd нулевой у всего поддерева, поиск по HWND
    // неотличим), иначе id ищется по цели в показанном дереве.
    private void LoadStoredTraceForNode(WindowElement info, WindowNode? node = null)
    {
        if (_traceAnalysisRunning || _customCapturing)
        {
            // Молча пропущенный клик невозможно отличить от «трассы нет»:
            // пишем, какой из флагов держит вид занятым.
            StudioLog.Info($"stored trace skipped for node id={node?.MapId}: " +
                $"analysis={_traceAnalysisRunning} capturing={_customCapturing}.");
            return;
        }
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
