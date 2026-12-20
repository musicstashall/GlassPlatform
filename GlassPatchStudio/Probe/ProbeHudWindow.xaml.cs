namespace GlassPatchStudio.Probe;

using GlassPatchStudio.Core;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinRT.Interop;

/// <summary>
/// Probe-HUD (Variant 3): отдельное topmost-окно захвата. «Захватить» → SetCapture →
/// GetCursorPos/WindowFromPoint/ChildWindowFromPointEx → инфо + highlight-оверлей →
/// черновик правила в редактор (RuleDraftRequested → MainWindow → PatchesPage).
/// Esc — отмена; Progman/WorkerW — отмена; свои окна (pid) пропускаются.
/// </summary>
public sealed partial class ProbeHudWindow : Window
{
    /// <summary>Правило-черновик (JSON) готово к вставке в редактор.</summary>
    public static event Action<string>? RuleDraftRequested;

    /// <summary>Накопленные черновики сеанса (для автосохранения при смерти цели).</summary>
    public List<string> Drafts { get; } = new();

    private static readonly UIntPtr ProbeSubclassId = new(0x4750_5248); // GPRH

    private readonly int? _targetPid;

    private bool _armed;
    private IntPtr _selected;
    private bool _subclassInstalled;
    private Win32WindowSubclass.Proc? _msgProc;
    private IntPtr _msgFn;

    public ProbeHudWindow(int? targetPid)
    {
        InitializeComponent();
        _targetPid = targetPid;

        // Topmost-хаб: маленькое окно поверх всего (highlight-оверлей — отдельный Win32).
        var hwnd = WindowNative.GetWindowHandle(this);
        var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd);
        var appWindow = AppWindow.GetFromWindowId(windowId);
        appWindow.Resize(new Windows.Graphics.SizeInt32(450, 480));
        if (appWindow.Presenter is OverlappedPresenter presenter)
            presenter.IsAlwaysOnTop = true;

        _msgProc ??= OnWindowMessage;
        if (Win32WindowSubclass.Install(hwnd, _msgProc, ProbeSubclassId, out _msgFn))
            _subclassInstalled = true;

        StatusText.Text = targetPid is int pid
            ? $"Цель --analyze: PID {pid} (захват не ограничивается целью)"
            : "Готов к захвату";

        Closed += (_, _) =>
        {
            CancelCaptureCore();
            WindowProbe.HideHighlight();
            if (_subclassInstalled)
            {
                Win32WindowSubclass.Remove(WindowNative.GetWindowHandle(this), _msgFn, ProbeSubclassId);
                _subclassInstalled = false;
            }
        };
    }

    private void Capture_Click(object sender, RoutedEventArgs e)
    {
        var hwnd = WindowNative.GetWindowHandle(this);
        if (WindowProbe.SetCapture(hwnd))
        {
            _armed = true;
            CaptureButton.IsEnabled = false;
            StatusText.Text = "Захват активен: наведите и щёлкните (Esc — отмена)";
        }
        else
        {
            StatusText.Text = "SetCapture не удался";
        }
    }

    private IntPtr OnWindowMessage(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam,
        UIntPtr uIdSubclass, UIntPtr dwRefData)
    {
        switch (uMsg)
        {
        case WindowProbe.WmMouseMove:
            if (_armed)
                UpdateFromCursor();
            break;

        case WindowProbe.WmLButtonUp:
            if (_armed)
            {
                UpdateFromCursor();
                _armed = false;
                WindowProbe.ReleaseCapture();
                CaptureButton.IsEnabled = true;
                StatusText.Text = _selected != IntPtr.Zero
                    ? "Окно выбрано — «Создать правило» отправит черновик в редактор"
                    : "Отпустено без выбора";
            }
            break;

        case WindowProbe.WmKeyDown:
            if (wParam == (IntPtr)WindowProbe.VkEscape)
            {
                CancelCaptureCore();
                WindowProbe.HideHighlight();
                StatusText.Text = "Отменено";
                return IntPtr.Zero;
            }
            break;
        }

        if (!_subclassInstalled)
            return IntPtr.Zero;
        return Win32WindowSubclass.CallDef(hWnd, uMsg, wParam, lParam);
    }

    private void UpdateFromCursor()
    {
        if (!WindowProbe.GetCursorPos(out var pt))
            return;
        var target = WindowProbe.WindowFromPointDeep(pt);
        if (target == IntPtr.Zero)
            return;

        // Не показываем свои окна (HUD и хаб), иначе ловим саму Studio.
        if (WindowProbe.GetPid(target) == Environment.ProcessId)
            return;

        var cls = WindowProbe.GetClassName(target);
        if (cls is "Progman" or "WorkerW")
        {
            CancelCaptureCore();
            WindowProbe.HideHighlight();
            StatusText.Text = $"{cls} — рабочий стол, захват отменён";
            return;
        }

        _selected = target;
        InfoText.Text = WindowProbe.Describe(target);
        WindowProbe.ShowHighlight(target);
    }

    private void Draft_Click(object sender, RoutedEventArgs e)
    {
        if (_selected == IntPtr.Zero)
        {
            StatusText.Text = "Сначала выберите окно («Захватить»)";
            return;
        }

        var draft = WindowProbe.BuildRuleDraft(_selected);
        Drafts.Add(draft);
        RuleDraftRequested?.Invoke(draft);
        StatusText.Text = "Черновик отправлен в редактор (страница «Патчи»)";
    }

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        CancelCaptureCore();
        WindowProbe.HideHighlight();
        _selected = IntPtr.Zero;
        InfoText.Text = string.Empty;
        StatusText.Text = "Очищено";
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void CancelCaptureCore()
    {
        if (!_armed && WindowProbe.GetCapture() == IntPtr.Zero)
            return;
        _armed = false;
        WindowProbe.ReleaseCapture();
        CaptureButton.IsEnabled = true;
    }
}
