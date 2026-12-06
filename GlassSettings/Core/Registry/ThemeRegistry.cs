using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace GlassSettings.Core.Registry;

public static class ThemeRegistry
{
    private const int ColorWindowIndex = 5;

    /// <summary>
    /// BWM Root/Menu/Flyout: та же цепочка, что ThemeHelper::ResolveEffectiveDarkMode в движке —
    /// COLOR_WINDOW, затем системная политика (uxtheme #132 ShouldAppsUseDarkMode + #139), затем
    /// AppsUseLightTheme. Одного COLOR_WINDOW мало: на Windows 10 в тёмной теме он остаётся
    /// 0xFFFFFF, GlassSettings считал тему светлой и писал цвета в LightMode_*, а движок читал
    /// DarkMode_* — в тёмной теме не применялся цвет и не запускалась анимация (LogViewer-9).
    /// </summary>
    public static bool IsDarkMode()
    {
        if (GetSysColor(ColorWindowIndex) < 0xFFFFFF)
            return true;
        if (IsSystemDarkMode())
            return true;
        return ReadAppsUseLightThemeIsDark();
    }

    private static bool IsSystemDarkMode() =>
        ShouldAppsUseDarkModeSafe() && IsDarkModeAllowedForAppSafe();

    private static bool ShouldAppsUseDarkModeSafe()
    {
        try
        {
            return ShouldAppsUseDarkMode();
        }
        catch (EntryPointNotFoundException)
        {
        }
        catch (DllNotFoundException)
        {
        }

        return false;
    }

    private static bool IsDarkModeAllowedForAppSafe()
    {
        try
        {
            return IsDarkModeAllowedForApp();
        }
        catch (EntryPointNotFoundException)
        {
        }
        catch (DllNotFoundException)
        {
        }

        return false;
    }

    /// <summary>
    /// Tray\Xaml* / смежные: uxtheme #132 (ShouldAppsUseDarkMode),
    /// fallback AppsUseLightTheme==0. Без #139 (как ThemeHelper::IsTrayXamlDarkMode).
    /// </summary>
    public static bool IsTrayXamlDarkMode()
    {
        if (ShouldAppsUseDarkModeSafe())
            return true;

        return ReadAppsUseLightThemeIsDark();
    }

    public static string GradientColorName()
        => (IsDarkMode() ? "DarkMode_" : "LightMode_") + "GradientColor";

    public static string BorderColorName()
        => (IsDarkMode() ? "DarkMode_" : "LightMode_") + "BorderColor";

    public static string TrayXamlGradientColorName()
        => (IsTrayXamlDarkMode() ? "DarkMode_" : "LightMode_") + "GradientColor";

    public static string TrayXamlBorderColorName()
        => (IsTrayXamlDarkMode() ? "DarkMode_" : "LightMode_") + "BorderColor";

    public static string GlobalTextGlowName()
        => (IsDarkMode() ? "DarkMode_" : "LightMode_") + "GlobalTextGlow";

    private static bool ReadAppsUseLightThemeIsDark()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key?.GetValue("AppsUseLightTheme") is int v)
                return v == 0;
            if (key?.GetValue("AppsUseLightTheme") is uint u)
                return u == 0;
        }
        catch
        {
        }

        return false;
    }

    [DllImport("user32.dll")]
    private static extern uint GetSysColor(int nIndex);

    [DllImport("uxtheme.dll", EntryPoint = "#132")]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool ShouldAppsUseDarkMode();

    [DllImport("uxtheme.dll", EntryPoint = "#139")]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool IsDarkModeAllowedForApp();
}
