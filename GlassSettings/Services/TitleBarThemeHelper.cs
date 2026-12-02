using GlassSettings.Core.Platform;
using GlassSettings.Core.Registry;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.UI;
using WinRT.Interop;

namespace GlassSettings.Services;

/// <summary>
/// Caption окна: DWM immersive dark + цвета AppWindow.TitleBar на Win11.
/// Части разделены намеренно: <see cref="ApplyDwmDarkMode"/> — чистый DwmSetWindowAttribute по hwnd,
/// применяется уже в конструкторе окна (до показа), а <see cref="ApplyTitleBarColors"/> после
/// Activate() трогает <c>AppWindow.TitleBar.*</c> только на Win11. На Win10 эти setter-ы небезопасны.
/// </summary>
internal static class TitleBarThemeHelper
{
    private const int DwmwaUseImmersiveDarkModeBefore20H1 = 19;
    private const int DwmwaUseImmersiveDarkMode = 20;

    private static bool? _lastDwmDark;
    private static bool? _lastTitleBarDark;
    private static TitleBarTheme? _lastPreferredTheme;

    /// <summary>Полный chrome caption (DWM + TitleBar цвета). Вызывать после Activate().</summary>
    public static void Apply(Window window, bool extendsContentIntoTitleBar = true)
    {
        ApplyDwmDarkMode(window);
        ApplyTitleBarColors(window, extendsContentIntoTitleBar);
    }

    /// <summary>Тёмная caption по DWM — безопасно до первого кадра.</summary>
    public static void ApplyDwmDarkMode(Window window)
    {
        var dark = AppThemeVisualResolver.ResolveIsDarkMode();
        if (_lastDwmDark == dark)
            return;

        _lastDwmDark = dark;

        try
        {
            var hwnd = WindowNative.GetWindowHandle(window);
            var darkMode = dark ? 1 : 0;
            var legacyResult = DwmSetWindowAttribute(
                hwnd,
                DwmwaUseImmersiveDarkModeBefore20H1,
                ref darkMode,
                sizeof(int));
            var currentResult = DwmSetWindowAttribute(
                hwnd,
                DwmwaUseImmersiveDarkMode,
                ref darkMode,
                sizeof(int));
            GlassSettingsDiagnosticLog.Write(
                "Theme",
                $"titlebar-dwm: dark={dark} hwnd=0x{hwnd.ToInt64():X} "
                + $"attr19=0x{legacyResult:X8} attr20=0x{currentResult:X8}");
        }
        catch (Exception ex)
        {
            GlassSettingsDiagnosticLog.WriteException("Theme", $"titlebar-dwm failed dark={dark}", ex);
        }
    }

    /// <summary>Цвета caption/кнопок через AppWindow.TitleBar — Win11 и только после Activate().</summary>
    public static void ApplyTitleBarColors(Window window, bool extendsContentIntoTitleBar = true)
    {
        var dark = AppThemeVisualResolver.ResolveIsDarkMode();
        var preferred = ResolvePreferredTheme();
        if (_lastTitleBarDark == dark && _lastPreferredTheme == preferred)
            return;

        if (!WindowsOsHelper.IsWindows11OrGreater())
        {
            // Win10 18363 может вернуть DCOMPOSITION_ERROR_SURFACE_BEING_RENDERED из
            // PreferredTheme/color setters во время смены темы, а затем уронить XAML.
            // На Win10 caption задают DWM immersive-dark и тематический XAML TitleBar;
            // AppWindow.TitleBar color/theme setters целиком оставляем Win11 path.
            _lastTitleBarDark = dark;
            _lastPreferredTheme = preferred;
            GlassSettingsDiagnosticLog.Write(
                "Theme",
                $"titlebar-colors: skipped-win10-safe dark={dark} preferred={preferred}");
            return;
        }

        _ = TryApplyTitleBarColors(window, extendsContentIntoTitleBar, dark, preferred);
    }

    private static bool TryApplyTitleBarColors(
        Window window,
        bool extendsContentIntoTitleBar,
        bool dark,
        TitleBarTheme preferred)
    {
        try
        {
            var titleBar = window.AppWindow.TitleBar;
            titleBar.PreferredTheme = preferred;

            var bg = dark ? Color.FromArgb(255, 32, 32, 32) : Color.FromArgb(255, 243, 243, 243);
            var fg = dark ? Colors.White : Color.FromArgb(255, 0, 0, 0);
            var inactiveBg = dark ? Color.FromArgb(255, 28, 28, 28) : Color.FromArgb(255, 230, 230, 230);
            var inactiveFg = dark
                ? Color.FromArgb(255, 180, 180, 180)
                : Color.FromArgb(255, 107, 114, 128);
            var hover = dark
                ? Color.FromArgb(255, 48, 48, 48)
                : Color.FromArgb(255, 220, 220, 220);
            var pressed = dark
                ? Color.FromArgb(255, 56, 56, 56)
                : Color.FromArgb(255, 200, 200, 200);

            titleBar.BackgroundColor = bg;
            titleBar.ForegroundColor = fg;
            titleBar.InactiveBackgroundColor = inactiveBg;
            titleBar.InactiveForegroundColor = inactiveFg;
            titleBar.ButtonForegroundColor = fg;
            titleBar.ButtonHoverBackgroundColor = hover;
            titleBar.ButtonPressedBackgroundColor = pressed;
            titleBar.ButtonHoverForegroundColor = fg;
            titleBar.ButtonPressedForegroundColor = fg;
            titleBar.ButtonInactiveForegroundColor = inactiveFg;

            if (extendsContentIntoTitleBar)
            {
                // Только фон кнопок прозрачный — caption остаётся тематическим, без DWM-синевы.
                titleBar.ButtonBackgroundColor = Colors.Transparent;
                titleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
            }
            else
            {
                titleBar.ButtonBackgroundColor = bg;
                titleBar.ButtonInactiveBackgroundColor = inactiveBg;
            }

            _lastTitleBarDark = dark;
            _lastPreferredTheme = preferred;
            GlassSettingsDiagnosticLog.Write(
                "Theme",
                $"titlebar-colors: dark={dark} preferred={preferred} "
                + $"extended={extendsContentIntoTitleBar} "
                + $"background=#{bg.A:X2}{bg.R:X2}{bg.G:X2}{bg.B:X2}");
            return true;
        }
        catch (Exception ex)
        {
            GlassSettingsDiagnosticLog.WriteException(
                "Theme",
                $"titlebar-colors failed dark={dark} preferred={preferred}",
                ex);
            return false;
        }
    }

    private static TitleBarTheme ResolvePreferredTheme() =>
        GlassSettingsRegistry.ReadAppTheme() switch
        {
            AppThemeMode.Light => TitleBarTheme.Light,
            AppThemeMode.Dark => TitleBarTheme.Dark,
            _ => TitleBarTheme.UseDefaultAppMode
        };

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
}
