namespace GlassPatchStudio;

using GlassPatchStudio.Pages;
using GlassPatchStudio.Probe;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Animation;

/// <summary>
/// Хаб Variant 3: NavigationView (Патчи/Анализ/Каталог) + кэшированные страницы в Frame.
/// WM_APP+0xA04 от второго экземпляра принимается через SetWindowSubclass
/// (паттерн GlassSettings; HwndSource в WinUI 3 не используется).
/// </summary>
public sealed partial class MainWindow : Window
{
    private const uint WmClose = 0x0010;

    private static readonly UIntPtr ActivateSubclassId = new(0x4750_5341); // GPSA

    /// <summary>Текущая страница Frame (навигация только Type-based, как в GlassSettings).</summary>
    private string? _currentTag;

    private bool _msgSubclassInstalled;
    private Win32WindowSubclass.Proc? _msgProc;
    private IntPtr _msgFn;

    public MainWindow()
    {
        InitializeComponent();

        Title = SingleInstance.WindowTitle;
        AppTitleBar.Title = SingleInstance.WindowTitle;

        // Расширенный заголовок — паттерн GlassSettings: system-кнопки поверх
        // контента, перетаскивание идёт через AppTitleBar.
        try
        {
            ExtendsContentIntoTitleBar = true;
            SetTitleBar(AppTitleBar);
        }
        catch
        {
            // TitleBar API может быть недоступен — оставляем стандартный заголовок.
        }

        AppTitleBar.IsEnabled = true;

        // Второй экземпляр шлёт WM_APP+0xA04 — поднять окно.
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        _msgProc ??= OnWindowMessage;
        if (Win32WindowSubclass.Install(hwnd, _msgProc, ActivateSubclassId, out _msgFn))
            _msgSubclassInstalled = true;

        // --analyze <pid|path> сразу открывает страницу Анализ.
        NavigateTo(Core.AnalyzeSession.IsActive || Core.AnalyzeSession.TargetDisplay is not null
            ? "analyze"
            : "patches");

        // Черновик правила из Probe-HUD → редактор на странице «Патчи».
        ProbeHudWindow.RuleDraftRequested += OnRuleDraftRequested;

        Closed += (_, _) =>
        {
            ProbeHudWindow.RuleDraftRequested -= OnRuleDraftRequested;
            if (_msgSubclassInstalled)
            {
                Win32WindowSubclass.Remove(
                    WinRT.Interop.WindowNative.GetWindowHandle(this), _msgFn, ActivateSubclassId);
                _msgSubclassInstalled = false;
            }
        };
    }

    private IntPtr OnWindowMessage(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam,
        UIntPtr uIdSubclass, UIntPtr dwRefData)
    {
        if (uMsg == SingleInstance.WmGlassPatchStudioActivate)
        {
            // Отправитель уже сделал ShowWindow/BringWindowToTop/SetForegroundWindow;
            // Activate() поднимает и XAML-состояние окна (как в GlassSettings).
            _ = DispatcherQueue.TryEnqueue(() => Activate());
            return IntPtr.Zero;
        }

        if (uMsg == WmClose)
        {
            // Штатное закрытие: subclass снимается в Closed.
            return Win32WindowSubclass.CallDef(hWnd, uMsg, wParam, lParam);
        }

        if (!_msgSubclassInstalled)
            return IntPtr.Zero;
        return Win32WindowSubclass.CallDef(hWnd, uMsg, wParam, lParam);
    }

    private void NavView_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItem is NavigationViewItem item && item.Tag is string tag)
            NavigateTo(tag);
    }

    private void NavigateTo(string tag)
    {
        if (!string.Equals(_currentTag, tag, StringComparison.Ordinal))
        {
            _currentTag = tag;
            var pageType = tag switch
            {
                "analyze" => typeof(AnalyzePage),
                "catalog" => typeof(CatalogPage),
                _ => typeof(PatchesPage),
            };
            // WinUI Frame навигирует только по Type (как GlassSettings NavFrame);
            // экземпляры кэшируются страницами через NavigationCacheMode.Required.
            PageHost.Navigate(pageType, null, new SuppressNavigationTransitionInfo());
        }

        foreach (var item in NavView.MenuItems.OfType<NavigationViewItem>())
            item.IsSelected = string.Equals(item.Tag as string, tag, StringComparison.Ordinal);
    }

    private void OnRuleDraftRequested(string draftJson)
    {
        NavigateTo("patches");
        if (PageHost.Content is PatchesPage patches)
            patches.InsertDraft(draftJson);
    }
}
