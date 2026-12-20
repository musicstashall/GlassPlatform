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

    private readonly Dictionary<string, Page> _pages = new();

    private bool _msgSubclassInstalled;
    private Win32WindowSubclass.Proc? _msgProc;
    private IntPtr _msgFn;

    public MainWindow()
    {
        InitializeComponent();

        Title = SingleInstance.WindowTitle;
        AppTitleBar.Title = SingleInstance.WindowTitle;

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
        if (!_pages.TryGetValue(tag, out var page))
        {
            page = tag switch
            {
                "analyze" => new AnalyzePage(),
                "catalog" => new CatalogPage(),
                _ => new PatchesPage(),
            };
            _pages[tag] = page;
        }

        if (!ReferenceEquals(PageHost.Content, page))
        {
            // SuppressNavigationTransitionInfo — как в GlassSettings (без анимации перехода).
            PageHost.Navigate(page, null, new SuppressNavigationTransitionInfo());
        }

        foreach (var item in NavView.MenuItems.OfType<NavigationViewItem>())
            item.IsSelected = string.Equals(item.Tag as string, tag, StringComparison.Ordinal);
    }

    private void OnRuleDraftRequested(string draftJson)
    {
        if (!_pages.TryGetValue("patches", out var page))
        {
            page = new PatchesPage();
            _pages["patches"] = page;
        }

        if (page is PatchesPage patches)
            patches.InsertDraft(draftJson);
        NavigateTo("patches");
    }
}
