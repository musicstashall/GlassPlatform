using System.Diagnostics;
using System.Text;
using GlassSettings.Core.Registry;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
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
    public static string Describe(Window? window, string phase)
    {
        var support = DescribeSupport();
        var probe = DescribeProbe(window);
        return $"{phase} | {support} | {probe}";
    }

    /// <summary>Однократная метка в <see cref="StartupPhaseTrace"/> (Debug) + Output.</summary>
    [Conditional("DEBUG")]
    public static void Trace(Window? window, string phase)
    {
        // Одна метка на фазу за жизнь процесса: раньше вызовы из событий окна писали строку
        // (зонд + поддержка контроллеров) на каждое переприменение — это и была «лавина логов».
        if (!MarkedPhases.Add(phase))
            return;

        StartupPhaseTrace.Mark(Describe(window, phase));
    }

    private static readonly HashSet<string> MarkedPhases = new(StringComparer.Ordinal);

    /// <summary>Эталонный accent применяется только в Debug-сборке (не в Release).</summary>
#if DEBUG
    private static readonly bool DiagnosticRawAccentEnabled = true;
#else
    private static readonly bool DiagnosticRawAccentEnabled = false;
#endif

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
            SolidColorBrush solid => $"0x{solid.Color.A:X2}",
            null => "none",
            { } brush => brush.GetType().Name,
        };

    /// <summary>
    /// Эталонный акрил в обход обвязки платформы: один SWCA-вызов, без blur-rect, без 1px-толчка,
    /// без dedup. Вызывается ТОЛЬКО диагностикой (Debug) в режиме «Акрил»/«Размытие».
    /// <para>
    /// Зачем: если акрил виден после этого вызова, а после обычного пути нет — виновата обвязка
    /// (`kAccentEnableBlurRect`/толчок в <c>SwcaBackdrop</c>). Если и здесь не видно — материал
    /// не композитится на этом окне (RDP/GPU/политика), и правки альфы/слоёв ничего не изменят.
    /// </para>
    /// </summary>
    public static string DescribeRawAccentProbe()
    {
        // Только Debug: в Release метод остаётся вызываемым, но ничего не применяет.
        if (!DiagnosticRawAccentEnabled)
            return "raw=off(release)";

        var window = ShellWindow;
        if (window is null)
            return "raw=none(window)";

        // NormalizeForCurrentOs — extension из GlassSettings.Core.Registry (using добавлен выше).
        var profile = Win10BackdropProfile.Resolve(
            GlassSettingsRegistry.ReadWindowBackdrop().NormalizeForCurrentOs(),
            AppThemeVisualResolver.ResolveIsDarkMode());
        if (profile.IsNone)
            return "raw=skip(system)";

        IntPtr hwnd;
        try
        {
            hwnd = WindowNative.GetWindowHandle(window);
        }
        catch
        {
            return "raw=none(hwnd)";
        }

        // Материал ставит живой контроллер: «голый» accent поверх него ничего не доказывает,
        // зато на 8 с замораживает обычный путь (FreezeForDiagnostics ниже) — это уже мешало
        // кадру заставки. Эталон нужен только когда контроллера нет.
        if ((window.SystemBackdrop as GlassWindowBackdrop)?.HasLiveController == true)
            return "raw=skip(controller)";

        // Состояние accent — то же, что ставит обычный путь: 4 = акрил, 3 = блюр.
        var state = profile.EffectType == 3 ? 3 : 4;
        var ok = NativeHostInterop.TryApplyWin10RawAccent(hwnd, state, profile.TintAbgr);

        // Эталон должен успеть попасть в кадр и провисеть: обычный путь не трогает accent 8 с,
        // иначе первый же досыл после кадра вернёт обвязку и вывод «виновата обвязка» станет
        // неотличим от «ничего не изменилось».
        if (ok)
            Win10SwcaBackdropService.FreezeForDiagnostics(8000);

        return $"raw={(ok ? 1 : 0)} state={state} want=0x{profile.TintAbgr:X8}";
    }

    /// <summary>
    /// Что реально в кадре: статистика пикселей окна и экрана.
    /// <para>
    /// Все прежние признаки материал подтверждали косвенно: <c>primed=</c> — это marker property,
    /// который <c>SwcaBackdrop</c> ставит ДО вызова SWCA (самоаттестация), <c>accent=none err=87</c> —
    /// отказ GWCA на 18363, <c>bg=null</c> — лишь отсутствие кисти у корня. Пока под окном
    /// рисуется сплошной фон вместо размытия, различить «акрил есть» и «акрила нет» нечем.
    /// </para>
    /// <para>
    /// <c>pix=</c> снимает окно (PrintWindow) и экран: <c>c=</c> (contrast, p90-p10), <c>lv=</c>
    /// (уровней яркости), <c>a=</c> (средняя альфа), <c>l=</c> (средняя яркость). У плоской заливки
    /// <c>c</c> ≈ 0 при <c>a=255</c>; у работающего размытия над контрастными обоями <c>c</c>
    /// заметно больше нуля, а у настоящего акрила ещё и <c>lv</c> &gt; 1.
    /// </para>
    /// </summary>
    public static string DescribePixelProbe()
    {
        var window = ShellWindow;
        if (window is null)
            return "pix=none(window)";

        IntPtr hwnd;
        try
        {
            hwnd = WindowNative.GetWindowHandle(window);
        }
        catch
        {
            return "pix=none(hwnd)";
        }

        // Кто сейчас владеет материалом: контроллер (host backdrop через WCA 19) или наш
        // accent policy. Это и есть ответ на «почему FallbackColor в кадре».
        var owner = (window.SystemBackdrop as GlassWindowBackdrop) switch
        {
            null => "nowindow",
            { HasLiveController: true } => "controller",
            _ => "accent",
        };

        var windowStats = Measure(hwnd, fromScreen: false);
        var screenStats = Measure(hwnd, fromScreen: true);
        return $"pix=({owner}) win({windowStats}) screen({screenStats})";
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
        + $"theme={(AppThemeVisualResolver.ResolveIsDarkMode() ? "dark" : "light")} | "
        + DescribeSurfaceBrushes() + " | " + DescribeOpaqueSurfaces(root) + " | "
        + DescribePixelProbe() + " | "
        + DescribeRawAccentProbe() + " | " + WallpaperContrastProbe.Describe();

    /// <summary>Метка фазы с фоном корня (Debug, как и остальные <c>backdrop:*</c>).</summary>
    [Conditional("DEBUG")]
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
    [Conditional("DEBUG")]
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
