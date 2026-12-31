namespace GlassUIStudio.Services.Project;

// Живое окно как вход сопоставления с картой: только данные, без HWND.
// Порядок детей — порядок обхода живого дерева. Чистая логика без Win32,
// покрывается headless-тестами.
public sealed class MapWindow
{
    // Нормализованный класс (WindowIdentity.NormalizeClass).
    public string Class { get; set; } = "";
    public string Title { get; set; } = "";
    public int ControlId { get; set; }
    public bool IsPopup { get; set; }
    // Полные данные для карты и офлайн-карточки (стиль + прямоугольник).
    public uint Style { get; set; }
    public uint ExStyle { get; set; }
    public int Left { get; set; }
    public int Top { get; set; }
    public int Right { get; set; }
    public int Bottom { get; set; }
    public List<MapWindow> Children { get; } = [];
}

// Карта окон цели (содержимое tree.json): стабильные Id вместо путей-папок.
// Сопоставление живого дерева с картой — позиционное внутри групп с ключом
// (class, controlId) в порядке обхода; Title в ключ не входит (волатилен:
// заголовки меняются от документа к документу). Совпавшее окно переиспользует
// Id (история трасс сохраняется), новое окно получает свежий Id, записи без
// живого соответствия остаются мёртвыми и прививаются офлайном при показе.
public sealed class WindowMap
{
    public List<TreeSnapshotNode> Entries { get; } = [];

    public static WindowMap FromNodes(IEnumerable<TreeSnapshotNode> nodes)
    {
        var map = new WindowMap();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in nodes)
        {
            if (node is null || !StudioProjectFormat.IsWindowId(node.Id) || !seen.Add(node.Id))
                continue;
            map.Entries.Add(CopyOf(node));
        }
        return map;
    }

    // Слияние baseline + draft: записи черновика побеждают по Id, новые Id
    // дописываются в порядке черновика. Порядок результата — порядок baseline
    // (родители раньше детей — инвариант записи), затем новые записи draft.
    public static WindowMap Merge(WindowMap baseline, WindowMap draft)
    {
        var merged = new WindowMap();
        var position = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var node in baseline.Entries)
        {
            position[node.Id] = merged.Entries.Count;
            merged.Entries.Add(CopyOf(node));
        }
        foreach (var node in draft.Entries)
        {
            if (position.TryGetValue(node.Id, out var at))
                merged.Entries[at] = CopyOf(node);
            else
            {
                position[node.Id] = merged.Entries.Count;
                merged.Entries.Add(CopyOf(node));
            }
        }
        return merged;
    }

    public TreeSnapshot ToSnapshot(string exe, string arch) => new()
    {
        TargetExe = exe,
        TargetArch = arch,
        CapturedUtc = DateTime.UtcNow,
        Nodes = Entries.Select(CopyOf).ToList(),
    };

    // Сопоставляет живое дерево с картой, раздавая Id (существующие
    // переиспользуются, новым выделяются wNNNN по нарастающей и СРАЗУ
    // дописываются в Entries — иначе их трассы остались бы сиротами).
    // idsByNode — Id для каждого живого узла; dead — записи карты без живого
    // соответствия в порядке карты (родители раньше детей) для офлайн-прививки.
    public void ResolveIds(
        MapWindow root,
        Dictionary<MapWindow, string> idsByNode,
        List<TreeSnapshotNode> dead) =>
        ResolveGroupIds([root], idsByNode, dead);

    // Раздача Id нескольким живым корням сразу: каждое независимое окно
    // цели — своя группа узлов. Сохранённый корень достаётся не более чем
    // одному живому окну (паросочетание один-к-одному), поэтому окно того же
    // класса (все окна папок Explorer — CabinetWClass с controlId 0) больше не
    // забирает чужую историю: лишние живые корни получают свежие Id, а их
    // сохранённые записи остаются мёртвыми до возвращения своего окна.
    public void ResolveGroupIds(
        IReadOnlyList<MapWindow> roots,
        Dictionary<MapWindow, string> idsByNode,
        List<TreeSnapshotNode> dead)
    {
        var byId = Entries.ToDictionary(n => n.Id, StringComparer.Ordinal);
        var childrenOf = new Dictionary<string, List<TreeSnapshotNode>>(StringComparer.Ordinal);
        var mapRoots = new List<TreeSnapshotNode>();
        foreach (var node in Entries)
        {
            if (!string.IsNullOrEmpty(node.ParentId) && byId.ContainsKey(node.ParentId))
            {
                if (!childrenOf.TryGetValue(node.ParentId, out var list))
                {
                    list = [];
                    childrenOf[node.ParentId] = list;
                }
                list.Add(node);
            }
            else
            {
                mapRoots.Add(node);
            }
        }
        var matched = new HashSet<string>(StringComparer.Ordinal);
        var used = new HashSet<string>(Entries.Select(n => n.Id), StringComparer.Ordinal);
        var claimed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var root in roots)
        {
            if (root is null)
                continue;
            var rootEntry = BestStoredRoot(mapRoots, root, claimed);
            if (rootEntry is null)
            {
                // Окно, которого карта ещё не знает: всё живое — новое. Новые
                // записи дописываются в карту (родитель — корень карты), иначе
                // их трассы остались бы сиротами без узла.
                AllocateFresh(root, parentId: "", idsByNode, used);
                continue;
            }
            claimed.Add(rootEntry.Id);
            MatchSubtree(rootEntry, root, childrenOf, matched, idsByNode, used);
        }
        // Свежие записи дописаны в Entries выше, но у них есть живое
        // соответствие по построению — мёртвыми они не являются.
        foreach (var id in idsByNode.Values)
            matched.Add(id);
        foreach (var node in Entries)
        {
            if (!matched.Contains(node.Id))
                dead.Add(node);
        }
    }

    // Диагностический путь по классам ("A/B/C") для заголовка трассы и логов.
    // Не идентификатор: индексов сиблингов у карты нет.
    public string DisplayPath(string id)
    {
        var byId = Entries.ToDictionary(n => n.Id, StringComparer.Ordinal);
        if (!byId.TryGetValue(id, out var node))
            return id;
        var parts = new List<string>();
        for (var current = node; current is not null; current = byId.TryGetValue(current.ParentId, out var parent) ? parent : null)
            parts.Add(string.IsNullOrEmpty(current.Class) ? "?" : current.Class);
        parts.Reverse();
        return string.Join('/', parts);
    }

    private static TreeSnapshotNode CopyOf(TreeSnapshotNode node) => new()
    {
        Id = node.Id,
        ParentId = node.ParentId,
        Class = node.Class,
        Title = node.Title,
        ControlId = node.ControlId,
        IsPopup = node.IsPopup,
        Style = node.Style,
        ExStyle = node.ExStyle,
        Left = node.Left,
        Top = node.Top,
        Right = node.Right,
        Bottom = node.Bottom,
    };

    private static bool IsSameWindow(TreeSnapshotNode entry, MapWindow live) =>
        string.Equals(entry.Class, live.Class, StringComparison.Ordinal) &&
        entry.ControlId == live.ControlId;

    // Лучшая свободная запись среди корней карты для живого окна. Класс и
    // controlId — фильтр, заголовок — сигнал (одинаковый заголовок почти всегда
    // то же окно: папка, документ), порядок карты — последний тай-брейк.
    // Ничего не подошло — null, живое окно станет новой группой.
    private static TreeSnapshotNode? BestStoredRoot(
        IReadOnlyList<TreeSnapshotNode> mapRoots, MapWindow live, HashSet<string> claimed)
    {
        TreeSnapshotNode? best = null;
        var bestScore = -1;
        foreach (var entry in mapRoots)
        {
            if (claimed.Contains(entry.Id) || !IsSameWindow(entry, live))
                continue;
            var score = TitleScore(entry.Title, live.Title);
            if (score > bestScore)
            {
                best = entry;
                bestScore = score;
            }
        }
        return best;
    }

    // 2 — заголовок совпал точно, 1 — совпал без регистра и крайних пробелов,
    // 0 — разный. Одинаковый заголовок почти всегда то же окно (папка,
    // документ), поэтому при равном классе он и решает, кому достанется запись;
    // переименованное окно всё равно получает свою запись, а не новую.
    private static int TitleScore(string stored, string live)
    {
        if (string.Equals(stored, live, StringComparison.Ordinal))
            return 2;
        if (stored.Trim().Length != 0 &&
            string.Equals(stored.Trim(), live.Trim(), StringComparison.OrdinalIgnoreCase))
            return 1;
        return 0;
    }

    private void MatchSubtree(
        TreeSnapshotNode entry,
        MapWindow live,
        Dictionary<string, List<TreeSnapshotNode>> childrenOf,
        HashSet<string> matched,
        Dictionary<MapWindow, string> idsByNode,
        HashSet<string> used)
    {
        matched.Add(entry.Id);
        idsByNode[live] = entry.Id;
        var stored = childrenOf.TryGetValue(entry.Id, out var list) ? list : [];
        var liveByKey = new Dictionary<(string, int), Queue<MapWindow>>();
        foreach (var child in live.Children)
        {
            var key = (child.Class, child.ControlId);
            if (!liveByKey.TryGetValue(key, out var queue))
            {
                queue = new Queue<MapWindow>();
                liveByKey[key] = queue;
            }
            queue.Enqueue(child);
        }
        foreach (var storedChild in stored)
        {
            var key = (storedChild.Class, storedChild.ControlId);
            if (liveByKey.TryGetValue(key, out var queue) && queue.Count > 0)
                MatchSubtree(storedChild, queue.Dequeue(), childrenOf, matched, idsByNode, used);
        }
        // Несопоставленные живые дети — целиком новые поддеревья: дописать
        // в карту под текущую запись, иначе трассы новых окон — сироты.
        foreach (var queue in liveByKey.Values)
        {
            while (queue.Count > 0)
                AllocateFresh(queue.Dequeue(), entry.Id, idsByNode, used);
        }
    }

    private void AllocateFresh(
        MapWindow live, string parentId,
        Dictionary<MapWindow, string> idsByNode, HashSet<string> used)
    {
        var id = NextId(used);
        used.Add(id);
        idsByNode[live] = id;
        Entries.Add(new TreeSnapshotNode
        {
            Id = id,
            ParentId = parentId,
            Class = live.Class,
            Title = live.Title,
            ControlId = live.ControlId,
            IsPopup = live.IsPopup,
            Style = live.Style,
            ExStyle = live.ExStyle,
            Left = live.Left,
            Top = live.Top,
            Right = live.Right,
            Bottom = live.Bottom,
        });
        foreach (var child in live.Children)
            AllocateFresh(child, id, idsByNode, used);
    }

    private static string NextId(HashSet<string> used)
    {
        var max = 0;
        foreach (var id in used)
        {
            if (id.Length > 1 && id[0] == 'w' && int.TryParse(id[1..], out var n) && n > max)
                max = n;
        }
        return "w" + (max + 1).ToString("D4");
    }
}
