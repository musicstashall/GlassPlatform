using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;

namespace GlassUIStudio.Services;

/// <summary>
/// Non-activating probe overlay. A dedicated native-message thread owns three layered
/// windows (highlight frame, HUD grip, reticle), the global hotkey and low-level
/// mouse/keyboard hooks. The target application keeps foreground while a menu is open.
/// </summary>
public sealed class ProbeService : IDisposable
{
    public enum ProbeState { Idle, Aim, Interact, Locked }

    private enum FrameKind { Hover = 0, Locked = 1, Selected = 2 }

    private const uint WM_PROBE_TOGGLE = 0x8000 + 1;
    private const uint WM_PROBE_SET_HIGHLIGHT = 0x8000 + 2;
    private const uint WM_PROBE_CANCEL = 0x8000 + 3;
    private const uint WM_PROBE_QUIT = 0x8000 + 4;
    private const uint WM_PROBE_LOCK_AT = 0x8000 + 10;
    private const uint WM_PROBE_SET_RECT = 0x8000 + 11; // rect из _pendingRect (этап 3)
    private const uint WM_PROBE_POLL = 0x8000 + 12; // полл по WM_MOUSEMOVE из хука
    private const uint WM_PROBE_SET_MOUSE_BLOCKED = 0x8000 + 13; // блокировка движения на время трассы (любой режим)
    private const uint WM_PROBE_SET_HOTKEY = 0x8000 + 14; // смена горячей клавиши зонда из настроек
    private const uint WM_PROBE_SET_HUD = 0x8000 + 15; // видимость HUD-кнопки из ленты

    private const int HotkeyId = 1;
    // Назначенная горячая клавиша зонда (реестр студии); модификаторы
    // хранятся без MOD_NOREPEAT — он добавляется при регистрации.
    private uint _hotkeyModifiers;
    private uint _hotkeyVk;
    private static readonly UIntPtr PollTimerId = new(1);
    private const string WindowClassName = "GlassUIStudio.ProbeOverlay";
    private const int HudSize = 54;

    private static ProbeService? s_instance;
    private static NativeMethods.WndProc? s_wndProc;

    private readonly DispatcherQueue _dispatcher;
    private readonly NativeMethods.WndProc _wndProcDelegate;
    private readonly NativeMethods.HookProc _mouseProc;
    private readonly NativeMethods.HookProc _keyboardProc;

    private Thread? _thread;
    private ManualResetEventSlim? _ready;
    private IntPtr _hidden;
    private IntPtr _frame;
    private IntPtr _hud;
    private enum CursorMode { None, Reticle, Forbidden }

    private IntPtr _probeCursor;
    private IntPtr _handCursor;
    private bool _cursorReplaced;
    private CursorMode _cursorMode = CursorMode.None;
    private IntPtr _mismatchHwnd;
    // Отклонение чужого процесса в режиме проекта (этап 5): окно под
    // курсором, уже показанное через TargetRejectedChanged, и кэш
    // результата фильтра для него (валидируется IsWindow от повтора HWND).
    private IntPtr _rejectedHwnd;
    private IntPtr _filterHwnd;
    private bool _filterAllowed = true;
    private IntPtr _mouseHook;
    private IntPtr _keyboardHook;
    // Watchdog саможивучести хуков: Windows начиная с 7 silently снимает
    // LL-хук, чей колбэк не уложился в LowLevelHooksTimeout, оставляя
    // протухший ненулевой хендл. Оверлейный таймер от хука не зависит,
    // поэтому движение курсора без событий хука доказывает его смерть.
    private long _lastHookEventTick;
    private NativeMethods.POINT _lastPollCursor = new() { X = int.MinValue, Y = int.MinValue };
    private long _hookGraceUntil;
    private int _hookReinstalls;
    private const int HookWatchdogGraceMs = 2000;
    private const int HookWatchdogSilenceMs = 1000;
    private const int HookWatchdogMaxReinstalls = 3;
    private bool _classRegistered;
    private bool _hotkeyRegistered;
    private ProbeState _state = ProbeState.Idle;
    private WindowElement? _hover;
    private WindowElement? _locked;
    private IntPtr _lastHoverHwnd;
    // Dwell-активация исследуемого окна: корневое окно текущего
    // элемента, момент непрерывного нахождения над ним и флаг,
    // что активация уже выполнена для этого эпизода.
    private IntPtr _dwellRootHwnd;
    private long _dwellSinceTick64;
    private bool _dwellActivated;
    private IntPtr _staticHwnd;
    // Подсветка выбранного элемента живёт, пока исследуемое окно в фокусе:
    // при первой потере фокуса гаснет до выбора узла в дереве.
    private bool _staticFocusLost;
    private bool _staticHadForeground;
    private NativeMethods.RECT _pendingRect;
    private NativeMethods.RECT _staticRect;
    private bool _hasStaticRect;
    private long _staticRectUntil;
    private IntPtr _frameTarget;
    private NativeMethods.RECT _frameRect;
    private FrameKind _frameKind = FrameKind.Hover;
    private bool _frameShown;
    private bool _suppressLeftUp;
    private volatile bool _mouseMoveBlocked;
    private bool _blockHookInstalled;
    private bool _dragging;
    private bool _hudPressed; // нажата кнопка HUD и удерживается: отпускание = захват под курсором
    // Видимость HUD-кнопки. Переключается тумблером в ленте, не сохраняется:
    // старт всегда со скрытым HUD (решение по этапу 7). Поле читается с
    // overlay-потока, пишется из UI — volatile достаточно для флага.
    private volatile bool _hudEnabled;
    private bool _disposed;

    public event Action<ProbeState>? StateChanged;
    public event Action<WindowElement?>? HoverChanged;
    public event Action<WindowElement>? Locked;
    public event Action? Cancelled;
    public event Action<string>? Faulted;
    public event Action<WindowElement?>? ArchMismatchChanged;
    // Этап 5: в режиме проекта фильтр отклоняет чужие процессы при наведении
    // (жёлтый InfoBar в UI) и запрещает захват (HitTestTarget).
    // В свободном режиме null — разрешено всё, поведение без изменений.
    public event Action<WindowElement?>? TargetRejectedChanged;
    public Func<string, bool>? ExeFilter { get; set; }
    // Горячая клавиша перерегистрирована (или не удалось): UI обновляет тексты.
    public event Action? HotkeyChanged;

    public bool HotkeyRegistered => _hotkeyRegistered;
    public ProbeState State => _state;

    // Тумблер HUD в ленте — глобальное владение: пока он включён, студия держит
    // горячую клавишу и вправе ставить хуки мыши и клавиатуры; пока выключен, не
    // регистрируется клавиша и не ставится ни один хук (см. HandleSetHud).
    public bool HudEnabled
    {
        get => _hudEnabled;
        set
        {
            if (_hudEnabled == value)
                return;
            _hudEnabled = value;
            if (_hidden != IntPtr.Zero)
                NativeMethods.PostMessageW(_hidden, WM_PROBE_SET_HUD,
                    value ? new IntPtr(1) : IntPtr.Zero, IntPtr.Zero);
            else
                StudioLog.Info($"hud enabled={value} (overlay not started)");
        }
    }

    public ProbeService(DispatcherQueue dispatcher, uint hotkeyModifiers, uint hotkeyVk)
    {
        _dispatcher = dispatcher;
        _hotkeyModifiers = hotkeyModifiers;
        _hotkeyVk = hotkeyVk;
        _wndProcDelegate = StaticWndProc;
        _mouseProc = MouseHookCallback;
        _keyboardProc = KeyboardHookCallback;
    }

    public void Start()
    {
        if (_thread is not null)
            return;
        _ready = new ManualResetEventSlim(false);
        _thread = new Thread(ThreadMain) { IsBackground = true, Name = "GlassUIStudio.ProbeOverlay" };
        _thread.Start();
        _ready.Wait(4000);
    }

    public void ToggleProbe()
    {
        if (_hidden != IntPtr.Zero)
            NativeMethods.PostMessageW(_hidden, WM_PROBE_TOGGLE, IntPtr.Zero, IntPtr.Zero);
    }

    // Смена горячей клавиши зонда из настроек студии: применяется на
    // потоке оверлея (там живут hidden-окно и регистрация).
    public void SetHotkey(uint modifiers, uint vk)
    {
        _hotkeyModifiers = modifiers;
        _hotkeyVk = vk;
        if (_hidden != IntPtr.Zero)
            NativeMethods.PostMessageW(_hidden, WM_PROBE_SET_HOTKEY, (IntPtr)modifiers, (IntPtr)vk);
        else
            PostToUi(() => HotkeyChanged?.Invoke());
    }

    private void HandleSetHotkey(uint modifiers, uint vk)
    {
        _hotkeyModifiers = modifiers;
        _hotkeyVk = vk;
        ApplyHotkeyRegistration();
    }

    // Горячая клавиша живёт ровно пока включён HUD: тумблер HUD — это и есть
    // глобальное владение, он один разрешает захват и регистрацию клавиши.
    private void ApplyHotkeyRegistration()
    {
        var shouldRegister = _hudEnabled && _hotkeyVk != 0;
        if (shouldRegister == _hotkeyRegistered)
            return;
        if (_hotkeyRegistered)
        {
            NativeMethods.UnregisterHotKey(_hidden, HotkeyId);
            _hotkeyRegistered = false;
        }
        _hotkeyRegistered = shouldRegister && NativeMethods.RegisterHotKey(
            _hidden, HotkeyId, _hotkeyModifiers | NativeMethods.MOD_NOREPEAT, _hotkeyVk);
        StudioLog.Info(
            $"probe hotkey registered={_hotkeyRegistered} (hud={_hudEnabled}) " +
            $"mod=0x{_hotkeyModifiers:X} vk=0x{_hotkeyVk:X}");
        PostToUi(() => HotkeyChanged?.Invoke());
    }

    public void CancelProbe()
    {
        if (_hidden != IntPtr.Zero)
            NativeMethods.PostMessageW(_hidden, WM_PROBE_CANCEL, IntPtr.Zero, IntPtr.Zero);
    }

    // Хуки мыши и клавиатуры навешаны, пока идёт сессия захвата: тумблер HUD их
    // не снимает.
    public bool HooksInstalled => _mouseHook != IntPtr.Zero || _keyboardHook != IntPtr.Zero;

    // Передача владения HUD другому экземпляру студии: прежний держатель обязан
    // снять свои хуки, иначе обе студии будут двигать курсор и ловить ESC.
    // Отменяем сессию и прячем HUD на overlay-потоке синхронно и подтверждаем,
    // что хуков больше нет. true — держатель отпустил захват.
    public bool ReleaseForHandover()
    {
        var hidden = _hidden;
        if (hidden == IntPtr.Zero)
        {
            _hudEnabled = false;
            return true;
        }
        SendOverlay(hidden, WM_PROBE_CANCEL);
        SendOverlay(hidden, WM_PROBE_SET_HUD);
        _hudEnabled = false;
        var released = !HooksInstalled;
        StudioLog.Info($"hud handover: release requested, hooks released={released} state={_state}");
        return released;
    }

    // Сообщение overlay-потоку — синхронно: вызов возвращается, только когда
    // поток отработал его до конца, поэтому проверка хуков ниже честная.
    private static void SendOverlay(IntPtr hidden, uint msg, IntPtr wParam = default)
    {
        NativeMethods.SendMessageW(hidden, msg, wParam, IntPtr.Zero);
    }

    public void SetHighlight(IntPtr hwnd)
    {
        if (_hidden != IntPtr.Zero)
            NativeMethods.PostMessageW(_hidden, WM_PROBE_SET_HIGHLIGHT, hwnd, IntPtr.Zero);
    }

    // Подсветка произвольного экранного rect (этап 3: rect из записи трассы).
    public void SetRectHighlight(NativeMethods.RECT rect)
    {
        if (rect.Right <= rect.Left || rect.Bottom <= rect.Top || _hidden == IntPtr.Zero)
            return;
        _pendingRect = rect;
        NativeMethods.PostMessageW(_hidden, WM_PROBE_SET_RECT, IntPtr.Zero, IntPtr.Zero);
    }

    // LockAt физически уводит курсор от цели только в авто-режиме
    // студии (авто-трассировка при захвате): синтетический restore не
    // снимает HOT, пока курсор стоит над элементом. В ручном режиме
    // курсор при захвате не трогаем.
    public bool MoveCursorAwayOnLock { get; set; }

    // Опция «Активировать окно перед трассировкой»: HUD-курсор,
    // удерживаемый над исследуемым (верхнеуровневым) окном дольше
    // ActivateWindowDwellMs, активирует это окно. Выставляется
    // студией из тумблера и параметра карточки зонда.
    public bool ActivateWindowOnDwell { get; set; }
    public int ActivateWindowDwellMs { get; set; } = 1000;

    // Блокировка физического движения мыши на время активации зонда и
    // сбора (любой режим): ставится в начале трассы, снимается после окна
    // сбора. Выполнение — на
    // overlay-потоке (владелец хука), вызов допустим с любого потока.
    public void SetMouseMoveBlocked(bool blocked)
    {
        if (_disposed || _hidden == IntPtr.Zero)
            return;
        NativeMethods.PostMessageW(_hidden, WM_PROBE_SET_MOUSE_BLOCKED,
            new IntPtr(blocked ? 1 : 0), IntPtr.Zero);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        if (_thread is null)
            return;
        if (_hidden != IntPtr.Zero)
            NativeMethods.PostMessageW(_hidden, WM_PROBE_QUIT, IntPtr.Zero, IntPtr.Zero);
        if (!_thread.Join(2500))
            NativeMethods.PostMessageW(_hidden, NativeMethods.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
        _ready?.Dispose();
        _ready = null;
        _thread = null;
    }

    // ── overlay thread ───────────────────────────────────────────────────────
    private void ThreadMain()
    {
        try
        {
            s_instance = this;
            s_wndProc = _wndProcDelegate;
            var instance = NativeMethods.GetModuleHandleW(null);
            var wc = new NativeMethods.WNDCLASSEXW
            {
                cbSize = (uint)Marshal.SizeOf<NativeMethods.WNDCLASSEXW>(),
                lpfnWndProc = _wndProcDelegate,
                hInstance = instance,
                lpszClassName = WindowClassName,
            };
            var atom = NativeMethods.RegisterClassExW(ref wc);
            _classRegistered = atom != 0 || Marshal.GetLastWin32Error() == 1410;

            var messageParent = new IntPtr(-3);
            _hidden = NativeMethods.CreateWindowExW(0, WindowClassName, "hidden", NativeMethods.WS_POPUP,
                0, 0, 0, 0, messageParent, IntPtr.Zero, instance, IntPtr.Zero);
            _frame = NativeMethods.CreateWindowExW(
                NativeMethods.WS_EX_LAYERED | NativeMethods.WS_EX_TRANSPARENT |
                NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE |
                NativeMethods.WS_EX_TOPMOST,
                WindowClassName, "ProbeFrame", NativeMethods.WS_POPUP,
                0, 0, 10, 10, IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);
            // WS_EX_NOACTIVATE (+ MA_NOACTIVATE в HandleWindowMessage) сохраняет
            // фокус и активное окно у цели, но НЕ сохраняет её popup-ы: меню и
            // выпадающие списки держат захват мыши потока цели и закрываются
            // самим нажатием кнопки над чужим окном (разрыв захвата,
            // WM_CAPTURECHANGED/WM_CANCELMODE), а не потерей активации. Клик по
            // HUD при открытом popup-е должен глотаться в WH_MOUSE_LL и
            // обрабатываться хуком по координатам — см. StudioUi.md,
            // «What WS_EX_NOACTIVATE on the HUD does and does not give».
            _hud = NativeMethods.CreateWindowExW(
                NativeMethods.WS_EX_LAYERED | NativeMethods.WS_EX_TOOLWINDOW |
                NativeMethods.WS_EX_NOACTIVATE | NativeMethods.WS_EX_TOPMOST,
                WindowClassName, "ProbeHud", NativeMethods.WS_POPUP,
                0, 0, HudSize, HudSize, IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);
            // Отдельная копия руки: переживает замену системных курсоров
            // (SetSystemCursor в SetProbeCursorMode), нужна для HUD.
            var handSource = NativeMethods.LoadCursorW(IntPtr.Zero, new IntPtr(32649)); // IDC_HAND
            if (handSource != IntPtr.Zero)
                _handCursor = NativeMethods.CopyImage(handSource, NativeMethods.IMAGE_CURSOR, 0, 0, 0);
            LoadProbeCursor();

            if (_hidden == IntPtr.Zero || _frame == IntPtr.Zero || _hud == IntPtr.Zero)
            {
                PostFault(StudioResources.Get("Probe_FaultCreate"));
            }
            else
            {
                // HUD стартует выключенным, значит и клавиша не регистрируется:
                // захват разрешает только тумблер HUD.
                ApplyHotkeyRegistration();
                // HUD стартует скрытым (решение по этапу 7): кнопка захвата
                // включается тумблером в ленте, состояние не сохраняется.
                ShowHudRendered(interact: false);
            }
            StudioLog.Info(
                $"overlay thread ready hidden=0x{_hidden.ToInt64():X} frame=0x{_frame.ToInt64():X} " +
                $"hud=0x{_hud.ToInt64():X} hotkey={_hotkeyRegistered} cursor=0x{_probeCursor.ToInt64():X}");
            _ready?.Set();

            while (NativeMethods.GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                NativeMethods.TranslateMessage(ref msg);
                NativeMethods.DispatchMessageW(ref msg);
            }
        }
        catch (Exception ex)
        {
            PostFault(StudioResources.Format("Probe_FaultThreadFormat", ex.Message));
            _ready?.Set();
        }
        finally
        {
            Cleanup();
            if (ReferenceEquals(s_instance, this))
                s_instance = null;
        }
    }

    private static IntPtr StaticWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (s_instance is null)
            return NativeMethods.DefWindowProcW(hwnd, msg, wParam, lParam);
        try
        {
            return s_instance.HandleWindowMessage(hwnd, msg, wParam, lParam);
        }
        catch (Exception ex)
        {
            // Сбой одного сообщения не должен ни ронять overlay-поток
            // (раньше исключение уходило в ThreadMain и поток завершался),
            // ни долетать до UnhandledException студии: пишем в crash log,
            // сообщаем через Faulted и просто пропускаем сообщение.
            App.LogCrash("ProbeService.WndProc", ex);
            s_instance.PostFault(StudioResources.Format("Probe_FaultThreadFormat", ex.Message));
            return IntPtr.Zero;
        }
    }

    private IntPtr HandleWindowMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (hwnd == _hud)
        {
            if (msg == NativeMethods.WM_MOUSEACTIVATE)
                return new IntPtr(NativeMethods.MA_NOACTIVATE);
            if (msg == NativeMethods.WM_SETCURSOR)
            {
                // Наведение на HUD — рука с захватом, а не прицел/ожидание.
                if (_handCursor != IntPtr.Zero)
                    NativeMethods.SetCursor(_handCursor);
                return new IntPtr(1); // TRUE
            }
            if (msg == NativeMethods.WM_MOUSEMOVE)
            {
                if (_handCursor != IntPtr.Zero)
                    NativeMethods.SetCursor(_handCursor);
                return NativeMethods.DefWindowProcW(hwnd, msg, wParam, lParam);
            }
            if (msg == NativeMethods.WM_LBUTTONDOWN)
            {
                // Нажатие на HUD: курсор остаётся «рукой», режим не включаем.
                // SetCapture направляет WM_LBUTTONUP сюда, куда бы курсор
                // ни ушёл — хуки в Idle не установлены, поэтому решение
                // принимаем в WndProc HUD, а не в MouseHookCallbackCore.
                if (_state == ProbeState.Idle || _state == ProbeState.Interact)
                {
                    _hudPressed = true;
                    NativeMethods.SetCapture(_hud);
                    StudioLog.Info($"hud pressed state={_state} captureSet={NativeMethods.GetCapture() == _hud}");
                }
                return IntPtr.Zero;
            }
            if (msg == NativeMethods.WM_LBUTTONUP && _hudPressed)
            {
                _hudPressed = false;
                NativeMethods.ReleaseCapture();
                if (!NativeMethods.GetCursorPos(out var pt))
                    return IntPtr.Zero;
                var overHud = NativeMethods.WindowFromPoint(pt) == _hud;
                StudioLog.Info($"hud released at ({pt.X},{pt.Y}) overHud={overHud} state={_state}");
                if (overHud)
                {
                    // Отпустили над HUD — включаем режим захвата (крестик).
                    if (_state == ProbeState.Idle)
                        Arm();
                    else if (_state == ProbeState.Interact)
                        ResumeAimFromInteract();
                }
                else if (HitTestTarget(pt) != IntPtr.Zero)
                {
                    // Перетаскивание с HUD — захват в точке отпускания.
                    LockAt(pt);
                }
                return IntPtr.Zero;
            }
            if (msg == NativeMethods.WM_CAPTURECHANGED && wParam != _hud)
            {
                // Захват потерян извне (Alt+Tab и т.п.) — сбрасываем флаг.
                _hudPressed = false;
            }
            return NativeMethods.DefWindowProcW(hwnd, msg, wParam, lParam);
        }

        if (hwnd == _frame)
        {
            if (msg == NativeMethods.WM_NCHITTEST)
                return new IntPtr(NativeMethods.HTTRANSPARENT);
            if (msg == NativeMethods.WM_MOUSEACTIVATE)
                return new IntPtr(NativeMethods.MA_NOACTIVATE);
            return NativeMethods.DefWindowProcW(hwnd, msg, wParam, lParam);
        }

        if (hwnd != _hidden)
            return NativeMethods.DefWindowProcW(hwnd, msg, wParam, lParam);

        switch (msg)
        {
            case NativeMethods.WM_HOTKEY:
                if (wParam.ToInt32() == HotkeyId)
                    AdvanceState();
                return IntPtr.Zero;
            case WM_PROBE_TOGGLE:
                AdvanceState();
                return IntPtr.Zero;
            case WM_PROBE_SET_RECT:
                HandleSetRect();
                return IntPtr.Zero;
            case WM_PROBE_SET_MOUSE_BLOCKED:
                HandleSetMouseBlocked(wParam != IntPtr.Zero);
                return IntPtr.Zero;
            case WM_PROBE_SET_HOTKEY:
                HandleSetHotkey((uint)wParam, (uint)lParam);
                return IntPtr.Zero;
            case WM_PROBE_SET_HUD:
                HandleSetHud(wParam != IntPtr.Zero);
                return IntPtr.Zero;
            case WM_PROBE_SET_HIGHLIGHT:
                HandleSetHighlight(wParam);
                return IntPtr.Zero;
            case WM_PROBE_CANCEL:
                CancelSession();
                return IntPtr.Zero;
            case WM_PROBE_QUIT:
                CancelSession();
                RestoreProbeCursor();
                NativeMethods.UnregisterHotKey(_hidden, HotkeyId);
                _hotkeyRegistered = false;
                NativeMethods.DestroyWindow(_hud);
                _hud = IntPtr.Zero;
                NativeMethods.DestroyWindow(_frame);
                _frame = IntPtr.Zero;
                NativeMethods.DestroyWindow(_hidden);
                _hidden = IntPtr.Zero;
                NativeMethods.PostQuitMessage(0);
                return IntPtr.Zero;
            case WM_PROBE_POLL:
                if (_state == ProbeState.Aim)
                    PollArmed();
                return IntPtr.Zero;
            case WM_PROBE_LOCK_AT:
                if (_state == ProbeState.Aim || _state == ProbeState.Idle)
                {
                    _dragging = false;
                    _hudPressed = false;
                    LockAt(new NativeMethods.POINT { X = wParam.ToInt32(), Y = lParam.ToInt32() });
                }
                return IntPtr.Zero;
            case NativeMethods.WM_TIMER:
                if (wParam.ToInt64() == (long)PollTimerId.ToUInt64())
                {
                    if (_state == ProbeState.Aim)
                        PollArmed();
                    else
                        TrackFrame();
                }
                return IntPtr.Zero;
            case NativeMethods.WM_CLOSE:
                CancelSession();
                if (_hidden != IntPtr.Zero)
                    NativeMethods.DestroyWindow(_hidden);
                _hidden = IntPtr.Zero;
                NativeMethods.PostQuitMessage(0);
                return IntPtr.Zero;
            default:
                return NativeMethods.DefWindowProcW(hwnd, msg, wParam, lParam);
        }
    }

    private void AdvanceState()
    {
        // Захват разрешён только при включённом HUD: тумблер — глобальный
        // владелец, без него не ставится ни один хук и клавиша не работает.
        if (!_hudEnabled)
        {
            StudioLog.Info("probe toggle ignored: HUD is off (no ownership, no hooks)");
            return;
        }
        switch (_state)
        {
            case ProbeState.Idle:
                Arm();
                break;
            case ProbeState.Aim:
                EnterInteract();
                break;
            case ProbeState.Interact:
                ResumeAimFromInteract();
                break;
            default:
                CancelSession();
                break;
        }
    }

    private void Arm()
    {
        if (_state != ProbeState.Idle)
            return;
        if (!_hudEnabled)
        {
            StudioLog.Info("arm ignored: HUD is off");
            return;
        }
        _state = ProbeState.Aim;
        _hover = null;
        _locked = null;
        _lastHoverHwnd = IntPtr.Zero;
        _mismatchHwnd = IntPtr.Zero;
        _rejectedHwnd = IntPtr.Zero;
        _filterHwnd = IntPtr.Zero;
        _suppressLeftUp = false;
        _dragging = false;
        _hudPressed = false;
        _staticHwnd = IntPtr.Zero;
        _hookReinstalls = 0;
        StudioLog.Info("state Idle -> Aim");
        _mouseMoveBlocked = false; // в Aim движение не блокируется никогда
        HideFrame();
        if (_hud != IntPtr.Zero)
            NativeMethods.ShowWindow(_hud, NativeMethods.SW_HIDE);
        ReinstallHooks();
        ApplyProbeCursor();
        _lastHookPollPoint = new NativeMethods.POINT { X = int.MinValue, Y = int.MinValue };
        var timerId = NativeMethods.SetTimer(_hidden, PollTimerId, 35, IntPtr.Zero);
        StudioLog.Info($"poll timer armed id=0x{timerId.ToUInt64():X}");
        PollArmed();
        PostToUi(() => StateChanged?.Invoke(ProbeState.Aim));
    }

    // Aim -> Interact: normal cursor and unmodified clicks go to the target so a
    // ComboBox/list/menu can be opened by the application's own input path.
    private void EnterInteract()
    {
        if (_state != ProbeState.Aim)
            return;
        _state = ProbeState.Interact;
        StudioLog.Info("state Aim -> Interact");
        _hover = null;
        _lastHoverHwnd = IntPtr.Zero;
        _suppressLeftUp = false;
        _dragging = false;
        _hudPressed = false;
        ClearMismatch();
        ClearTargetRejection();
        RestoreProbeCursor();
        UninstallMouseHook();
        if (_hidden != IntPtr.Zero)
            NativeMethods.KillTimer(_hidden, PollTimerId);
        HideFrame();
        ShowHudRendered(interact: true);
        PostToUi(() =>
        {
            HoverChanged?.Invoke(null);
            StateChanged?.Invoke(ProbeState.Interact);
        });
    }

    // Interact -> Aim: popup stays open because this transition happens by HUD
    // click (no activation) or global hotkey; foreground never leaves the target.
    private void ResumeAimFromInteract()
    {
        if (_state != ProbeState.Interact)
            return;
        _state = ProbeState.Aim;
        _hookReinstalls = 0;
        StudioLog.Info("state Interact -> Aim");
        _hover = null;
        _lastHoverHwnd = IntPtr.Zero;
        _suppressLeftUp = false;
        _dragging = false;
        _hudPressed = false;
        if (_hud != IntPtr.Zero)
            NativeMethods.ShowWindow(_hud, NativeMethods.SW_HIDE);
        ReinstallHooks();
        ApplyProbeCursor();
        _lastHookPollPoint = new NativeMethods.POINT { X = int.MinValue, Y = int.MinValue };
        var timerId = NativeMethods.SetTimer(_hidden, PollTimerId, 35, IntPtr.Zero);
        StudioLog.Info($"poll timer armed id=0x{timerId.ToUInt64():X}");
        PollArmed();
        PostToUi(() => StateChanged?.Invoke(ProbeState.Aim));
    }

    // Увести физический курсор за пределы элемента в ближайшую точку
    // наружу от текущей позиции курсора (не в фиксированный левый
    // верхний угол): кандидаты — точки у каждой грани rect с отступом
    // margin, выбирается ближайшая к текущему курсору, укладывающаяся
    // в виртуальный экран. Реальное событие ухода возвращает элемент
    // в дефолтное состояние надёжнее синтетики.
    private void MoveCursorAway(NativeMethods.RECT rect)
    {
        const int margin = 12;
        var left = NativeMethods.GetSystemMetrics(76); // SM_XVIRTUALSCREEN
        var top = NativeMethods.GetSystemMetrics(77); // SM_YVIRTUALSCREEN
        var width = NativeMethods.GetSystemMetrics(78); // SM_CXVIRTUALSCREEN
        var height = NativeMethods.GetSystemMetrics(79); // SM_CYVIRTUALSCREEN
        var maxX = left + Math.Max(0, width - 1);
        var maxY = top + Math.Max(0, height - 1);
        NativeMethods.GetCursorPos(out var cursor);
        var clampedY = Math.Clamp(cursor.Y, rect.Top, Math.Max(rect.Top, rect.Bottom - 1));
        var clampedX = Math.Clamp(cursor.X, rect.Left, Math.Max(rect.Left, rect.Right - 1));
        var candidates = new[]
        {
            (X: rect.Left - margin, Y: clampedY),
            (X: rect.Right + margin, Y: clampedY),
            (X: clampedX, Y: rect.Top - margin),
            (X: clampedX, Y: rect.Bottom + margin),
        };
        var x = clampedX;
        var y = clampedY;
        var bestDistance = long.MaxValue;
        var nearestX = candidates[0].X;
        var nearestY = candidates[0].Y;
        var nearestDistance = long.MaxValue;
        foreach (var candidate in candidates)
        {
            var distance = (long)(candidate.X - cursor.X) * (candidate.X - cursor.X)
                + (long)(candidate.Y - cursor.Y) * (candidate.Y - cursor.Y);
            if (distance < nearestDistance)
            {
                nearestDistance = distance;
                nearestX = candidate.X;
                nearestY = candidate.Y;
            }
            var inside = candidate.X >= left && candidate.X <= maxX
                && candidate.Y >= top && candidate.Y <= maxY;
            if (inside && distance < bestDistance)
            {
                bestDistance = distance;
                x = candidate.X;
                y = candidate.Y;
            }
        }
        if (bestDistance == long.MaxValue)
        {
            // Элемент перекрывает весь виртуальный экран: ближайшая
            // точка всё равно вне его — клампим в экран.
            x = nearestX;
            y = nearestY;
        }
        x = Math.Clamp(x, left, maxX);
        y = Math.Clamp(y, top, maxY);
        if (NativeMethods.SetCursorPos(x, y))
            StudioLog.Info($"lock cursor moved away -> nearest ({x},{y}) from ({cursor.X},{cursor.Y}) rect=[{rect.Left},{rect.Top} {rect.Width}x{rect.Height}]");
        else
            StudioLog.Warn($"lock cursor move away failed err={Marshal.GetLastWin32Error()} -> ({x},{y})");
    }

    private void LockAt(NativeMethods.POINT pt)
    {
        var hwnd = HitTestTarget(pt);
        if (hwnd == IntPtr.Zero)
            return;
        var info = WindowProbe.Describe(hwnd);
        _locked = info;
        _hover = info;
        StudioLog.Info(
            $"locked hwnd=0x{info.Hwnd.ToInt64():X} class=\"{info.ClassName}\" pid={info.ProcessId} " +
            $"exe={info.ExeName} rect=[{info.HighlightRect.Left},{info.HighlightRect.Top} " +
            $"{info.HighlightRect.Width}x{info.HighlightRect.Height}]");
        // Элемент под курсором мог войти в HOT/ховер-состояние за время
        // прицеливания: возвращаем его в дефолтное состояние, чтобы
        // подготовка трассы стартовала чисто. Синтетический move-out +
        // WM_MOUSELEAVE не помогает, пока физический курсор стоит над
        // элементом (кнопка перепроверяет позицию и остаётся HOT —
        // «button still HOT after restore»), поэтому при любом типе
        // трассировки сначала отпускаем capture и физически уводим
        // курсор за пределы элемента, затем шлём синтетический restore.
        NativeMethods.ReleaseCapture();
        StudioLog.Info($"lock cursor-away armed={MoveCursorAwayOnLock}");
        if (MoveCursorAwayOnLock)
            MoveCursorAway(info.HighlightRect);
        var hoverHit = NativeMethods.WindowFromPoint(pt);
        TraceStimulus.RestoreHover(hoverHit != IntPtr.Zero ? hoverHit : info.Hwnd);
        // Захват завершён: режим захвата отключается сразу — хуки снимаются,
        // курсор восстанавливается, подсветка остаётся на выбранном
        // элементе (Selected, через TrackFrame в Idle).
        _staticHwnd = info.Hwnd;
        _staticFocusLost = false;
        _staticHadForeground = false;
        RestoreProbeCursor();
        UninstallHooks();
        _state = ProbeState.Idle;
        RenderFrame(info.HighlightRect, FrameKind.Selected, info.Hwnd);
        NativeMethods.SetTimer(_hidden, PollTimerId, 60, IntPtr.Zero);
        // HUD возвращается: следующий клик по нему — новый захват цели.
        ShowHud();
        PostToUi(() =>
        {
            StateChanged?.Invoke(ProbeState.Idle);
            Locked?.Invoke(info);
        });
    }

    private void ShowHud()
    {
        if (!_hudEnabled)
        {
            // Тумблер выключен: кнопка захвата не появляется, захват идёт
            // только с горячей клавиши.
            if (_hud != IntPtr.Zero)
                NativeMethods.ShowWindow(_hud, NativeMethods.SW_HIDE);
            return;
        }
        ShowHudRendered(interact: false);
    }

    // Единственная точка показа HUD: подпись кнопки зависит от состояния
    // (в Interact — возврат к прицеливанию), видимость — от тумблера.
    private void ShowHudRendered(bool interact)
    {
        if (_hud == IntPtr.Zero || !_hudEnabled)
            return;
        RenderHud(interact);
        var screenW = NativeMethods.GetSystemMetrics(0);
        NativeMethods.SetWindowPos(_hud, NativeMethods.HWND_TOPMOST, Math.Max(0, screenW - HudSize - 28), 28,
            HudSize, HudSize, NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);
        NativeMethods.ShowWindow(_hud, NativeMethods.SW_SHOWNOACTIVATE);
    }

    // Применение тумблера на overlay-потоке: включение показывает HUD в
    // Idle/Interact (в Aim он скрыт по определению), выключение прячет сразу.
    private void HandleSetHud(bool enabled)
    {
        _hudEnabled = enabled;
        StudioLog.Info($"hud toggle applied enabled={enabled} state={_state}");
        // Клавиша регистрируется только у владельца HUD; у остальных она молчит.
        ApplyHotkeyRegistration();
        if (_hud == IntPtr.Zero)
            return;
        if (!enabled)
        {
            // Выключили HUD — снимаем захват целиком: и мышиные, и клавишные
            // хуки, курсор и подсветку. Иначе хуки продолжали бы жить без HUD.
            CancelSession();
            RestoreProbeCursor();
            NativeMethods.ShowWindow(_hud, NativeMethods.SW_HIDE);
            return;
        }
        if (_state == ProbeState.Idle)
            ShowHudRendered(interact: false);
        else if (_state == ProbeState.Interact)
            ShowHudRendered(interact: true);
    }

    private void CancelSession()
    {
        var wasActive = _state != ProbeState.Idle || _staticHwnd != IntPtr.Zero;
        if (wasActive)
            StudioLog.Info($"state {_state} -> Idle (cancel/exit)");
        _state = ProbeState.Idle;
        _hover = null;
        _locked = null;
        _lastHoverHwnd = IntPtr.Zero;
        _suppressLeftUp = false;
        _dragging = false;
        _hudPressed = false;
        ClearMismatch();
        ClearTargetRejection();
        if (_hudPressed)
        {
            _hudPressed = false;
            NativeMethods.ReleaseCapture();
        }
        UninstallHooks();
        RestoreProbeCursor();
        // Выбранный в дереве элемент сохраняется: подсветка поддерживается
        // в Idle через TrackFrame, пока выбор не снят (HandleSetHighlight(0)).
        if (_staticHwnd == IntPtr.Zero || !NativeMethods.IsWindow(_staticHwnd))
        {
            _staticHwnd = IntPtr.Zero;
            if (_hidden != IntPtr.Zero)
                NativeMethods.KillTimer(_hidden, PollTimerId);
            HideFrame();
        }
        else
        {
            if (_hidden != IntPtr.Zero)
                NativeMethods.SetTimer(_hidden, PollTimerId, 60, IntPtr.Zero);
            RenderFrame(WindowProbe.WindowRect(_staticHwnd), FrameKind.Selected, _staticHwnd);
        }
        ShowHud();
        if (wasActive)
        {
            PostToUi(() =>
            {
                StateChanged?.Invoke(ProbeState.Idle);
                Cancelled?.Invoke();
            });
        }
    }

    private void HandleSetRect()
    {
        if (_state == ProbeState.Aim || _state == ProbeState.Interact)
            return;
        var rect = _pendingRect;
        if (rect.Right <= rect.Left || rect.Bottom <= rect.Top)
            return;
        _staticRect = rect;
        _hasStaticRect = true;
        _staticRectUntil = Environment.TickCount64 + 3000;
        RenderFrame(rect, FrameKind.Selected, IntPtr.Zero);
        NativeMethods.SetTimer(_hidden, PollTimerId, 60, IntPtr.Zero);
    }

    private void HandleSetHighlight(IntPtr hwnd)
    {
        if (_state == ProbeState.Aim || _state == ProbeState.Interact)
            return;
        if (hwnd == IntPtr.Zero || !NativeMethods.IsWindow(hwnd))
        {
            _staticHwnd = IntPtr.Zero;
            if (_state == ProbeState.Idle)
            {
                HideFrame();
                NativeMethods.KillTimer(_hidden, PollTimerId);
            }
            else if (_locked is not null)
            {
                RenderFrame(_locked.HighlightRect, FrameKind.Locked, _locked.Hwnd);
            }
            return;
        }
        _staticHwnd = hwnd;
        // Выбор узла восстанавливает подсветку после потери фокуса.
        _staticFocusLost = false;
        _staticHadForeground = false;
        var rect = WindowProbe.WindowRect(hwnd);
        RenderFrame(rect, FrameKind.Selected, hwnd);
        if (_state == ProbeState.Idle)
            NativeMethods.SetTimer(_hidden, PollTimerId, 60, IntPtr.Zero);
    }

    // Watchdog мёртвых хуков (поток оверлея, вызывается таймером 35 мс
    // независимо от хука): курсор движется, а событий от мышиного хука
    // нет дольше HookWatchdogSilenceMs — Windows silently сняла хук по
    // LowLevelHooksTimeout. Переустанавливаем оба хука (клавиатурный
    // умирает от того же клинча) и рапортуем в лог.
    private void WatchHookLiveness(NativeMethods.POINT cursor)
    {
        var now = Environment.TickCount64;
        if (cursor.X == _lastPollCursor.X && cursor.Y == _lastPollCursor.Y)
            return;
        _lastPollCursor = cursor;
        if (now < _hookGraceUntil)
            return;
        if (now - _lastHookEventTick < HookWatchdogSilenceMs)
            return;
        if (_hookReinstalls >= HookWatchdogMaxReinstalls)
        {
            StudioLog.Error("aim hooks dead and reinstall limit reached: low-level hooks fail system-wide");
            _hookGraceUntil = now + 10000;
            return;
        }
        _hookReinstalls++;
        StudioLog.Warn($"aim mouse hook silent {now - _lastHookEventTick} ms while cursor moves, " +
            $"reinstalling hooks (attempt {_hookReinstalls})");
        ReinstallHooks();
    }

    private void PollArmed()
    {
        if (_state != ProbeState.Aim)
            return;
        if (!NativeMethods.GetCursorPos(out var cursor))
            return;
        WatchHookLiveness(cursor);
        var candidate = HitTestCandidate(cursor);
        if (candidate != IntPtr.Zero && !WindowProbe.MatchesStudioArch(candidate))
        {
            // Bitness mismatch: explicit warning and "forbidden" cursor, no highlight.
            var mismatchInfo = WindowProbe.Describe(candidate);
            _dwellRootHwnd = IntPtr.Zero;
            _dwellActivated = false;
            ApplyForbiddenCursor();
            if (_hover is not null)
            {
                _hover = null;
                _lastHoverHwnd = IntPtr.Zero;
                HideFrame();
                PostToUi(() => HoverChanged?.Invoke(null));
            }
            if (_mismatchHwnd != candidate)
            {
                _mismatchHwnd = candidate;
                StudioLog.Warn(
                    $"architecture mismatch: studio={PatchPaths.Arch} target={mismatchInfo.ExeName} arch={mismatchInfo.ProcessArch} " +
                    $"hwnd=0x{mismatchInfo.Hwnd.ToInt64():X}");
                PostToUi(() => ArchMismatchChanged?.Invoke(mismatchInfo));
            }
            return;
        }
        if (candidate != IntPtr.Zero && !IsTargetAllowed(candidate))
        {
            // Чужой процесс в режиме проекта: то же «запрещающее»
            // обращение, но рапорт через TargetRejectedChanged (UI
            // показывает жёлтый InfoBar). Проверка несовпадения битности
            // выше остаётся первой.
            _dwellRootHwnd = IntPtr.Zero;
            _dwellActivated = false;
            ApplyForbiddenCursor();
            if (_hover is not null)
            {
                _hover = null;
                _lastHoverHwnd = IntPtr.Zero;
                HideFrame();
                PostToUi(() => HoverChanged?.Invoke(null));
            }
            if (_rejectedHwnd != candidate)
            {
                _rejectedHwnd = candidate;
                var rejectedInfo = WindowProbe.Describe(candidate);
                StudioLog.Warn(
                    $"project target rejected: exe={rejectedInfo.ExeName} arch={rejectedInfo.ProcessArch} " +
                    $"hwnd=0x{rejectedInfo.Hwnd.ToInt64():X}");
                PostToUi(() => TargetRejectedChanged?.Invoke(rejectedInfo));
            }
            return;
        }
        ClearTargetRejection();

        ClearMismatch();
        ApplyProbeCursor();

        var hwnd = candidate != IntPtr.Zero && WindowProbe.MatchesStudioArch(candidate) ? candidate : IntPtr.Zero;
        if (hwnd == IntPtr.Zero)
        {
            if (candidate != _lastNoneCandidate)
            {
                _lastNoneCandidate = candidate;
                StudioLog.Info($"aim hover none: candidate=0x{candidate.ToInt64():X} " +
                               $"class={WindowProbe.ClassNameOf(candidate)} at ({cursor.X},{cursor.Y})");
            }
            if (_hover is not null)
            {
                _hover = null;
                _lastHoverHwnd = IntPtr.Zero;
                HideFrame();
                PostToUi(() => HoverChanged?.Invoke(null));
            }
            _dwellRootHwnd = IntPtr.Zero;
            _dwellActivated = false;
            return;
        }

        UpdateDwellActivation(hwnd);

        // HWND-only analysis: moving inside the same menu/control does not change
        // the highlighted element.
        if (hwnd == _lastHoverHwnd && _hover is not null)
            return;

        var info = WindowProbe.Describe(hwnd);
        _lastHoverHwnd = hwnd;
        _lastNoneCandidate = IntPtr.Zero;
        _hover = info;
        StudioLog.Info($"aim hover hwnd=0x{hwnd.ToInt64():X} class={info.ClassName} " +
                       $"rect=[{info.HighlightRect.Left},{info.HighlightRect.Top} " +
                       $"{info.HighlightRect.Width}x{info.HighlightRect.Height}]");
        RenderFrame(info.HighlightRect, FrameKind.Hover, info.Hwnd);
        PostToUi(() => HoverChanged?.Invoke(info));
    }

    // Непрерывное нахождение HUD-курсора над одним верхнеуровневым
    // окном дольше ActivateWindowDwellMs активирует это окно (один
    // раз за эпизод наведения). Вызывается из PollArmed на каждом
    // тике при валидном кандидате.
    private void UpdateDwellActivation(IntPtr hwnd)
    {
        if (!ActivateWindowOnDwell)
        {
            _dwellRootHwnd = IntPtr.Zero;
            _dwellActivated = false;
            return;
        }
        var root = NativeMethods.GetAncestor(hwnd, NativeMethods.GA_ROOT);
        if (root == IntPtr.Zero)
            root = hwnd;
        var now = Environment.TickCount64;
        if (root != _dwellRootHwnd)
        {
            _dwellRootHwnd = root;
            _dwellSinceTick64 = now;
            _dwellActivated = false;
            return;
        }
        if (_dwellActivated || now - _dwellSinceTick64 < Math.Max(0, ActivateWindowDwellMs))
            return;
        _dwellActivated = true;
        if (root == NativeMethods.GetForegroundWindow())
            return;
        var activated = NativeMethods.TryActivateWindow(root);
        StudioLog.Info($"dwell activated window root=0x{root.ToInt64():X} ok={activated} dwellMs={now - _dwellSinceTick64}");
    }

    private void ClearMismatch()
    {
        if (_mismatchHwnd == IntPtr.Zero)
            return;
        _mismatchHwnd = IntPtr.Zero;
        PostToUi(() => ArchMismatchChanged?.Invoke(null));
    }

    private void ClearTargetRejection()
    {
        if (_rejectedHwnd == IntPtr.Zero)
            return;
        _rejectedHwnd = IntPtr.Zero;
        _filterHwnd = IntPtr.Zero;
        PostToUi(() => TargetRejectedChanged?.Invoke(null));
    }

    // Этап 5: фильтр цели проекта. null = свободный режим, разрешено всё.
    // Результат кэшируется по HWND с проверкой IsWindow от повтора дескриптора.
    public void ClearTargetFilter()
    {
        ExeFilter = null;
        ClearTargetRejection();
    }

    private bool IsTargetAllowed(IntPtr hwnd)
    {
        var filter = ExeFilter;
        if (filter is null)
            return true;
        if (hwnd == _filterHwnd && NativeMethods.IsWindow(hwnd))
            return _filterAllowed;
        NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
        var allowed = filter(WindowProbe.ProcessExeOf(pid));
        _filterHwnd = hwnd;
        _filterAllowed = allowed;
        return allowed;
    }

    private void TrackFrame()
    {
        if (_hasStaticRect)
        {
            if (Environment.TickCount64 >= _staticRectUntil)
            {
                _hasStaticRect = false;
                if (_state == ProbeState.Idle)
                {
                    HideFrame();
                    NativeMethods.KillTimer(_hidden, PollTimerId);
                }
                // Locked: обычный путь ниже перерисует рамку окна.
            }
            else
            {
                return;
            }
        }
        if (_state == ProbeState.Aim)
            return;
        if (_state == ProbeState.Locked)
        {
            if (_staticHwnd != IntPtr.Zero)
            {
                if (!NativeMethods.IsWindow(_staticHwnd))
                {
                    _staticHwnd = IntPtr.Zero;
                    if (_locked is not null)
                        RenderFrame(_locked.HighlightRect, FrameKind.Locked, _locked.Hwnd);
                    return;
                }
                var rect = WindowProbe.WindowRect(_staticHwnd);
                if (!RectEquals(rect, _frameRect) || _frameKind != FrameKind.Selected)
                    RenderFrame(rect, FrameKind.Selected, _staticHwnd);
                return;
            }
            if (_locked is not null)
            {
                if (!NativeMethods.IsWindow(_locked.Hwnd))
                {
                    HideFrame();
                    return;
                }
                var rect = WindowProbe.WindowRect(_locked.Hwnd);
                if (!RectEquals(rect, _frameRect))
                    RenderFrame(rect, FrameKind.Locked, _locked.Hwnd);
                return;
            }
            return;
        }

        // Idle with a selected tree node: keep the frame attached to the element,
        // но только пока исследуемое окно в фокусе — при первой потере фокуса
        // подсветка гаснет до выбора узла в дереве (HandleSetHighlight).
        if (_staticHwnd != IntPtr.Zero)
        {
            if (!NativeMethods.IsWindow(_staticHwnd))
            {
                _staticHwnd = IntPtr.Zero;
                HideFrame();
                NativeMethods.KillTimer(_hidden, PollTimerId);
                return;
            }
            if (!NativeMethods.IsWindowVisible(_staticHwnd))
            {
                // Элемент скрыт глазом: рамка гаснет, таймер живёт —
                // при показе элемент подсветится на следующем тике.
                HideFrame();
                return;
            }
            var root = NativeMethods.GetAncestor(_staticHwnd, NativeMethods.GA_ROOT);
            var fg = NativeMethods.GetForegroundWindow();
            if (root != IntPtr.Zero && fg != IntPtr.Zero && fg != root)
            {
                if (_staticHadForeground)
                {
                    _staticHadForeground = false;
                    _staticFocusLost = true;
                    HideFrame();
                    return;
                }
            }
            else
            {
                _staticHadForeground = true;
            }
            if (_staticFocusLost)
                return;
            var rect = WindowProbe.WindowRect(_staticHwnd);
            if (!RectEquals(rect, _frameRect) || _frameKind != FrameKind.Selected)
                RenderFrame(rect, FrameKind.Selected, _staticHwnd);
        }
        else
        {
            HideFrame();
            NativeMethods.KillTimer(_hidden, PollTimerId);
        }
    }

    // Элементы, скрытые глазом дерева: подбор проходит сквозь них к тому,
    // что ниже в Z-порядке (перекрывающий элемент может блокировать
    // изменение фона/текста, и пользователю нужен доступ под ним).
    private readonly HashSet<IntPtr> _hiddenHwnds = [];

    // Доступ к множеству: UI-поток (глаз дерева, глифы узлов) и overlay-поток
    // (подбор в поллинге/хуке). Без замка параллельные Contains/Add с двух
    // потоков могут испортить внутренние бакеты HashSet.
    private readonly object _hiddenGate = new();

    public void SetElementHidden(IntPtr hwnd, bool hidden)
    {
        if (hwnd == IntPtr.Zero)
            return;
        lock (_hiddenGate)
        {
            if (hidden)
                _hiddenHwnds.Add(hwnd);
            else
                _hiddenHwnds.Remove(hwnd);
            StudioLog.Info($"hidden set: hwnd=0x{hwnd.ToInt64():X} hidden={hidden} count={_hiddenHwnds.Count}");
        }
    }

    public bool IsElementHidden(IntPtr hwnd) => IsHiddenNow(hwnd);

    private bool IsHiddenNow(IntPtr hwnd)
    {
        lock (_hiddenGate)
            return _hiddenHwnds.Contains(hwnd);
    }

    private bool HasHiddenElements
    {
        get
        {
            lock (_hiddenGate)
                return _hiddenHwnds.Count != 0;
        }
    }

    private IntPtr TopLevelAtPoint(NativeMethods.POINT pt)
    {
        var hwnd = NativeMethods.WindowFromPoint(pt);
        if (hwnd != IntPtr.Zero && !IsHiddenNow(hwnd))
            return hwnd;
        // Верхний скрыт: идём вниз по Z-порядку верхних окон.
        for (var w = NativeMethods.GetTopWindow(IntPtr.Zero); w != IntPtr.Zero;
             w = NativeMethods.GetWindow(w, NativeMethods.GW_HWNDNEXT))
        {
            if (IsHiddenNow(w) || WindowProbe.IsOwnWindow(w) || !NativeMethods.IsWindowVisible(w))
                continue;
            if (NativeMethods.GetWindowRect(w, out var rect) && NativeMethods.PtInRect(ref rect, pt))
                return w;
        }
        return IntPtr.Zero;
    }

    private IntPtr ChildAtPoint(IntPtr parent, NativeMethods.POINT screenPt)
    {
        // Ручной обход детей в Z-порядке (только когда глаз активен):
        // точка — экранная, rect ребёнка — экранный (GetWindowRect),
        // никаких клиентских пересчётов между уровнями.
        var guard = 0;
        for (var c = NativeMethods.GetWindow(parent, NativeMethods.GW_CHILD); c != IntPtr.Zero;
             c = NativeMethods.GetWindow(c, NativeMethods.GW_HWNDNEXT))
        {
            if (++guard > 8192)
                break;
            if (IsHiddenNow(c) || !NativeMethods.IsWindowVisible(c))
                continue;
            if (NativeMethods.GetWindowRect(c, out var rect) && NativeMethods.PtInRect(ref rect, screenPt))
                return c;
        }
        return IntPtr.Zero;
    }

    private NativeMethods.POINT _lastHookPollPoint = new() { X = int.MinValue, Y = int.MinValue };
    private IntPtr _lastNoneCandidate;
    private IntPtr _lastRawCandidate;
    private IntPtr _lastFinalCandidate;

    private IntPtr LogCandidate(IntPtr candidate, NativeMethods.POINT pt)
    {
        if (candidate != _lastFinalCandidate)
        {
            _lastFinalCandidate = candidate;
            StudioLog.Info($"hit-test candidate hwnd=0x{candidate.ToInt64():X} " +
                           $"class={WindowProbe.ClassNameOf(candidate)} at ({pt.X},{pt.Y})");
        }
        return candidate;
    }

    private IntPtr HitTestCandidate(NativeMethods.POINT pt)
    {
        var hwnd = TopLevelAtPoint(pt);
        if (hwnd != _lastRawCandidate)
        {
            _lastRawCandidate = hwnd;
            StudioLog.Info($"hit-test top-level hwnd=0x{hwnd.ToInt64():X} " +
                           $"class={WindowProbe.ClassNameOf(hwnd)} at ({pt.X},{pt.Y})");
        }
        if (hwnd == IntPtr.Zero)
            return IntPtr.Zero;
        if (!HasHiddenElements)
        {
            // Быстрый штатный спуск (горячий путь поллинга/хука): ручной
            // перебор детей на каждый тик таймера и движение мыши нельзя —
            // UI-поток уходит в перебор чужих деревьев окон.
            // Каждый уровень — от ИСХОДНОЙ экранной точки.
            for (var i = 0; i < 64; i++)
            {
                var point = pt;
                if (!NativeMethods.ScreenToClient(hwnd, ref point))
                    break;
                var child = NativeMethods.ChildWindowFromPointEx(hwnd, point, NativeMethods.CWP_SKIPINVISIBLE);
                if (child == IntPtr.Zero || child == hwnd)
                    break;
                hwnd = child;
            }
            return LogCandidate(FinishCandidateChecks(hwnd), pt);
        }
        // Глаз активен: ручной спуск со пропуском скрытых.
        for (var i = 0; i < 64; i++)
        {
            var child = ChildAtPoint(hwnd, pt);
            if (child == IntPtr.Zero || child == hwnd)
                break;
            hwnd = child;
        }
        return LogCandidate(FinishCandidateChecks(hwnd), pt);
    }

    private static IntPtr FinishCandidateChecks(IntPtr hwnd)
    {
        if (WindowProbe.IsOwnWindow(hwnd) || !NativeMethods.IsWindowVisible(hwnd))
            return IntPtr.Zero;
        // Рабочий стол не исследуется: окно иконок и всё его поддерево.
        // Критерий — предок-оболочка (Progman/WorkerW), а НЕ класс окна:
        // SysListView32/SysHeader32 в обычных окнах — легитимные цели
        // (список и шапка цели!), их нельзя отбрасывать по классу, иначе
        // прицел берёт только root-окно, а клики уходят в цель.
        for (var w = hwnd; w != IntPtr.Zero; w = NativeMethods.GetParent(w))
        {
            var cls = WindowProbe.ClassNameOf(w);
            if (cls is "Progman" or "WorkerW")
                return IntPtr.Zero;
        }
        return hwnd;
    }

    private IntPtr HitTestTarget(NativeMethods.POINT pt)
    {
        var hwnd = HitTestCandidate(pt);
        // Этап 4: меню (#32768) остаётся целью захвата (раньше подменялось
        // владельцем; владелец нужен только дереву — Describe/RootOwnerOf
        // резолвит его через GetGUIThreadInfo().hwndMenuOwner).
        // Bitness guard: x64 Studio works only with x64 targets, x86 only with x86.
        if (hwnd != IntPtr.Zero && !WindowProbe.MatchesStudioArch(hwnd))
            return IntPtr.Zero;
        // Этап 5: в режиме проекта захват чужого процесса запрещён.
        if (hwnd != IntPtr.Zero && !IsTargetAllowed(hwnd))
            return IntPtr.Zero;
        return hwnd;
    }

    // ── hooks ────────────────────────────────────────────────────────────────
    private void InstallMouseHook()
    {
        // Единственное место, где ставится хука мыши: без включённого HUD хуков
        // не бывает ни от прицеливания, ни от блокировки движения.
        if (!_hudEnabled)
        {
            StudioLog.Info("mouse hook skipped: HUD is off");
            return;
        }
        if (_mouseHook == IntPtr.Zero)
        {
            var module = NativeMethods.GetModuleHandleW(null);
            _mouseHook = NativeMethods.SetWindowsHookExW(NativeMethods.WH_MOUSE_LL, _mouseProc, module, 0);
            StudioLog.Info($"mouse hook installed={_mouseHook != IntPtr.Zero} handle=0x{_mouseHook.ToInt64():X}");
        }
    }

    private void InstallHooks()
    {
        if (!_hudEnabled)
        {
            StudioLog.Info("hooks skipped: HUD is off");
            return;
        }
        var module = NativeMethods.GetModuleHandleW(null);
        if (_keyboardHook == IntPtr.Zero)
        {
            _keyboardHook = NativeMethods.SetWindowsHookExW(NativeMethods.WH_KEYBOARD_LL, _keyboardProc, module, 0);
            StudioLog.Info($"keyboard hook installed={_keyboardHook != IntPtr.Zero} handle=0x{_keyboardHook.ToInt64():X}");
        }
        InstallMouseHook();
    }

    // Принудительная переустановка: сносит хендлы, которые Windows могла
    // silently снять по таймауту (guard Install* протухший ненулевой хендл
    // пропускает и переустановки не происходит — Aim остаётся с мёртвыми
    // хуками: клики проходят в цель, ESC глух). Вызывается при каждом
    // входе в Aim и из watchdog, всё на потоке оверлея.
    private void ReinstallHooks()
    {
        UninstallHooks();
        InstallHooks();
        _lastHookEventTick = Environment.TickCount64;
        _lastPollCursor = new NativeMethods.POINT { X = int.MinValue, Y = int.MinValue };
        _hookGraceUntil = Environment.TickCount64 + HookWatchdogGraceMs;
    }

    // Включение/выключение блокировки движения (overlay-поток): хук мыши
    // ставится только ради блокировки и снимается с ней в Idle; в Aim
    // установленный хук принадлежит прицеливанию и не трогается.
    private void HandleSetMouseBlocked(bool blocked)
    {
        _mouseMoveBlocked = blocked;
        if (blocked)
        {
            if (_mouseHook == IntPtr.Zero)
                InstallMouseHook();
            // Хук мог не поставиться: без включённого HUD блокировка движения
            // невозможна, и запоминаем именно факт хука.
            _blockHookInstalled = _mouseHook != IntPtr.Zero;
            StudioLog.Info($"mouse move block on hook={_mouseHook != IntPtr.Zero}");
        }
        else
        {
            if (_blockHookInstalled && _state == ProbeState.Idle)
            {
                UninstallMouseHook();
                _blockHookInstalled = false;
            }
            StudioLog.Info("mouse move block off");
        }
    }

    private void UninstallMouseHook()
    {
        if (_mouseHook != IntPtr.Zero)
        {
            NativeMethods.UnhookWindowsHookEx(_mouseHook);
            _mouseHook = IntPtr.Zero;
        }
        _blockHookInstalled = false;
    }

    private void UninstallHooks()
    {
        UninstallMouseHook();
        if (_keyboardHook != IntPtr.Zero)
        {
            NativeMethods.UnhookWindowsHookEx(_keyboardHook);
            _keyboardHook = IntPtr.Zero;
        }
    }

    private IntPtr MouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            return MouseHookCallbackCore(nCode, wParam, lParam);
        }
        catch (Exception ex)
        {
            // Исключение в LL-колбэке нельзя выпускать в нативный код:
            // событие уходит дальше по цепочке хуков, сбой — в crash log.
            App.LogCrash("ProbeService.MouseHook", ex);
            StudioLog.Error("probe mouse hook callback failed: " + ex);
            return NativeMethods.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
        }
    }

    private IntPtr MouseHookCallbackCore(int nCode, IntPtr wParam, IntPtr lParam)
    {
        // Heartbeat для watchdog: хук вызвался — значит, жив (Windows
        // silently снимает просроченные хуки, см. WatchHookLiveness).
        _lastHookEventTick = Environment.TickCount64;
        if (nCode < 0)
            return NativeMethods.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
        var msg = (uint)wParam.ToInt64();
        // Блокировка движения на время трассы (любой режим): физическое движение
        // не доходит до окон (синтетический стимул идёт PostMessage и
        // хуком не затрагивается), чтобы пользователь не завёл элемент
        // обратно в анимацию посреди сбора. В Aim флаг всегда снят —
        // там движение проходит (проглот в Aim замораживал курсор цели).
        if (_mouseMoveBlocked && msg == NativeMethods.WM_MOUSEMOVE)
            return new IntPtr(1);
        if (_state == ProbeState.Locked)
        {
            if (_suppressLeftUp && msg == NativeMethods.WM_LBUTTONUP)
            {
                _suppressLeftUp = false;
                return new IntPtr(1);
            }
            return NativeMethods.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
        }
        var info = Marshal.PtrToStructure<NativeMethods.MSLLHOOKSTRUCT>(lParam);
        if (_state != ProbeState.Aim)
            return NativeMethods.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
        if (msg == NativeMethods.WM_MOUSEMOVE)
        {
            // Подсветка не должна зависеть только от WM_TIMER: каждый
            // новый пункт курсора ставит полл в очередь overlay-потока.
            // Само движение НЕ глотается: проглот WM_MOUSEMOVE в LL-хуке
            // замораживал курсор цели. Ховер-состояние элемента сбрасывается
            // в момент фиксации (LockAt), а не по дороге прицеливания.
            if ((info.pt.X != _lastHookPollPoint.X || info.pt.Y != _lastHookPollPoint.Y) &&
                _hidden != IntPtr.Zero)
            {
                _lastHookPollPoint = info.pt;
                NativeMethods.PostMessageW(_hidden, WM_PROBE_POLL, new IntPtr(info.pt.X), new IntPtr(info.pt.Y));
            }
            return NativeMethods.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
        }
        if (msg == NativeMethods.WM_LBUTTONDOWN)
        {
            if (_dragging || HitTestTarget(info.pt) == IntPtr.Zero)
            {
                // Клик в Aim, ушедший мимо захвата в целевое окно: рапортуем
                // в лог, иначе выглядит как «хук пропускает клик». Причины:
                // чужое окно (своё/десктоп/отклонено проектом/битность).
                if (!_dragging)
                    StudioLog.Info($"aim click passed through: no capture target at ({info.pt.X},{info.pt.Y})");
                return NativeMethods.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
            }
            // Этап 3: перетаскивание прицела — нажатие только начинает жест,
            // захват происходит при отпускании в точке отпускания.
            _dragging = true;
            _suppressLeftUp = true;
            return new IntPtr(1);
        }
        if (_dragging)
        {
            if (msg == NativeMethods.WM_LBUTTONUP)
            {
                _dragging = false;
        _hudPressed = false;
                _suppressLeftUp = false;
                NativeMethods.PostMessageW(_hidden, WM_PROBE_LOCK_AT, new IntPtr(info.pt.X), new IntPtr(info.pt.Y));
                return new IntPtr(1);
            }
            // Подавление мыши при focus-sensitive целях: во время жеста целевое окно
            // не получает кликов/колеса — только подсветка по poll'у.
            if (msg is NativeMethods.WM_RBUTTONDOWN or NativeMethods.WM_RBUTTONUP or
                NativeMethods.WM_MBUTTONDOWN or NativeMethods.WM_MBUTTONUP or
                NativeMethods.WM_MOUSEWHEEL or NativeMethods.WM_XBUTTONDOWN or
                NativeMethods.WM_XBUTTONUP)
                return new IntPtr(1);
        }
        if (msg == NativeMethods.WM_LBUTTONUP && _suppressLeftUp)
        {
            _suppressLeftUp = false;
            return new IntPtr(1);
        }
        return NativeMethods.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    private IntPtr KeyboardHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            return KeyboardHookCallbackCore(nCode, wParam, lParam);
        }
        catch (Exception ex)
        {
            App.LogCrash("ProbeService.KeyboardHook", ex);
            StudioLog.Error("probe keyboard hook callback failed: " + ex);
            return NativeMethods.CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
        }
    }

    private IntPtr KeyboardHookCallbackCore(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode < 0 || _state == ProbeState.Idle)
            return NativeMethods.CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
        var info = Marshal.PtrToStructure<NativeMethods.KBDLLHOOKSTRUCT>(lParam);
        // Для WH_KEYBOARD_LL wParam — это vkCode, а не сообщение; нажатие и
        // отпускание различаются флагом LLKHF_UP в KBDLLHOOKSTRUCT.
        if (info.vkCode == NativeMethods.VK_ESCAPE && (info.flags & NativeMethods.LLKHF_UP) == 0)
        {
            StudioLog.Info("escape key: cancel requested");
            NativeMethods.PostMessageW(_hidden, WM_PROBE_CANCEL, IntPtr.Zero, IntPtr.Zero);
            return new IntPtr(1);
        }
        return NativeMethods.CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
    }

    // ── layered rendering ────────────────────────────────────────────────────
    private static bool RectEquals(NativeMethods.RECT a, NativeMethods.RECT b) =>
        a.Left == b.Left && a.Top == b.Top && a.Right == b.Right && a.Bottom == b.Bottom;

    private void RenderFrame(NativeMethods.RECT rect, FrameKind kind, IntPtr targetHwnd)
    {
        if (_frame == IntPtr.Zero || rect.Width <= 0 || rect.Height <= 0)
        {
            StudioLog.Warn($"RenderFrame skipped: frame=0x{_frame.ToInt64():X} " +
                           $"rect=[{rect.Left},{rect.Top} {rect.Width}x{rect.Height}] kind={kind}");
            return;
        }
        var dpi = NativeMethods.GetDpiForWindow(targetHwnd);
        var scale = dpi > 0 ? dpi / 96.0 : 1.0;
        var pad = (int)Math.Ceiling(7 * scale);
        var width = rect.Width + pad * 2;
        var height = rect.Height + pad * 2;
        if (width <= 0 || height <= 0 || (long)width * height > 40_000_000)
            return;

        var pixels = new byte[width * height * 4];
        var left = pad + 0.5;
        var top = pad + 0.5;
        var right = pad + rect.Width - 0.5;
        var bottom = pad + rect.Height - 0.5;
        var radius = Math.Min(9 * scale, Math.Min(right - left, bottom - top) / 2.0);
        var halfThickness = Math.Max(1.25, 1.6 * scale);
        var glow = 5.5 * scale;
        var (cr, cg, cb) = kind switch
        {
            FrameKind.Locked => (52.0, 211.0, 153.0),
            FrameKind.Selected => (167.0, 139.0, 250.0),
            _ => (96.0, 205.0, 255.0),
        };

        for (var y = 0; y < height; ++y)
        {
            for (var x = 0; x < width; ++x)
            {
                var d = RoundedRectSdf(x + 0.5, y + 0.5, left, top, right, bottom, radius);
                var core = Math.Clamp(halfThickness + 0.5 - Math.Abs(d), 0.0, 1.0);
                var glowAlpha = 0.0;
                if (d > halfThickness && d < halfThickness + glow)
                {
                    var t = 1.0 - (d - halfThickness) / glow;
                    glowAlpha = t * t * 0.42;
                }
                if (core <= 0.0 && glowAlpha <= 0.0)
                    continue;
                var alpha = Math.Clamp(core + glowAlpha * (1.0 - core), 0.0, 1.0);
                var offset = (y * width + x) * 4;
                pixels[offset + 0] = (byte)Math.Round(cb * alpha);
                pixels[offset + 1] = (byte)Math.Round(cg * alpha);
                pixels[offset + 2] = (byte)Math.Round(cr * alpha);
                pixels[offset + 3] = (byte)Math.Round(alpha * 255.0);
            }
        }

        PresentLayered(_frame, pixels, width, height, rect.Left - pad, rect.Top - pad,
            constantAlpha: 255, showNoActivate: true);

        // Highlight is always on top of the whole stack: the frame is
        // topmost, above the target root and its children alike.
        var reordered = NativeMethods.SetWindowPos(_frame, NativeMethods.HWND_TOPMOST, 0, 0, 0, 0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
        StudioLog.Info($"frame shown kind={kind} target=0x{targetHwnd.ToInt64():X} " +
                       $"reordered={reordered} rect=[{rect.Left},{rect.Top} {rect.Width}x{rect.Height}]");

        _frameRect = rect;
        _frameKind = kind;
        _frameTarget = targetHwnd;
        _frameShown = true;
    }

    private void HideFrame()
    {
        if (_frameShown && _frame != IntPtr.Zero)
            NativeMethods.ShowWindow(_frame, NativeMethods.SW_HIDE);
        _frameShown = false;
        _frameTarget = IntPtr.Zero;
        _frameRect = default;
    }

    private void RenderHud(bool interact)
    {
        if (_hud == IntPtr.Zero)
            return;
        const int size = HudSize;
        var pixels = new byte[size * size * 4];
        var c = size / 2.0;
        var accentR = interact ? 134.0 : 226.0;
        var accentG = interact ? 239.0 : 241.0;
        var accentB = interact ? 172.0 : 255.0;
        var fillR = interact ? 16.0 : 18.0;
        var fillG = interact ? 36.0 : 24.0;
        var fillB = interact ? 29.0 : 33.0;
        for (var y = 0; y < size; ++y)
        {
            for (var x = 0; x < size; ++x)
            {
                var dx = x + 0.5 - c;
                var dy = y + 0.5 - c;
                var r = Math.Sqrt(dx * dx + dy * dy);
                var fill = Math.Clamp(19.5 - r, 0.0, 1.0) * 0.78;
                var ring = Math.Clamp(2.2 + 0.5 - Math.Abs(r - 21.0), 0.0, 1.0);
                var cross = 0.0;
                if (r < 12.0)
                {
                    if (Math.Abs(dx) <= 1.6 || Math.Abs(dy) <= 1.6)
                    {
                        cross = Math.Max(
                            Math.Clamp(1.9 - Math.Abs(dx) + 0.5, 0.0, 1.0) * (Math.Abs(dy) <= 8.0 ? 1 : 0),
                            Math.Clamp(1.9 - Math.Abs(dy) + 0.5, 0.0, 1.0) * (Math.Abs(dx) <= 8.0 ? 1 : 0));
                    }
                }
                var alpha = Math.Clamp(Math.Max(ring, cross) + fill * (1.0 - Math.Max(ring, cross)), 0.0, 1.0);
                if (alpha <= 0.004)
                    continue;
                var ringWeight = Math.Max(ring, cross);
                var baseR = fillR + (accentR - fillR) * ringWeight;
                var baseG = fillG + (accentG - fillG) * ringWeight;
                var baseB = fillB + (accentB - fillB) * ringWeight;
                var a = Math.Clamp(alpha, 0.0, 1.0);
                var offset = (y * size + x) * 4;
                pixels[offset + 0] = (byte)Math.Round(baseB * a);
                pixels[offset + 1] = (byte)Math.Round(baseG * a);
                pixels[offset + 2] = (byte)Math.Round(baseR * a);
                pixels[offset + 3] = (byte)Math.Round(a * 255.0);
            }
        }
        PresentLayered(_hud, pixels, size, size, 0, 0, 255, showNoActivate: false);
    }

    // ── probe cursor resource ────────────────────────────────────────────────
    private void LoadProbeCursor()
    {
        try
        {
            using var stream = typeof(ProbeService).Assembly.GetManifestResourceStream("probe-reticle.cur");
            if (stream is not null)
            {
                var bytes = new byte[stream.Length];
                stream.ReadExactly(bytes);
                var path = Path.Combine(PatchPaths.CacheDir, "probe-reticle.cur");
                var same = false;
                if (File.Exists(path))
                {
                    var existing = File.ReadAllBytes(path);
                    same = existing.AsSpan().SequenceEqual(bytes);
                }
                if (!same)
                    File.WriteAllBytes(path, bytes);
                _probeCursor = NativeMethods.LoadCursorFromFileW(path);
            }
        }
        catch (Exception ex)
        {
            StudioLog.Warn("probe cursor resource failed: " + ex.Message);
            _probeCursor = IntPtr.Zero;
        }
        if (_probeCursor == IntPtr.Zero)
        {
            _probeCursor = NativeMethods.LoadCursorW(IntPtr.Zero, new IntPtr(32515)); // IDC_CROSS fallback
            StudioLog.Warn("probe cursor fallback to IDC_CROSS");
        }
        else
        {
            StudioLog.Info($"probe cursor loaded handle=0x{_probeCursor.ToInt64():X}");
        }
    }

    private void SetProbeCursorMode(CursorMode mode)
    {
        if (_cursorMode == mode)
            return;
        if (_cursorMode != CursorMode.None && _cursorReplaced)
        {
            NativeMethods.SystemParametersInfoW(NativeMethods.SPI_SETCURSORS, 0, IntPtr.Zero,
                NativeMethods.SPIF_SENDCHANGE);
            _cursorReplaced = false;
            // SPI_SETCURSORS обновляет таблицу, но текущий рисунок курсора
            // остаётся до следующего WM_SETCURSOR: сбрасываем явно.
            var arrow = NativeMethods.LoadCursorW(IntPtr.Zero, new IntPtr(32512)); // IDC_ARROW
            if (arrow != IntPtr.Zero)
                NativeMethods.SetCursor(arrow);
        }
        _cursorMode = mode;
        if (mode == CursorMode.None)
        {
            StudioLog.Info("standard cursors restored");
            return;
        }
        IntPtr source;
        if (mode == CursorMode.Reticle)
        {
            if (_probeCursor == IntPtr.Zero)
                LoadProbeCursor();
            source = _probeCursor;
        }
        else
        {
            source = NativeMethods.LoadCursorW(IntPtr.Zero, new IntPtr(32648)); // IDC_NO
        }
        if (source == IntPtr.Zero)
            return;
        var failed = 0;
        foreach (var id in NativeMethods.SystemCursorIds)
        {
            var copy = NativeMethods.CopyImage(source, NativeMethods.IMAGE_CURSOR, 0, 0, 0);
            if (copy == IntPtr.Zero)
            {
                ++failed;
                continue;
            }
            // SetSystemCursor takes ownership of the copy and destroys it.
            if (!NativeMethods.SetSystemCursor(copy, id))
            {
                ++failed;
                NativeMethods.DestroyCursor(copy);
            }
        }
        NativeMethods.SetCursor(source);
        _cursorReplaced = true;
        StudioLog.Info($"probe cursor mode={mode} applied to standard cursors (failed={failed})");
    }

    private void ApplyProbeCursor() => SetProbeCursorMode(CursorMode.Reticle);

    private void ApplyForbiddenCursor() => SetProbeCursorMode(CursorMode.Forbidden);

    private void RestoreProbeCursor() => SetProbeCursorMode(CursorMode.None);

    private static double RoundedRectSdf(double px, double py, double left, double top, double right, double bottom, double radius)
    {
        var cx = (left + right) / 2.0;
        var cy = (top + bottom) / 2.0;
        var hx = Math.Max(0.0, (right - left) / 2.0 - radius);
        var hy = Math.Max(0.0, (bottom - top) / 2.0 - radius);
        var dx = Math.Abs(px - cx) - hx;
        var dy = Math.Abs(py - cy) - hy;
        var outside = Math.Sqrt(Math.Max(dx, 0.0) * Math.Max(dx, 0.0) + Math.Max(dy, 0.0) * Math.Max(dy, 0.0));
        var inside = Math.Min(Math.Max(dx, dy), 0.0);
        return outside + inside - radius;
    }

    private static void PresentLayered(IntPtr hwnd, byte[] pixels, int width, int height, int x, int y,
        byte constantAlpha, bool showNoActivate)
    {
        var bmi = new NativeMethods.BITMAPINFO
        {
            bmiHeader = new NativeMethods.BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<NativeMethods.BITMAPINFOHEADER>(),
                biWidth = width,
                biHeight = -height,
                biPlanes = 1,
                biBitCount = 32,
                biCompression = NativeMethods.BI_RGB,
            },
        };
        var screenDc = NativeMethods.CreateCompatibleDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero)
            return;
        var dib = NativeMethods.CreateDIBSection(screenDc, ref bmi, NativeMethods.DIB_RGB_COLORS, out var bits, IntPtr.Zero, 0);
        if (dib == IntPtr.Zero)
        {
            NativeMethods.DeleteDC(screenDc);
            return;
        }
        try
        {
            Marshal.Copy(pixels, 0, bits, pixels.Length);
            var old = NativeMethods.SelectObject(screenDc, dib);
            var dst = new NativeMethods.POINT { X = x, Y = y };
            var size = new NativeMethods.SIZE { Cx = width, Cy = height };
            var src = new NativeMethods.POINT();
            var blend = new NativeMethods.BLENDFUNCTION
            {
                BlendOp = NativeMethods.AC_SRC_OVER,
                SourceConstantAlpha = constantAlpha,
                AlphaFormat = NativeMethods.AC_SRC_ALPHA,
            };
            var presented = NativeMethods.UpdateLayeredWindow(hwnd, IntPtr.Zero, ref dst, ref size, screenDc, ref src, 0, ref blend,
                NativeMethods.ULW_ALPHA);
            if (!presented)
                StudioLog.Warn($"UpdateLayeredWindow failed hwnd=0x{hwnd.ToInt64():X} " +
                               $"dst=({dst.X},{dst.Y}) size={size.Cx}x{size.Cy} err={Marshal.GetLastWin32Error()}");
            NativeMethods.SelectObject(screenDc, old);
            if (showNoActivate)
                NativeMethods.ShowWindow(hwnd, NativeMethods.SW_SHOWNOACTIVATE);
        }
        finally
        {
            NativeMethods.DeleteObject(dib);
            NativeMethods.DeleteDC(screenDc);
        }
    }

    // ── lifecycle ────────────────────────────────────────────────────────────
    private void Cleanup()
    {
        UninstallHooks();
        if (_hidden != IntPtr.Zero)
            NativeMethods.KillTimer(_hidden, PollTimerId);
        if (_hidden != IntPtr.Zero)
            NativeMethods.UnregisterHotKey(_hidden, HotkeyId);
        _hotkeyRegistered = false;
        RestoreProbeCursor();
        foreach (var hwnd in new[] { _hud, _frame, _hidden })
        {
            if (hwnd != IntPtr.Zero)
                NativeMethods.DestroyWindow(hwnd);
        }
        _hud = _frame = _hidden = IntPtr.Zero;
    }

    private void PostToUi(Action action)
    {
        if (_dispatcher.HasThreadAccess)
            RunUiGuarded(action);
        else
            _dispatcher.TryEnqueue(() => RunUiGuarded(action));
    }

    // UI-колбэки Probe (StateChanged/HoverChanged/ArchMismatchChanged/Faulted/
    // Locked/Cancelled) не должны пробрасывать исключение в сгенерированный
    // обработчик UnhandledException студии (в Debug это Debugger.Break в
    // App.g.i.cs): сбой колбэка пишется в crash log и StudioLog, зонд и
    // студия продолжают работу.
    private static void RunUiGuarded(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            App.LogCrash("ProbeService.UI", ex);
            StudioLog.Error("probe UI callback failed: " + ex);
        }
    }

    private void PostFault(string message)
    {
        StudioLog.Error("probe fault: " + message);
        PostToUi(() => Faulted?.Invoke(message));
    }
}
