using GlassSettings.Core.Registry;
using Microsoft.UI.Xaml;

namespace GlassSettings.Services;

/// <summary>Тема окна GlassSettings: пользовательский выбор или следование системе.</summary>
public static class AppThemeService
{
    public static bool ShouldFollowDesktopTheme() =>
        GlassSettingsRegistry.ReadAppTheme() == AppThemeMode.System;

    /// <summary>
    /// Установить <see cref="Application.RequestedTheme"/> до загрузки App.xaml.
    /// После <c>InitializeComponent()</c> WinUI не разрешает менять это свойство.
    /// </summary>
    public static void ApplyApplicationThemeBeforeInitialize(Application application)
    {
        try
        {
            var target = ResolveApplicationTheme(GlassSettingsRegistry.ReadAppTheme());
            if (application.RequestedTheme != target)
                application.RequestedTheme = target;
        }
        catch
        {
            // При недоступном реестре WinUI использует тему по умолчанию.
        }
    }

    private static ApplicationTheme ResolveApplicationTheme(AppThemeMode mode)
    {
        if (mode != AppThemeMode.System)
            return mode == AppThemeMode.Light ? ApplicationTheme.Light : ApplicationTheme.Dark;

        var elementTheme = WindowThemeBootstrap.ResolveElementTheme();
        if (elementTheme != ElementTheme.Default)
            return elementTheme == ElementTheme.Dark ? ApplicationTheme.Dark : ApplicationTheme.Light;

        return AppThemeVisualResolver.ResolveIsDarkMode()
            ? ApplicationTheme.Dark
            : ApplicationTheme.Light;
    }

    public static void ApplyFromRegistry(FrameworkElement root) =>
        ApplyMode(GlassSettingsRegistry.ReadAppTheme(), root);

    /// <summary>Тема для произвольного элемента (диалог, панель) без смены Application.RequestedTheme.</summary>
    public static void ApplyThemeToElement(FrameworkElement element)
    {
        ApplyElementThemeOnly(element);
        WindowThemeBootstrap.ScheduleExpanderRefreshPublic(element);
    }

    /// <summary>Только RequestedTheme — без каскадного SettingsAlert/Expander refresh.</summary>
    internal static void ApplyElementThemeOnly(FrameworkElement element)
    {
        var mode = GlassSettingsRegistry.ReadAppTheme();
        var target = mode == AppThemeMode.System
            ? ElementTheme.Default
            : mode == AppThemeMode.Light ? ElementTheme.Light : ElementTheme.Dark;
        if (element.RequestedTheme != target)
            element.RequestedTheme = target;
    }

    public static void ApplyMode(AppThemeMode mode, FrameworkElement root)
    {
        if (mode == AppThemeMode.System)
        {
            WindowThemeBootstrap.ApplyToRoot(root);
            return;
        }

        var theme = mode == AppThemeMode.Light ? ElementTheme.Light : ElementTheme.Dark;
        if (root.RequestedTheme != theme)
            root.RequestedTheme = theme;

        WindowThemeBootstrap.ScheduleExpanderRefreshPublic(root);
    }
}
