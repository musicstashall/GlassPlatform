// Stage 5b: window-map glue (format v2).
//
// The project snapshot is a window MAP (flat id/parentId entries in
// tree.json), not a path tree. Traces are flat files (traces/<id>.<mode>)
// bound by map id; WindowNode.MapId is that binding for the shown tree.
//
// Live lock: AssignLiveMapIds resolves the live tree against the working map
// (reused ids keep trace history, new windows get fresh ids) and grafts dead
// map entries as offline children so their traces stay clickable.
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

    // Resolves live-tree ids against the working map and grafts dead entries.
    // No-op without a working map (drafts unavailable).
    private void AssignLiveMapIds(WindowNode root)
    {
        var map = _draftViewMap;
        if (map is null)
            return;
        var live = ToMapWindow(root);
        var idsByNode = new Dictionary<MapWindow, string>();
        var dead = new List<TreeSnapshotNode>();
        map.ResolveIds(live, idsByNode, dead);
        ApplyMapIds(live, root, idsByNode);
        if (dead.Count > 0)
            GraftDeadEntries(root, dead);
        StudioLog.Info(
            $"map ids: live tree bound ({CountNodes(root)} nodes), {dead.Count} dead entries grafted.");
    }

    private static void ApplyMapIds(
        MapWindow live, WindowNode ui, Dictionary<MapWindow, string> idsByNode)
    {
        if (idsByNode.TryGetValue(live, out var id))
            ui.MapId = id;
        for (var i = 0; i < live.Children.Count && i < ui.Children.Count; i++)
            ApplyMapIds(live.Children[i], ui.Children[i], idsByNode);
    }

    // Dead map entries (matched by nothing live) become offline children so
    // their stored traces stay reachable. Entries arrive parents-first, so a
    // grafted parent is already lookable-up when its children are processed.
    private static void GraftDeadEntries(
        WindowNode root, IReadOnlyList<TreeSnapshotNode> dead)
    {
        var byId = new Dictionary<string, WindowNode>(StringComparer.Ordinal);
        CollectNodesById(root, byId);
        foreach (var entry in dead)
        {
            if (byId.ContainsKey(entry.Id))
                continue;
            WindowNode? parent = null;
            if (entry.ParentId.Length == 0)
            {
                // A dead root (the live root took a fresh id): hang it under
                // the live root rather than dropping its whole subtree.
                if (!string.Equals(entry.Id, root.MapId, StringComparison.Ordinal))
                    parent = root;
            }
            else
            {
                byId.TryGetValue(entry.ParentId, out parent);
            }
            parent ??= root;
            var grafted = new WindowNode
            {
                Hwnd = IntPtr.Zero,
                Parent = parent,
            };
            CopyMapDataToNode(entry, grafted);
            parent.Children.Add(grafted);
            byId[entry.Id] = grafted;
        }
    }

    private static void CollectNodesById(WindowNode node, Dictionary<string, WindowNode> byId)
    {
        if (node.MapId.Length != 0 && !byId.ContainsKey(node.MapId))
            byId[node.MapId] = node;
        foreach (var child in node.Children)
            CollectNodesById(child, byId);
    }

    // Offline model from the working map: entries in stored order (parents
    // first), children nested by ParentId. Several roots hang under a
    // synthetic container so the view stays a tree.
    private static WindowNode? BuildOfflineModelFromMap(WindowMap map, string title)
    {
        if (map.Entries.Count == 0)
            return null;
        var models = new Dictionary<string, WindowNode>(StringComparer.Ordinal);
        var roots = new List<WindowNode>();
        foreach (var entry in map.Entries)
        {
            var node = new WindowNode { Hwnd = IntPtr.Zero };
            CopyMapDataToNode(entry, node);
            models[entry.Id] = node;
            if (entry.ParentId.Length == 0)
                roots.Add(node);
            else if (models.TryGetValue(entry.ParentId, out var parent))
            {
                node.Parent = parent;
                parent.Children.Add(node);
            }
            else
            {
                roots.Add(node);
            }
        }
        if (roots.Count == 0)
            return null;
        if (roots.Count == 1)
            return roots[0];
        var container = new WindowNode
        {
            Hwnd = IntPtr.Zero,
            ClassName = title,
            Title = "",
            VisibilityKind = "missing",
        };
        foreach (var root in roots)
        {
            root.Parent = container;
            container.Children.Add(root);
        }
        return container;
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
