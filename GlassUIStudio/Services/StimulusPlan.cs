using System.Text;

namespace GlassUIStudio.Services;

// Тип элемента, от которого зависит hover-стимул. Решение и таблица «класс ->
// что у него загорается» — TraceStimulusPlan.md, §3; здесь только код.
public enum StimulusClass
{
    Unknown = 0,

    // Вся поверхность элемента — одна горячая область (кнопка, поле ввода).
    Button,
    TextInput,

    // Горячее состояние живёт в пунктах: строки дерева, пункты списка,
    // пункты заголовка, кнопки панели, язычки вкладок.
    TreeView,
    ListView,
    Header,
    Toolbar,
    Tab,
    ScrollBar,

    // Рисуется композицией (WinUI/UWP): детуры GDI не видят ничего, стимул
    // бессмыслен — сбор откатывается на перерисовку без стимула.
    CompositionOnly,
}

// Цель стимула: всё, что нужно планировщику, читается один раз, до сбора.
// Ширина/высота — клиентская область: точки плана считаются в её координатах.
public sealed record StimulusTarget(
    IntPtr Hwnd,
    string ClassName,
    uint Style,
    uint ExStyle,
    int Width,
    int Height)
{
    public static StimulusTarget Read(IntPtr hwnd)
    {
        var name = "";
        if (hwnd != IntPtr.Zero)
        {
            var buffer = new StringBuilder(128);
            if (NativeMethods.GetClassNameW(hwnd, buffer, buffer.Capacity) > 0)
                name = buffer.ToString();
        }
        var width = 0;
        var height = 0;
        if (hwnd != IntPtr.Zero && NativeMethods.GetClientRect(hwnd, out var rect))
        {
            width = Math.Max(0, rect.Right - rect.Left);
            height = Math.Max(0, rect.Bottom - rect.Top);
        }
        var style = hwnd == IntPtr.Zero ? 0u : unchecked((uint)NativeMethods.GetWindowLong32(hwnd, NativeMethods.GWL_STYLE));
        var exStyle = hwnd == IntPtr.Zero ? 0u : unchecked((uint)NativeMethods.GetWindowLong32(hwnd, NativeMethods.GWL_EXSTYLE));
        return new StimulusTarget(hwnd, name, style, exStyle, width, height);
    }
}

// Что удалось прочитать о содержимом сообщениями без указателей: они
// безопасны между процессами (см. TraceStimulusPlan.md §4, вариант A).
// Note — причина, которую стоит назвать в логе до попыток, например
// "no-track-select": строка элемента не загорится, и это не промах точки.
public sealed record StimulusFacts(
    int ItemCount = 0,
    int RowHeight = 0,
    int HeaderHeight = 0,
    int Indent = 0,
    int ScrollBarWidth = 0,
    bool ReportView = false,
    bool TrackSelect = false,
    bool HotTrack = false,
    bool VerticalScroll = false,
    string Note = "")
{
    public static readonly StimulusFacts Empty = new();
}

// Второй сдвиг внутри той же цели («проезд» курсора) — был у кнопок и
// остаётся только у них: у пунктов он уводил бы на соседний пункт. Отдельная
// структура, а не поле того же типа: struct не может содержать сам себя даже
// через Nullable (CS0523, цикл в макете).
public readonly record struct StimulusNudge(int X, int Y);

// Одна точка плана.
public readonly record struct StimulusCandidate(int X, int Y, string Kind)
{
    public StimulusNudge? Nudge { get; init; }
}

// Планировщик стимула: чистые функции «класс + стиль -> тип» и
// «тип + прямоугольник + факты -> кандидаты». Чистота нужна не для красоты:
// зеркало этого кода живёт в GlassSetup/tests/studio_stimulus_mock.py, потому
// что Windows здесь нет ни у кого (TraceStimulusPlan.md §9).
public static class StimulusPlan
{
    // Лестница: больше пяти кандидатов — это уже sweep, а не прицельная проба.
    public const int MaxCandidates = 5;

    // Шаг sweep: шестая часть высоты, не меньше 8 px.
    public const int SweepGridDivisor = 6;
    public const int MinSweepStep = 8;

    public static StimulusClass Classify(string? className, uint style, uint exStyle)
    {
        if (string.IsNullOrEmpty(className))
            return StimulusClass.Unknown;
        if (Equal(className, "Button"))
            return StimulusClass.Button;
        if (Equal(className, "SysTreeView32"))
            return StimulusClass.TreeView;
        if (Equal(className, "SysListView32"))
            return StimulusClass.ListView;
        if (Equal(className, "SysHeader32"))
            return StimulusClass.Header;
        if (Equal(className, "ToolbarWindow32"))
            return StimulusClass.Toolbar;
        if (Equal(className, "SysTabControl32"))
            return StimulusClass.Tab;
        if (Equal(className, "ScrollBar"))
            return StimulusClass.ScrollBar;
        if (Equal(className, "Edit") || Equal(className, "ComboBox") ||
            Equal(className, "ComboBoxEx32") || Equal(className, "Static") ||
            className.StartsWith("RichEdit", StringComparison.OrdinalIgnoreCase) ||
            className.StartsWith("RICHEDIT", StringComparison.OrdinalIgnoreCase))
            return StimulusClass.TextInput;
        if (Equal(className, "DirectUIHWND") ||
            className.Contains("Composition", StringComparison.OrdinalIgnoreCase) ||
            className.Contains("Content.DesktopChildSiteBridge", StringComparison.OrdinalIgnoreCase) ||
            className.Contains("Windows.UI.Input.InputSite", StringComparison.OrdinalIgnoreCase))
            return StimulusClass.CompositionOnly;
        return StimulusClass.Unknown;
    }

    // Кандидаты по типу. Нулевой прямоугольник — не повод гадать: пустой план
    // означает «стимула не будет», и сбор откатывается на перерисовку.
    public static IReadOnlyList<StimulusCandidate> Points(
        StimulusClass type, int width, int height, StimulusFacts facts)
    {
        var points = new List<StimulusCandidate>();
        if (width < 8 || height < 8)
        {
            if (width > 0 && height > 0)
                points.Add(new StimulusCandidate(width / 2, height / 2, "centre"));
            return points;
        }
        switch (type)
        {
            case StimulusClass.CompositionOnly:
                // Композиция: ни одна точка не даст GDI-рисования.
                break;
            case StimulusClass.Button:
            case StimulusClass.TextInput:
            {
                var cx = width / 2;
                var cy = height / 2;
                // «Проезд» остаётся внутри той же цели: сдвиг на восемь/шесть
                // пикселей, но не за край клиентской области.
                points.Add(new StimulusCandidate(cx, cy, "centre")
                {
                    Nudge = new StimulusNudge(
                        Math.Min(width - 2, cx + 8), Math.Min(height - 2, cy + 6)),
                });
                break;
            }
            case StimulusClass.TreeView:
            {
                var row = facts.RowHeight > 4 ? facts.RowHeight : height / 8;
                var x = Clamp(facts.Indent + 3 * row + 12, 2, width - 2);
                var top = row / 2;
                // Строка дерева, соседняя строка (переход пункта), ещё одна —
                // на случай строки-заголовка группы сверху.
                for (var i = 0; i < 3 && top + i * row < height; i++)
                    points.Add(new StimulusCandidate(x, top + i * row,
                        i == 0 ? "tree-row" : "tree-row-next"));
                // Глиф раскрытия живёт слева от текста и загорается отдельно.
                points.Add(new StimulusCandidate(Clamp(facts.Indent + row / 2, 2, width - 2), top, "tree-glyph"));
                points.Add(new StimulusCandidate(width / 2, height / 2, "centre"));
                break;
            }
            case StimulusClass.ListView:
            {
                var row = facts.RowHeight > 4 ? facts.RowHeight : height / 8;
                var y = facts.HeaderHeight + row / 2;
                var x = Clamp(24, 2, width - 2);
                if (facts.VerticalScroll)
                    x = Clamp(24, 2, Math.Max(2, width - facts.ScrollBarWidth - 4));
                // Первый пункт под заголовком, второй пункт (переход), центр.
                points.Add(new StimulusCandidate(x, Clamp(y, 2, height - 2), "list-row"));
                points.Add(new StimulusCandidate(x, Clamp(y + row, 2, height - 2), "list-row-next"));
                if (!facts.ReportView)
                {
                    // Значковый/списочный вид: первый слот сетки и его сосед.
                    var slot = row > 8 ? row : Math.Max(16, height / 6);
                    points.Add(new StimulusCandidate(Clamp(slot / 2, 2, width - 2), Clamp(slot / 2, 2, height - 2), "list-slot"));
                    points.Add(new StimulusCandidate(Clamp(slot / 2, 2, width - 2), Clamp(slot / 2 + slot, 2, height - 2), "list-slot-next"));
                }
                points.Add(new StimulusCandidate(width / 2, Math.Max(height / 2, Clamp(y, 2, height - 2)), "centre"));
                break;
            }
            case StimulusClass.Header:
            {
                var count = Math.Clamp(facts.ItemCount, 1, 4);
                var y = height / 2;
                for (var i = 0; i < count && i < 3; i++)
                {
                    var x = width * (2 * i + 1) / (2 * count);
                    // Точка на разделителе — курсор изменения ширины, не пункт.
                    if (NearDivider(x, width, count))
                        continue;
                    points.Add(new StimulusCandidate(x, y, "header-item"));
                }
                points.Add(new StimulusCandidate(width / 4, Math.Max(4, height / 4), "header-caption"));
                points.Add(new StimulusCandidate(width / 2, y, "centre"));
                break;
            }
            case StimulusClass.Toolbar:
            {
                points.Add(new StimulusCandidate(width / 8, height / 2, "toolbar-button"));
                points.Add(new StimulusCandidate(width / 4, height / 2, "toolbar-button-next"));
                points.Add(new StimulusCandidate(width / 2, height / 2, "centre"));
                break;
            }
            case StimulusClass.Tab:
            {
                // Полоса язычков — верхние ~24 px, дальше начинается страница.
                var y = Math.Max(4, Math.Min(height / 2, 12));
                points.Add(new StimulusCandidate(width / 8, y, "tab-item"));
                points.Add(new StimulusCandidate(width / 4, y, "tab-item-next"));
                points.Add(new StimulusCandidate(width / 2, y, "centre"));
                break;
            }
            case StimulusClass.ScrollBar:
                points.Add(new StimulusCandidate(width / 2, height / 2, "centre"));
                break;
            default:
            {
                // Незнакомый класс: центр, смещения внутри и сетка строк — те же
                // кандидаты, что у item-контролов, применённые вслепую.
                points.Add(new StimulusCandidate(width / 2, height / 2, "centre"));
                points.Add(new StimulusCandidate(3 * width / 8, height / 2, "offset"));
                points.Add(new StimulusCandidate(Math.Max(2, width / 6), Math.Max(2, height / 6), "row"));
                points.Add(new StimulusCandidate(width / 2, Math.Max(2, height / 6), "row-next"));
                break;
            }
        }
        return points;
    }

    // Нужен ли этому типу точный прямоугольник из дерева доступности: у
    // кнопки он ничего не добавляет (вся поверхность — одна горячая область),
    // а межпроцессный вызов стоит времени и потока.
    public static bool WantsGeometry(StimulusClass type) => type switch
    {
        StimulusClass.TreeView or StimulusClass.ListView or StimulusClass.Header or
        StimulusClass.Toolbar or StimulusClass.Tab or StimulusClass.ScrollBar or
        StimulusClass.Unknown => true,
        _ => false,
    };

    // Точный пункт из дерева доступности (вариант C): он идёт первым, потому
    // что это прямоугольник самого пункта, а не догадка о его месте.
    public static IReadOnlyList<StimulusCandidate> Refine(
        IReadOnlyList<StimulusCandidate> points, int width, int height, int itemX, int itemY)
    {
        if (itemX < 0 || itemY < 0 || itemX >= width || itemY >= height)
            return points;
        var refined = new List<StimulusCandidate>(points.Count + 1);
        var known = false;
        foreach (var point in points)
        {
            if (point.X == itemX && point.Y == itemY)
                known = true;
            refined.Add(point);
        }
        if (!known)
            refined.Insert(0, new StimulusCandidate(itemX, itemY, "item-rect"));
        return refined;
    }

    // Типы, у которых горячее состояние живёт только на собственной
    // поверхности цели: движение, разрешённое в дочернее окно (заголовок
    // списка, страница вкладки, комбобокс панели), — это hover другого
    // элемента, и его записи не должны засчитываться цели. Заголовок списка —
    // главный случай: SysHeader32 с HDS_HOTTRACK рисует пункт при любом
    // движении, и трасса «списка» оказывалась трассой заголовка.
    public static bool RequiresOwnSurface(StimulusClass type) => type switch
    {
        StimulusClass.ListView or StimulusClass.TreeView or
        StimulusClass.Toolbar or StimulusClass.Tab => true,
        _ => false,
    };

    // Последний шаг лестницы: вертикальный проход двумя колонками с шагом в
    // шестую часть высоты. Трасса после sweep содержит несколько переходов —
    // поэтому он последний и помечен в логе (TraceStimulusPlan.md §5, S5).
    // topInset — полоса сверху, которую sweep не трогает: у списка в режиме
    // отчёта это заголовок (дочернее окно с собственным hover).
    public static IReadOnlyList<StimulusCandidate> Sweep(int width, int height, int topInset = 0)
    {
        var points = new List<StimulusCandidate>();
        if (width < 8 || height < 8)
            return points;
        var top = Math.Clamp(topInset, 0, Math.Max(0, height - 8));
        var step = Math.Max(MinSweepStep, (height - top) / SweepGridDivisor);
        for (var y = top + step / 2; y < height - 2 && points.Count < MaxCandidates; y += step)
        {
            points.Add(new StimulusCandidate(width / 4, y, "sweep"));
            if (points.Count >= MaxCandidates)
                break;
            points.Add(new StimulusCandidate(width / 2, y, "sweep"));
        }
        return points;
    }

    private static bool Equal(string left, string right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static bool NearDivider(int x, int width, int count)
    {
        for (var i = 1; i < count; i++)
        {
            if (Math.Abs(x - width * i / count) < 4)
                return true;
        }
        return false;
    }

    private static int Clamp(int value, int low, int high) =>
        high < low ? low : Math.Clamp(value, low, high);
}
