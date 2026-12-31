// Stage 5b: window-map glue (format v2).
//
// The project snapshot is a window MAP (flat id/parentId entries in
// tree.json), not a path tree. Traces are flat files (traces/<id>.<mode>)
// bound by map id; WindowNode.MapId is that binding for the shown tree.
//
// Live lock: MainWindow.WindowGroups resolves every captured window against
// the working map (reused ids keep trace history, new windows get fresh ids)
// and turns dead map roots into closed groups so their traces stay clickable.
// Aim/cancel: the hover chain replaces _treeRoot, so the pre-aim tree is
// stashed and restored on Idle (Escape) instead of leaving a husk.
using GlassUIStudio.Services;
using GlassUIStudio.Services.Project;

namespace GlassUIStudio;

public sealed partial class MainWindow
{
    // Working map behind the shown tree (overlay in project mode, the free
    // draft's own map otherwise). Mutated by lock-time id resolution;
    // refreshed from disk after every save.
    private WindowMap? _draftViewMap;

    // Pre-aim tree, replaced by the hover chain; restored on cancel.
    private WindowNode? _stashedAimTreeRoot;

    // Конвертер живого узла в данные сопоставления: всё берётся из снимка
    // узла (BuildNode снял при построении), новых Win32-вызовов нет.
    private static MapWindow ToMapWindow(WindowNode node)
    {
        var mapped = new MapWindow
        {
            Class = WindowIdentity.NormalizeClass(node.ClassName),
            Title = node.Title,
            ControlId = node.ControlId,
            IsPopup = node.IsPopup,
            Style = node.Style,
            ExStyle = node.ExStyle,
            Left = node.Rect.Left,
            Top = node.Rect.Top,
            Right = node.Rect.Right,
            Bottom = node.Rect.Bottom,
        };
        foreach (var child in node.Children)
            mapped.Children.Add(ToMapWindow(child));
        return mapped;
    }

    // Копия полных данных записи карты в модельный узел (офлайн-показ
    // и прививка мёртвых записей): карточка работает без живого окна.
    private static void CopyMapDataToNode(TreeSnapshotNode entry, WindowNode node)
    {
        node.ClassName = entry.Class;
        node.Title = entry.Title;
        node.IsPopup = entry.IsPopup;
        node.MapId = entry.Id;
        node.Style = entry.Style;
        node.ExStyle = entry.ExStyle;
        node.ControlId = entry.ControlId;
        // Старый мусорный снимок (свёрнутое окно, -32000) позицией не является:
        // в модель уходит ноль, а не большие отрицательные значения.
        node.Rect = WindowProbe.IsParkedRect(entry.Left, entry.Top)
            ? default
            : new NativeMethods.RECT
            {
                Left = entry.Left,
                Top = entry.Top,
                Right = entry.Right,
                Bottom = entry.Bottom,
            };
        node.VisibilityKind = "missing";
    }

    private static void ApplyMapIds(
        MapWindow live, WindowNode ui, Dictionary<MapWindow, string> idsByNode)
    {
        if (idsByNode.TryGetValue(live, out var id))
            ui.MapId = id;
        for (var i = 0; i < live.Children.Count && i < ui.Children.Count; i++)
            ApplyMapIds(live.Children[i], ui.Children[i], idsByNode);
    }

    private static void CollectNodesById(WindowNode node, Dictionary<string, WindowNode> byId)
    {
        if (node.MapId.Length != 0 && !byId.ContainsKey(node.MapId))
            byId[node.MapId] = node;
        foreach (var child in node.Children)
            CollectNodesById(child, byId);
    }

    // Window-id of the target: the selected model node's binding first
    // (offline stubs share Hwnd zero, so HWND search cannot tell them
    // apart), then a live-tree search. Empty when the node was never bound
    // (hover chains) — such nodes have no stored traces by construction.
    private string? MapIdForTarget(WindowElement info)
    {
        var selected = _selectedNode;
        if (selected is not null && selected.Hwnd == info.Hwnd &&
            selected.MapId.Length != 0)
            return selected.MapId;
        var root = _treeRoot;
        var node = root is null ? null : FindNode(root, info.Hwnd);
        return string.IsNullOrEmpty(node?.MapId) ? null : node!.MapId;
    }

    private string DisplayPathOrId(string id) =>
        _draftViewMap?.DisplayPath(id) ?? id;

    private void StashTreeForAim()
    {
        if (_stashedAimTreeRoot is null)
            _stashedAimTreeRoot = _treeRoot;
    }

    // Restores the pre-aim tree after a cancelled aim (Escape). A lock clears
    // the stash, so a restore never overwrites a live tree.
    private void TryRestoreStashedTree()
    {
        var stashed = _stashedAimTreeRoot;
        _stashedAimTreeRoot = null;
        _hoverRootHwnd = IntPtr.Zero;
        if (stashed is null)
            return;
        _treeRoot = stashed;
        _selectedNode = null;
        ComputeNodeGlyphs(stashed);
        ApplyTree(stashed, IntPtr.Zero, WindowNode.NoHighlightBrush);
        QueueDraftMarksRefresh();
        StudioLog.Info("aim cancelled: project snapshot restored.");
    }
}
