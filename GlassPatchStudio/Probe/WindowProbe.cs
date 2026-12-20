namespace GlassPatchStudio.Probe;

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using GlassPatchStudio.Core;

/// <summary>
/// Win32-механика Probe-HUD: окно под точкой (с погружением через ChildWindowFromPointEx),
/// инфо о окне, highlight-оверлей, призрачный целёк и черновик правила. Захват — polling
/// через GetAsyncKeyState без SetCapture: перехват мыши не даёт меню открываться.
/// Нормализация класса — порт WndCompat/Tracker/WindowClassUtils.cpp (WinForms/WPF/WinUI).
/// </summary>
internal static class WindowProbe
{
    // Клавиши для polling-захвата (бит 15 GetAsyncKeyState — «нажата»).
    public const int VkLButton = 0x01;
    public const int VkReturn = 0x0D;
    public const int VkEscape = 0x1B;

    private const int GwlStyle = -16;
    private const int GwlExStyle = -20;
    private const uint GaRoot = 2;
    private const uint GaParent = 3;
    private const uint WsChild = 0x40000000;
    private const uint WsPopup = 0x80000000;
    private const uint WsBorder = 0x00800000;
    private const uint WsExTopmost = 0x00000008;
    private const uint WsExToolwindow = 0x00000080;
    private const uint WsExTransparent = 0x00000020;
    private const uint WsExNoactivate = 0x08000000;
    private const uint CwpSkipInvisible = 0x0001;
    private const uint CwpSkipTransparent = 0x0002;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpShowWindow = 0x0040;
    private static readonly IntPtr HwndTopmost = new(-1);
    private const int SwHide = 0;

    private static IntPtr s_highlight;

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    // ------------------------------ курсор/окно ------------------------------

    public static bool GetCursorPos(out POINT pt) => GetCursorPosNative(out pt);

    /// <summary>
    /// Окно под экранным пунктом: WindowFromPoint + погружение в детей
    /// (SKIPINVISIBLE|SKIPTRANSPARENT), точка конвертируется в client на каждом шаге.
    /// </summary>
    public static IntPtr WindowFromPointDeep(POINT screen)
    {
        var hwnd = WindowFromPoint(screen);
        if (hwnd == IntPtr.Zero)
            return IntPtr.Zero;

        var current = hwnd;
        for (var depth = 0; depth < 32; depth++)
        {
            var client = screen;
            if (!ScreenToClient(current, ref client))
                break;
            var child = ChildWindowFromPointEx(current, client,
                CwpSkipInvisible | CwpSkipTransparent);
            if (child == IntPtr.Zero || child == current)
                break;
            current = child;
        }

        return current;
    }

    public static string GetClassName(IntPtr hwnd)
    {
        var sb = new StringBuilder(256);
        return GetClassNameW(hwnd, sb, sb.Capacity) == 0 ? string.Empty : sb.ToString();
    }

    public static uint GetPid(IntPtr hwnd)
    {
        GetWindowThreadProcessId(hwnd, out var pid);
        return pid;
    }

    /// <summary>Нормализация класса — точный порт NormalizeWindowClass (WindowClassUtils.cpp).</summary>
    public static string NormalizeWindowClass(IntPtr hwnd, string? raw = null)
    {
        raw ??= GetClassName(hwnd);
        if (string.IsNullOrEmpty(raw))
            return string.Empty;

        const string winFormsPrefix = "WindowsForms10.";
        if (raw.StartsWith(winFormsPrefix, StringComparison.Ordinal))
        {
            // WindowsForms10.<RealClass>.<version>.<app>.<random> → ".<RealClass>"
            var pos = raw.IndexOf('.', winFormsPrefix.Length);
            if (pos > 0)
                return "." + raw.Substring(winFormsPrefix.Length, pos - winFormsPrefix.Length);
        }

        if (raw.StartsWith("HwndWrapper", StringComparison.Ordinal))
            return "WPF_HwndWrapper";
        if (string.Equals(raw, "ApplicationFrameWindow", StringComparison.Ordinal))
            return "WinUI_Frame";
        return raw;
    }

    /// <summary>Инфо о окне для HUD (raw/нормализованный класс, стили, id, родитель, pid/exe).</summary>
    public static string Describe(IntPtr hwnd)
    {
        var raw = GetClassName(hwnd);
        var normalized = NormalizeWindowClass(hwnd, raw);
        var style = unchecked((uint)(long)GetWindowLongPtr(hwnd, GwlStyle));
        var exStyle = unchecked((uint)(long)GetWindowLongPtr(hwnd, GwlExStyle));
        var ctrlId = GetDlgCtrlID(hwnd);
        var parent = GetAncestor(hwnd, GaParent);
        var parentCls = parent == IntPtr.Zero ? "(нет)" : GetClassName(parent);
        var pid = GetPid(hwnd);
        var exe = ProcessExe(pid);
        var role = GuessRole(hwnd, style);

        var sb = new StringBuilder();
        sb.AppendLine($"Класс (raw):   {raw}");
        sb.AppendLine($"Класс (норм.): {normalized}");
        sb.AppendLine($"Стиль:    0x{style:X8}");
        sb.AppendLine($"Exстиль:  0x{exStyle:X8}");
        sb.AppendLine($"controlId: {ctrlId}");
        sb.AppendLine($"Родитель: {parentCls}");
        sb.AppendLine($"PID: {pid}  EXE: {exe}");
        sb.AppendLine($"Роль (draft): {role}");
        return sb.ToString().TrimEnd();
    }

    /// <summary>Черновик правила: нормализованный класс + угаданный kind + role.</summary>
    public static string BuildRuleDraft(IntPtr hwnd)
    {
        var normalized = NormalizeWindowClass(hwnd);
        var style = unchecked((uint)(long)GetWindowLongPtr(hwnd, GwlStyle));
        return StudioJson.RuleDraft(normalized, GuessKind(normalized, style),
            GuessRole(hwnd, style));
    }

    private static string GuessRole(IntPtr hwnd, uint style)
    {
        if ((style & WsChild) != 0)
            return "control";
        if (GetAncestor(hwnd, GaRoot) == hwnd)
            return "root";
        if ((style & WsPopup) != 0)
            return "popup";
        return "control";
    }

    // Имя ControlKind (паритет enum WindowClassifier.h) по классу; иначе — фолбэки.
    private static readonly Dictionary<string, string> KindByClass = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Button"] = "Button",
        ["Static"] = "Static",
        ["Edit"] = "Edit",
        ["RichEdit20W"] = "RichEdit20W",
        ["RichEdit50W"] = "RichEdit50W",
        ["ListBox"] = "ListBox",
        ["ComboBox"] = "ComboBox",
        ["ComboBoxEx32"] = "ComboBoxEx32",
        ["ListView"] = "ListView",
        ["SysListView32"] = "ListView",
        ["TreeView"] = "TreeView",
        ["SysTreeView32"] = "TreeView",
        ["TabControl"] = "TabControl",
        ["SysTabControl32"] = "TabControl",
        ["ScrollBar"] = "ScrollBar",
        ["msctls_progress32"] = "ProgressBar",
        ["msctls_trackbar32"] = "TrackBar",
        ["msctls_updown32"] = "UpDown",
        ["HeaderControl32"] = "Header",
        ["ToolbarWindow32"] = "ToolBar",
        ["ReBarWindow32"] = "ReBar",
        ["msctls_statusbar32"] = "StatusBar",
        ["ComboLBox"] = "ComboLBox",
        ["DirectUIHWND"] = "DirectUI",
        ["Animate"] = "Animate",
        ["SysDateTimePick32"] = "DateTimePicker",
        ["SysMonthCal32"] = "MonthCal",
    };

    private static string GuessKind(string normalizedClass, uint style)
    {
        var key = normalizedClass.TrimStart('.');
        if (KindByClass.TryGetValue(key, out var kind))
            return kind;
        return (style & WsChild) != 0 ? "GenericContainer" : "NativeTopLevelRoot";
    }

    private static string ProcessExe(uint pid)
    {
        try
        {
            // MainModule?.FileName — путь образа (паттерн RunningProcessCatalog в GlassSettings);
            // бросает при недоступном/чужой битности процессе — тогда "?".
            using var p = Process.GetProcessById((int)pid);
            return p.MainModule?.FileName ?? "?";
        }
        catch
        {
            return "?";
        }
    }

    // ------------------------------ highlight ------------------------------

    /// <summary>Подсветка выбранного окна: Win32 WS_POPUP|WS_BORDER, topmost/toolwindow/transparent.</summary>
    public static void ShowHighlight(IntPtr target)
    {
        if (!GetWindowRect(target, out var rect))
            return;
        var w = rect.Right - rect.Left;
        var h = rect.Bottom - rect.Top;
        if (w <= 0 || h <= 0)
            return;

        if (s_highlight == IntPtr.Zero)
        {
            s_highlight = CreateWindowExW(
                WsExTopmost | WsExToolwindow | WsExTransparent | WsExNoactivate,
                "STATIC",
                string.Empty,
                WsPopup | WsBorder,
                rect.Left, rect.Top, w, h,
                IntPtr.Zero, IntPtr.Zero, GetModuleHandleW(null), IntPtr.Zero);
            if (s_highlight == IntPtr.Zero)
                return;
        }

        // PerMonitorV2 (манифест): координаты GetWindowRect/SetWindowPos — физические px.
        SetWindowPos(s_highlight, HwndTopmost, rect.Left, rect.Top, w, h,
            SwpNoActivate | SwpShowWindow);
    }

    public static void HideHighlight()
    {
        if (s_highlight == IntPtr.Zero)
            return;
        _ = DestroyWindow(s_highlight);
        s_highlight = IntPtr.Zero;
    }

    // ------------------------------ захват (polling) ------------------------------

    /// <summary>Клавиша зажата? Глобально — работает, даже когда фокус в другом окне.</summary>
    public static bool IsKeyDown(int vKey) => (GetAsyncKeyState(vKey) & 0x8000) != 0;

    /// <summary>Рабочий стол (guard-лист Classify): бросок целёка сюда = отмена.</summary>
    public static bool IsCancelTarget(IntPtr hwnd)
    {
        var cls = GetClassName(hwnd);
        return cls is "Progman" or "WorkerW";
    }

    // ------------------------------ призрачный целёк ------------------------------

    private const int SsCenter = 0x00000001;
    private const int WmSetFont = 0x0030;

    private static IntPtr s_sight;
    private static IntPtr s_sightFont;

    /// <summary>
    /// Призрачный «+» под курсором во время drag-захвата: WS_EX_TRANSPARENT — клики
    /// проходят сквозь, WindowFromPoint/ChildWindowFromPointEx его не видят.
    /// </summary>
    public static void MoveSight(int screenX, int screenY)
    {
        if (s_sight == IntPtr.Zero)
        {
            s_sight = CreateWindowExW(
                WsExTopmost | WsExToolwindow | WsExTransparent | WsExNoactivate,
                "STATIC",
                "+",
                WsPopup | SsCenter,
                0, 0, 36, 36,
                IntPtr.Zero, IntPtr.Zero, GetModuleHandleW(null), IntPtr.Zero);
            if (s_sight == IntPtr.Zero)
                return;

            if (s_sightFont == IntPtr.Zero)
            {
                // Один шрифт на процесс: жирный «+» по центру окна 36×36.
                s_sightFont = CreateFontW(
                    -28, 0, 0, 0, 700, 0, 0, 0,
                    1 /*DEFAULT_CHARSET*/, 0, 0, 4 /*ANTIALIASED_QUALITY*/, 0,
                    "Segoe UI");
            }

            if (s_sightFont != IntPtr.Zero)
                _ = SendMessageW(s_sight, WmSetFont, s_sightFont, IntPtr.Zero);
        }

        _ = SetWindowPos(s_sight, HwndTopmost, screenX - 18, screenY - 18, 0, 0,
            SwpNoActivate | SwpShowWindow);
    }

    public static void HideSight()
    {
        if (s_sight == IntPtr.Zero)
            return;
        _ = DestroyWindow(s_sight);
        s_sight = IntPtr.Zero;
    }

    // ------------------------------ P/Invoke ------------------------------

    [DllImport("user32.dll", EntryPoint = "GetCursorPos")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPosNative(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(POINT point);

    [DllImport("user32.dll")]
    private static extern IntPtr ChildWindowFromPointEx(IntPtr hWndParent, POINT pt, uint uFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ScreenToClient(IntPtr hWnd, ref POINT lpPoint);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    // Каноничный паттерн: на x86 GetWindowLongPtrW недоступен как экспорт.
    private static IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex) =>
        IntPtr.Size == 8
            ? GetWindowLongPtr64(hWnd, nIndex)
            : new IntPtr(GetWindowLong32(hWnd, nIndex));

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong32(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern int GetDlgCtrlID(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hWnd, uint gaFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowExW(uint dwExStyle, string lpClassName,
        string lpWindowName, uint dwStyle, int x, int y, int nWidth, int nHeight,
        IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter,
        int x, int y, int cx, int cy, uint uFlags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode, EntryPoint = "CreateFontW")]
    private static extern IntPtr CreateFontW(int cHeight, int cWidth, int cEscapement,
        int cOrientation, int cWeight, int cItalic, int cUnderline, int cStrikeOut,
        int cCharSet, int cOutPrecision, int cClipPrecision, int cQuality,
        int cPitchAndFamily, string pszFacename);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "SendMessageW")]
    private static extern IntPtr SendMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
}
