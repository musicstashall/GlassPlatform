using GlassSettings.Core.Registry;
using Microsoft.UI.Xaml;

namespace GlassSettings.Services;

/// <summary>Тема окна GlassSettings: пользовательский выбор или следование системе.</summary>
public static class AppThemeService
{
    private static string _preInitializeResult = "not-called";

    public static bool ShouldFollowDesktopTheme() =>
        GlassSettingsRegistry.ReadAppTheme() == AppThemeMode.System;

    /// <summary>
    /// Единственная допустимая точка смены <see cref="Application.RequestedTheme"/>:
    /// конструктор App до <c>InitializeComponent()</c>. В OnLaunched WinUI 3 2.1.3 уже
    /// возвращает COMException 0x80131515, если тема отличается от системной.
    /// </summary>
    public static void ApplyApplicationThemeBeforeInitialize(Application application)
    {
        try
        {
            var mode = GlassSettingsRegistry.ReadAppTheme();
            var target = ResolveApplicationTheme(mode);
            var before = application.RequestedTheme;
            if (before != target)
                application.RequestedTheme = target;
            _preInitializeResult = $"ok mode={mode} requested={before}->{application.RequestedTheme}";
        }
        catch (Exception ex)
        {
            // Файловый logger намеренно ещё не запущен: второй instance не должен создавать
            // новую сессию до SingleInstance.TryAcquire(). Результат допечатается в OnLaunched.
            _preInitializeResult = $"failed 0x{ex.HResult:X8} {ex.GetType().Name}";
        }
    }

    /// <summary>Проверить и залогировать тему, установленную до загрузки App.xaml.</summary>
    public static void ApplyApplicationThemeAtStartup()
    {
        try
        {
            var mode = GlassSettingsRegistry.ReadAppTheme();
            var target = ResolveApplicationTheme(mode);
            var before = Application.Current.RequestedTheme;
            GlassSettingsDiagnosticLog.Write(
                "Theme",
                $"startup-application-theme: begin gsMode={mode} before={before} target={target} "
                + $"preInitialize={_preInitializeResult}");

            // Нормальный путь уже совпадает. Повторная запись после InitializeComponent запрещена;
            // не маскируем исходную ошибку второй гарантированно неудачной попыткой.
            if (before != target)
            {
                GlassSettingsDiagnosticLog.Write(
                    "Theme",
                    $"startup-application-theme: mismatch requested={before} target={target}; "
                    + "runtime write skipped");
                return;
            }

            GlassSettingsDiagnosticLog.Write(
                "Theme",
                $"startup-application-theme: end gsMode={mode} requested={before}");
        }
        catch (Exception ex)
        {
            GlassSettingsDiagnosticLog.WriteException("Theme", "ApplyApplicationThemeAtStartup failed", ex);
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
