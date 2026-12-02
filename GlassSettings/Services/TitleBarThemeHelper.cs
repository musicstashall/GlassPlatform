using GlassSettings.Core.Platform;
using GlassSettings.Core.Registry;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.UI;
using WinRT.Interop;

namespace GlassSettings.Services;

/// <summary>
/// Caption окна: DWM immersive dark + цвета AppWindow.TitleBar.
/// Части разделены намеренно: <see cref="ApplyDwmDarkMode"/> — чистый DwmSetWindowAttribute по hwnd,
/// применяется уже в конструкторе окна. После Activate() Win11 получает полный TitleBar path;
/// Win10 — только отложенные цвета без аварийного <c>PreferredTheme</c> во время DComp transaction.
/// </summary>
internal static class TitleBarThemeHelper
{
    private const int DwmwaUseImmersiveDarkModeBefore20H1 = 19;
    private const int DwmwaUseImmersiveDarkMode = 20;

    private static bool? _lastDwmDark;
    private static bool? _lastTitleBarDark;
    private static TitleBarTheme? _lastPreferredTheme;
    private static DispatcherQueueTimer? _win10ColorTimer;
    private static Window? _pendingWin10Window;
    private static bool _pendingWin10ExtendsContent;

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

    /// <summary>Цвета caption/кнопок через AppWindow.TitleBar — только после Activate().</summary>
    public static void ApplyTitleBarColors(Window window, bool extendsContentIntoTitleBar = true)
    {
        var dark = AppThemeVisualResolver.ResolveIsDarkMode();
        var preferred = ResolvePreferredTheme();
        if (_lastTitleBarDark == dark && _lastPreferredTheme == preferred)
            return;

        if (!WindowsOsHelper.IsWindows11OrGreater())
        {
            ScheduleWin10Colors(window, extendsContentIntoTitleBar);
            return;
        }

        _ = TryApplyTitleBarColors(
            window,
            extendsContentIntoTitleBar,
            dark,
            preferred,
            setPreferredTheme: true);
    }

    private static bool TryApplyTitleBarColors(
        Window window,
        bool extendsContentIntoTitleBar,
        bool dark,
        TitleBarTheme preferred,
        bool setPreferredTheme)
    {
        try
        {
            var titleBar = window.AppWindow.TitleBar;
            if (setPreferredTheme)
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
                $"titlebar-colors: dark={dark} "
                + $"preferred={(setPreferredTheme ? preferred : $"skipped-win10({preferred})")} "
                + $"extended={extendsContentIntoTitleBar} "
                + $"background=#{bg.A:X2}{bg.R:X2}{bg.G:X2}{bg.B:X2}");
            return true;
        }
        catch (Exception ex)
        {
            GlassSettingsDiagnosticLog.WriteException(
                "Theme",
                $"titlebar-colors failed dark={dark} preferred={preferred} "
                + $"setPreferred={setPreferredTheme}",
                ex);
            return false;
        }
    }

    private static void ScheduleWin10Colors(Window window, bool extendsContentIntoTitleBar)
    {
        _pendingWin10Window = window;
        _pendingWin10ExtendsContent = extendsContentIntoTitleBar;
        _win10ColorTimer ??= window.DispatcherQueue.CreateTimer();
        _win10ColorTimer.Interval = TimeSpan.FromMilliseconds(350);
        _win10ColorTimer.IsRepeating = false;
        _win10ColorTimer.Tick -= OnWin10ColorTimerTick;
        _win10ColorTimer.Tick += OnWin10ColorTimerTick;
        _win10ColorTimer.Stop();
        _win10ColorTimer.Start();
        GlassSettingsDiagnosticLog.Write(
            "Theme",
            "titlebar-colors: scheduled-win10-safe preferred=skipped delay=350ms");
    }

    private static void OnWin10ColorTimerTick(DispatcherQueueTimer sender, object args)
    {
        var window = _pendingWin10Window;
        _pendingWin10Window = null;
        if (window is null)
            return;

        var dark = AppThemeVisualResolver.ResolveIsDarkMode();
        var preferred = ResolvePreferredTheme();
        _ = TryApplyTitleBarColors(
            window,
            _pendingWin10ExtendsContent,
            dark,
            preferred,
            setPreferredTheme: false);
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
