namespace GlassPatchStudio.Probe;

using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using WinRT.Interop;

/// <summary>
/// Probe-HUD: перенос целика и анализ на броске. Обычный режим — штатный
/// PointerPressed пада; при ОТКРЫТОМ меню клик по HUD поглощает
/// MenuSafeDragHook (WH_MOUSE_LL, см. обоснование там) — меню остаётся
/// открытым и с фокусом. Физический отпуск кнопки хук доносит отдельным
/// событием (авторитетное завершение броска); GetAsyncKeyState-поллинг —
/// резерв с грейсом DragGraceMs. Свои окна (pid) — не цели. Отмена: Esc,
/// бросок на рабочем столе (Progman/WorkerW) или на своём окне.
/// </summary>
public sealed partial class ProbeHudWindow : Window
{
    /// <summary>Правило-черновик (JSON) готово к вставке в редактор.</summary>
    public static event Action<string>? RuleDraftRequested;

    /// <summary>Накопленные черновики сеанса (для автосохранения при смерти цели).</summary>
    public List<string> Drafts { get; } = new();

    private readonly DispatcherQueueTimer _timer;
    private readonly DispatcherQueueTimer _hookWatchdog;
    private readonly MenuSafeDragHook _grabHook;

    private IntPtr _hwnd;
    private bool _dragging;
    private IntPtr _currentHwnd;
    private long _dragStartedAt;

    /// <summary>Резервный поллинг не должен завершать перенос сразу после старта.</summary>
    private const long DragGraceMs = 150;

    private const string HintPad = "Нажмите и перетащите на объект";
    private const string HintDrag = "Отпустите над целью";

    public ProbeHudWindow(int? targetPid)
    {
        InitializeComponent();

        // Topmost-хаб: маленькое окно поверх всего (highlight и целик — отдельные Win32).
        _hwnd = WindowNative.GetWindowHandle(this);
        var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(_hwnd);
        var appWindow = AppWindow.GetFromWindowId(windowId);
        appWindow.Resize(new Windows.Graphics.SizeInt32(360, 540));
        if (appWindow.Presenter is OverlappedPresenter presenter)
            presenter.IsAlwaysOnTop = true;

        // Polling-цикл переноса: 16 мс, без захвата мыши — меню живут своей жизнью.
        _timer = DispatcherQueue.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(16);
        _timer.Tick += OnCaptureTick;

        // Хук: поглощение клика при открытом меню + событие физического
        // отпускания для завершения броска (см. MenuSafeDragHook).
        _grabHook = new MenuSafeDragHook(_hwnd, StartDrag, OnPhysicalRelease);

        // Снятие LL-хука по LowLevelHooksTimeout недетектируемо — watchdog
        // переустанавливает его каждые 5 с (см. MenuSafeDragHook.Reinstall).
        _hookWatchdog = DispatcherQueue.CreateTimer();
        _hookWatchdog.Interval = TimeSpan.FromSeconds(5);
        _hookWatchdog.Tick += (_, _) => _grabHook.Reinstall();
        _hookWatchdog.Start();

        InfoText.Text = targetPid is int pid
            ? $"Цель --analyze: PID {pid} (захват не ограничивается целью)"
            : "Нет цели — перетащите целик на окно.";
        HintText.Text = HintPad;

        Closed += (_, _) =>
        {
            _timer.Stop();
            _hookWatchdog.Stop();
            _grabHook.Dispose();
            WindowProbe.SetDragCursor(false);
            WindowProbe.HideSight();
            WindowProbe.HideHighlight();
        };
    }

    private void DragPad_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!e.GetCurrentPoint(DragPad).Properties.IsLeftButtonPressed)
            return;
        e.Handled = true;
        // Обычный режим: down доходит до пада штатно (меню не открыто).
        StartDrag();
    }

    /// <summary>Старт переноса — из пада (обычный режим) или из хука (при открытом меню).</summary>
    private void StartDrag()
    {
        if (_dragging)
            return;
        _dragging = true;
        _dragStartedAt = Environment.TickCount64;
        _currentHwnd = IntPtr.Zero;
        HintText.Text = HintDrag;
        WindowProbe.SetDragCursor(true); // курсор-крестик на время переноса
        _timer.Start();
    }

    /// <summary>
    /// Физический отпуск кнопки (событие из WH_MOUSE_LL-хука) — авторитетное
    /// завершение броска: не зависит от GetAsyncKeyState-поллинга.
    /// </summary>
    private void OnPhysicalRelease()
    {
        if (!_dragging)
            return;
        if (!WindowProbe.GetCursorPos(out var point))
            return;

        var hwnd = WindowProbe.WindowFromPointDeep(point);
        CompleteCapture(hwnd, IsValidTarget(hwnd));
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
            // Призрачный целик — всегда под курсором; крестик повторно ставим
            // каждый тик: WM_SETCURSOR от окна под курсором его сбрасывает.
            WindowProbe.MoveSight(point.X, point.Y);
            WindowProbe.SetDragCursor(true);

            // Резерв: если событие отпускания потеряно (хук снят по таймауту),
            // поллинг завершает бросок после грейса.
            if (!WindowProbe.IsKeyDown(WindowProbe.VkLButton) &&
                Environment.TickCount64 - _dragStartedAt >= DragGraceMs)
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

            return;
        }

        if (hwnd != _currentHwnd)
        {
            _currentHwnd = hwnd;
            // Живая карточка цели — что именно сейчас под целиком.
            InfoText.Text = WindowProbe.Describe(hwnd);
            WindowProbe.ShowHighlight(hwnd);
            if (_dragging)
                HintText.Text = HintDrag;
        }
    }

    private bool IsValidTarget(IntPtr hwnd) =>
        hwnd != IntPtr.Zero &&
        hwnd != _hwnd &&
        // Свои окна (Probe, MainWindow, призрачный целик, подсветка) — не цели.
        WindowProbe.GetPid(hwnd) != (uint)Environment.ProcessId &&
        !WindowProbe.IsCancelTarget(hwnd);

    private void CompleteCapture(IntPtr hwnd, bool valid)
    {
        // Защита от двойного завершения (событие отпускания + поллинг).
        if (!_dragging)
            return;
        _timer.Stop();
        _dragging = false;
        WindowProbe.SetDragCursor(false);
        WindowProbe.HideSight();

        if (!valid)
        {
            _currentHwnd = IntPtr.Zero;
            WindowProbe.HideHighlight();
            HintText.Text = HintPad;
            StatusText.Text = "Отпущено без цели";
            return;
        }

        _currentHwnd = hwnd;
        InfoText.Text = WindowProbe.Describe(hwnd);
        WindowProbe.ShowHighlight(hwnd);

        // Анализ срабатывает на броске: черновик сразу в «Патчи».
        // MainWindow не зовёт Activate() — меню сохраняет фокус.
        var draft = WindowProbe.BuildRuleDraft(hwnd);
        Drafts.Add(draft);
        RuleDraftRequested?.Invoke(draft);

        HintText.Text = HintPad;
        StatusText.Text = "Черновик отправлен в редактор (страница «Патчи»)";
    }

    private void CancelCapture(string status)
    {
        _timer.Stop();
        _dragging = false;
        WindowProbe.SetDragCursor(false);
        WindowProbe.HideSight();
        WindowProbe.HideHighlight();
        HintText.Text = HintPad;
        StatusText.Text = status;
    }

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        CancelCapture("Очищено");
        InfoText.Text = "Нет цели — перетащите целик на окно.";
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
