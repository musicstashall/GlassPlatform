using System.Diagnostics;
using System.Text;
using Microsoft.UI.Composition.SystemBackdrops;
using WinRT.Interop;

namespace GlassSettings.Services;

/// <summary>
/// Диагностика бэкдропа окна GlassSettings: почему окно получило материал или осталось на
/// сплошной подложке. Пишет одну строку с состоянием accent policy (её владелец — WinAppSDK
/// через <c>Theming_TryEnableHostBackdropBrush</c>), поддержкой контроллеров и политикой ОС.
/// Состояние только читается; ничего не применяет и не переприсваивает.
/// <para>
/// План и таблица причин P1–P7: docs/win10-glasssettings-backdrop-plan.md.
/// </para>
/// </summary>
internal static class WindowBackdropDiagnostics
{
    /// <summary>Снимок одного зонда: строка для Output и/или лога фазы.</summary>
    public static string Describe(Microsoft.UI.Xaml.Window? window, string phase)
    {
        var support = DescribeSupport();
        var probe = DescribeProbe(window);
        return $"{phase} | {support} | {probe}";
    }

    /// <summary>Однократная метка в <see cref="StartupPhaseTrace"/> (Debug) + Output.</summary>
    [Conditional("DEBUG")]
    public static void Trace(Microsoft.UI.Xaml.Window? window, string phase) =>
        StartupPhaseTrace.Mark(Describe(window, phase));

    public static string DescribeSupport()
    {
        var builder = new StringBuilder("mica=");
        builder.Append(SafeSupported(SafeMicaSupported));
        builder.Append(" acrylic=");
        builder.Append(SafeSupported(SafeAcrylicSupported));
        builder.Append(" win11=");
        builder.Append(GlassSettings.Core.Platform.WindowsOsHelper.IsWindows11OrGreater() ? '1' : '0');
        return builder.ToString();
    }

    public static string DescribeProbe(Microsoft.UI.Xaml.Window? window)
    {
        if (window is null)
            return "probe=none(window=null)";

        IntPtr hwnd;
        try
        {
            hwnd = WindowNative.GetWindowHandle(window);
        }
        catch (Exception ex)
        {
            return $"probe=none(hwnd:{ex.GetType().Name})";
        }

        if (!NativeHostInterop.TryQueryWindowBackdropState(hwnd, out var probe))
            return "probe=unavailable";

        // accent=5 — host backdrop (этот путь включает WinAppSDK), accent=nopolicy — политики нет,
        // accent=none+err — вызов GetWindowCompositionAttribute не удался.
        var accent = probe.HasAccentPolicy != 0
            ? $"accent={probe.AccentState}/0x{probe.AccentFlags:X} tint=0x{probe.GradientAbgr:X8}"
            : probe.LastError == 0
                ? "accent=nopolicy"
                : $"accent=none err={probe.LastError}";

        return string.Join(' ',
            accent,
            $"os={probe.BuildNumber}",
            $"transp={probe.TransparencyEnabled}",
            $"hc={probe.HighContrast}",
            $"rdp={probe.RemoteSession}",
            $"ac={probe.OnAcPower}",
            $"battSaver={probe.BatterySaver}",
            $"vis={probe.WindowVisible}",
            $"fg={probe.ForegroundWindow}",
            $"cloak={probe.DwmCloaked}",
            $"noredir={probe.NoRedirectionBitmap}");
    }

    /// <summary>Короткая строка для метки фазы: только то, что меняется между кадрами.</summary>
    [Conditional("DEBUG")]
    public static void TraceShort(Microsoft.UI.Xaml.Window? window, string phase) =>
        StartupPhaseTrace.Mark($"{phase} | {DescribeProbe(window)}");

    private static string SafeSupported(Func<bool> check)
    {
        try
        {
            return check() ? "1" : "0";
        }
        catch
        {
            return "err";
        }
    }

    private static bool SafeMicaSupported()
    {
        try
        {
            return MicaController.IsSupported();
        }
        catch
        {
            return false;
        }
    }

    private static bool SafeAcrylicSupported()
    {
        try
        {
            return DesktopAcrylicController.IsSupported();
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Строка диагностики в Output. Не <c>[Conditional]</c>, чтобы аргументы (и переменные
    /// в <c>catch</c>) оставались использованными в Release; сам вывод отключён.
    /// </summary>
    public static void WriteLine(string text)
    {
#if DEBUG
        Debug.WriteLine($"[GlassSettings][Backdrop] {text}");
#endif
    }
}
