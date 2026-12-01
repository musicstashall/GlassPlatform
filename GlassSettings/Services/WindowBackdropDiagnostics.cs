using System.Text;
using GlassSettings.Core.Registry;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using WinRT.Interop;

namespace GlassSettings.Services;

internal static class WindowBackdropDiagnostics
{
    /// <summary>Снимок одного зонда: строка для Output и/или лога фазы.</summary>
    public static string Describe(Window? window, string phase)
    {
        var support = DescribeSupport();
        var probe = DescribeProbe(window);
        return $"{phase} | {support} | {probe}";
    }

    /// <summary>Однократная метка в постоянный журнал и Output.</summary>
    public static void Trace(Window? window, string phase)
    {
        // Одна метка на фазу за жизнь процесса: раньше вызовы из событий окна писали строку
        // (зонд + поддержка контроллеров) на каждое переприменение — это и была «лавина логов».
        if (!MarkedPhases.Add(phase))
            return;

        StartupPhaseTrace.Mark(Describe(window, phase));
    }

    private static readonly HashSet<string> MarkedPhases = new(StringComparer.Ordinal);

    private static Action? _cancelModeTrace;
    private static Action? _cancelOverlayTrace;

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

    public static string DescribeProbe(Window? window)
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

        var win10 = Win10SwcaBackdropService.IsApplicable();
        var accent = probe.HasAccentPolicy != 0
            ? $"{(win10 ? "read" : "accent")}={probe.AccentState}/0x{probe.AccentFlags:X} tint=0x{probe.GradientAbgr:X8}"
            : win10 ? $"read=unavailable({probe.LastError})"
            : probe.LastError == 0 ? "accent=nopolicy" : $"accent=none err={probe.LastError}";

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
    public static string DescribeRootBackground(Panel? root)
    {
        if (root is null)
            return "bg=none(root=null)";

        return root.Background switch
        {
            null => "bg=null",
            SolidColorBrush solid =>
                $"bg=solid:#{solid.Color.A:X2}{solid.Color.R:X2}{solid.Color.G:X2}{solid.Color.B:X2}",
            { } brush => $"bg=brush:{brush.GetType().Name}",
        };
    }

    /// <summary>
    /// Фактическая альфа слоёв XAML в текущей теме: <c>surfaces=layer:0x3D card:0x57 …</c>.
    /// <para>
    /// Это проверка по дефекту «в светлой теме акрила нет»: даже при успешной записи native
    /// accent (<c>set=ok state=3/4</c>) видимую плиту могут дать поверхности WinUI. В Light-теме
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
            SolidColorBrush solid => $"0x{solid.Color.A:X2}",
            null => "none",
            { } brush => brush.GetType().Name,
        };

    public static void TraceWin10Mode(Window window, Panel? root, AppWindowBackdropMode mode)
    {
        CancelWin10ModeTrace();
        TraceWin10Snapshot(window, root, $"backdrop:mode={mode}");
        var timer = window.DispatcherQueue.CreateTimer();
        var active = true;
        _cancelModeTrace = Cancel;
        CompositionTarget.Rendered += OnRendered;
        timer.Interval = TimeSpan.FromMilliseconds(400);
        timer.IsRepeating = false;
        timer.Tick += OnDelayedSample;
        timer.Start();

        void OnRendered(object? sender, RenderedEventArgs args)
        {
            if (!active || root?.XamlRoot?.IsHostVisible != true)
                return;

            CompositionTarget.Rendered -= OnRendered;
            TraceWin10Snapshot(window, root, $"backdrop:mode-frame mode={mode}");
        }

        void OnDelayedSample(DispatcherQueueTimer sender, object args)
        {
            if (!active)
                return;

            CancelWin10ModeTrace();
            if (root?.XamlRoot?.IsHostVisible == true)
                TraceWin10Snapshot(window, root, $"backdrop:mode-delayed mode={mode} | {DescribePixelProbe()}");
        }

        void Cancel()
        {
            active = false;
            CompositionTarget.Rendered -= OnRendered;
            timer.Tick -= OnDelayedSample;
            timer.Stop();
        }
    }

    public static void CancelWin10ModeTrace()
    {
        _cancelModeTrace?.Invoke();
        _cancelModeTrace = null;
    }

    /// <summary>
    /// Чистый кадр после снятия полнооконной busy-шторы. Theme-transition samples внутри
    /// диалога помечены overlay=1 и показывают итоговую композицию со шторой; этот зонд
    /// отдельно подтверждает, что сам native backdrop остаётся видим после её закрытия.
    /// </summary>
    public static void TraceAfterWin10OverlayHidden(Window window, Panel? root, string phase)
    {
        if (!Win10SwcaBackdropService.IsApplicable())
            return;

        _cancelOverlayTrace?.Invoke();
        var timer = window.DispatcherQueue.CreateTimer();
        var active = true;
        _cancelOverlayTrace = Cancel;
        CompositionTarget.Rendered += OnRendered;
        timer.Interval = TimeSpan.FromMilliseconds(250);
        timer.IsRepeating = false;
        timer.Tick += OnDelayedSample;
        timer.Start();

        void OnRendered(object? sender, RenderedEventArgs args)
        {
            if (!active || root?.XamlRoot?.IsHostVisible != true)
                return;

            CompositionTarget.Rendered -= OnRendered;
            TraceWin10Snapshot(window, root, $"{phase}:frame | {DescribePixelProbe()}");
        }

        void OnDelayedSample(DispatcherQueueTimer sender, object args)
        {
            if (!active)
                return;

            Cancel();
            _cancelOverlayTrace = null;
            if (root?.XamlRoot?.IsHostVisible == true)
                TraceWin10Snapshot(window, root, $"{phase}:settled | {DescribePixelProbe()}");
        }

        void Cancel()
        {
            active = false;
            CompositionTarget.Rendered -= OnRendered;
            timer.Tick -= OnDelayedSample;
            timer.Stop();
        }
    }

    public static void TraceWin10Snapshot(Window window, Panel? root, string phase)
    {
        if (Win10SwcaBackdropService.IsApplicable())
            StartupPhaseTrace.Mark($"{phase} | {DescribeWin10Material(window)} {DescribeRootBackground(root)} | {DescribeProbe(window)}");
    }

    private static string DescribeWin10Material(Window? window) =>
        $"owner={Win10SwcaBackdropService.Owner} "
        + ((window?.SystemBackdrop as GlassWindowBackdrop)?.DescribeWin10Host() ?? "host=none");

    public static string DescribePixelProbe()
    {
        var window = ShellWindow;
        if (window is null)
            return "pix=none(window)";
        var overlay = window is MainWindow { IsBackdropSampleObscured: true };
        var splash = window is MainWindow { IsStartupSplashVisible: true };

        IntPtr hwnd;
        try
        {
            hwnd = WindowNative.GetWindowHandle(window);
        }
        catch
        {
            return "pix=none(hwnd)";
        }

        var owner = Win10SwcaBackdropService.IsApplicable() ? Win10SwcaBackdropService.Owner
            : (window.SystemBackdrop as GlassWindowBackdrop) switch
            {
                null => "nowindow",
                { HasLiveController: true } => "controller",
                _ => "accent",
            };

        var windowStats = Measure(hwnd, fromScreen: false);
        var screenStats = Measure(hwnd, fromScreen: true);
        // При открытом dialog/busy overlay центр показывает именно дефектную итоговую
        // composition-поверхность. Раньше этот самый важный кадр терялся как skip(overlay).
        return $"pix=({owner},overlay={(overlay ? 1 : 0)},splash={(splash ? 1 : 0)}) "
            + $"win({windowStats}) screen({screenStats})";
    }

    private static string Measure(IntPtr hwnd, bool fromScreen)
    {
        if (!NativeHostInterop.TryMeasureWindowPixels(hwnd, fromScreen, out var stats))
            return $"fail({stats.LastError})";

        return $"c={stats.Contrast} lv={stats.Levels} a={stats.Alpha} l={stats.Luma}";
    }

    /// <summary>
    /// Кто закрывает материал: обход визуального дерева и поиск непрозрачных поверхностей,
    /// покрывающих окно. Это последний шаг диагностики «акрила не видно» — вместо перебора
    /// альф показывает конкретный элемент.
    /// <para>
    /// Считается только то, что реально может закрыть окно: непрозрачный (<c>Opacity=1</c>)
    /// <c>Panel</c>/<c>Border</c>/<c>Shape</c> с непрозрачной кистью, чья площадь в корневых
    /// координатах ≥ 40 % окна. Прозрачные и полупрозрачные в отчёт не попадают.
    /// </para>
    /// </summary>
    public static string DescribeOpaqueSurfaces(FrameworkElement? root)
    {
        if (root is null || root.XamlRoot is null)
            return "opaque=none(root)";

        double windowArea;
        try
        {
            windowArea = root.ActualWidth * root.ActualHeight;
        }
        catch
        {
            return "opaque=none(size)";
        }

        if (windowArea <= 0)
            return "opaque=none(size)";

        var findings = new List<string>();
        var visited = 0;
        try
        {
            Walk(root, 0);
        }
        catch
        {
            return "opaque=err";
        }

        return findings.Count == 0
            ? $"opaque=none(visits={visited})"
            : $"opaque={string.Join(',', findings)}";

        void Walk(DependencyObject node, int depth)
        {
            // Глубина 24 — с запасом: окно не глубже, а бесконечные деревья шаблонов не нужны.
            if (depth > 24 || findings.Count >= 6 || visited >= 4000)
                return;

            var count = VisualTreeHelper.GetChildrenCount(node);
            for (var i = 0; i < count; i++)
            {
                visited++;
                var child = VisualTreeHelper.GetChild(node, i);
                // ActualWidth/ActualHeight/Name объявлены на FrameworkElement, а не на UIElement.
                if (child is FrameworkElement element)
                    Inspect(element);

                Walk(child, depth + 1);
            }
        }

        void Inspect(FrameworkElement element)
        {
            if (element.Visibility != Visibility.Visible || element.Opacity < 0.99)
                return;

            Brush? brush = element switch
            {
                Border border => border.Background,
                Panel panel => panel.Background,
                Shape shape => shape.Fill,
                _ => null,
            };

            // Только сплошная непрозрачная кисть: градиент/изображение закроют окно так же,
            // но их прозрачность считается иначе, и для этого дефекта они не встречались.
            if (brush is not SolidColorBrush { Color.A: 255 } solid)
                return;

            double width;
            double height;
            try
            {
                var bounds = element.TransformToVisual(root)
                    .TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
                width = bounds.Width;
                height = bounds.Height;
            }
            catch
            {
                return;
            }

            if (width <= 0 || height <= 0 || width * height < windowArea * 0.40)
                return;

            var name = string.IsNullOrEmpty(element.Name) ? "?" : element.Name;
            findings.Add(
                $"{element.GetType().Name}#{name}"
                + $"#{solid.Color.R:X2}{solid.Color.G:X2}{solid.Color.B:X2}"
                // InvariantCulture: в логе не должно быть запятых/пробелов из региональных
                // настроек — иначе «:85 %» и «:85%» в разных локалях ломают разбор строки.
                + $":{(width * height / windowArea).ToString("P0", System.Globalization.CultureInfo.InvariantCulture)}");
        }
    }

    /// <summary>Дополнение к строке зонда: фон корня и тема, по которой выбран тинт.</summary>
    public static string DescribeRootAndTheme(Panel? root, string phase) =>
        $"{phase} | {DescribeProbe(ShellWindow)} | {DescribeRootBackground(root)} | "
        + (Win10SwcaBackdropService.IsApplicable() ? DescribeWin10Material(ShellWindow) + " | " : "")
        + $"theme={(AppThemeVisualResolver.ResolveIsDarkMode() ? "dark" : "light")} | "
        + DescribeSurfaceBrushes() + " | " + DescribeOpaqueSurfaces(root) + " | "
        + DescribePixelProbe() + " | " + WallpaperContrastProbe.Describe();

    /// <summary>Метка фазы с фоном корня в постоянном журнале.</summary>
    public static void TraceRootAndTheme(Panel? root, string phase)
    {
        StartupPhaseTrace.Mark(DescribeRootAndTheme(root, phase));
        // Ответ по обоям приходит из фонового измерения: допечатываем его отдельной строкой,
        // когда оно готово, — иначе `wall=pending` в одноразовой метке потерял бы главный вывод.
        // Фаза задаётся до первого измерения: если оно уже идёт, метка всё равно будет допечатана.
        _ = WallpaperContrastProbe.Describe(phase + ":wall");
    }

    private static Window? ShellWindow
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
    public static void TraceShort(Window? window, string phase) =>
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

    /// <summary>Строка диагностики backdrop в постоянный журнал и Output.</summary>
    public static void WriteLine(string text) =>
        GlassSettingsDiagnosticLog.Write("Backdrop", text);
}
