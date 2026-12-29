using System.Diagnostics;
using GlassUIStudio.Services;
using Microsoft.UI.Xaml.Controls;

namespace GlassUIStudio;

// Построение узлов дерева потока порциями. Узлы TreeView — UI-объекты, поэтому
// строятся на UI-потоке, но не одним блоком: каждые TraceTreeNodesPerSlice узлов
// управление отдаётся диспетчеру (Task.Yield), чтобы шторка с полоской прогресса
// перерисовывалась. Новая сборка того же дерева отменяет предыдущую; очистка
// трассы отменяет все сборки.
public sealed partial class MainWindow
{
    private const int TraceTreeNodesPerSlice = 512;
    // Уровень 0 (корни) раскрыт, с уровня 1 и глубже узлы свёрнуты и строятся по раскрытию.
    public const int TraceTreeExpandedLevels = 1;

    private sealed record TraceTreeBuildRun(CancellationTokenSource Cts, TraceThreadLogViewModel Thread);

    private readonly Dictionary<TreeView, TraceTreeBuildRun> _traceTreeBuilds = [];
    // Дерево уже построено для этой трассы: повторные запросы Loaded/DataContext пропускаются.
    private readonly Dictionary<TreeView, TraceThreadLogViewModel> _traceTreeBuiltFor = [];
    private int _traceTreeBuildDone;
    private int _traceTreeBuildTotal;
    private Stopwatch _traceTreeBuildWatch = new();
    private readonly Stopwatch _traceTreeSliceWatch = new();
    private const int TraceTreeSliceBudgetMs = 30;

    private bool IsTraceTreeBuilding(TreeView tree) => _traceTreeBuilds.ContainsKey(tree);

    // Сборка этого же дерева для этой же трассы уже идёт: повторный запуск не нужен.
    private bool IsTraceTreeBuildingFor(TreeView tree, TraceThreadLogViewModel thread) =>
        _traceTreeBuilds.TryGetValue(tree, out var run) && ReferenceEquals(run.Thread, thread);

    private void CancelTraceTreeBuild(TreeView tree)
    {
        if (_traceTreeBuilds.Remove(tree, out var run))
            run.Cts.Cancel();
        _suppressTraceTreeEvents.Remove(tree);
    }

    private void CancelAllTraceTreeBuilds()
    {
        _traceTreeBuiltFor.Clear();
        foreach (var tree in _traceTreeBuilds.Keys.ToList())
            CancelTraceTreeBuild(tree);
    }

    // Полная пересборка дерева потока порциями. По окончании — выделение,
    // заголовки и ширины, как у синхронной RebuildTraceTree.
    private async Task RebuildTraceTreeChunkedAsync(
        TreeView tree, TraceThreadLogViewModel thread, Action<double>? onProgress = null)
    {
        CancelTraceTreeBuild(tree);
        var cts = new CancellationTokenSource();
        _traceTreeBuilds[tree] = new TraceTreeBuildRun(cts, thread);
        _suppressTraceTreeEvents.Add(tree);

        var scroll = FindDescendant<ScrollViewer>(tree);
        var oldOffset = scroll?.VerticalOffset ?? 0;
        var oldHorizontalOffset = scroll?.HorizontalOffset ?? 0;
        _traceLogTreeVersions[tree] = _traceLogTreeVersions.GetValueOrDefault(tree) + 1;
        CancelTraceLogAnimation(tree);
        foreach (var row in thread.Rows)
        {
            row.AnimationOffsetY = 0;
            row.AnimationOpacity = 1;
        }
        tree.RootNodes.Clear();
        var roots = new List<TreeViewNode>(thread.RootRows.Count);
        _traceTreeBuildDone = 0;
        _traceTreeBuildTotal = Math.Max(1, thread.Rows.Count);
        _traceTreeBuildWatch = Stopwatch.StartNew();
        _traceTreeSliceWatch.Restart();
        var watch = _traceTreeBuildWatch;
        var attachMs = 0L;
        try
        {
            // Узлы строятся вне дерева (оно пустое и не раскладывается), поэтому
            // порции не вызывают раскладку TreeView. Корни добавляются разом ниже.
            foreach (var root in thread.RootRows.ToList())
            {
                cts.Token.ThrowIfCancellationRequested();
                roots.Add(await BuildTraceNativeNodeSlicedAsync(root, cts.Token, onProgress));
            }
            cts.Token.ThrowIfCancellationRequested();
            var attachWatch = Stopwatch.StartNew();
            foreach (var node in roots)
                tree.RootNodes.Add(node);
            attachMs = attachWatch.ElapsedMilliseconds;
            _traceTreeBuiltFor[tree] = thread;
        }
        catch (OperationCanceledException)
        {
            // Заменена новой сборкой или очисткой трассы: владельцем остаётся более новая.
            return;
        }
        catch (Exception ex)
        {
            App.LogCrash("MainWindow.RebuildTraceTreeChunkedAsync", ex);
            return;
        }
        finally
        {
            if (_traceTreeBuilds.TryGetValue(tree, out var current) && ReferenceEquals(current.Cts, cts))
            {
                _traceTreeBuilds.Remove(tree);
                _suppressTraceTreeEvents.Remove(tree);
            }
        }

        if (scroll is not null && (Math.Abs(oldOffset) > 0.5 || Math.Abs(oldHorizontalOffset) > 0.5))
        {
            tree.UpdateLayout();
            if (Math.Abs(scroll.VerticalOffset - oldOffset) > 0.5 ||
                Math.Abs(scroll.HorizontalOffset - oldHorizontalOffset) > 0.5)
                scroll.ChangeView(oldHorizontalOffset, oldOffset, null, disableAnimation: true);
        }
        EnsureTraceLogScrollSync(tree);
        StudioLog.Info($"trace tree built thread={thread.ThreadId} rows={thread.Rows.Count} " +
                       $"rootNodes={tree.RootNodes.Count} ms={watch.ElapsedMilliseconds} attachMs={attachMs}");
        SynchronizeTraceLogSelection(tree);
        RefreshTraceLogHeaders();
        EnqueueTraceThreadWidthRefresh(tree);
    }

    // Деревья всех вкладок — под шторкой переключения вида: каждая вкладка
    // выбирается (её презентер отрисовывается), дерево строится порциями, по
    // окончании выбор возвращается на первую вкладку. Прогресс — по строкам всех потоков.
    private async Task BuildAllThreadTreesUnderVeilAsync(IProgress<double>? progress)
    {
        var threads = TraceThreads.ToList();
        if (threads.Count == 0)
            return;
        var totalRows = Math.Max(1, threads.Sum(thread => thread.Rows.Count));
        var doneRows = 0;
        try
        {
            for (var i = 0; i < threads.Count; i++)
            {
                var thread = threads[i];
                // Трасса могла смениться (новый сбор, очистка) — дальше строить нечего.
                if (!TraceThreads.Any(candidate => ReferenceEquals(candidate, thread)))
                    break;
                if (TraceThreadTabView.SelectedIndex != i)
                    TraceThreadTabView.SelectedIndex = i;
                var baseRows = doneRows;
                var rows = thread.Rows.Count;
                var tree = await WaitForTraceTreeRealizedAsync(thread, 3000);
                if (tree is null)
                {
                    // Презентер не появился: дерево достроит LayoutUpdated при показе вкладки.
                    StudioLog.Warn($"trace tree not realized thread={thread.ThreadId}");
                }
                else
                {
                    // Сборка, уже запущенная очередью (Low), — ждём её, а не запускаем вторую.
                    if (IsTraceTreeBuildingFor(tree, thread))
                        await WaitForTraceTreeBuildAsync(tree);
                    else if (!(ReferenceEquals(_traceTreeBuiltFor.GetValueOrDefault(tree), thread) &&
                               tree.RootNodes.Count == thread.RootRows.Count))
                        await RebuildTraceTreeChunkedAsync(tree, thread, fraction =>
                            progress?.Report(0.85 + 0.15 * (baseRows + rows * fraction) / totalRows));
                }
                doneRows += rows;
                progress?.Report(0.85 + 0.15 * doneRows / totalRows);
            }
        }
        finally
        {
            if (TraceThreadTabView.SelectedIndex != 0 && TraceThreads.Count > 0)
                TraceThreadTabView.SelectedIndex = 0;
        }
    }

    // Презентер вкладки создаётся на проходе раскладки после выбора вкладки.
    // Ждём, пока дерево этой трассы появится и загрузится (ограниченно по времени).
    private async Task<TreeView?> WaitForTraceTreeRealizedAsync(TraceThreadLogViewModel thread, int timeoutMs)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (true)
        {
            TraceThreadTabView.UpdateLayout();
            var tree = FindTraceLogTrees(thread).FirstOrDefault(candidate => candidate.IsLoaded);
            if (tree is not null)
                return tree;
            if (Environment.TickCount64 >= deadline)
                return null;
            await Task.Delay(16);
        }
    }

    private async Task WaitForTraceTreeBuildAsync(TreeView tree)
    {
        while (IsTraceTreeBuilding(tree))
            await Task.Delay(16);
    }

    private async Task<TreeViewNode> BuildTraceNativeNodeSlicedAsync(
        TraceLogRowViewModel row, CancellationToken token, Action<double>? onProgress)
    {
        token.ThrowIfCancellationRequested();
        var native = new TraceLogTreeNode(row);
        row.NativeNode = native;
        // Отдаём UI-поток по времени, а не по числу узлов: каждая отдача ждёт кадр,
        // поэтому частые отдачи съедали время сборки.
        if (IsLazyTraceTreeRow(row))
        {
            row.Node.Expanded = false;
            native.IsExpanded = false;
            native.HasUnrealizedChildren = true;
            return native;
        }
        if (++_traceTreeBuildDone % TraceTreeNodesPerSlice == 0 &&
            _traceTreeSliceWatch.ElapsedMilliseconds >= TraceTreeSliceBudgetMs)
        {
            var fraction = Math.Min(1.0, (double)_traceTreeBuildDone / _traceTreeBuildTotal);
            onProgress?.Invoke(fraction);
            if (_traceTreeBuildDone % (TraceTreeNodesPerSlice * 64) == 0)
                StudioLog.Info($"trace tree slice nodes={_traceTreeBuildDone} total={_traceTreeBuildTotal} " +
                               $"elapsedMs={_traceTreeBuildWatch.ElapsedMilliseconds}");
            await Task.Yield();
            _traceTreeSliceWatch.Restart();
        }
        foreach (var child in row.Children)
            native.Children.Add(await BuildTraceNativeNodeSlicedAsync(child, token, onProgress));
        // Листья не раскрываются, как и в BuildTraceNativeNode.
        native.IsExpanded = row.Node.Expanded && row.ShowExpander;
        return native;
    }
}
