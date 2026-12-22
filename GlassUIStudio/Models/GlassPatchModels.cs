using System.Text.Json.Serialization;

namespace GlassUIStudio.Models;

public static class GlassPatchCatalog
{
    public sealed record HookSpec(string Api, string Role, bool OpaqueBlack, bool AlphaBrush, bool AlphaText = false);

    // Только API с реальным IAT-слотом Root-хуков GlassCore (этап IAT-only).
    public static readonly IReadOnlyList<HookSpec> Hooks =
    [
        new("user32!FillRect", "background", true, true),
        new("gdi32!PatBlt", "background", true, false),
        new("uxtheme!DrawThemeBackground", "background", true, true),
        new("user32!DrawTextW", "text", false, false, true),
        new("user32!DrawTextExW", "text", false, false, true),
        new("gdi32!ExtTextOutW", "text", false, false, true),
        new("uxtheme!DrawThemeTextEx", "text", false, false, true),
        // gdi32!TextOutW и msimg32!GradientFill убраны из каталога (этап 3):
        // их Root-тела работают только для rarext.dll; честного патчевого
        // поведения для произвольного окна нет, а молчаливый no-op вводит
        // в заблуждение. Трасса покажет эти API как неподдерживаемые.
    ];

    public static readonly IReadOnlyList<string> Roles =
        ["Root", "Popup", "Control", "Tray", "Special", "Ignored"];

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
        "PopupMenu", "PopupTooltip", "PopupGeneric",
        "Wtl_PropertyGrid", "Wtl_InplacePropertyEdit", "Wtl_InplacePropertyList",
        "Wtl_SplitterWindow",
    ];

    private static readonly HashSet<string> PresetKinds = new(StringComparer.OrdinalIgnoreCase)
    {
        "Button", "Static", "Edit", "RichEdit20W", "RichEdit50W", "ListBox", "ComboBox",
        "ComboBoxEx32", "ListView", "TreeView", "TabControl", "ProgressBar", "StatusBar",
        "TrackBar", "UpDown", "Header", "Animate", "ScrollBar", "DateTimePicker", "MonthCal",
        "ReBar", "ToolBar", "ComboLBox", "WinForms_Button", "WinForms_Static", "WinForms_Edit",
        "WinForms_ListBox", "WinForms_ListView", "WinForms_TabControl",
        "WinForms_DateTimePicker", "WinForms_ComboBox", "Atl_Edit", "Atl_ListBox",
        "Wtl_PropertyGrid",
    };

    // BWM-пресет условий alphaText по API (зеркало DefaultGlassPatchHooks
    // нативной стороны): ExtTextOutW — skip ETO_IGNORELANGUAGE, BLACKNESS по
    // clip, сдвиг clip +2/+1, glyph-index через текст окна; DrawText* —
    // skip DT_CALCRECT, OPAQUE-заливка highlight.
    public static GlassPatchHookConditions? BwmPresetConditions(string api) => api switch
    {
        "gdi32!ExtTextOutW" => new GlassPatchHookConditions
        {
            ForbidFlag = 0x1000, // ETO_IGNORELANGUAGE
            OpaqueFill = "blackness",
            ClipOffset = [2, 1],
            GlyphIndexUseWindowText = true,
        },
        "user32!DrawTextW" or "user32!DrawTextExW" => new GlassPatchHookConditions
        {
            ForbidFlag = 0x400, // DT_CALCRECT
            OpaqueFill = "highlight",
        },
        _ => null,
    };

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
        "gdi32!ExtTextOutW" => EtoFlags,
        "user32!DrawTextW" or "user32!DrawTextExW" or "uxtheme!DrawThemeTextEx" => DtFlags,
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

    public static IReadOnlyList<HookSpec> BackgroundHooks =>
        Hooks.Where(h => h.Role == "background").ToList();

    public static IReadOnlyList<HookSpec> TextHooks =>
        Hooks.Where(h => h.Role == "text").ToList();

    public static List<GlassPatchHook> DefaultHooks(string kind, string caller)
    {
        var result = new List<GlassPatchHook>();
        if (string.IsNullOrWhiteSpace(caller) || !PresetKinds.Contains(kind))
            return result;

        result.Add(new GlassPatchHook
        {
            Api = "user32!FillRect",
            Mode = "opaqueBlack",
            Caller = new GlassPatchCaller { Module = caller, Match = "direct" },
        });
        if (string.Equals(kind, "Wtl_PropertyGrid", StringComparison.OrdinalIgnoreCase))
        {
            // BWM-эквивалент: alphaText + условия (этап 5 зеркалится нативом).
            GlassPatchHook TextHook(string api, GlassPatchHookConditions? conditions) => new()
            {
                Api = api,
                Mode = "alphaText",
                Conditions = conditions,
                Caller = new GlassPatchCaller { Module = caller, Match = "direct" },
            };
            result.Add(TextHook("gdi32!ExtTextOutW", BwmPresetConditions("gdi32!ExtTextOutW")));
            result.Add(TextHook("user32!DrawTextW", BwmPresetConditions("user32!DrawTextW")));
            result.Add(TextHook("user32!DrawTextExW", BwmPresetConditions("user32!DrawTextExW")));
            result.Add(TextHook("uxtheme!DrawThemeTextEx", null));
            return result;
        }
        foreach (var api in new[]
                 {
                     "gdi32!ExtTextOutW", "uxtheme!DrawThemeTextEx", "user32!DrawTextExW",
                     "user32!DrawTextW",
                 })
        {
            result.Add(new GlassPatchHook
            {
                Api = api,
                Mode = null,
                Caller = new GlassPatchCaller { Module = caller, Match = "direct" },
            });
        }
        return result;
    }
}

public sealed class GlassPatchDocument
{
    public string Schema { get; set; } = "glasspatch/1";
    public string Arch { get; set; } = "";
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
    public string? Arch { get; set; }
    public string? Product { get; set; }
    public GlassPatchVersion? Version { get; set; }
    public string? Sha256 { get; set; }
}

public sealed class GlassPatchVersion
{
    public string? Min { get; set; }
    public string? Max { get; set; }
}

public sealed class GlassPatchRule
{
    public GlassPatchMatch Match { get; set; } = new();
    public GlassPatchClassification Classify { get; set; } = new();
    public GlassPatchHooks Hooks { get; set; } = new();
    public string Origin { get; set; } = "manual";
    public bool Verified { get; set; }
}

public sealed class GlassPatchMatch
{
    public string Class { get; set; } = "";
    public string Match { get; set; } = "exact";
    public string? ParentClass { get; set; }
    public bool? Popup { get; set; }
    public string? StyleMask { get; set; }
}

public sealed class GlassPatchClassification
{
    public string Role { get; set; } = "Control";
    public string Kind { get; set; } = "Button";
}

public sealed class GlassPatchHooks
{
    public List<GlassPatchHook> Background { get; set; } = [];
    public List<GlassPatchHook> Text { get; set; } = [];
}

public sealed class GlassPatchHook
{
    public string Api { get; set; } = "";
    public string? Mode { get; set; }
    public GlassPatchCaller Caller { get; set; } = new();
    public GlassPatchHookConditions? Conditions { get; set; }

    [JsonIgnore]
    public bool IsBackground => Mode is "opaqueBlack" or "alphaBrush";
}

// Условия перехвата хука (схема+1): числовые флаги Win32 API этого вызова.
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
    public int? MaxDepth { get; set; }
}
