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
    public static void Trace(Microsoft.UI.Xaml.Window? window, string phase)
    {
        // Одна метка на фазу за жизнь процесса: раньше вызовы из событий окна писали строку
        // (зонд + поддержка контроллеров) на каждое переприменение — это и была «лавина логов».
        if (!MarkedPhases.Add(phase))
            return;

        StartupPhaseTrace.Mark(Describe(window, phase));
    }

    private static readonly HashSet<string> MarkedPhases = new(StringComparer.Ordinal);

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

    /// <summary>
    /// Что лежит в фоне корня: <c>bg=null</c> (сквозь окно виден материал), <c>bg=solid:&lt;цвет&gt;</c>
    /// (сплошная подложка поверх материала) или <c>bg=brush:&lt;тип&gt;</c>. Без этого невозможно
    /// отличить «акрил не применился» от «акрил есть, но закрыт кистью» — оба выглядят как
    /// плотный фон.
    /// </summary>
    public static string DescribeRootBackground(Microsoft.UI.Xaml.Controls.Panel? root)
    {
        if (root is null)
            return "bg=none(root=null)";

        return root.Background switch
        {
            null => "bg=null",
            Microsoft.UI.Xaml.Media.SolidColorBrush solid =>
                $"bg=solid:#{solid.Color.A:X2}{solid.Color.R:X2}{solid.Color.G:X2}{solid.Color.B:X2}",
            { } brush => $"bg=brush:{brush.GetType().Name}",
        };
    }

    /// <summary>
    /// Фактическая альфа слоёв XAML в текущей теме: <c>surfaces=layer:0x3D card:0x57 …</c>.
    /// <para>
    /// Это доказательство по дефекту «в светлой теме акрила нет»: материал встаёт в обеих темах
    /// (<c>primed=1</c>), но видимую плиту дают поверхности WinUI. В Light-теме
    /// <c>CardBackgroundFillColorDefault</c> по умолчанию α .70 белым (в Dark — α .05), поэтому
    /// окно выглядело сплошным. Если в журнале <c>card:0x57</c>, перекрытие из App.xaml
    /// применилось; если снова <c>0xB3</c> — не применилось, и искать надо в словарях.
    /// </para>
    /// </summary>
    public static string DescribeSurfaceBrushes()
    {
        // LayerFillColorDefault: α .50 в Light против .30 в Dark; CardBackgroundFillColorDefault:
        // α .70 против .05 — самый большой разрыв между темами.
        return $"surfaces=layer:{DescribeAlpha("LayerFillColorDefaultBrush")}"
            + $" card:{DescribeAlpha("CardBackgroundFillColorDefaultBrush")}"
            + $" alt:{DescribeAlpha("LayerFillColorAltBrush")}";
    }

    private static string DescribeAlpha(string resourceKey) =>
        AppThemeVisualResolver.ResolveThemeResourceBrush(resourceKey) switch
        {
            Microsoft.UI.Xaml.Media.SolidColorBrush solid => $"0x{solid.Color.A:X2}",
            null => "none",
            { } brush => brush.GetType().Name,
        };

    /// <summary>Дополнение к строке зонда: фон корня и тема, по которой выбран тинт.</summary>
    public static string DescribeRootAndTheme(Microsoft.UI.Xaml.Controls.Panel? root, string phase) =>
        $"{phase} | {DescribeProbe(ShellWindow)} | {DescribeRootBackground(root)} | "
        + $"theme={(AppThemeVisualResolver.ResolveIsDarkMode() ? "dark" : "light")} | "
        + DescribeSurfaceBrushes();

    /// <summary>Метка фазы с фоном корня (Debug, как и остальные <c>backdrop:*</c>).</summary>
    [Conditional("DEBUG")]
    public static void TraceRootAndTheme(Microsoft.UI.Xaml.Controls.Panel? root, string phase) =>
        StartupPhaseTrace.Mark(DescribeRootAndTheme(root, phase));

    private static Microsoft.UI.Xaml.Window? ShellWindow
    {
        get
        {
            try
            {
                return App.ShellWindow;
            }
            catch
            {
                return null;
            }
        }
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
