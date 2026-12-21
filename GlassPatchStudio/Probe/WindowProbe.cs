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

    /// <summary>Короткое описание окна для логов диагностики (без Process — дёшево для тиков).</summary>
    public static string Short(IntPtr hwnd) =>
        hwnd == IntPtr.Zero
            ? "(нет)"
            : $"0x{hwnd.ToInt64():X} cls={GetClassName(hwnd)} pid={GetPid(hwnd)}";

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

    // ------------------------------ highlight (слоистое окно) ------------------------------

    // WS_EX_LAYERED — «многослойное окно» (MSDN): UpdateLayeredWindow даёт
    // поэлементную альфу, поэтому шторочка ПОЛНОСТЬЮ прозрачна внутри (alpha 0)
    // и видна только цветная рамка выделения вокруг объекта под целиком.
    private const uint WsExLayered = 0x00080000;
    private const uint UlwAlpha = 0x00000002;
    private const byte AcSrcOver = 0x00;
    private const byte AcSrcAlpha = 0x01;
    private const int HlBorderPx = 3;

    // Рамка выделения: акцентный синий, альфа 0xC8 — читается на светлом и тёмном.
    private const byte HlAlpha = 0xC8;
    private const byte HlRed = 0x4C;
    private const byte HlGreen = 0x8D;
    private const byte HlBlue = 0xFF;

    private static IntPtr s_highlight;
    private static IntPtr s_memDc;
    private static IntPtr s_bitmap;
    private static IntPtr s_bits;
    private static int s_hlWidth;
    private static int s_hlHeight;

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public int BiSize;
        public int BiWidth;
        public int BiHeight;
        public short BiPlanes;
        public short BiBitCount;
        public int BiCompression;
        public int BiSizeImage;
        public int BiXPelsPerMeter;
        public int BiYPelsPerMeter;
        public int BiClrUsed;
        public int BiClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER BmiHeader;
        public uint BmiColor0; // подложка под colors[1]: для 32bpp BI_RGB не читается
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BLENDFUNCTION
    {
        public byte BlendOp;
        public byte BlendFlags;
        public byte SourceConstantAlpha;
        public byte AlphaFormat;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE
    {
        public int Cx;
        public int Cy;
    }

    /// <summary>
    /// Шторочка-выделение: многослойное окно (WS_EX_LAYERED + UpdateLayeredWindow,
    /// premultiplied BGRA) — непрозрачная рамка 3px, всё внутри прозрачно:
    /// объект под целиком виден сквозь шторочку и обведён рамкой выделения.
    /// </summary>
    public static void ShowHighlight(IntPtr target)
    {
        if (!GetWindowRect(target, out var rect))
            return;
        var w = rect.Right - rect.Left;
        var h = rect.Bottom - rect.Top;
        if (w <= 0 || h <= 0)
            return;

        var created = false;
        if (s_highlight == IntPtr.Zero)
        {
            // Класс «STATIC» годится: содержимое задаёт только UpdateLayeredWindow.
            s_highlight = CreateWindowExW(
                WsExLayered | WsExTopmost | WsExToolwindow | WsExTransparent | WsExNoactivate,
                "STATIC",
                string.Empty,
                WsPopup,
                0, 0, 0, 0,
                IntPtr.Zero, IntPtr.Zero, GetModuleHandleW(null), IntPtr.Zero);
            if (s_highlight == IntPtr.Zero)
                return;
            created = true;
        }

        var rebuilt = false;
        if (s_bitmap == IntPtr.Zero || w != s_hlWidth || h != s_hlHeight)
            rebuilt = RebuildHighlightImage(w, h);

        if (!rebuilt && !created)
        {
            // Размер тот же — только перенос, без переблита содержимого.
            // PerMonitorV2 (манифест): координаты GetWindowRect/SetWindowPos — физические px.
            _ = SetWindowPos(s_highlight, HwndTopmost, rect.Left, rect.Top, 0, 0,
                SwpNoActivate | SwpShowWindow);
            return;
        }

        var hdcWnd = GetDC(s_highlight);
        var dst = new POINT { X = rect.Left, Y = rect.Top };
        var src = new POINT { X = 0, Y = 0 };
        var size = new SIZE { Cx = w, Cy = h };
        var blend = new BLENDFUNCTION
        {
            BlendOp = AcSrcOver,
            BlendFlags = 0,
            SourceConstantAlpha = 0xFF,
            AlphaFormat = AcSrcAlpha, // premultiplied — паттерн альфа-вывода репо
        };
        _ = UpdateLayeredWindow(s_highlight, hdcWnd, ref dst, ref size,
            s_memDc, ref src, 0, ref blend, UlwAlpha);
        _ = ReleaseDC(s_highlight, hdcWnd);
        _ = SetWindowPos(s_highlight, HwndTopmost, rect.Left, rect.Top, 0, 0,
            SwpNoActivate | SwpShowWindow);
    }

    public static void HideHighlight()
    {
        if (s_highlight != IntPtr.Zero)
        {
            _ = DestroyWindow(s_highlight);
            s_highlight = IntPtr.Zero;
        }

        DeleteHighlightImage();
    }

    /// <summary>DIB 32bpp (top-down) + DC; содержимое — premultiplied BGRA-пиксели.</summary>
    private static bool RebuildHighlightImage(int w, int h)
    {
        DeleteHighlightImage();

        var hdcScreen = GetDC(IntPtr.Zero);
        if (hdcScreen == IntPtr.Zero)
            return false;
        s_memDc = CreateCompatibleDC(hdcScreen);
        _ = ReleaseDC(IntPtr.Zero, hdcScreen);
        if (s_memDc == IntPtr.Zero)
            return false;

        var bmi = new BITMAPINFO
        {
            BmiHeader = new BITMAPINFOHEADER
            {
                BiSize = 40,
                BiWidth = w,
                BiHeight = -h, // top-down: строка 0 — верх рамки
                BiPlanes = 1,
                BiBitCount = 32,
                BiCompression = 0, // BI_RGB
            },
        };
        s_bitmap = CreateDIBSection(s_memDc, ref bmi, 0, out s_bits, IntPtr.Zero, 0);
        if (s_bitmap == IntPtr.Zero || s_bits == IntPtr.Zero)
        {
            DeleteHighlightImage();
            return false;
        }

        _ = SelectObject(s_memDc, s_bitmap);
        var pixels = BuildFramePixels(w, h);
        Marshal.Copy(pixels, 0, s_bits, pixels.Length);
        s_hlWidth = w;
        s_hlHeight = h;
        return true;
    }

    private static void DeleteHighlightImage()
    {
        // DC — до DIB: удаление DC снимает выборку битмапа из контекста.
        if (s_memDc != IntPtr.Zero)
        {
            _ = DeleteDC(s_memDc);
            s_memDc = IntPtr.Zero;
        }

        if (s_bitmap != IntPtr.Zero)
        {
            _ = DeleteObject(s_bitmap);
            s_bitmap = IntPtr.Zero;
        }

        s_bits = IntPtr.Zero;
        s_hlWidth = 0;
        s_hlHeight = 0;
    }

    /// <summary>
    /// Пиксели шторочки: прозрачная заливка (все байты 0) + рамка 3px в
    /// premultiplied BGRA — альфа-канал читает UpdateLayeredWindow (AC_SRC_ALPHA).
    /// </summary>
    private static byte[] BuildFramePixels(int w, int h)
    {
        var buf = new byte[w * h * 4];
        byte a = HlAlpha;
        byte r = (byte)(HlRed * a / 255);
        byte g = (byte)(HlGreen * a / 255);
        byte b = (byte)(HlBlue * a / 255);
        uint px = (uint)(a << 24 | b << 16 | g << 8 | r); // BGRA little-endian
        int t = HlBorderPx;

        for (int x = 0; x < w; x++)
        {
            for (int y = 0; y < t; y++)
            {
                WriteFramePixel(buf, w, x, y, px);
                if (h - 1 - y >= t)
                    WriteFramePixel(buf, w, x, h - 1 - y, px);
            }
        }

        for (int y = t; y < h - t; y++)
        {
            for (int x = 0; x < t; x++)
            {
                WriteFramePixel(buf, w, x, y, px);
                if (w - 1 - x >= t)
                    WriteFramePixel(buf, w, w - 1 - x, y, px);
            }
        }

        return buf;
    }

    private static void WriteFramePixel(byte[] buf, int width, int x, int y, uint px)
    {
        int o = (y * width + x) * 4;
        buf[o] = (byte)px;
        buf[o + 1] = (byte)(px >> 8);
        buf[o + 2] = (byte)(px >> 16);
        buf[o + 3] = (byte)(px >> 24);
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

    // ------------------------------ призрачный целик (слоистое окно) ------------------------------

    private static IntPtr s_sight;
    private static IntPtr s_sightMemDc;
    private static IntPtr s_sightBitmap;
    private static IntPtr s_sightBits;

    private const int SightSize = 36;
    private const int SightBarHalf = 2; // полутолщина луча «+» (полоса 5px)
    private const int SightArm = 14;    // полудлина луча

    /// <summary>
    /// Призрачный целик «+» под курсором во время переноса: многослойное окно
    /// (WS_EX_LAYERED + UpdateLayeredWindow), пиксели считаются аналитически —
    /// только полосы «+» непрозрачны, фон alpha 0. WS_EX_TRANSPARENT — клики
    /// проходят сквозь, WindowFromPoint/ChildWindowFromPointEx его не видят.
    /// </summary>
    public static void MoveSight(int screenX, int screenY)
    {
        var created = false;
        if (s_sight == IntPtr.Zero)
        {
            s_sight = CreateWindowExW(
                WsExLayered | WsExTopmost | WsExToolwindow | WsExTransparent | WsExNoactivate,
                "STATIC",
                string.Empty,
                WsPopup,
                0, 0, 0, 0,
                IntPtr.Zero, IntPtr.Zero, GetModuleHandleW(null), IntPtr.Zero);
            if (s_sight == IntPtr.Zero)
                return;
            created = true;
        }

        var rebuilt = false;
        if (s_sightBitmap == IntPtr.Zero)
            rebuilt = RebuildSightImage();

        var x = screenX - SightSize / 2;
        var y = screenY - SightSize / 2;
        if (!rebuilt && !created)
        {
            _ = SetWindowPos(s_sight, HwndTopmost, x, y, 0, 0,
                SwpNoActivate | SwpShowWindow);
            return;
        }

        var hdcWnd = GetDC(s_sight);
        var dst = new POINT { X = x, Y = y };
        var src = new POINT { X = 0, Y = 0 };
        var size = new SIZE { Cx = SightSize, Cy = SightSize };
        var blend = new BLENDFUNCTION
        {
            BlendOp = AcSrcOver,
            BlendFlags = 0,
            SourceConstantAlpha = 0xFF,
            AlphaFormat = AcSrcAlpha,
        };
        var ulwOk = UpdateLayeredWindow(s_sight, hdcWnd, ref dst, ref size,
            s_sightMemDc, ref src, 0, ref blend, UlwAlpha);
        if (!ulwOk)
        {
            // Fallback: ULW не встал — показываем окно сплошной заливкой (SLWA)
            // с текстом «+», чтобы целик хотя бы был виден и двигался.
            _ = SetLayeredWindowAttributes(s_sight, 0x00FFFFFF, 0xFF, LwaAlpha);
            _ = SetWindowTextW(s_sight, "+");
        }

        _ = ReleaseDC(s_sight, hdcWnd);
        _ = SetWindowPos(s_sight, HwndTopmost, x, y, 0, 0,
            SwpNoActivate | SwpShowWindow);
    }

    public static void HideSight()
    {
        if (s_sight != IntPtr.Zero)
        {
            _ = DestroyWindow(s_sight);
            s_sight = IntPtr.Zero;
        }

        DeleteSightImage();
    }

    /// <summary>DIB 36×36 + аналитические пиксели «+» (premultiplied BGRA).</summary>
    private static bool RebuildSightImage()
    {
        DeleteSightImage();

        var hdcScreen = GetDC(IntPtr.Zero);
        if (hdcScreen == IntPtr.Zero)
            return false;
        s_sightMemDc = CreateCompatibleDC(hdcScreen);
        _ = ReleaseDC(IntPtr.Zero, hdcScreen);
        if (s_sightMemDc == IntPtr.Zero)
            return false;

        var bmi = new BITMAPINFO
        {
            BmiHeader = new BITMAPINFOHEADER
            {
                BiSize = 40,
                BiWidth = SightSize,
                BiHeight = -SightSize,
                BiPlanes = 1,
                BiBitCount = 32,
                BiCompression = 0,
            },
        };
        s_sightBitmap = CreateDIBSection(s_sightMemDc, ref bmi, 0, out s_sightBits, IntPtr.Zero, 0);
        if (s_sightBitmap == IntPtr.Zero || s_sightBits == IntPtr.Zero)
        {
            DeleteSightImage();
            return false;
        }

        _ = SelectObject(s_sightMemDc, s_sightBitmap);
        var pixels = BuildSightPixels();
        Marshal.Copy(pixels, 0, s_sightBits, pixels.Length);
        return true;
    }

    private static void DeleteSightImage()
    {
        if (s_sightMemDc != IntPtr.Zero)
        {
            _ = DeleteDC(s_sightMemDc);
            s_sightMemDc = IntPtr.Zero;
        }

        if (s_sightBitmap != IntPtr.Zero)
        {
            _ = DeleteObject(s_sightBitmap);
            s_sightBitmap = IntPtr.Zero;
        }

        s_sightBits = IntPtr.Zero;
    }

    /// <summary>Пиксели «+»: полосы цвета выделения, фон полностью прозрачен (0).</summary>
    private static byte[] BuildSightPixels()
    {
        var buf = new byte[SightSize * SightSize * 4];
        byte a = HlAlpha;
        byte r = (byte)(HlRed * a / 255);
        byte g = (byte)(HlGreen * a / 255);
        byte b = (byte)(HlBlue * a / 255);
        uint px = (uint)(a << 24 | b << 16 | g << 8 | r);
        int c = SightSize / 2;

        for (int y = 0; y < SightSize; y++)
        {
            for (int x = 0; x < SightSize; x++)
            {
                bool vertical = Math.Abs(x - c) <= SightBarHalf && Math.Abs(y - c) <= SightArm;
                bool horizontal = Math.Abs(y - c) <= SightBarHalf && Math.Abs(x - c) <= SightArm;
                if (!vertical && !horizontal)
                    continue;

                int o = (y * SightSize + x) * 4;
                buf[o] = (byte)px;
                buf[o + 1] = (byte)(px >> 8);
                buf[o + 2] = (byte)(px >> 16);
                buf[o + 3] = (byte)(px >> 24);
            }
        }

        return buf;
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

    /// <summary>Клиентские координаты (физ. px) → экранные; для прямоугольника пада-целика.</summary>
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool ClientToScreen(IntPtr hWnd, ref POINT lpPoint);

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

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst,
        ref SIZE psize, IntPtr hdcSrc, ref POINT pptSrc, uint crKey,
        ref BLENDFUNCTION pblend, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFO pbmi, uint iUsage,
        out IntPtr ppvBits, IntPtr hSection, uint dwOffset);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hObject);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadCursorW(IntPtr hInstance, IntPtr lpCursorName);

    [DllImport("user32.dll")]
    private static extern IntPtr SetCursor(IntPtr hCursor);

    /// <summary>Копия курсора (handle не общий — обязателен для SetSystemCursor).</summary>
    [DllImport("user32.dll")]
    private static extern IntPtr CopyIcon(IntPtr hIcon);

    /// <summary>
    /// Заменяет системный курсор (OCR-слот) на hcur ГЛОБАЛЬНО на всю сессию;
    /// handle hcur при этом уничтожается — передавать свежую копию.
    /// </summary>
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetSystemCursor(IntPtr hcur, uint id);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint crKey,
        byte bAlpha, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowTextW(IntPtr hWnd, string lpString);

    // ------------------------------ курсор переноса ------------------------------

    private const uint IdcArrow = 32512;
    private const uint IdcCross = 32515;
    private const uint OcrNormal = 32512; // слот системной стрелки для SetSystemCursor
    private const uint LwaAlpha = 0x00000002;

    private static IntPtr s_savedArrow;
    private static bool s_systemCross;
    private static bool s_exitHooked;

    /// <summary>
    /// Курсор во время переноса — крестик; по завершении — стрелка. Как в
    /// референсной AutoIt-реализации (IngeneringMode: _SetCursor/_RestoreCursors):
    /// стрелка подменяется СИСТЕМНО (SetSystemCursor), поэтому WM_SETCURSOR от
    /// окон под курсором уже ставит крестик — без мерцания. SetCursor на каждом
    /// тике — подстраховка для окон с собственными курсорами (рука и т.п.).
    /// SetSystemCursor уничтожает переданный handle — каждый раз свежая
    /// копия (CopyIcon); исходная стрелка сохраняется копией до первой подмены.
    /// Подстраховка восстановления — ProcessExit (смерть процесса посреди переноса).
    /// </summary>
    public static void SetDragCursor(bool cross)
    {
        if (!s_exitHooked)
        {
            s_exitHooked = true;
            AppDomain.CurrentDomain.ProcessExit += (_, _) => SetDragCursor(false);
        }

        if (cross)
        {
            if (!s_systemCross)
            {
                // Копия ДО подмены: LoadCursor(OCR_NORMAL) после подмены вернул бы крестик.
                if (s_savedArrow == IntPtr.Zero)
                    s_savedArrow = CopyIcon(LoadCursorW(IntPtr.Zero, new IntPtr(IdcArrow)));
                _ = SetSystemCursor(CopyIcon(LoadCursorW(IntPtr.Zero, new IntPtr(IdcCross))), OcrNormal);
                s_systemCross = true;
                ProbeLog.Drag("курсор: системная стрелка → крестик");
            }

            _ = SetCursor(LoadCursorW(IntPtr.Zero, new IntPtr(IdcCross)));
        }
        else
        {
            if (s_systemCross)
            {
                if (s_savedArrow != IntPtr.Zero)
                    _ = SetSystemCursor(CopyIcon(s_savedArrow), OcrNormal);
                s_systemCross = false;
                ProbeLog.Drag("курсор: крестик → системная стрелка");
            }

            _ = SetCursor(LoadCursorW(IntPtr.Zero, new IntPtr(IdcArrow)));
        }
    }
}
