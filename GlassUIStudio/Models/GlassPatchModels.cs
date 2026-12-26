using System.Text.Json.Serialization;

namespace GlassUIStudio.Models;

// Каталог API патчей (схема glasspatch/2). Источник истины —
// GlassShared/include/GlassPatchApiCatalog.h; здесь зеркало для UI
// (подписи, фильтры, флаги). Различие с нативным каталогом — ошибка.
public static class GlassPatchCatalog
{
    // Вид API: fill — заливка фона (mode black/opaqueBrush), text — текст
    // (режим не задаётся, альфа по умолчанию).
    public sealed record HookSpec(
        string Api, string Kind, string DefaultSession,
        bool Black = false, bool OpaqueBrush = false, string ConditionFields = "");

    public static readonly IReadOnlyList<HookSpec> Hooks =
    [
        new("user32!FillRect", "fill", "paint", true, true),
        new("gdi32!PatBlt", "fill", "paint", true, false),
        new("uxtheme!DrawThemeBackground", "fill", "paint", true, true, "theme"),
        new("msimg32!GradientFill", "fill", "paint", true, false),
        new("user32!DrawTextW", "text", "getdc", ConditionFields: "flags|opaqueFill"),
        new("user32!DrawTextA", "text", "getdc", ConditionFields: "flags|opaqueFill"),
        new("user32!DrawTextExW", "text", "getdc", ConditionFields: "flags|opaqueFill"),
        new("user32!DrawTextExA", "text", "getdc", ConditionFields: "flags|opaqueFill"),
        new("uxtheme!DrawThemeText", "text", "getdc", ConditionFields: "flags|theme"),
        new("uxtheme!DrawThemeTextEx", "text", "getdc", ConditionFields: "flags|theme"),
        new("gdi32!TextOutW", "text", "getdc", ConditionFields: "opaqueFill"),
        new("gdi32!TextOutA", "text", "getdc", ConditionFields: "opaqueFill"),
        new("gdi32!ExtTextOutW", "text", "getdc", ConditionFields: "flags|opaqueFill|clip|glyph"),
        new("gdi32!ExtTextOutA", "text", "getdc", ConditionFields: "flags|opaqueFill|clip|glyph"),
        new("gdi32!TabbedTextOutW", "text", "getdc", ConditionFields: "flags|opaqueFill"),
        new("gdi32!TabbedTextOutA", "text", "getdc", ConditionFields: "flags|opaqueFill"),
    ];

    public static readonly IReadOnlyList<string> Roles =
        ["Root", "Popup", "Control", "Special", "Other"];

    public static readonly IReadOnlyList<string> Kinds =
    [
        "Unknown", "Button", "Static", "Edit", "RichEdit20W", "RichEdit50W", "ListBox",
        "ComboBox", "ComboBoxEx32", "ListView", "TreeView", "TabControl", "ProgressBar",
        "StatusBar", "TrackBar", "UpDown", "Header", "Animate", "ScrollBar",
        "DateTimePicker", "MonthCal", "ReBar", "CoolBar", "ToolBar", "DirectUI", "NetUI",
        "NetUiToolWindow", "AMCCustomTab", "DelphiContainer", "GenericContainer",
        "WinForms_Button", "WinForms_Static", "WinForms_Edit", "WinForms_RichEdit20W",
        "WinForms_RichEdit50W", "WinForms_ListBox", "WinForms_ListView", "WinForms_TabControl",
        "WinForms_DateTimePicker", "WinForms_ComboBox", "WinForms_Window", "Atl_Edit",
        "Atl_ToolBar", "Atl_ListBox", "Wtl_SearchBand", "WinUiDesktopBridge",
        "WinUiContentBridge", "WinUiPopupBridge", "ListviewPopup", "ViewControl", "ComboLBox",
        "InternetExplorer_Server", "ShellTray", "ShellNotificationCore", "ShellStartMenuCore",
        "NativeTopLevelRoot", "FileExplorerShellRoot", "FileExplorerIslandContainer",
        "PopupMenu", "PopupTooltip", "PopupGeneric", "Custom",
    ];

    // Имена флагов text-out API: инструменты условий студии (forbid/require)
    // выбирают флаги по имени, а не по hex; записанные трассой флаги
    // разворачиваются этими же именами в строке.
    private static readonly (string Name, uint Value)[] EtoFlags =
    [
        ("ETO_OPAQUE", 0x0001), ("ETO_CLIPPED", 0x0002), ("ETO_GLYPH_INDEX", 0x0010),
        ("ETO_RTLREADING", 0x0080), ("ETO_NUMERICSLATIN", 0x0800),
        ("ETO_IGNORELANGUAGE", 0x1000), ("ETO_PDY", 0x2000),
    ];

    private static readonly (string Name, uint Value)[] DtFlags =
    [
        ("DT_CENTER", 0x0001), ("DT_RIGHT", 0x0002), ("DT_VCENTER", 0x0004),
        ("DT_BOTTOM", 0x0008), ("DT_WORDBREAK", 0x0010), ("DT_SINGLELINE", 0x0020),
        ("DT_EXPANDTABS", 0x0040), ("DT_TABSTOP", 0x0080), ("DT_NOCLIP", 0x0100),
        ("DT_EXTERNALLEADING", 0x0200), ("DT_CALCRECT", 0x0400), ("DT_NOPREFIX", 0x0800),
        ("DT_INTERNAL", 0x1000), ("DT_EDITCONTROL", 0x2000), ("DT_PATH_ELLIPSIS", 0x4000),
        ("DT_END_ELLIPSIS", 0x8000), ("DT_MODIFYSTRING", 0x10000), ("DT_RTLREADING", 0x20000),
        ("DT_WORD_ELLIPSIS", 0x40000), ("DT_HIDEPREFIX", 0x100000), ("DT_PREFIXONLY", 0x200000),
    ];

    public static IReadOnlyList<(string Name, uint Value)> FlagsFor(string? api) => api switch
    {
        "gdi32!ExtTextOutW" or "gdi32!ExtTextOutA" => EtoFlags,
        "user32!DrawTextW" or "user32!DrawTextA" or "user32!DrawTextExW" or "user32!DrawTextExA" or
        "uxtheme!DrawThemeText" or "uxtheme!DrawThemeTextEx" => DtFlags,
        _ => [],
    };

    // Записанные флаги -> "ETO_CLIPPED|ETO_IGNORELANGUAGE" ("" если пусто).
    public static string DecodeFlags(string? api, uint flags)
    {
        if (flags == 0)
            return "";
        var names = FlagsFor(api)
            .Where(f => f.Value != 0 && (flags & f.Value) == f.Value)
            .Select(f => f.Name);
        return string.Join("|", names);
    }

    public static HookSpec? FindHook(string? api) =>
        api is null ? null : Hooks.FirstOrDefault(h => string.Equals(h.Api, api, StringComparison.OrdinalIgnoreCase));

    public static bool IsFill(string? api) => FindHook(api)?.Kind == "fill";

    public static IReadOnlyList<HookSpec> FillHooks =>
        Hooks.Where(h => h.Kind == "fill").ToList();

    public static IReadOnlyList<HookSpec> TextHooks =>
        Hooks.Where(h => h.Kind == "text").ToList();
}

public sealed class GlassPatchDocument
{
    public string Schema { get; set; } = "glasspatch/2";
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public string Scope { get; set; } = "process";
    public GlassPatchProcess? Process { get; set; }
    public List<GlassPatchRule> Rules { get; set; } = [];
    public string? Notes { get; set; }
}

public sealed class GlassPatchProcess
{
    public string Exe { get; set; } = "";
}

public sealed class GlassPatchRule
{
    public GlassPatchMatch Match { get; set; } = new();
    public GlassPatchClassification Classify { get; set; } = new();
    public GlassPatchSessions Sessions { get; set; } = new();
    public string Origin { get; set; } = "manual";
    public bool Verified { get; set; }
}

public sealed class GlassPatchMatch
{
    public string Class { get; set; } = "";
    public string? ParentClass { get; set; }
    public bool? Popup { get; set; }
    public string? StyleMask { get; set; }
}

public sealed class GlassPatchClassification
{
    public string Role { get; set; } = "Control";
    public string Kind { get; set; } = "Button";
}

// Хуки правила по сессиям отрисовки (зеркало PaintDispatcher).
public sealed class GlassPatchSessions
{
    public List<GlassPatchHook> Paint { get; set; } = [];
    public List<GlassPatchHook> PostPaint { get; set; } = [];
    public List<GlassPatchHook> GetDC { get; set; } = [];
    public List<GlassPatchHook> CompatDC { get; set; } = [];

    public IEnumerable<GlassPatchHook> AllHooks() =>
        Paint.Concat(PostPaint).Concat(GetDC).Concat(CompatDC);

    public int Count => Paint.Count + PostPaint.Count + GetDC.Count + CompatDC.Count;
}

public sealed class GlassPatchHook
{
    public string Api { get; set; } = "";
    public string? Mode { get; set; }
    public GlassPatchCaller Caller { get; set; } = new();
    public GlassPatchHookConditions? Conditions { get; set; }

    [JsonIgnore]
    public bool IsFill => GlassPatchCatalog.IsFill(Api);
}

// Условия перехвата хука: числовые флаги Win32 API этого вызова.
public sealed class GlassPatchHookConditions
{
    public int? RequireFlag { get; set; }
    public int? ForbidFlag { get; set; }
    public int? ThemePart { get; set; }
    public int? ThemeState { get; set; }
    public string? OpaqueFill { get; set; }
    public int[]? ClipOffset { get; set; }
    public bool? GlyphIndexUseWindowText { get; set; }
}

public sealed class GlassPatchCaller
{
    public string Module { get; set; } = "";
    public string Match { get; set; } = "direct";
}
