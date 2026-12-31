// Группы окон цели: каждое независимое корневое окно процесса — своя группа
// узлов в дереве, со своей моделью и своим состоянием.
//
// Захват окна больше не заменяет дерево: группа добавляется к уже захваченным.
// Окно узнаётся по модели (класс корня, заголовок и состав иерархии), а не по
// HWND: переоткрытое окно с той же моделью — это то же окно, и его группа
// обновляется на месте; модель отличается (другая папка, другой документ,
// другой диалог) — это новая группа. Один корень показывается как раньше, без
// лишнего уровня; несколько корней живут под контейнером цели.
//
// Раздача Id карты тоже групповая: каждое живое окно получает свою сохранённую
// запись (не более одной на окно), поэтому окно того же класса не забирает
// историю чужого окна, а сохранённая запись без живого окна остаётся закрытой
// группой со своим поддеревом и трассами.
using System.Text;
using GlassUIStudio.Services;
using GlassUIStudio.Services.Project;

namespace GlassUIStudio;

public sealed partial class MainWindow
{
    // Одно захваченное независимое окно цели.
    private sealed class CapturedWindowGroup
    {
        // Живое окно; ноль — окно закрыто, модель и Id остались.
        public IntPtr Hwnd;
        public WindowNode Root = null!;
        // Ключ узнавания модели (для закрытой группы — id корневой записи карты).
        public string Signature = "";
        public string ClassName = "";
        public string Title = "";
        // Id корневой записи карты после раздачи (пусто у свободного анализа без карты).
        public string MapId = "";
        // Последнее увиденное состояние: маркеры пересчитываются только на
        // переходах, а не каждый тик таймера.
        public TargetWindowState LastState;
    }

    // Потолок групп на проект (plan §4.8): столько деревьев по 2000 узлов
    // студия ещё показывает без риска, а больше — уже не «несколько окон».
    private const int MaxWindowGroups = 32;

    // Порядок — порядок захвата: первая группа стоит первой в дереве.
    private readonly List<CapturedWindowGroup> _windowGroups = [];
    private int _activeGroupIndex;

    private CapturedWindowGroup? ActiveWindowGroup =>
        _activeGroupIndex >= 0 && _activeGroupIndex < _windowGroups.Count
            ? _windowGroups[_activeGroupIndex]
            : _windowGroups.Count > 0 ? _windowGroups[0] : null;

    // Модель окна для узнавания: класс и заголовок корня плюс состав иерархии
    // (класс и controlId узлов в порядке обхода). Переоткрытое окно даёт ту же
    // модель; другая папка или документ отличается заголовком; другое окно того
    // же класса — составом.
    private static string WindowGroupSignature(WindowNode root)
    {
        var builder = new StringBuilder();
        builder.Append(WindowIdentity.NormalizeClass(root.ClassName)).Append('|')
            .Append(root.Title.Trim()).Append('|');
        AppendSignature(root, builder, 0);
        // FNV-1a: короткий детерминированный ключ, сравнение — по строке.
        var hash = 2166136261u;
        foreach (var c in builder.ToString())
        {
            hash ^= c;
            hash *= 16777619u;
        }
        return "sig" + hash.ToString("X8");
    }

    private static void AppendSignature(WindowNode node, StringBuilder builder, int depth)
    {
        if (depth > 24)
            return;
        builder.Append(WindowIdentity.NormalizeClass(node.ClassName))
            .Append('#').Append(node.ControlId)
            .Append('[').Append(node.Children.Count).Append(']')
            .Append('/');
        foreach (var child in node.Children)
            AppendSignature(child, builder, depth + 1);
    }

    // Захват или привязка корневого окна. Совпавшая модель обновляет свою
    // группу на месте (окно переоткрыли — это не другое окно), новая модель
    // добавляет группу. Принятое окно становится активным.
    private CapturedWindowGroup AdoptCapturedWindow(WindowNode root, IntPtr hwnd)
    {
        var signature = WindowGroupSignature(root);
        var group = _windowGroups.FirstOrDefault(g => hwnd != IntPtr.Zero && g.Hwnd == hwnd);
        if (group is null)
        {
            // То же окно, переоткрытое: прежний HWND уже мёртв, а модель
            // совпала — группа обновляется на месте, а не плодит двойника.
            group = _windowGroups.FirstOrDefault(g =>
                !NativeMethods.IsWindow(g.Hwnd) && g.Signature == signature);
        }
        var added = group is null;
        if (group is null)
        {
            group = new CapturedWindowGroup();
            _windowGroups.Add(group);
        }
        root.Parent = null;
        group.Hwnd = hwnd;
        group.Root = root;
        group.Signature = signature;
        group.ClassName = root.ClassName;
        group.Title = root.Title;
        group.LastState = TargetWindowState.Live;
        _activeGroupIndex = _windowGroups.IndexOf(group);
        StudioLog.Info(added
            ? $"window group added: class={root.ClassName} title=\"{root.Title}\" groups={_windowGroups.Count}"
            : $"window group updated: class={root.ClassName} title=\"{root.Title}\" groups={_windowGroups.Count}");
        return group;
    }

    private void ClearWindowGroups()
    {
        _windowGroups.Clear();
        _activeGroupIndex = 0;
    }

    // Корень показанного дерева: одна группа — её корень (как раньше), несколько
    // — контейнер цели, под которым стоят группы. Контейнер не окно: у него нет
    // HWND, и маркеры окна на нём не рисуются.
    private WindowNode? BuildForestRoot()
    {
        if (_windowGroups.Count == 0)
            return null;
        foreach (var group in _windowGroups)
            group.Root.Parent = null;
        if (_windowGroups.Count == 1)
            return _windowGroups[0].Root;
        var container = new WindowNode
        {
            Hwnd = IntPtr.Zero,
            ClassName = _draftViewExe.Length != 0 ? _draftViewExe : ProjectDisplayName(),
            Title = "",
            IsGroupContainer = true,
            VisibilityKind = "visible",
        };
        foreach (var group in _windowGroups)
        {
            group.Root.Parent = container;
            container.Children.Add(group.Root);
        }
        return container;
    }

    // Показ леса: Id из карты, закрытые группы, контейнер, маркеры и само
    // дерево — одним проходом, чтобы экран не показывал полусобранное состояние.
    private void PresentWindowForest(IntPtr selectedHwnd)
    {
        // Сначала карта и закрытые группы: лес собирается уже с ними.
        var dead = ResolveForestIds(out var liveRoots);
        AddClosedGroupsFromDead(dead);
        var forest = BuildForestRoot();
        if (forest is null)
            return;
        _treeRoot = forest;
        if (dead.Count > 0)
            GraftDeadChildren(forest, dead);
        ComputeNodeGlyphs(forest);
        ApplyTree(forest, selectedHwnd, WindowNode.SelectedHighlightBrush);
        QueueDraftMarksRefresh();
        StudioLog.Info(
            $"window forest: groups={_windowGroups.Count} live={liveRoots} dead={dead.Count} " +
            $"root={forest.ClassName} nodes={CountNodes(forest)}.");
    }

    // Первый настоящий узел леса: контейнер групп окном не является, трасс у
    // него нет — выделение по умолчанию берёт первое окно первой группы.
    private static WindowNode? FirstWindowNode(WindowNode node)
    {
        if (!node.IsGroupContainer)
            return node;
        foreach (var child in node.Children)
        {
            var found = FirstWindowNode(child);
            if (found is not null)
                return found;
        }
        return null;
    }

    // Показ проекта без живого окна: каждая сохранённая корневая запись карты
    // становится закрытой группой, поэтому на экране оказываются те же окна
    // цели, что были захвачены, и их трассы доступны кликом без привязки к
    // процессу. Тот же путь используется после закрытия окна: группы не
    // исчезают, а краснеют.
    private bool BindOfflineForest()
    {
        var map = _draftViewMap;
        if (map is null || map.Entries.Count == 0)
            return false;
        ClearWindowGroups();
        foreach (var entry in map.Entries)
        {
            if (entry.ParentId.Length == 0)
                AddClosedGroup(entry);
        }
        if (_windowGroups.Count == 0)
            return false;
        _activeGroupIndex = 0;
        PresentWindowForest(IntPtr.Zero);
        StudioLog.Info($"offline forest: groups={_windowGroups.Count} of {map.Entries.Count} entries.");
        return true;
    }

    // Состояние группы: окно на экране, свёрнуто или закрыто.
    private static TargetWindowState GroupStateOf(CapturedWindowGroup group)
    {
        if (group.Hwnd == IntPtr.Zero || !NativeMethods.IsWindow(group.Hwnd))
            return TargetWindowState.Absent;
        return NativeMethods.IsIconic(group.Hwnd) ? TargetWindowState.Minimized : TargetWindowState.Live;
    }

    private bool HasLiveGroupWindow()
    {
        foreach (var group in _windowGroups)
        {
            if (GroupStateOf(group) != TargetWindowState.Absent)
                return true;
        }
        return false;
    }

    // Сколько групп закрыто и сколько их всего — для сводных уведомлений.
    private (int Closed, int Total) CountClosedWindowGroups()
    {
        var closed = 0;
        foreach (var group in _windowGroups)
        {
            if (GroupStateOf(group) == TargetWindowState.Absent)
                closed++;
        }
        return (closed, _windowGroups.Count);
    }

    private void ActivateWindowGroup(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
            return;
        for (var i = 0; i < _windowGroups.Count; i++)
        {
            if (_windowGroups[i].Hwnd != hwnd)
                continue;
            _activeGroupIndex = i;
            return;
        }
    }

    // Прочие независимые корневые окна того же процесса: каждое становится
    // своей группой. Дерево каждого строится в фоне (BuildTree — HWND-вызовы),
    // а захват отменяется по поколению, если пользователь тут же прицелился
    // заново. Захваченный корень остаётся активным в конце, что бы ни
    // добавилось рядом.
    // captureRequest < 0 — вызов из привязки проекта: поколения захвата там
    // нет, отменять нечего.
    private async Task CaptureSiblingWindowsAsync(
        uint processId, IntPtr primaryRoot, int captureRequest = -1)
    {
        List<WindowElement> siblings;
        try
        {
            siblings = WindowProbe.EnumerateTargetWindows(processId, primaryRoot);
        }
        catch (Exception ex)
        {
            StudioLog.Warn("sibling window enumeration failed: " + ex.Message);
            return;
        }
        foreach (var element in siblings)
        {
            if (_windowGroups.Count >= MaxWindowGroups)
            {
                StudioLog.Warn($"window groups: limit {MaxWindowGroups} reached, the rest is ignored.");
                break;
            }
            // Захват отменён (прицел заново или уход в Idle) — соседей не
            // собираем: их дерево принадлежало бы уже другой сессии.
            if (captureRequest >= 0 &&
                (captureRequest != _captureRequestSerial || _capturedElement is null))
                return;
            var rootOwner = element.RootOwnerHwnd != IntPtr.Zero ? element.RootOwnerHwnd : element.Hwnd;
            if (rootOwner == primaryRoot || NativeMethods.IsIconic(rootOwner))
                continue;
            if (_windowGroups.Any(g => g.Hwnd == rootOwner))
                continue;
            WindowNode? tree = null;
            try
            {
                tree = await Task.Run(() => WindowProbe.BuildTree(rootOwner, element.Hwnd));
            }
            catch (Exception ex)
            {
                StudioLog.Warn("sibling window tree build failed: " + ex.Message);
            }
            if (tree is null)
                continue;
            AdoptCapturedWindow(tree, rootOwner);
        }
        ActivateWindowGroup(primaryRoot);
    }

    // Маркеры одной группы: только на переходах состояния. Закрытое окно —
    // красные узлы, свёрнутое — жёлтые; дерево, выбор и трассы остаются
    // рабочими в любом случае.
    private void RefreshGroupMarkers(CapturedWindowGroup group)
    {
        var state = GroupStateOf(group);
        if (state == group.LastState)
            return;
        group.LastState = state;
        if (state == TargetWindowState.Absent)
        {
            WindowProbe.MarkWindowTreeUnavailable(group.Root);
            return;
        }
        WindowProbe.RefreshWindowTreeAvailability(group.Root);
        SetTargetMinimized(group.Root, state == TargetWindowState.Minimized);
    }

    private void RefreshAllGroupMarkers()
    {
        foreach (var group in _windowGroups)
            RefreshGroupMarkers(group);
    }

    // ── Id карты по группам ────────────────────────────────────────────────

    // Раздаёт Id карты каждому живому окну-группе. Возвращает мёртвые записи:
    // их корни становятся закрытыми группами, а потомки живых узлов
    // прививаются в лес при показе.
    private List<TreeSnapshotNode> ResolveForestIds(out int liveRoots)
    {
        liveRoots = 0;
        var dead = new List<TreeSnapshotNode>();
        var map = _draftViewMap;
        if (map is null)
            return dead;
        var liveGroups = new List<CapturedWindowGroup>();
        var liveTrees = new List<MapWindow>();
        foreach (var group in _windowGroups)
        {
            if (group.Hwnd == IntPtr.Zero)
                continue;
            liveGroups.Add(group);
            liveTrees.Add(ToMapWindow(group.Root));
        }
        liveRoots = liveGroups.Count;
        if (liveRoots == 0)
            return dead;
        var idsByNode = new Dictionary<MapWindow, string>();
        map.ResolveGroupIds(liveTrees, idsByNode, dead);
        var liveIds = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < liveGroups.Count; i++)
        {
            ApplyMapIds(liveTrees[i], liveGroups[i].Root, idsByNode);
            liveGroups[i].MapId = idsByNode.TryGetValue(liveTrees[i], out var id) ? id : "";
            liveIds.Add(liveGroups[i].MapId);
        }
        // Ожившая запись: закрытая группа, чей корень теперь принадлежит живому
        // окну, убирается — иначе в дереве было бы две копии одного окна.
        _windowGroups.RemoveAll(g =>
            g.Hwnd == IntPtr.Zero && g.MapId.Length != 0 && liveIds.Contains(g.MapId));
        if (_activeGroupIndex >= _windowGroups.Count)
            _activeGroupIndex = _windowGroups.Count > 0 ? _windowGroups.Count - 1 : 0;
        return dead;
    }

    // Мёртвые корни карты — закрытые группы со своим поддеревом: окна нет, а
    // его трассы остаются достижимыми. Живое окно с той же записью потом
    // обновит группу на месте, а не создаст вторую.
    private void AddClosedGroupsFromDead(IReadOnlyList<TreeSnapshotNode> dead)
    {
        if (dead.Count == 0)
            return;
        var roots = new List<TreeSnapshotNode>();
        foreach (var entry in dead)
        {
            if (entry.ParentId.Length == 0)
                roots.Add(entry);
        }
        foreach (var entry in roots)
            AddClosedGroup(entry);
    }

    private void AddClosedGroup(TreeSnapshotNode rootEntry)
    {
        if (_windowGroups.Any(g => g.Signature == rootEntry.Id))
            return;
        var root = new WindowNode { Hwnd = IntPtr.Zero };
        CopyMapDataToNode(rootEntry, root);
        var map = _draftViewMap;
        if (map is not null)
        {
            var children = new Dictionary<string, List<TreeSnapshotNode>>(StringComparer.Ordinal);
            foreach (var entry in map.Entries)
            {
                if (entry.ParentId.Length == 0)
                    continue;
                if (!children.TryGetValue(entry.ParentId, out var list))
                    children[entry.ParentId] = list = [];
                list.Add(entry);
            }
            BuildStoredSubtree(root, rootEntry.Id, children, 0);
        }
        _windowGroups.Add(new CapturedWindowGroup
        {
            Hwnd = IntPtr.Zero,
            Root = root,
            Signature = rootEntry.Id,
            ClassName = rootEntry.Class,
            Title = rootEntry.Title,
            MapId = rootEntry.Id,
        });
    }

    private void BuildStoredSubtree(
        WindowNode parent, string parentId,
        Dictionary<string, List<TreeSnapshotNode>> children, int depth)
    {
        if (depth > 64 || !children.TryGetValue(parentId, out var list))
            return;
        foreach (var entry in list)
        {
            var child = new WindowNode { Hwnd = IntPtr.Zero, Parent = parent };
            CopyMapDataToNode(entry, child);
            parent.Children.Add(child);
            BuildStoredSubtree(child, entry.Id, children, depth + 1);
        }
    }

    // Мёртвые потомки живых узлов прививаются на свои места в лесу.
    private static void GraftDeadChildren(WindowNode forest, IReadOnlyList<TreeSnapshotNode> dead)
    {
        var byId = new Dictionary<string, WindowNode>(StringComparer.Ordinal);
        CollectNodesById(forest, byId);
        foreach (var entry in dead)
        {
            if (entry.ParentId.Length == 0 || byId.ContainsKey(entry.Id))
                continue;
            if (!byId.TryGetValue(entry.ParentId, out var parent))
                continue;
            var grafted = new WindowNode { Hwnd = IntPtr.Zero, Parent = parent };
            CopyMapDataToNode(entry, grafted);
            parent.Children.Add(grafted);
            byId[entry.Id] = grafted;
        }
    }
}
