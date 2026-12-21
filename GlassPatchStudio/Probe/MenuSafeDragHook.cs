namespace GlassPatchStudio.Probe;

using System.Runtime.InteropServices;

/// <summary>
/// Перехват мыши (WH_MOUSE_LL) для переноса целика — глобально, как в
/// референсной AutoIt-реализации (IngeneringMode: _MouseSetOnEvent с блокировкой
/// обработки): физический down НА ПАДЕ-ЦЕЛИКЕ поглощается ВСЕГДА (не только при
/// открытом меню) и запускает перенос; up во время переноса поглощается и
/// завершает бросок. Ни меню (TrackPopupMenu/WPF/WinUI-flyout), ни HUD, ни
/// цель down/up не видят: меню остаётся открытым и с фокусом, окно HUD при
/// захвате не активируется. Если хук не установлен — работает штатный
/// PointerPressed пада (ProbeHudWindow), завершение — поллинг по keyState.
///
/// Обоснование хука (в репо хуки ставятся только по обоснованию, прецедент
/// WH_GETMESSAGE в WndCompat/Tracker/WinEventHandler.cpp): без перехвата клик
/// по паду при открытом меню доходит до меню и закрывает его, а XAML
/// PointerPressed в этом случае не срабатывает вовсе (меню держит ввод).
///
/// Таймаут: колбэк обязан вернуться быстрее HKCU\Control Panel\Desktop\
/// LowLevelHooksTimeout (REG_DWORD, мс; на Windows 10 1709+ потолок 1000 мс) —
/// иначе система МОЛЧА снимает хук, недетектируемо для приложения. Поэтому
/// в колбэке только лёгкая статика: чтение своего прямоугольника
/// (GetWindowRect), ставка состояния и очередь диагностики; WindowFromPoint и
/// кросс-процессные сообщения запрещены (синхронный WM_NCHITTEST на занятом
/// окне — типичный убийца таймаута). Тяжёлые последствия броска (Describe,
/// навигация) ProbeHudWindow откладывает через DispatcherQueue.TryEnqueue.
/// Снятие по таймауту восстанавливает watchdog: ProbeHudWindow переустанавливает
/// хук каждые 5 с (Reinstall).
/// </summary>
internal sealed class MenuSafeDragHook : IDisposable
{
    private const int WhMouseLl = 14;
    private const int WmLButtonDown = 0x0201;
    private const int WmLButtonUp = 0x0202;

    private readonly IntPtr _hud;
    private readonly Func<WindowProbe.RECT?> _padRect;
    private readonly Action _grabbed;
    private readonly Action? _released;

    /// <summary>Живая ссылка на колбэк: иначе GC вычистит его до вызова системой.</summary>
    private readonly LowLevelMouseProc _proc;

    private IntPtr _hook;

    /// <summary>Down на паде поглощён — up ещё не видели (авторитетный сигнал «кнопка зажата»).</summary>
    private bool _hookDrag;

    /// <summary>Время последнего события хука (включая движения) — живость для диагностики.</summary>
    private long _lastEventAt;

    private delegate IntPtr LowLevelMouseProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct MsllHookStruct
    {
        public WindowProbe.POINT Pt;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public IntPtr DwExtraInfo;
    }

    public MenuSafeDragHook(IntPtr hud, Func<WindowProbe.RECT?> padRect, Action grabbed, Action? released = null)
    {
        _hud = hud;
        _padRect = padRect;
        _grabbed = grabbed;
        _released = released;
        _proc = HookCallback;
        _hook = SetWindowsHookExW(WhMouseLl, _proc, GetModuleHandleW(null), 0);
        _lastEventAt = Environment.TickCount64;
        ProbeLog.Hook($"install: hud=0x{hud.ToInt64():X} ok={IsInstalled}" +
                      (IsInstalled ? string.Empty : $" err={Marshal.GetLastWin32Error()}"));
    }

    /// <summary>Хук встал? Если нет — работает только PointerPressed-путь (без меню).</summary>
    public bool IsInstalled => _hook != IntPtr.Zero;

    /// <summary>Хук видел down на паде и ещё не видел up — кнопка «зажата» для переноса.</summary>
    public bool IsHookDragActive => _hookDrag;

    /// <summary>
    /// Хук недавно получал события (живость). Простой мыши события не даёт —
    /// поэтому во время переноса живость подтверждает сам факт переноса
    /// (_lastEventAt обновляется на каждом движении).
    /// </summary>
    public bool IsFresh => Environment.TickCount64 - _lastEventAt < 2000;

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            try
            {
                _lastEventAt = Environment.TickCount64;
                var msg = (int)wParam;
                if (msg != WmLButtonDown && msg != WmLButtonUp)
                    return CallNextHookEx(_hook, nCode, wParam, lParam);

                var pt = Marshal.PtrToStructure<MsllHookStruct>(lParam).Pt;

                if (msg == WmLButtonDown)
                {
                    if (_hookDrag)
                    {
                        // Повторный down во время переноса — поглощаем, старт уже дан.
                        return (IntPtr)1;
                    }

                    if (IsOverPad(pt))
                    {
                        _hookDrag = true;
                        ProbeLog.Hook($"DOWN ({pt.X},{pt.Y}) на паде → поглощён, старт переноса");
                        _grabbed();
                        // Down не доходит ни до HUD (PointerPressed молчит), ни до
                        // меню/цели — перенос целиком принадлежит хуку.
                        return (IntPtr)1;
                    }

                    if (IsOverHud(pt))
                        ProbeLog.Hook($"DOWN ({pt.X},{pt.Y}) в HUD вне пада → пропущен");
                }
                else // WmLButtonUp
                {
                    if (_hookDrag)
                    {
                        _hookDrag = false;
                        ProbeLog.Hook($"UP ({pt.X},{pt.Y}) → поглощён, бросок");
                        _released?.Invoke();
                        return (IntPtr)1;
                    }

                    // Старт не через хук (пад-путь, либо хук установился посреди
                    // переноса) — доносим отпуск в любом случае: ProbeHudWindow
                    // сам решает, тянется ли перенос (guard на _dragging).
                    _released?.Invoke();
                }
            }
            catch (Exception ex)
            {
                // Исключение не должно выходить за нативный колбэк.
                ProbeLog.Warn("Hook", "исключение в колбэке: " + ex.Message);
            }
        }

        return CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    /// <summary>Точка внутри экранных границ пада-целика (прямоугольник даёт HUD).</summary>
    private bool IsOverPad(WindowProbe.POINT pt)
    {
        var pad = _padRect();
        if (pad is not WindowProbe.RECT r)
            return false;
        return pt.X >= r.Left && pt.X < r.Right && pt.Y >= r.Top && pt.Y < r.Bottom;
    }

    /// <summary>
    /// Точка внутри HUD (для диагностики событий вне пада). GetWindowRect
    /// собственного окна — win32k-чтение без сообщений; WindowFromPoint в
    /// LL-колбэке шлёт синхронный кросс-процессный WM_NCHITTEST и может
    /// зависнуть на занятом окне → превышение LowLevelHooksTimeout → система
    /// молча снимает хук.
    /// </summary>
    private bool IsOverHud(WindowProbe.POINT pt)
    {
        if (!GetWindowRect(_hud, out var rect))
            return false;
        return pt.X >= rect.Left && pt.X < rect.Right &&
               pt.Y >= rect.Top && pt.Y < rect.Bottom;
    }

    /// <summary>
    /// Переустановка хука (watchdog ProbeHudWindow, каждые 5 с): снятие по
    /// LowLevelHooksTimeout недетектируемо — периодический re-arm возвращает
    /// хук. Во время активного переноса (_hookDrag) не переустанавливаем:
    /// up ещё должен быть поглощён.
    /// </summary>
    public void Reinstall()
    {
        if (_hookDrag)
            return;

        var old = _hook;
        if (_hook != IntPtr.Zero)
        {
            // Старый handle может быть уже молча снят системой — Unhook
            // вернёт false, это безопасно.
            _ = UnhookWindowsHookEx(_hook);
            _hook = IntPtr.Zero;
        }

        _hook = SetWindowsHookExW(WhMouseLl, _proc, GetModuleHandleW(null), 0);
        if (_hook != old)
            ProbeLog.Hook($"reinstall: 0x{old.ToInt64():X} → 0x{_hook.ToInt64():X}" +
                          (_hook == IntPtr.Zero ? $" err={Marshal.GetLastWin32Error()}" : string.Empty));
    }

    public void Dispose()
    {
        if (_hook != IntPtr.Zero)
        {
            _ = UnhookWindowsHookEx(_hook);
            _hook = IntPtr.Zero;
        }

        GC.SuppressFinalize(this);
    }

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr SetWindowsHookExW(int idHook, LowLevelMouseProc lpfn,
        IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out WindowProbe.RECT lpRect);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);
}
