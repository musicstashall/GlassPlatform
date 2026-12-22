using System.Collections.Concurrent;
using System.Text;

namespace GlassUIStudio.Services;

public sealed class WindowElement
{
    public IntPtr Hwnd { get; init; }
    public string ClassName { get; init; } = "";
    public string Title { get; init; } = "";
    public uint ProcessId { get; init; }
    public string ExeName { get; init; } = "";
    public string ProcessArch { get; init; } = "x64";
    public NativeMethods.RECT Rect { get; init; }
    public NativeMethods.RECT HighlightRect { get; init; }
    public IntPtr RootOwnerHwnd { get; init; }
    public bool IsPopup { get; init; }
    // Captured at lock time so the rule can be edited after the popup HWND closes.
    public uint Style { get; init; }
    public string ParentClassName { get; init; } = "";
    public string DisplayName => ClassName;
}

public sealed class WindowNode
{
    public IntPtr Hwnd { get; init; }
    public string ClassName { get; init; } = "";
    public string Title { get; init; } = "";
    public string Subtitle { get; init; } = "";
    public bool IsPopup { get; init; }
    public WindowNode? Parent { get; init; }
    public List<WindowNode> Children { get; } = [];

    // Глиф состояния (этап 3): платформа / патч / неклассифицирован / заблокирован.
    // Выставляется студией при построении дерева; пусто — без значка.
    public string StateGlyph { get; set; } = "";

    public string Header => string.IsNullOrWhiteSpace(Title) ? ClassName : $"{ClassName} — {Title}";
    public string Detail
    {
        get
        {
            var hex = "0x" + Hwnd.ToInt64().ToString("X");
            return string.IsNullOrEmpty(Subtitle) ? hex : $"{hex} · {Subtitle}";
        }
    }

    // Default TreeView item content is rendered through ToString(); using plain text
    // here avoids WinUI runtime-binding data-context pitfalls (empty nodes).
    public override string ToString() => string.IsNullOrEmpty(StateGlyph)
        ? $"{Header}   {Detail}"
        : $"{StateGlyph} {Header}   {Detail}";
}

public static class WindowProbe
{
    private const int MaxNodes = 2000;

    public static string ClassNameOf(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
            return "";
        var buffer = new StringBuilder(256);
        return NativeMethods.GetClassNameW(hwnd, buffer, buffer.Capacity) > 0 ? buffer.ToString() : "";
    }

    public static string TitleOf(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
            return "";
        var buffer = new StringBuilder(512);
        return NativeMethods.GetWindowTextW(hwnd, buffer, buffer.Capacity) > 0 ? buffer.ToString() : "";
    }

    public static bool IsOwnWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
            return false;
        NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
        return pid == (uint)Environment.ProcessId;
    }

    public static IntPtr RootOwnerOf(IntPtr hwnd)
    {
        var root = NativeMethods.GetAncestor(hwnd, NativeMethods.GA_ROOTOWNER);
        if (root == IntPtr.Zero)
            root = NativeMethods.GetAncestor(hwnd, NativeMethods.GA_ROOT);
        return root == IntPtr.Zero ? hwnd : root;
    }

    public static bool HasChildWindows(IntPtr hwnd) =>
        hwnd != IntPtr.Zero && NativeMethods.GetWindow(hwnd, NativeMethods.GW_CHILD) != IntPtr.Zero;

    public static string ProcessExeOf(uint pid)
    {
        var handle = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (handle == IntPtr.Zero)
            return "";
        try
        {
            var buffer = new StringBuilder(32768);
            uint size = (uint)buffer.Capacity;
            if (!NativeMethods.QueryFullProcessImageNameW(handle, 0, buffer, ref size))
                return "";
            var path = buffer.ToString(0, (int)size);
            return Path.GetFileName(path);
        }
        finally
        {
            NativeMethods.CloseHandle(handle);
        }
    }

    private static readonly ConcurrentDictionary<uint, string> ArchCache = new();

    public static string ProcessArchOf(uint pid)
    {
        if (ArchCache.TryGetValue(pid, out var cached))
            return cached;
        var fallback = Environment.Is64BitProcess ? "x64" : "x86";
        string arch;
        var handle = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (handle == IntPtr.Zero)
        {
            arch = fallback;
        }
        else
        {
            try
            {
                if (!NativeMethods.IsWow64Process2(handle, out var processMachine, out var nativeMachine))
                    arch = fallback;
                else if (nativeMachine == 0x014C)
                    arch = "x86";
                else
                    arch = processMachine == 0 ? "x64" : "x86";
            }
            finally
            {
                NativeMethods.CloseHandle(handle);
            }
        }
        if (ArchCache.Count > 4096)
            ArchCache.Clear();
        ArchCache[pid] = arch;
        return arch;
    }

    public static bool MatchesStudioArch(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
            return false;
        NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
        return pid != 0 && string.Equals(ProcessArchOf(pid), PatchPaths.Arch, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsPopupWindow(IntPtr hwnd, uint style, string className)
    {
        if ((style & NativeMethods.WS_CHILD) != 0)
            return false;
        if (NativeMethods.GetWindow(hwnd, NativeMethods.GW_OWNER) != IntPtr.Zero)
            return true;
        if (className.Equals("#32768", StringComparison.OrdinalIgnoreCase) ||
            className.Equals("tooltips_class32", StringComparison.OrdinalIgnoreCase))
            return true;
        return NativeMethods.GetAncestor(hwnd, NativeMethods.GA_ROOT) != hwnd;
    }

    public static NativeMethods.RECT WindowRect(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !NativeMethods.IsWindow(hwnd))
            return default;
        var root = NativeMethods.GetAncestor(hwnd, NativeMethods.GA_ROOT);
        if (root == hwnd &&
            NativeMethods.DwmGetWindowAttribute(hwnd, NativeMethods.DWMWA_EXTENDED_FRAME_BOUNDS,
                out var frame, System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.RECT>()) == 0)
        {
            return frame;
        }
        NativeMethods.GetWindowRect(hwnd, out var rect);
        return rect;
    }

    public static WindowElement Describe(IntPtr hwnd)
    {
        var style = (uint)NativeMethods.GetWindowLong32(hwnd, NativeMethods.GWL_STYLE);
        NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
        var cls = ClassNameOf(hwnd);
        var rect = WindowRect(hwnd);
        var rootOwner = RootOwnerOf(hwnd);
        var isPopup = IsPopupWindow(hwnd, style, cls);
        return new WindowElement
        {
            Hwnd = hwnd,
            ClassName = cls,
            Title = TitleOf(hwnd),
            ProcessId = pid,
            ExeName = ProcessExeOf(pid),
            ProcessArch = ProcessArchOf(pid),
            Rect = rect,
            HighlightRect = rect,
            RootOwnerHwnd = rootOwner,
            IsPopup = isPopup,
            Style = style,
            ParentClassName = ClassNameOf(NativeMethods.GetParent(hwnd)),
        };
    }

    public static WindowNode BuildTree(IntPtr rootOwner, IntPtr selectedHwnd)
    {
        var root = rootOwner != IntPtr.Zero ? rootOwner : selectedHwnd;
        var node = BuildNode(root, null, selectedHwnd, new HashSet<IntPtr>(), null, 0);
        return node ?? new WindowNode { Hwnd = root, ClassName = ClassNameOf(root) };
    }

    private static WindowNode? BuildNode(IntPtr hwnd, WindowNode? parent, IntPtr selectedHwnd,
        HashSet<IntPtr> added, Dictionary<IntPtr, List<IntPtr>>? ownedPopups, int depth)
    {
        if (hwnd == IntPtr.Zero || !NativeMethods.IsWindow(hwnd) || added.Count >= MaxNodes ||
            depth > 64 || !added.Add(hwnd))
        {
            return null;
        }

        if (depth > 0 && !NativeMethods.IsWindowVisible(hwnd) && hwnd != selectedHwnd)
            return null;

        var cls = ClassNameOf(hwnd);
        var style = (uint)NativeMethods.GetWindowLong32(hwnd, NativeMethods.GWL_STYLE);
        var root = NativeMethods.GetAncestor(hwnd, NativeMethods.GA_ROOT);
        var node = new WindowNode
        {
            Hwnd = hwnd,
            ClassName = cls,
            Title = TitleOf(hwnd),
            IsPopup = IsPopupWindow(hwnd, style, cls),
            Parent = parent,
        };

        foreach (var child in DirectChildren(hwnd))
        {
            var childNode = BuildNode(child, node, selectedHwnd, added, ownedPopups, depth + 1);
            if (childNode is not null)
                node.Children.Add(childNode);
        }

        // Popup-меню и дропдауны не являются WS_CHILD: показываем их веткой под владельцем.
        if (depth <= 32)
        {
            ownedPopups ??= CollectOwnedPopups(root, added);
            if (ownedPopups.TryGetValue(hwnd, out var popups))
            {
                foreach (var popup in popups)
                {
                    var popupNode = BuildNode(popup, node, selectedHwnd, added, ownedPopups, depth + 1);
                    if (popupNode is not null)
                        node.Children.Add(popupNode);
                }
            }
        }
        return node;
    }

    private static IEnumerable<IntPtr> DirectChildren(IntPtr hwnd)
    {
        var result = new List<IntPtr>();
        for (var child = NativeMethods.GetWindow(hwnd, NativeMethods.GW_CHILD);
             child != IntPtr.Zero;
             child = NativeMethods.GetWindow(child, NativeMethods.GW_HWNDNEXT))
        {
            result.Add(child);
        }
        return result;
    }

    private static Dictionary<IntPtr, List<IntPtr>> CollectOwnedPopups(IntPtr root, HashSet<IntPtr> added)
    {
        var map = new Dictionary<IntPtr, List<IntPtr>>();
        NativeMethods.GetWindowThreadProcessId(root, out var rootPid);
        NativeMethods.EnumWindows((hwnd, _) =>
        {
            if (hwnd == root || added.Contains(hwnd) || !NativeMethods.IsWindowVisible(hwnd) ||
                IsOwnWindow(hwnd) || NativeMethods.GetWindow(hwnd, NativeMethods.GW_OWNER) == IntPtr.Zero)
                return true;
            NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
            if (pid != rootPid)
                return true;
            var owner = NativeMethods.GetWindow(hwnd, NativeMethods.GW_OWNER);
            if (!map.TryGetValue(owner, out var list))
                map[owner] = list = [];
            list.Add(hwnd);
            return true;
        }, IntPtr.Zero);
        return map;
    }

    // Снимок окна в BMP-файл (блок «До/После», этап 3): PrintWindow в DIBSection,
    // пиксели BGRA сверху вниз. Возвращает false при неудаче (окно закрыто,
    // слишком большое, PrintWindow не поддержал).
    public static bool CaptureWindowBmp(IntPtr hwnd, string path)
    {
        StudioLog.Info($"capture begin hwnd=0x{hwnd.ToInt64():X}");
        IntPtr memDc = IntPtr.Zero;
        IntPtr bmp = IntPtr.Zero;
        IntPtr oldObj = IntPtr.Zero;
        try
        {
            if (hwnd == IntPtr.Zero || !NativeMethods.IsWindow(hwnd))
                return false;
            if (!NativeMethods.GetWindowRect(hwnd, out var rect))
                return false;
            var width = rect.Right - rect.Left;
            var height = rect.Bottom - rect.Top;
            if (width <= 0 || height <= 0 || (long)width * height > 16_000_000)
                return false;

            memDc = NativeMethods.CreateCompatibleDC(IntPtr.Zero);
            if (memDc == IntPtr.Zero)
                return false;
            var info = new NativeMethods.BITMAPINFO
            {
                bmiHeader = new NativeMethods.BITMAPINFOHEADER
                {
                    biSize = 40,
                    biWidth = width,
                    biHeight = -height, // top-down: строки в буфере сверху вниз
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0,
                    biSizeImage = (uint)(width * height * 4),
                },
            };
            bmp = NativeMethods.CreateDIBSection(memDc, ref info, 0, out var bits, IntPtr.Zero, 0);
            if (bmp == IntPtr.Zero || bits == IntPtr.Zero)
                return false;
            oldObj = NativeMethods.SelectObject(memDc, bmp);
            if (!NativeMethods.PrintWindow(hwnd, memDc, NativeMethods.PW_RENDERFULLCONTENT))
                return false;

            var pixels = new byte[width * height * 4];
            System.Runtime.InteropServices.Marshal.Copy(bits, pixels, 0, pixels.Length);
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read))
            using (var writer = new BinaryWriter(fs))
            {
                var pixelBytes = (uint)(width * height * 4);
                writer.Write((byte)'B');
                writer.Write((byte)'M');
                writer.Write(14u + 40u + pixelBytes);
                writer.Write(0u);
                writer.Write(54u);
                writer.Write(40u);
                writer.Write(width);
                writer.Write(-height);
                writer.Write((ushort)1);
                writer.Write((ushort)32);
                writer.Write(0u);
                writer.Write(pixelBytes);
                writer.Write(0);
                writer.Write(0);
                writer.Write(0u);
                writer.Write(0u);
                writer.Write(pixels);
            }
            StudioLog.Info($"capture written {width}x{height}");
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (memDc != IntPtr.Zero && oldObj != IntPtr.Zero)
                NativeMethods.SelectObject(memDc, oldObj);
            if (bmp != IntPtr.Zero)
                NativeMethods.DeleteObject(bmp);
            if (memDc != IntPtr.Zero)
                NativeMethods.DeleteDC(memDc);
        }
    }

    public static void Repaint(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !NativeMethods.IsWindow(hwnd))
            return;
        NativeMethods.RedrawWindow(hwnd, IntPtr.Zero, IntPtr.Zero,
            NativeMethods.RDW_INVALIDATE | NativeMethods.RDW_UPDATENOW |
            NativeMethods.RDW_ALLCHILDREN | NativeMethods.RDW_NOERASE);
    }
}
