using System.Globalization;
using GlassSettings.Core.Registry;
using Microsoft.UI.Xaml.Controls;

namespace GlassSettings.Services;

/// <summary>Недавно изменённые разделы GlassSettings для карточки «Рекомендуемые параметры».</summary>
internal sealed record RecentSectionUsage(string Destination, int Count, DateTime LastUsedUtc);

/// <summary>
/// Учёт изменённых разделов: HKCU\Software\StanislavKa\GlassPlatform\GlassSettings\RecentChangedSections.
/// Хранится строка «destination=count=lastUsedUtcUnix;...» — без снимков, dirty и revert
/// (подключ GlassSettings исключён из snapshot в <see cref="RegistryPaths"/>).
/// </summary>
internal static class SettingsRecentSectionsService
{
    private const string ValueName = "RecentChangedSections";
    private const string LegacyValueName = "RecentSections";
    private const int MaxEntries = 8;
    private const int ShownCount = 3;

    private static readonly object Gate = new();

    static SettingsRecentSectionsService()
    {
        // Старое значение отражало простую навигацию; оно не соответствует новой семантике.
        GlassRegistry.DeleteValue("GlassSettings", LegacyValueName);
    }

    private static readonly Dictionary<string, string> EmptyState = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, string> LabelKeys = new(StringComparer.Ordinal)
    {
        ["system"] = "NavSystem",
        ["attach"] = "NavAttach",
        ["glass"] = "NavGlass",
        ["dwm"] = "NavDwm",
        ["themes"] = "NavThemes",
        ["text"] = "NavText",
        ["root-windows"] = "Breadcrumb_RootSwca",
        ["popup"] = "Breadcrumb_PopupWindows",
        ["taskbar"] = "Breadcrumb_Taskbar",
        ["adjacent"] = "Breadcrumb_AdjacentWindows",
        ["dwm-colorization"] = "Breadcrumb_Colorization",
        ["dwm-glass"] = "Breadcrumb_DwmGlass",
        ["dwm-theme"] = "Breadcrumb_DwmTheme",
        ["themes-colors"] = "Breadcrumb_ThemesColors",
        ["themes-background"] = "Breadcrumb_ThemesDesktopBackground",
    };

    private static readonly Dictionary<string, string> Glyphs = new(StringComparer.Ordinal)
    {
        ["system"] = Controls.SettingsSectionGlyphs.General,
        ["attach"] = Controls.SettingsSectionGlyphs.Processes,
        ["glass"] = Controls.SettingsSectionGlyphs.Glass,
        ["dwm"] = Controls.SettingsSectionGlyphs.Dwm,
        ["themes"] = Controls.SettingsSectionGlyphs.Theme,
        ["text"] = Controls.SettingsSectionGlyphs.Text,
        ["root-windows"] = Controls.SettingsSectionGlyphs.Root,
        ["popup"] = Controls.SettingsSectionGlyphs.Popup,
        ["taskbar"] = Controls.SettingsSectionGlyphs.Taskbar,
        ["adjacent"] = Controls.SettingsSectionGlyphs.Taskbar,
        ["dwm-colorization"] = Controls.SettingsSectionGlyphs.Composition,
        ["dwm-glass"] = Controls.SettingsSectionGlyphs.Appearance,
        ["dwm-theme"] = Controls.SettingsSectionGlyphs.Stylization,
        ["themes-colors"] = Controls.SettingsSectionGlyphs.GlassColor,
        ["themes-background"] = Controls.SettingsSectionGlyphs.Image,
    };

    /// <summary>Разделы, доступные в текущей сборке: DWM без OpenGlass и Glass без платформы скрываются.</summary>
    public static Func<string, bool>? IsDestinationAvailable { get; set; }

    public static bool IsKnownDestination(string destination) => LabelKeys.ContainsKey(destination);

    public static string LocalizedLabel(string destination) =>
        LabelKeys.TryGetValue(destination, out var key)
            ? Strings.GlassSettingsResources.Get(key)
            : destination;

    public static string GlyphFor(string destination) =>
        Glyphs.TryGetValue(destination, out var glyph) ? glyph : Controls.SettingsSectionGlyphs.General;

    /// <summary>Зафиксировать раздел после перехода из чистого в изменённое состояние.</summary>
    public static void RecordChangedPage(Type? pageType)
    {
        var destination = DestinationForPage(pageType);
        if (destination is null)
            return;

        lock (Gate)
        {
            var state = ReadState();
            var count = 1;
            if (state.TryGetValue(destination, out var raw))
            {
                var parts = raw.Split('=', 2);
                if (parts.Length == 2 && int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0)
                    count = Math.Min(parsed + 1, 9999);
            }

            state[destination] = count.ToString(CultureInfo.InvariantCulture)
                                 + "="
                                 + DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);

            WriteState(state);
        }
    }

    /// <summary>До трёх самых релевантных разделов: частота и свежесть.</summary>
    public static IReadOnlyList<RecentSectionUsage> QueryTop()
    {
        lock (Gate)
        {
            var state = ReadState();
            if (state.Count == 0)
                return Array.Empty<RecentSectionUsage>();

            var cutoff = DateTime.UtcNow.AddDays(-120);
            var result = new List<RecentSectionUsage>(ShownCount);
            foreach (var (destination, raw) in state)
            {
                if (!IsKnownDestination(destination) || IsDestinationAvailable?.Invoke(destination) == false)
                    continue;

                var parts = raw.Split('=', 2);
                if (parts.Length != 2)
                    continue;
                if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var count) || count <= 0)
                    continue;
                if (!long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var unix))
                    continue;

                DateTime last;
                try
                {
                    last = DateTimeOffset.FromUnixTimeSeconds(unix).UtcDateTime;
                }
                catch (ArgumentOutOfRangeException)
                {
                    continue;
                }

                if (last < cutoff)
                    continue;

                result.Add(new RecentSectionUsage(destination, count, last));
            }

            return result
                .OrderByDescending(item => item.Count)
                .ThenByDescending(item => item.LastUsedUtc)
                .Take(ShownCount)
                .ToArray();
        }
    }

    /// <summary>Для тестов и сброса профиля.</summary>
    public static void Clear() => GlassRegistry.DeleteValue("GlassSettings", ValueName);

    /// <summary>
    /// Раздел по типу страницы. Сравнение — <c>typeof</c> в <c>_ when</c>:
    /// шаблон типа от переменной <see cref="Type"/> компилятор не принимает (CS8121).
    /// </summary>
    private static string? DestinationForPage(Type? pageType) => pageType switch
    {
        _ when pageType == typeof(Pages.SystemPage) => "system",
        _ when pageType == typeof(Pages.ProcessesPage) => "attach",
        _ when pageType == typeof(Pages.Glass.GlassSettingsHubPage) => "glass",
        _ when pageType == typeof(Pages.Dwm.DwmSettingsHubPage) => "dwm",
        _ when pageType == typeof(Pages.VisualStylesPage) => "themes",
        _ when pageType == typeof(Pages.Text.TextAndFontsPage) => "text",
        _ when pageType == typeof(Pages.Glass.RootWindowsPage) => "root-windows",
        _ when pageType == typeof(Pages.Glass.PopupHubPage) => "popup",
        _ when pageType == typeof(Pages.Glass.TaskbarFlyoutPage) => "taskbar",
        _ when pageType == typeof(Pages.Glass.TaskbarAdjacentWindowsPage) => "adjacent",
        _ when pageType == typeof(Pages.Dwm.DwmColorizationDetailPage) => "dwm-colorization",
        _ when pageType == typeof(Pages.Dwm.DwmGlassDetailPage) => "dwm-glass",
        _ when pageType == typeof(Pages.Dwm.DwmThemeDetailPage) => "dwm-theme",
        _ when pageType == typeof(Pages.ThemesColorsPage) => "themes-colors",
        _ when pageType == typeof(Pages.ThemesDesktopBackgroundPage) => "themes-background",
        _ => null
    };

    private static Dictionary<string, string> ReadState()
    {
        var raw = GlassRegistry.ReadString("GlassSettings", ValueName);
        var state = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(raw))
            return state;

        foreach (var chunk in raw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var eq = chunk.IndexOf('=');
            if (eq <= 0 || eq >= chunk.Length - 1)
                continue;

            state[chunk[..eq]] = chunk[(eq + 1)..];
        }

        return state;
    }

    private static void WriteState(Dictionary<string, string> state)
    {
        var ordered = state
            .Select(pair =>
            {
                var parts = pair.Value.Split('=', 2);
                var unix = parts.Length == 2
                           && long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
                    ? value
                    : 0;
                return (pair.Key, Value: pair.Value, Unix: unix);
            })
            .OrderByDescending(item => item.Unix)
            .Take(MaxEntries)
            .Select(item => $"{item.Key}={item.Value}")
            .ToArray();

        if (ordered.Length == 0)
        {
            GlassRegistry.DeleteValue("GlassSettings", ValueName);
            return;
        }

        GlassRegistry.WriteString("GlassSettings", ValueName, string.Join(';', ordered));
    }
}
