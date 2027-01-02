namespace GlassUIStudio.Services;

/// <summary>Есть ли у элемента состояние наведения, которое можно снять Hover-трассой.</summary>
public enum HoverAvailability
{
    /// <summary>Класс незнаком или зависит от приложения: ничего не утверждаем.</summary>
    Unknown = 0,

    /// <summary>Элемент перерисовывается при наведении.</summary>
    Available,

    /// <summary>Элемент на наведение не реагирует: Hover-трасса совпадёт с обычной перерисовкой.</summary>
    Unavailable,
}

/// <summary>
/// Вердикт: доступность и код причины — суффикс ключа ресурса
/// <c>Trace_HoverReason*</c> (пустой, когда причины нет).
/// </summary>
public readonly record struct HoverVerdict(HoverAvailability Availability, string Reason)
{
    public static readonly HoverVerdict Unknown = new(HoverAvailability.Unknown, "");
    public static readonly HoverVerdict Available = new(HoverAvailability.Available, "");
    public static HoverVerdict No(string reason) => new(HoverAvailability.Unavailable, reason);
}

// Анализ элемента на предмет hover-состояния — до сбора, по тем же фактам,
// на которых строится стимул (TraceStimulusPlan.md §3): класс, стиль и
// расширенный стиль списка. Чистая часть (Judge) зеркалится в
// GlassSetup/tests/studio_stimulus_mock.py; запрос стиля списка — в Assess.
//
// Оговорка, которую нельзя снять снаружи процесса: список и дерево с темой
// Explorer (SetWindowTheme L"Explorer") подсвечивают пункт и без
// *_TRACKSELECT, а тему чужого окна прочитать нечем. Поэтому текст причины
// для них упоминает тему, а стимул всё равно пробует точки: вердикт —
// предупреждение пользователю, не запрет сбора.
public static class HoverSupport
{
    private const uint BS_TYPEMASK = 0x0000000F;
    private const uint BS_GROUPBOX = 0x00000007;
    private const uint BS_OWNERDRAW = 0x0000000B;
    private const uint TVS_TRACKSELECT = 0x0200;
    private const uint HDS_HOTTRACK = 0x0004;
    private const uint TBSTYLE_FLAT = 0x0800;
    private const uint TCS_HOTTRACK = 0x0040;
    private const uint TCS_OWNERDRAWFIXED = 0x2000;
    private const uint LVS_EX_TRACKSELECT = 0x00000008;
    private const uint LVS_EX_ONECLICKACTIVATE = 0x00000040;
    private const uint LVS_EX_TWOCLICKACTIVATE = 0x00000080;
    private const uint LVS_OWNERDRAWFIXED = 0x0400;

    private const uint LVM_GETEXTENDEDLISTVIEWSTYLE = 0x1000 + 55;
    private const uint SMTO_ABORTIFHUNG = 0x0002;
    private const uint QueryTimeoutMs = 200;

    // Живой элемент: читает расширенный стиль списка сообщением без
    // указателей и отдаёт вердикт. Мёртвый HWND — Unknown: стилей не узнать.
    public static HoverVerdict Assess(IntPtr hwnd, string? className, uint style, uint exStyle)
    {
        var type = StimulusPlan.Classify(className, style, exStyle);
        var extended = 0u;
        if (type == StimulusClass.ListView)
        {
            if (hwnd == IntPtr.Zero || !NativeMethods.IsWindow(hwnd))
                return HoverVerdict.Unknown;
            if (NativeMethods.SendMessageTimeoutW(hwnd, LVM_GETEXTENDEDLISTVIEWSTYLE, IntPtr.Zero, IntPtr.Zero,
                    SMTO_ABORTIFHUNG, QueryTimeoutMs, out var result) == IntPtr.Zero)
                return HoverVerdict.Unknown;
            extended = unchecked((uint)result.ToUInt64());
        }
        return Judge(type, className, style, extended);
    }

    // Чистое решение «тип + стили -> вердикт». listExtended — расширенный
    // стиль списка (для остальных типов игнорируется).
    public static HoverVerdict Judge(StimulusClass type, string? className, uint style, uint listExtended)
    {
        switch (type)
        {
            case StimulusClass.Button:
            {
                var kind = style & BS_TYPEMASK;
                if (kind == BS_GROUPBOX)
                    return HoverVerdict.No("GroupBox");
                if (kind == BS_OWNERDRAW)
                    return HoverVerdict.Unknown;
                return HoverVerdict.Available;
            }
            case StimulusClass.TextInput:
                // Static — единственный «текстовый» класс без реакции на курсор;
                // поле ввода и комбобокс в теме подсвечивают рамку.
                return string.Equals(className, "Static", StringComparison.OrdinalIgnoreCase)
                    ? HoverVerdict.No("Static")
                    : HoverVerdict.Available;
            case StimulusClass.TreeView:
                return (style & TVS_TRACKSELECT) != 0
                    ? HoverVerdict.Available
                    : HoverVerdict.No("TreeNoTrackSelect");
            case StimulusClass.ListView:
            {
                if ((style & LVS_OWNERDRAWFIXED) != 0)
                    return HoverVerdict.Unknown;
                var hot = (listExtended & (LVS_EX_TRACKSELECT | LVS_EX_ONECLICKACTIVATE | LVS_EX_TWOCLICKACTIVATE)) != 0;
                return hot ? HoverVerdict.Available : HoverVerdict.No("ListNoTrackSelect");
            }
            case StimulusClass.Header:
                return (style & HDS_HOTTRACK) != 0
                    ? HoverVerdict.Available
                    : HoverVerdict.No("HeaderNoHotTrack");
            case StimulusClass.Toolbar:
                return (style & TBSTYLE_FLAT) != 0
                    ? HoverVerdict.Available
                    : HoverVerdict.No("ToolbarNotFlat");
            case StimulusClass.Tab:
                if ((style & TCS_OWNERDRAWFIXED) != 0)
                    return HoverVerdict.Unknown;
                return (style & TCS_HOTTRACK) != 0
                    ? HoverVerdict.Available
                    : HoverVerdict.No("TabNoHotTrack");
            case StimulusClass.ScrollBar:
                return HoverVerdict.Available;
            case StimulusClass.CompositionOnly:
                return HoverVerdict.No("Composition");
            default:
                return HoverVerdict.Unknown;
        }
    }
}
