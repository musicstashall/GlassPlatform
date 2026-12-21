namespace GlassPatchStudio.Probe;

using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using WinRT.Interop;

/// <summary>
/// Probe-HUD: перенос целика и анализ на броске. Захват и завершение ведёт
/// MenuSafeDragHook (WH_MOUSE_LL, обоснование там): down на паде поглощается
/// всегда — меню (любое) не видит ни down, ни up, остаётся открытым и с фокусом;
/// PointerPressed пада — резерв, когда хук не установлен. Физическое отпуск —
/// авторитетное завершение (событие из хука, работа откладывается от колбэка
/// через TryEnqueue — вне LL-колбэка, чтобы не превысить LowLevelHooksTimeout).
/// Поллинг 16 мс — резерв: при живом хуке завершение идёт только от его up
/// (keyState при поглощённом down может врать — поллинг его не использует).
/// Свои окна (pid) — не цели. Отмена: Esc, бросок на рабочем столе
/// (Progman/WorkerW) или на своём окне. Диагностика — ProbeLog → LogViewer.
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
    private long _lastHeartbeatAt;
    private int _dragTicks;

    /// <summary>Резервный поллинг не должен завершать перенос сразу после старта.</summary>
    private const long DragGraceMs = 150;

    /// <summary>Хук мёртв посреди переноса: нет событий дольше этого срока → принудительный резерв.</summary>
    private const long StaleDragMs = 10_000;

    /// <summary>Период heartbeat-строки диагностики во время переноса.</summary>
    private const long HeartbeatMs = 500;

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

        // Хук: поглощение down на паде + up во время переноса + событие
        // физического отпускания (см. MenuSafeDragHook).
        _grabHook = new MenuSafeDragHook(_hwnd, GetDragPadScreenRect,
            () => StartDrag("хук"), OnPhysicalRelease);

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

        ProbeLog.Drag($"HUD создан hwnd=0x{_hwnd.ToInt64():X} хук={_grabHook.IsInstalled}");

        Closed += (_, _) =>
        {
            ProbeLog.Drag("HUD закрыт");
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
        // Резервный путь: срабатывает только если хук не установлен (или не смог
        // вычислить прямоугольник пада) — при живом хуке down сюда не доходит.
        StartDrag("пад");
    }

    /// <summary>
    /// Экранный прямоугольник пада-целика — зона поглощения down в LL-хуке.
    /// XAML-координаты в DIP → физ. px через RasterizationScale (PerMonitorV2),
    /// клиентские → экранные через ClientToScreen. null → хук пропускает down
    /// (пад-резерв через PointerPressed).
    /// </summary>
    private WindowProbe.RECT? GetDragPadScreenRect()
    {
        try
        {
            var transform = DragPad.TransformToVisual(null);
            var tl = transform.TransformPoint(new Windows.Foundation.Point(0, 0));
            var br = transform.TransformPoint(new Windows.Foundation.Point(DragPad.ActualWidth, DragPad.ActualHeight));
            var scale = DragPad.XamlRoot?.RasterizationScale ?? 1.0;
            var origin = new WindowProbe.POINT { X = (int)(tl.X * scale), Y = (int)(tl.Y * scale) };
            if (!WindowProbe.ClientToScreen(_hwnd, ref origin))
                return null;
            var w = (int)((br.X - tl.X) * scale);
            var h = (int)((br.Y - tl.Y) * scale);
            return new WindowProbe.RECT
            {
                Left = origin.X,
                Top = origin.Y,
                Right = origin.X + w,
                Bottom = origin.Y + h,
            };
        }
        catch (Exception ex)
        {
            ProbeLog.Warn("Drag", "GetDragPadScreenRect: " + ex.Message);
            return null;
        }
    }

    /// <summary>Старт переноса — из хука (основной путь) или из пада (резерв).</summary>
    private void StartDrag(string source)
    {
        if (_dragging)
            return;
        _dragging = true;
        _dragStartedAt = Environment.TickCount64;
        _lastHeartbeatAt = _dragStartedAt;
        _dragTicks = 0;
        _currentHwnd = IntPtr.Zero;
        HintText.Text = HintDrag;
        WindowProbe.SetDragCursor(true); // системный крестик на время переноса
        _timer.Start();
        ProbeLog.Drag($"СТАРТ ({source}) keyL={WindowProbe.IsKeyDown(WindowProbe.VkLButton)} " +
                      $"hookDrag={_grabHook.IsHookDragActive} хук={_grabHook.IsInstalled}");
    }

    /// <summary>
    /// Физическое отпуск кнопки (событие из WH_MOUSE_LL-хука). Само завершение
    /// откладывается в диспетчер: Describe/навигация внутри LL-колбэка могли бы
    /// превысить LowLevelHooksTimeout (система молча снимает хук).
    /// </summary>
    private void OnPhysicalRelease()
    {
        if (!_dragging)
            return; // не наш бросок — без логов и очередей
        ProbeLog.Drag("отпуск из хука → завершение в диспетчере");
        if (!DispatcherQueue.TryEnqueue(CompleteFromRelease))
            ProbeLog.Warn("Drag", "TryEnqueue не принял — завершит поллинг");
    }

    private void CompleteFromRelease()
    {
        if (!_dragging)
            return;
        if (!WindowProbe.GetCursorPos(out var point))
        {
            ProbeLog.Warn("Drag", "GetCursorPos сорвался при отпускании");
            return;
        }

        var hwnd = WindowProbe.WindowFromPointDeep(point);
        var valid = IsValidTarget(hwnd);
        ProbeLog.Drag($"ОТПУСК (хук) pt=({point.X},{point.Y}) {WindowProbe.Short(hwnd)} " +
                      $"valid={valid} через {Environment.TickCount64 - _dragStartedAt} мс");
        CompleteCapture(hwnd, valid, "хук");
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
            _dragTicks++;

            // Призрачный целик — всегда под курсором; крестик повторно ставим
            // каждый тик: WM_SETCURSOR от окна под курсором его сбрасывает.
            WindowProbe.MoveSight(point.X, point.Y);
            WindowProbe.SetDragCursor(true);

            var keyL = WindowProbe.IsKeyDown(WindowProbe.VkLButton);
            var hookDrag = _grabHook.IsHookDragActive;
            var elapsed = Environment.TickCount64 - _dragStartedAt;

            if (!hookDrag)
            {
                // Хук down не держит: старт был из пада (keyState достоверен —
                // down дошёл) либо up уже доношен. Резерв с грейсом.
                if (elapsed >= DragGraceMs && !keyL)
                {
                    ProbeLog.Drag($"ОТПУСК (поллинг) keyL={keyL} {WindowProbe.Short(hwnd)} " +
                                  $"через {elapsed} мс");
                    CompleteCapture(hwnd, valid, "поллинг");
                    return;
                }
            }
            else if (elapsed >= StaleDragMs && !_grabHook.IsFresh && !keyL)
            {
                // Хук держал down, но событий нет дольше StaleDragMs — мёртв
                // (снят по LowLevelHooksTimeout). Требуем и !keyL, чтобы не
                // оборвать живой перенос по ложному keyState.
                ProbeLog.Warn("Drag", $"хук мёртв посреди переноса ({elapsed} мс) — завершение по keyState");
                CompleteCapture(hwnd, valid, "поллинг(хук мёртв)");
                return;
            }

            // Диагностика LogViewer: первые 10 тиков, смена цели, heartbeat 500 мс —
            // по строкам видно, кто и когда оборвал перенос.
            var changed = hwnd != _currentHwnd;
            if (_dragTicks <= 10 || changed || Environment.TickCount64 - _lastHeartbeatAt >= HeartbeatMs)
            {
                _lastHeartbeatAt = Environment.TickCount64;
                ProbeLog.Drag($"тик#{_dragTicks} keyL={keyL} hookDrag={hookDrag} fresh={_grabHook.IsFresh} " +
                              $"pt=({point.X},{point.Y}) {WindowProbe.Short(hwnd)} valid={valid} {elapsed} мс");
                if (changed && hwnd != IntPtr.Zero && !valid)
                {
                    var reason = WindowProbe.GetPid(hwnd) == (uint)Environment.ProcessId
                        ? "свое окно (pid)"
                        : WindowProbe.IsCancelTarget(hwnd) ? "рабочий стол" : "неизвестно";
                    ProbeLog.Drag($"цель отклонена: {WindowProbe.Short(hwnd)} — {reason}");
                }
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

    private void CompleteCapture(IntPtr hwnd, bool valid, string source)
    {
        // Защита от двойного завершения (событие отпускания + поллинг).
        if (!_dragging)
            return;
        var elapsed = Environment.TickCount64 - _dragStartedAt;
        _timer.Stop();
        _dragging = false;
        WindowProbe.SetDragCursor(false);
        WindowProbe.HideSight();

        if (!valid)
        {
            ProbeLog.Drag($"ЗАВЕРШЕНИЕ ({source}) без цели: {WindowProbe.Short(hwnd)} через {elapsed} мс");
            _currentHwnd = IntPtr.Zero;
            WindowProbe.HideHighlight();
            HintText.Text = HintPad;
            StatusText.Text = "Отпущено без цели";
            return;
        }

        ProbeLog.Drag($"ЗАВЕРШЕНИЕ ({source}) цель {WindowProbe.Short(hwnd)} через {elapsed} мс → черновик");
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
        // Логируем только реальную отмену переноса (Clear вне переноса — без строки).
        if (_dragging)
            ProbeLog.Drag($"ОТМЕНА: {status} через {Environment.TickCount64 - _dragStartedAt} мс");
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
