using System.Text.Json.Serialization;

namespace GlassUIStudio.Models;

public static class GlassPatchCatalog
{
    public sealed record HookSpec(string Api, string Role, bool OpaqueBlack, bool AlphaBrush);

    // Только API с реальным IAT-слотом Root-хуков GlassCore (этап IAT-only).
    public static readonly IReadOnlyList<HookSpec> Hooks =
    [
        new("user32!FillRect", "background", true, true),
        new("gdi32!PatBlt", "background", true, false),
        new("uxtheme!DrawThemeBackground", "background", true, true),
        new("user32!DrawTextW", "text", false, false),
        new("user32!DrawTextExW", "text", false, false),
        new("gdi32!ExtTextOutW", "text", false, false),
        new("uxtheme!DrawThemeTextEx", "text", false, false),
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
    ];

    private static readonly HashSet<string> PresetKinds = new(StringComparer.OrdinalIgnoreCase)
    {
        "Button", "Static", "Edit", "RichEdit20W", "RichEdit50W", "ListBox", "ComboBox",
        "ComboBoxEx32", "ListView", "TreeView", "TabControl", "ProgressBar", "StatusBar",
        "TrackBar", "UpDown", "Header", "Animate", "ScrollBar", "DateTimePicker", "MonthCal",
        "ReBar", "ToolBar", "ComboLBox", "WinForms_Button", "WinForms_Static", "WinForms_Edit",
        "WinForms_ListBox", "WinForms_ListView", "WinForms_TabControl",
        "WinForms_DateTimePicker", "WinForms_ComboBox", "Atl_Edit", "Atl_ListBox",
    };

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

    [JsonIgnore]
    public bool IsBackground => Mode is not null;
}

public sealed class GlassPatchCaller
{
    public string Module { get; set; } = "";
    public string Match { get; set; } = "direct";
    public int? MaxDepth { get; set; }
}
