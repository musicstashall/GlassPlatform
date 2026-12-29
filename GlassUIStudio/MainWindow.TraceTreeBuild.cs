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

    private readonly Dictionary<TreeView, CancellationTokenSource> _traceTreeBuilds = [];
    private int _traceTreeBuildDone;
    private int _traceTreeBuildTotal;

    private bool IsTraceTreeBuilding(TreeView tree) => _traceTreeBuilds.ContainsKey(tree);

    private void CancelTraceTreeBuild(TreeView tree)
    {
        if (_traceTreeBuilds.Remove(tree, out var cts))
            cts.Cancel();
        _suppressTraceTreeEvents.Remove(tree);
    }

    private void CancelAllTraceTreeBuilds()
    {
        foreach (var tree in _traceTreeBuilds.Keys.ToList())
            CancelTraceTreeBuild(tree);
    }

    // Полная пересборка дерева потока порциями. По окончании — выделение,
    // заголовки и ширины, как у синхронной RebuildTraceTree.
    private async Task RebuildTraceTreeChunkedAsync(TreeView tree, TraceThreadLogViewModel thread)
    {
        CancelTraceTreeBuild(tree);
        var cts = new CancellationTokenSource();
        _traceTreeBuilds[tree] = cts;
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
        _traceTreeBuildDone = 0;
        _traceTreeBuildTotal = Math.Max(1, thread.Rows.Count);
        var watch = Stopwatch.StartNew();
        try
        {
            foreach (var root in thread.RootRows.ToList())
            {
                cts.Token.ThrowIfCancellationRequested();
                var node = await BuildTraceNativeNodeSlicedAsync(root, cts.Token);
                cts.Token.ThrowIfCancellationRequested();
                tree.RootNodes.Add(node);
            }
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
            if (_traceTreeBuilds.TryGetValue(tree, out var current) && ReferenceEquals(current, cts))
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
                       $"rootNodes={tree.RootNodes.Count} ms={watch.ElapsedMilliseconds}");
        SynchronizeTraceLogSelection(tree);
        RefreshTraceLogHeaders();
        EnqueueTraceThreadWidthRefresh(tree);
    }

    private async Task<TreeViewNode> BuildTraceNativeNodeSlicedAsync(TraceLogRowViewModel row, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var native = new TraceLogTreeNode(row);
        row.NativeNode = native;
        if (++_traceTreeBuildDone % TraceTreeNodesPerSlice == 0)
            await Task.Yield();
        foreach (var child in row.Children)
            native.Children.Add(await BuildTraceNativeNodeSlicedAsync(child, token));
        // Листья не раскрываются, как и в BuildTraceNativeNode.
        native.IsExpanded = row.Node.Expanded && row.ShowExpander;
        return native;
    }
}
