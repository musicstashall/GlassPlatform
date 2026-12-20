namespace GlassPatchStudio.Probe;

using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using WinRT.Interop;

/// <summary>
/// Probe-HUD: два режима захвата БЕЗ перехвата мыши (SetCapture не даёт меню
/// открываться — поэтому старый поток меню и не ловился).
/// 1) Drag-целёк: нажать пад → призрачный «+» летит за курсором → бросок над
///    целью = анализ и черновик в «Патчи». Down случился на нашем окне: на цели
///    только hover, кликов и побочных эффектов нет.
/// 2) Hover-режим «Захватить» (для меню): курсор свободен — выпадашки и
///    контекстные меню открываются нормально; подтверждение: задержка ~0.7 с,
///    Enter или щелчок; Esc — отмена.
/// Свои окна (pid) и рабочий стол (Progman/WorkerW) — отмена.
/// </summary>
public sealed partial class ProbeHudWindow : Window
{
    /// <summary>Правило-черновик (JSON) готово к вставке в редактор.</summary>
    public static event Action<string>? RuleDraftRequested;

    /// <summary>Накопленные черновики сеанса (для автосохранения при смерти цели).</summary>
    public List<string> Drafts { get; } = new();

    private readonly DispatcherQueueTimer _timer;

    private IntPtr _hwnd;
    private bool _dragging;
    private bool _hoverMode;
    private IntPtr _currentHwnd;
    private IntPtr _dwellHwnd;
    private long _dwellStart;
    private long _ignoreClicksUntil;

    /// <summary>Долгое наведение в hover-режиме — подтверждение без клика (безопасно для меню).</summary>
    private const long DwellMs = 700;

    private const string HintPad = "Перетащите на объект и отпустите";
    private const string HintDrag = "Отпустите над целью";
    private const string HintHover = "Наведите и задержите · Enter · щелчок · Esc";
    private const string CaptureDefault = "Захватить";
    private const string CaptureHover = "Отмена (Esc)";

    public ProbeHudWindow(int? targetPid)
    {
        InitializeComponent();

        // Topmost-хаб: маленькое окно поверх всего (highlight и целёк — отдельные Win32).
        _hwnd = WindowNative.GetWindowHandle(this);
        var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(_hwnd);
        var appWindow = AppWindow.GetFromWindowId(windowId);
        appWindow.Resize(new Windows.Graphics.SizeInt32(360, 540));
        if (appWindow.Presenter is OverlappedPresenter presenter)
            presenter.IsAlwaysOnTop = true;

        // Polling-цикл захвата: 16 мс — без SetCapture, меню живут своей жизнью.
        _timer = DispatcherQueue.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(16);
        _timer.Tick += OnCaptureTick;

        InfoText.Text = targetPid is int pid
            ? $"Цель --analyze: PID {pid} (захват не ограничивается целью)"
            : "Нет цели — перетащите целёк на окно.";
        HintText.Text = HintPad;

        Closed += (_, _) =>
        {
            _timer.Stop();
            WindowProbe.HideSight();
            WindowProbe.HideHighlight();
        };
        Activated += (_, _) => CaptureButton.Focus(FocusState.Programmatic);
    }

    private void DragPad_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!e.GetCurrentPoint(DragPad).Properties.IsLeftButtonPressed)
            return;
        e.Handled = true;
        // Enter, подтвердивший захват, может дойти до кнопки/пада сразу после —глушим короткое окно.
        if (Environment.TickCount64 < _ignoreClicksUntil || _hoverMode)
            return;

        _dragging = true;
        _currentHwnd = IntPtr.Zero;
        ResetDwell();
        HintText.Text = HintDrag;
        _timer.Start();
    }

    private void Capture_Click(object sender, RoutedEventArgs e)
    {
        // Подтверждение Enter приходит и как Click на сфокусированной кнопке —
        // не пере-включаем режим сразу после срабатывания захвата.
        if (Environment.TickCount64 < _ignoreClicksUntil)
            return;

        if (_hoverMode)
        {
            CancelCapture("Отменено");
            return;
        }

        if (_dragging)
            return;

        _hoverMode = true;
        _currentHwnd = IntPtr.Zero;
        ResetDwell();
        HintText.Text = HintHover;
        CaptureButton.Content = CaptureHover;
        CaptureButton.Focus(FocusState.Programmatic);
        _timer.Start();
    }

    private void OnCaptureTick(object? sender, object e)
    {
        if (WindowProbe.IsKeyDown(WindowProbe.VkEscape))
        {
            CancelCapture("Отменено");
            return;
        }

        if (!WindowProbe.GetCursorPos(out var point))
            return;

        var hwnd = WindowProbe.WindowFromPointDeep(point);
        var valid = IsValidTarget(hwnd);

        if (_dragging)
        {
            // Призрачный целёк — всегда под курсором; кнопка отпущена → бросок.
            WindowProbe.MoveSight(point.X, point.Y);
            if (!WindowProbe.IsKeyDown(WindowProbe.VkLButton))
            {
                CompleteCapture(hwnd, valid);
                return;
            }
        }

        if (!valid)
        {
            if (_currentHwnd != IntPtr.Zero)
            {
                _currentHwnd = IntPtr.Zero;
                WindowProbe.HideHighlight();
            }
            ResetDwell();
            return;
        }

        if (hwnd != _currentHwnd)
        {
            _currentHwnd = hwnd;
            // Живая карточка цели — что именно сейчас под курсором.
            InfoText.Text = WindowProbe.Describe(hwnd);
            WindowProbe.ShowHighlight(hwnd);
            _dwellHwnd = hwnd;
            _dwellStart = Environment.TickCount64;
            HintText.Text = _hoverMode
                ? "Наведите и задержите · Enter · щелчок"
                : "Отпустите над целью";
        }

        if (!_hoverMode)
            return;

        // Подтверждения hover-режима: долгое наведение, Enter или щелчок.
        if (_dwellHwnd == hwnd && Environment.TickCount64 - _dwellStart >= DwellMs)
        {
            CompleteCapture(hwnd, valid: true);
            return;
        }

        if (WindowProbe.IsKeyDown(WindowProbe.VkReturn) ||
            WindowProbe.IsKeyDown(WindowProbe.VkLButton))
        {
            CompleteCapture(hwnd, valid: true);
        }
    }

    private bool IsValidTarget(IntPtr hwnd) =>
        hwnd != IntPtr.Zero && hwnd != _hwnd && !WindowProbe.IsCancelTarget(hwnd);

    private void CompleteCapture(IntPtr hwnd, bool valid)
    {
        _timer.Stop();
        _dragging = false;
        _hoverMode = false;
        ResetDwell();
        // Клик/Enter, подтвердивший захват, может дойти до кнопки уже после остановки
        // таймера — глушим повторное включение режима.
        _ignoreClicksUntil = Environment.TickCount64 + 600;
        WindowProbe.HideSight();

        if (!valid)
        {
            _currentHwnd = IntPtr.Zero;
            WindowProbe.HideHighlight();
            HintText.Text = HintPad;
            CaptureButton.Content = CaptureDefault;
            StatusText.Text = "Отпущено без цели";
            return;
        }

        _currentHwnd = hwnd;
        InfoText.Text = WindowProbe.Describe(hwnd);
        WindowProbe.ShowHighlight(hwnd);

        // Анализ срабатывает на броске/подтверждении: черновик сразу в «Патчи».
        var draft = WindowProbe.BuildRuleDraft(hwnd);
        Drafts.Add(draft);
        RuleDraftRequested?.Invoke(draft);

        HintText.Text = HintPad;
        CaptureButton.Content = CaptureDefault;
        StatusText.Text = "Черновик отправлен в редактор (страница «Патчи»)";
    }

    private void CancelCapture(string status)
    {
        _timer.Stop();
        _dragging = false;
        _hoverMode = false;
        ResetDwell();
        WindowProbe.HideSight();
        WindowProbe.HideHighlight();
        HintText.Text = HintPad;
        CaptureButton.Content = CaptureDefault;
        StatusText.Text = status;
    }

    private void ResetDwell()
    {
        _dwellHwnd = IntPtr.Zero;
        _dwellStart = 0;
    }

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        CancelCapture("Очищено");
        InfoText.Text = "Нет цели — перетащите целёк на окно.";
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
