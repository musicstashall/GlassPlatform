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
    public bool IsMenu { get; init; }
    public int MenuItemIndex { get; init; } = -1;
    public string MenuItemText { get; init; } = "";
    public string DisplayName => IsMenu && !string.IsNullOrEmpty(MenuItemText)
        ? $"{ClassName} → {MenuItemText}"
        : ClassName;
}

public sealed class WindowNode
{
    public IntPtr Hwnd { get; init; }
    public string ClassName { get; init; } = "";
    public string Title { get; init; } = "";
    public string Subtitle { get; init; } = "";
    public bool IsPopup { get; init; }
    public bool IsMenu { get; init; }
    public WindowNode? Parent { get; init; }
    public List<WindowNode> Children { get; } = [];

    public string Header => string.IsNullOrWhiteSpace(Title) ? ClassName : $"{ClassName} — {Title}";
    public string Detail
    {
        get
        {
            var hex = "0x" + Hwnd.ToInt64().ToString("X");
            return string.IsNullOrEmpty(Subtitle) ? hex : $"{hex} · {Subtitle}";
        }
    }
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

    public static string ProcessArchOf(uint pid)
    {
        var fallback = Environment.Is64BitProcess ? "x64" : "x86";
        var handle = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (handle == IntPtr.Zero)
            return fallback;
        try
        {
            if (!NativeMethods.IsWow64Process2(handle, out var processMachine, out var nativeMachine))
                return fallback;
            if (nativeMachine == 0x014C)
                return "x86";
            return processMachine == 0 ? "x64" : "x86";
        }
        finally
        {
            NativeMethods.CloseHandle(handle);
        }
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

    public static WindowElement Describe(IntPtr hwnd, NativeMethods.POINT? cursor = null)
    {
        var style = (uint)NativeMethods.GetWindowLong32(hwnd, NativeMethods.GWL_STYLE);
        NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
        var cls = ClassNameOf(hwnd);
        var rect = WindowRect(hwnd);
        var highlight = rect;
        var isMenu = string.Equals(cls, "#32768", StringComparison.OrdinalIgnoreCase);
        var menuIndex = -1;
        var menuText = "";

        if (isMenu)
        {
            var point = cursor ?? new NativeMethods.POINT
            {
                X = (rect.Left + rect.Right) / 2,
                Y = (rect.Top + rect.Bottom) / 2,
            };
            if (NativeMethods.SendMessageTimeoutW(hwnd, NativeMethods.MN_GETHMENU, IntPtr.Zero, IntPtr.Zero,
                    NativeMethods.SMTO_ABORTIFHUNG, 200, out var hMenu) != IntPtr.Zero && hMenu != IntPtr.Zero)
            {
                var item = NativeMethods.MenuItemFromPoint(hwnd, hMenu, point);
                if (item >= 0)
                {
                    menuIndex = item;
                    if (NativeMethods.GetMenuItemRect(hwnd, hMenu, (uint)item, out var itemRect))
                        highlight = itemRect;
                    var text = new StringBuilder(256);
                    if (NativeMethods.GetMenuStringW(hMenu, (uint)item, text, text.Capacity,
                            NativeMethods.MF_BYPOSITION) > 0)
                        menuText = text.ToString().Replace("&", "");
                }
            }
        }

        var rootOwner = RootOwnerOf(hwnd);
        var root = NativeMethods.GetAncestor(hwnd, NativeMethods.GA_ROOT);
        var isPopup = (style & NativeMethods.WS_CHILD) == 0 && root != hwnd;
        return new WindowElement
        {
            Hwnd = hwnd,
            ClassName = cls,
            Title = TitleOf(hwnd),
            ProcessId = pid,
            ExeName = ProcessExeOf(pid),
            ProcessArch = ProcessArchOf(pid),
            Rect = rect,
            HighlightRect = highlight,
            RootOwnerHwnd = rootOwner,
            IsPopup = isPopup,
            IsMenu = isMenu,
            MenuItemIndex = menuIndex,
            MenuItemText = menuText,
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
            IsPopup = (style & NativeMethods.WS_CHILD) == 0 && root != hwnd,
            IsMenu = string.Equals(cls, "#32768", StringComparison.OrdinalIgnoreCase),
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

    public static void Repaint(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !NativeMethods.IsWindow(hwnd))
            return;
        NativeMethods.RedrawWindow(hwnd, IntPtr.Zero, IntPtr.Zero,
            NativeMethods.RDW_INVALIDATE | NativeMethods.RDW_UPDATENOW |
            NativeMethods.RDW_ALLCHILDREN | NativeMethods.RDW_NOERASE);
    }
}
