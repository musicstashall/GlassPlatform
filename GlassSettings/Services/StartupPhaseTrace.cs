using System.Diagnostics;
using Microsoft.UI.Xaml;
using WinRT.Interop;

namespace GlassSettings.Services;

/// <summary>
/// Замеры фаз старта GlassSettings: Output и постоянный файл
/// <c>GlassSettings-diagnostics.log</c> на рабочем столе.
/// Начало отсчёта — <see cref="Begin"/> в конструкторе <c>MainWindow</c>.
/// </summary>
internal static class StartupPhaseTrace
{
    private static readonly Stopwatch Watch = new();
    private static readonly object Gate = new();
    private static long _lastMs;
    private static bool _started;

    public static void Begin()
    {
        lock (Gate)
        {
            Watch.Restart();
            _lastMs = 0;
            _started = true;
        }
        Mark("begin");
    }

    public static void Mark(string phase)
    {
        long totalMs;
        long deltaMs;
        lock (Gate)
        {
            if (!_started)
            {
                GlassSettingsDiagnosticLog.Write("Startup", $"pre-begin {phase}");
                return;
            }

            totalMs = Watch.ElapsedMilliseconds;
            deltaMs = totalMs - _lastMs;
            _lastMs = totalMs;
        }

        GlassSettingsDiagnosticLog.Write(
            "Startup",
            $"+{totalMs}ms (+{deltaMs}ms) {phase}");
    }

    /// <summary>
    /// Метка + снимок состояния окна: чем он отличается на «сером» и на «живом» кадре.
    /// visible/foreground/cloaked должны быть одинаковы в первом present и после него.
    /// </summary>
    public static void MarkWindow(string phase, Window? window) =>
        Mark(_started ? $"{phase} | {Describe(window)}" : phase);

    private static string Describe(Window? window)
    {
        if (window is null)
            return "window=null";

        try
        {
            var hwnd = WindowNative.GetWindowHandle(window);
            var cloaked = QueryCloaked(hwnd);
            var appWindow = window.AppWindow;
            var backdrop = window.SystemBackdrop?.GetType().Name ?? "<null>";
            return $"hwnd=0x{hwnd.ToInt64():X} visible={appWindow.IsVisible} "
                   + $"switchers={appWindow.IsShownInSwitchers} cloaked={cloaked} "
                   + $"fg={Win32GetForegroundWindow() == hwnd} backdrop={backdrop} "
                   + $"size={appWindow.Size.Width}x{appWindow.Size.Height} "
                   + $"pos={appWindow.Position.X},{appWindow.Position.Y}";
        }
        catch (Exception ex)
        {
            return $"describe-failed:{ex.GetType().Name}";
        }
    }

    private static string QueryCloaked(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
            return "n/a";

        try
        {
            var value = 0;
            // DWMWA_CLOAKED = 14: 0 — не скрыто, 1 — DWM cloak, 2 — owner, 4 — inode.
            return DwmGetWindowAttribute(hwnd, 14, out value, sizeof(int)) == 0
                ? value.ToString()
                : "err";
        }
        catch
        {
            return "err";
        }
    }

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetForegroundWindow")]
    private static extern IntPtr Win32GetForegroundWindow();
}
