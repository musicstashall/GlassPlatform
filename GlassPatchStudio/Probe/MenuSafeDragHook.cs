namespace GlassPatchStudio.Probe;

using System.Runtime.InteropServices;

/// <summary>
/// Перехват мыши (WH_MOUSE_LL) для захвата целика при ОТКРЫТОМ меню.
///
/// Обоснование хука (в репо хуки ставятся только по обоснованию, прецедент
/// WH_GETMESSAGE в WndCompat/Tracker/WinEventHandler.cpp): меню во время
/// TrackPopupMenu держит capture и фокус — клик по нашему HUD без перехвата
/// доходит до меню и закрывает его. Хук видит WM_LBUTTONDOWN раньше
/// диспетчеризации: если открыто меню (класс #32768) и клик пришёлся на HUD —
/// down поглощается, меню его не видит, остаётся открытым и с фокусом; up при
/// завершении переноса тоже поглощается. Так выполняется поток «открыл меню →
/// схватил целик → бросил → анализ → меню цело и с фокусом». Без открытого
/// меню хук пропускает всё насквозь — захват идёт штатным PointerPressed пада.
/// Каждый физический WM_LBUTTONUP дополнительно доносится в ProbeHudWindow
/// (released): отпускание — авторитетное завершение броска, независимое от
/// GetAsyncKeyState-поллинга.
///
/// Таймаут: колбэк обязан вернуться быстрее HKCU\Control Panel\Desktop\
/// LowLevelHooksTimeout (REG_DWORD, мс; на Windows 10 1709+ потолок 1000 мс) —
/// иначе система МОЛЧА снимает хук, недетектируемо для приложения. Поэтому
/// в колбэке нет WindowFromPoint (синхронный кросс-процессный WM_NCHITTEST —
/// типичный убийца таймаута на занятом окне): границы HUD читаются через
/// GetWindowRect собственного окна. Снятие по таймауту восстанавливает
/// watchdog: ProbeHudWindow переустанавливает хук каждые 5 с (Reinstall).
/// </summary>
internal sealed class MenuSafeDragHook : IDisposable
{
    private const int WhMouseLl = 14;
    private const int WmLButtonDown = 0x0201;
    private const int WmLButtonUp = 0x0202;

    private readonly IntPtr _hud;
    private readonly Action _grabbed;
    private readonly Action? _released;

    /// <summary>Живая ссылка на колбэк: иначе GC вычистит его до вызова системой.</summary>
    private readonly LowLevelMouseProc _proc;

    private IntPtr _hook;
    private bool _hookDrag;

    private delegate IntPtr LowLevelMouseProc(int nCode, IntPtr wParam, IntPtr lParam);

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct MsllHookStruct
    {
        public WindowProbe.POINT Pt;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public IntPtr DwExtraInfo;
    }

    public MenuSafeDragHook(IntPtr hud, Action grabbed, Action? released = null)
    {
        _hud = hud;
        _grabbed = grabbed;
        _released = released;
        _proc = HookCallback;
        _hook = SetWindowsHookExW(WhMouseLl, _proc, GetModuleHandleW(null), 0);
    }

    /// <summary>Хук встал? Если нет — работает только PointerPressed-путь (без меню).</summary>
    public bool IsInstalled => _hook != IntPtr.Zero;

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var msg = (int)wParam;
            if (msg == WmLButtonDown)
            {
                var pt = Marshal.PtrToStructure<MsllHookStruct>(lParam).Pt;
                if (IsMenuOpen() && IsOverHud(pt))
                {
                    _hookDrag = true;
                    // Меню не получает ни down, ни смены фокуса — старт переноса.
                    _grabbed();
                    return (IntPtr)1;
                }
            }
            else if (msg == WmLButtonUp)
            {
                if (_hookDrag)
                {
                    _hookDrag = false;
                    // Бросок: up поглощается — меню остаётся открытым и с фокусом.
                    _released?.Invoke();
                    return (IntPtr)1;
                }

                // Обычный режим: up проходит насквозь, но завершение броска
                // доносим в любом случае (ProbeHudWindow сам решает, тянется ли перенос).
                _released?.Invoke();
            }
        }

        return CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    /// <summary>
    /// Клик внутри HUD? GetWindowRect собственного окна — win32k-чтение без
    /// сообщений; WindowFromPoint в LL-колбэке шлёт синхронный кросс-процессный
    /// WM_NCHITTEST и может зависнуть на занятом окне → превышение
    /// LowLevelHooksTimeout → система молча снимает хук.
    /// </summary>
    private bool IsOverHud(WindowProbe.POINT pt)
    {
        if (!GetWindowRect(_hud, out var rect))
            return false;
        return pt.X >= rect.Left && pt.X < rect.Right &&
               pt.Y >= rect.Top && pt.Y < rect.Bottom;
    }

    /// <summary>Открыто ли хоть одно меню: top-level окна класса #32768 (MenuClass).</summary>
    private static bool IsMenuOpen()
    {
        var found = false;
        EnumWindows((hwnd, _) =>
        {
            // Внимание: `_` здесь — параметр лямбды (IntPtr), не discard.
            if (IsWindowVisible(hwnd) && WindowProbe.GetClassName(hwnd) == "#32768")
            {
                found = true;
                return false;
            }

            return true;
        }, IntPtr.Zero);
        return found;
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

        if (_hook != IntPtr.Zero)
        {
            // Старый handle может быть уже молча снят системой — Unhook
            // вернёт false, это безопасно.
            _ = UnhookWindowsHookEx(_hook);
            _hook = IntPtr.Zero;
        }

        _hook = SetWindowsHookExW(WhMouseLl, _proc, GetModuleHandleW(null), 0);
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

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hWnd);
}
