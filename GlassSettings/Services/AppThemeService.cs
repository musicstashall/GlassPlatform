using GlassSettings.Core.Registry;
using Microsoft.UI.Xaml;

namespace GlassSettings.Services;

/// <summary>Тема окна GlassSettings: пользовательский выбор или следование системе.</summary>
public static class AppThemeService
{
    public static bool ShouldFollowDesktopTheme() =>
        GlassSettingsRegistry.ReadAppTheme() == AppThemeMode.System;

    /// <summary>
    /// Задать Application.RequestedTheme до создания первого окна.
    /// После InitializeComponent окна WinUI бросает COMException при смене темы приложения.
    /// </summary>
    public static void ApplyApplicationThemeAtStartup()
    {
        try
        {
            var mode = GlassSettingsRegistry.ReadAppTheme();
            ApplicationTheme target;

            if (mode == AppThemeMode.System)
            {
                var elementTheme = WindowThemeBootstrap.ResolveElementTheme();
                if (elementTheme == ElementTheme.Default)
                {
                    var isDark = AppThemeVisualResolver.ResolveIsDarkMode();
                    target = isDark ? ApplicationTheme.Dark : ApplicationTheme.Light;
                }
                else
                {
                    target = elementTheme == ElementTheme.Dark ? ApplicationTheme.Dark : ApplicationTheme.Light;
                }
            }
            else
            {
                target = mode == AppThemeMode.Light ? ApplicationTheme.Light : ApplicationTheme.Dark;
            }

            var before = Application.Current.RequestedTheme;
            GlassSettingsDiagnosticLog.Write(
                "Theme",
                $"startup-application-theme: begin gsMode={mode} before={before} target={target}");
            if (before != target)
                Application.Current.RequestedTheme = target;
            GlassSettingsDiagnosticLog.Write(
                "Theme",
                $"startup-application-theme: end gsMode={mode} requested={Application.Current.RequestedTheme}");
        }
        catch (Exception ex)
        {
            GlassSettingsDiagnosticLog.WriteException("Theme", "ApplyApplicationThemeAtStartup failed", ex);
        }
    }

    public static void ApplyFromRegistry(FrameworkElement root, string source = "registry") =>
        ApplyMode(GlassSettingsRegistry.ReadAppTheme(), root, source);

    /// <summary>Тема для произвольного элемента (диалог, панель) без смены Application.RequestedTheme.</summary>
    public static void ApplyThemeToElement(FrameworkElement element)
    {
        ApplyElementThemeOnly(element);
        WindowThemeBootstrap.ScheduleExpanderRefreshPublic(element);
    }

    /// <summary>Только RequestedTheme — без каскадного SettingsAlert/Expander refresh (зеркало notice).</summary>
    internal static void ApplyElementThemeOnly(FrameworkElement element)
    {
        var mode = GlassSettingsRegistry.ReadAppTheme();
        var target = mode == AppThemeMode.System
            ? ElementTheme.Default
            : mode == AppThemeMode.Light ? ElementTheme.Light : ElementTheme.Dark;
        var before = element.RequestedTheme;
        if (before != target)
            element.RequestedTheme = target;

        if (before != target)
        {
            GlassSettingsDiagnosticLog.Write(
                "Theme",
                $"element-theme: {element.GetType().Name}#{element.Name} "
                + $"mode={mode} requested={before}->{target} actual={element.ActualTheme} loaded={element.IsLoaded}");
        }
    }

    public static void ApplyMode(AppThemeMode mode, FrameworkElement root, string source = "direct")
    {
        AppThemeDiagnostics.Trace($"apply-mode:begin source={source} target={mode}", root);
        try
        {
            if (mode == AppThemeMode.System)
            {
                WindowThemeBootstrap.ApplyToRoot(root);
                AppThemeDiagnostics.Trace($"apply-mode:end source={source} target={mode}", root);
                return;
            }

            var theme = mode == AppThemeMode.Light ? ElementTheme.Light : ElementTheme.Dark;

            if (root.RequestedTheme != theme)
                root.RequestedTheme = theme;

            WindowThemeBootstrap.ScheduleExpanderRefreshPublic(root);
            AppThemeDiagnostics.Trace($"apply-mode:end source={source} target={mode}", root);
        }
        catch (Exception ex)
        {
            GlassSettingsDiagnosticLog.WriteException(
                "Theme",
                $"apply-mode failed source={source} target={mode}",
                ex);
            throw;
        }
    }
}
