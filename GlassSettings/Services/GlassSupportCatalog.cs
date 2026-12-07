using GlassSettings.Controls;

namespace GlassSettings.Services;

/// <summary>Одна строка-группа «Как это работает» / «Как это настроить».</summary>
internal sealed record SupportLink(string Text, string Url);

/// <summary>Содержимое блока «Связанная поддержка» для конкретной страницы.</summary>
internal sealed record SupportTopic(string Title, string IconGlyph, IReadOnlyList<SupportLink> HowItWorks, IReadOnlyList<SupportLink> HowToConfigure);

/// <summary>
/// Каталог справки GlassSettings: тема страницы и ссылки на разделы сайта.
/// Заменяет прежнюю кнопку «Справка» в титлбаре (HelpTopicFor + help.html#topic).
/// </summary>
internal static class GlassSupportCatalog
{
    private static readonly SupportLink[] SiteLinks =
    [
        new("Support_SiteHelp", GlassSupportLinks.Help),
        new("Support_SiteDocs", GlassSupportLinks.Docs),
        new("Support_SiteRegistry", GlassSupportLinks.Registry),
        new("Support_SiteArchitecture", GlassSupportLinks.Docs + "#registry-effects"),
        new("Support_SiteWiki", GlassSupportLinks.Wiki),
        new("Support_SiteReleases", GlassSupportLinks.Releases),
    ];

    private static readonly IReadOnlyDictionary<Type, SupportTopic> Topics = new Dictionary<Type, SupportTopic>
    {
        [typeof(Pages.HomePage)] = new(
            "Support_TopicOverview", SettingsSectionGlyphs.General,
            [
                new("Support_Home_How1", GlassSupportLinks.Help + "#anatomy"),
                new("Support_Home_How2", GlassSupportLinks.Help + "#glass"),
                new("Support_Home_How3", GlassSupportLinks.Help + "#overview"),
            ],
            [
                new("Support_Home_Set1", GlassSupportLinks.Help + "#overview"),
                new("Support_Home_Set2", GlassSupportLinks.Help + "#troubleshooting"),
                new("Support_Home_Set3", GlassSupportLinks.Help + "#playbooks"),
            ]),

        [typeof(Pages.SystemPage)] = new(
            "Support_TopicSystem", SettingsSectionGlyphs.General,
            [
                new("Support_System_How1", GlassSupportLinks.Docs + "#glasssettings-indicators"),
                new("Support_System_How2", GlassSupportLinks.Docs),
                new("Support_System_How3", GlassSupportLinks.Help + "#system"),
            ],
            [
                new("Support_System_Set1", GlassSupportLinks.Help + "#system"),
                new("Support_System_Set2", GlassSupportLinks.Help + "#system"),
                new("Support_System_Set3", GlassSupportLinks.Help + "#troubleshooting"),
            ]),

        [typeof(Pages.ProcessesPage)] = new(
            "Support_TopicProcesses", SettingsSectionGlyphs.Processes,
            [
                new("Support_Processes_How1", GlassSupportLinks.Registry + "#registry-effects"),
                new("Support_Processes_How2", GlassSupportLinks.Docs + "#glasssettings-indicators"),
            ],
            [
                new("Support_Processes_Set1", GlassSupportLinks.Help + "#processes"),
                new("Support_Processes_Set2", GlassSupportLinks.Help + "#processes"),
                new("Support_Processes_Set3", GlassSupportLinks.Help + "#troubleshooting"),
            ]),

        [typeof(Pages.VisualStylesPage)] = new(
            "Support_TopicThemes", SettingsSectionGlyphs.Styling,
            [
                new("Support_Themes_How1", GlassSupportLinks.Help + "#themes"),
                new("Support_Themes_How2", GlassSupportLinks.Help + "#themes"),
            ],
            [
                new("Support_Themes_Set1", GlassSupportLinks.Help + "#themes"),
                new("Support_Themes_Set2", GlassSupportLinks.Help + "#themes"),
                new("Support_Themes_Set3", GlassSupportLinks.Help + "#playbooks"),
            ]),

        [typeof(Pages.ThemesColorsPage)] = new(
            "Support_TopicColors", SettingsSectionGlyphs.GlassColor,
            [
                new("Support_Colors_How1", GlassSupportLinks.Help + "#colors"),
                new("Support_Colors_How2", GlassSupportLinks.Help + "#colors"),
            ],
            [
                new("Support_Colors_Set1", GlassSupportLinks.Help + "#colors"),
                new("Support_Colors_Set2", GlassSupportLinks.Help + "#colors"),
                new("Support_Colors_Set3", GlassSupportLinks.Help + "#colors"),
            ]),

        [typeof(Pages.ThemesDesktopBackgroundPage)] = new(
            "Support_TopicWallpaper", SettingsSectionGlyphs.Image,
            [
                new("Support_Wallpaper_How1", GlassSupportLinks.Help + "#wallpaper"),
                new("Support_Wallpaper_How2", GlassSupportLinks.Registry),
            ],
            [
                new("Support_Wallpaper_Set1", GlassSupportLinks.Help + "#wallpaper"),
                new("Support_Wallpaper_Set2", GlassSupportLinks.Help + "#wallpaper"),
            ]),

        [typeof(Pages.Text.TextAndFontsPage)] = new(
            "Support_TopicText", SettingsSectionGlyphs.Text,
            [
                new("Support_Text_How1", GlassSupportLinks.Docs),
                new("Support_Text_How2", GlassSupportLinks.Registry),
            ],
            [
                new("Support_Text_Set1", GlassSupportLinks.Help + "#text"),
                new("Support_Text_Set2", GlassSupportLinks.Help + "#text"),
                new("Support_Text_Set3", GlassSupportLinks.Help + "#troubleshooting"),
            ]),

        [typeof(Pages.Dwm.DwmSettingsHubPage)] = new(
            "Support_TopicDwm", SettingsSectionGlyphs.Dwm,
            [
                new("Support_Dwm_How1", GlassSupportLinks.Help + "#anatomy"),
                new("Support_Dwm_How2", GlassSupportLinks.Help + "#dwm"),
                new("Support_Dwm_How3", GlassSupportLinks.Help + "#dwm"),
            ],
            [
                new("Support_Dwm_Set1", GlassSupportLinks.Help + "#dwm"),
                new("Support_Dwm_Set2", GlassSupportLinks.Help + "#dwm"),
            ]),

        [typeof(Pages.Dwm.DwmColorizationDetailPage)] = new(
            "Support_TopicDwmColor", SettingsSectionGlyphs.Composition,
            [
                new("Support_DwmColor_How1", GlassSupportLinks.Help + "#dwm-color"),
                new("Support_DwmColor_How2", GlassSupportLinks.Help + "#dwm-color"),
            ],
            [
                new("Support_DwmColor_Set1", GlassSupportLinks.Help + "#dwm-color"),
                new("Support_DwmColor_Set2", GlassSupportLinks.Help + "#dwm-color"),
                new("Support_DwmColor_Set3", GlassSupportLinks.Help + "#dwm-look"),
            ]),

        [typeof(Pages.Dwm.DwmGlassDetailPage)] = new(
            "Support_TopicDwmLook", SettingsSectionGlyphs.Appearance,
            [
                new("Support_DwmLook_How1", GlassSupportLinks.Help + "#dwm-look"),
                new("Support_DwmLook_How2", GlassSupportLinks.Docs),
            ],
            [
                new("Support_DwmLook_Set1", GlassSupportLinks.Help + "#dwm-look"),
                new("Support_DwmLook_Set2", GlassSupportLinks.Help + "#dwm-look"),
                new("Support_DwmLook_Set3", GlassSupportLinks.Help + "#troubleshooting"),
            ]),

        [typeof(Pages.Dwm.DwmThemeDetailPage)] = new(
            "Support_TopicDwmStyle", SettingsSectionGlyphs.Stylization,
            [
                new("Support_DwmStyle_How1", GlassSupportLinks.Docs + "#reflection-textures"),
                new("Support_DwmStyle_How2", GlassSupportLinks.Docs + "#reflection-textures"),
            ],
            [
                new("Support_DwmStyle_Set1", GlassSupportLinks.Help + "#dwm-style"),
                new("Support_DwmStyle_Set2", GlassSupportLinks.Help + "#dwm-style"),
                new("Support_DwmStyle_Set3", GlassSupportLinks.Help + "#dwm-style"),
            ]),

        [typeof(Pages.Glass.GlassSettingsHubPage)] = new(
            "Support_TopicGlass", SettingsSectionGlyphs.Glass,
            [
                new("Support_Glass_How1", GlassSupportLinks.Help + "#glass"),
                new("Support_Glass_How2", GlassSupportLinks.Help + "#glass"),
            ],
            [
                new("Support_Glass_Set1", GlassSupportLinks.Help + "#glass"),
                new("Support_Glass_Set2", GlassSupportLinks.Help + "#glass"),
            ]),

        [typeof(Pages.Glass.RootWindowsPage)] = new(
            "Support_TopicRoot", SettingsSectionGlyphs.Root,
            [
                new("Support_Root_How1", GlassSupportLinks.Registry + "#registry-effects"),
                new("Support_Root_How2", GlassSupportLinks.Docs),
            ],
            [
                new("Support_Root_Set1", GlassSupportLinks.Help + "#root"),
                new("Support_Root_Set2", GlassSupportLinks.Help + "#root"),
                new("Support_Root_Set3", GlassSupportLinks.Help + "#troubleshooting"),
            ]),

        [typeof(Pages.Glass.PopupHubPage)] = new(
            "Support_TopicPopup", SettingsSectionGlyphs.Popup,
            [
                new("Support_Popup_How1", GlassSupportLinks.Registry + "#registry-effects"),
                new("Support_Popup_How2", GlassSupportLinks.Registry + "#registry-effects"),
            ],
            [
                new("Support_Popup_Set1", GlassSupportLinks.Help + "#popup"),
                new("Support_Popup_Set2", GlassSupportLinks.Help + "#popup"),
                new("Support_Popup_Set3", GlassSupportLinks.Help + "#troubleshooting"),
            ]),

        [typeof(Pages.Glass.TaskbarFlyoutPage)] = new(
            "Support_TopicTaskbar", SettingsSectionGlyphs.Taskbar,
            [
                new("Support_Taskbar_How1", GlassSupportLinks.Registry + "#registry-effects"),
                new("Support_Taskbar_How2", GlassSupportLinks.Docs + "#explorer-taskbar"),
            ],
            [
                new("Support_Taskbar_Set1", GlassSupportLinks.Help + "#taskbar"),
                new("Support_Taskbar_Set2", GlassSupportLinks.Help + "#taskbar"),
                new("Support_Taskbar_Set3", GlassSupportLinks.Help + "#troubleshooting"),
            ]),

        [typeof(Pages.Glass.TaskbarAdjacentWindowsPage)] = new(
            "Support_TopicAdjacent", SettingsSectionGlyphs.Taskbar,
            [
                new("Support_Adjacent_How1", GlassSupportLinks.Registry + "#registry-effects"),
            ],
            [
                new("Support_Adjacent_Set1", GlassSupportLinks.Help + "#adjacent"),
                new("Support_Adjacent_Set2", GlassSupportLinks.Help + "#adjacent"),
            ]),
    };

    private static readonly SupportTopic Fallback = new(
        "Support_TopicOverview", SettingsSectionGlyphs.General,
        [new("Support_Home_How1", GlassSupportLinks.Help + "#overview")],
        [new("Support_Home_Set2", GlassSupportLinks.Help + "#troubleshooting")]);

    /// <summary>Тема страницы по её типу; неизвестные страницы получают обзорную справку.</summary>
    public static SupportTopic ForPage(Type? pageType) =>
        pageType is not null && Topics.TryGetValue(pageType, out var topic) ? topic : Fallback;

    public static IReadOnlyList<SupportLink> Site => SiteLinks;
}
