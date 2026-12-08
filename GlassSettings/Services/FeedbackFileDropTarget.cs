using System.Runtime.InteropServices;
using System.Text;
using Microsoft.UI.Xaml;
using Windows.Foundation;
using WinRT.Interop;

namespace GlassSettings.Services;

/// <summary>Shell file drop из обычного Проводника в elevated GlassSettings, только на время формы.</summary>
internal sealed class FeedbackFileDropTarget : IDisposable
{
    private const uint WmDropFiles = 0x0233;
    private const uint WmCopyGlobalData = 0x0049;
    private static readonly UIntPtr SubclassId = new(0x47534644); // GSFD
    private readonly IntPtr _hwnd;
    private readonly FrameworkElement _surface;
    private readonly Func<bool> _canAccept;
    private readonly Func<IReadOnlyList<string>, Task> _addFiles;
    private sealed record WindowHook(IntPtr Hwnd, IntPtr Function, Win32WindowSubclass.Proc Callback,
        bool AcceptedFiles, List<uint> ChangedFilters);
    private readonly List<WindowHook> _hooks = [];
    private bool _disposed;

    public FeedbackFileDropTarget(FrameworkElement surface, Func<bool> canAccept,
        Func<IReadOnlyList<string>, Task> addFiles)
    {
        _surface = surface;
        _canAccept = canAccept;
        _addFiles = addFiles;
        _hwnd = App.ShellWindow is { } window ? WindowNative.GetWindowHandle(window) : IntPtr.Zero;
        AttachWindows();
        // XAML может создать дочерний input HWND после открытия hosted-диалога.
        _surface.Loaded += OnSurfaceLoaded;
    }

    private void OnSurfaceLoaded(object sender, RoutedEventArgs e) => AttachWindows();

    private void AttachWindows()
    {
        if (_disposed || _hwnd == IntPtr.Zero)
            return;
        AttachWindow(_hwnd);
        EnumWindowsProc enumerate = (hwnd, _) =>
        {
            AttachWindow(hwnd);
            return true;
        };
        _ = EnumChildWindows(_hwnd, enumerate, IntPtr.Zero);
    }

    private void AttachWindow(IntPtr hwnd)
    {
        if (_hooks.Any(hook => hook.Hwnd == hwnd))
            return;
        // Отдельный delegate на HWND: Win32WindowSubclass хранит pin по function pointer.
        Win32WindowSubclass.Proc callback = (window, message, wParam, lParam, id, data) =>
            OnMessage(hwnd, message, wParam, lParam, id, data);
        if (!Win32WindowSubclass.Install(hwnd, callback, SubclassId, out var function))
            return;

        var wasAccepting = (GetWindowLong(hwnd, -20) & 0x10) != 0; // GWL_EXSTYLE / WS_EX_ACCEPTFILES
        var changed = new List<uint>();
        // Не разрешаем WM_COPYDATA: он используется другими командами приложения.
        foreach (var message in new[] { WmDropFiles, WmCopyGlobalData })
        {
            var change = new ChangeFilter { Size = (uint)Marshal.SizeOf<ChangeFilter>() };
            if (ChangeWindowMessageFilterEx(hwnd, message, 1, ref change)
                && change.Status is not (1 or 3))
                changed.Add(message);
        }
        _hooks.Add(new WindowHook(hwnd, function, callback, wasAccepting, changed));
        DragAcceptFiles(hwnd, true);
    }

    private IntPtr OnMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam, UIntPtr id, UIntPtr data)
    {
        if (message == 0x0082) // WM_NCDESTROY: дочерний input HWND может исчезнуть раньше формы.
        {
            var hook = _hooks.FirstOrDefault(entry => entry.Hwnd == hwnd);
            if (hook is not null)
            {
                _hooks.Remove(hook);
                Win32WindowSubclass.Remove(hwnd, hook.Function, SubclassId);
            }
        }
        if (message != WmDropFiles)
            return Win32WindowSubclass.CallDef(hwnd, message, wParam, lParam);
        try
        {
            if (_disposed || !_canAccept() || _surface.XamlRoot is not { } root
                || !DragQueryPoint(wParam, out var point))
                return IntPtr.Zero;
            // DragQueryPoint возвращает координаты HWND-получателя, не обязательно окна Settings.
            if (!ClientToScreen(hwnd, ref point) || !ScreenToClient(_hwnd, ref point))
                return IntPtr.Zero;
            var scale = root.RasterizationScale;
            var bounds = _surface.TransformToVisual(root.Content).TransformBounds(
                new Rect(0, 0, _surface.ActualWidth, _surface.ActualHeight));
            if (!bounds.Contains(new Point(point.X / scale, point.Y / scale)))
                return IntPtr.Zero;

            var paths = new List<string>();
            var count = DragQueryFile(wParam, uint.MaxValue, null, 0);
            for (uint i = 0; i < count; i++)
            {
                var length = DragQueryFile(wParam, i, null, 0);
                if (length is 0 or > 32767)
                    continue;
                var buffer = new StringBuilder((int)length + 1);
                if (DragQueryFile(wParam, i, buffer, (uint)buffer.Capacity) > 0
                    && File.Exists(buffer.ToString()))
                    paths.Add(buffer.ToString());
            }
            if (paths.Count > 0)
                _surface.DispatcherQueue.TryEnqueue(async () =>
                {
                    if (!_disposed && _canAccept())
                        await _addFiles(paths);
                });
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Feedback shell drop failed: {ex}"); }
        finally { DragFinish(wParam); }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _surface.Loaded -= OnSurfaceLoaded;
        foreach (var hook in _hooks)
        {
            DragAcceptFiles(hook.Hwnd, hook.AcceptedFiles);
            foreach (var message in hook.ChangedFilters)
            {
                var change = new ChangeFilter { Size = (uint)Marshal.SizeOf<ChangeFilter>() };
                _ = ChangeWindowMessageFilterEx(hook.Hwnd, message, 0, ref change);
            }
            Win32WindowSubclass.Remove(hook.Hwnd, hook.Function, SubclassId);
        }
        _hooks.Clear();
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr data);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumChildWindows(IntPtr hwnd, EnumWindowsProc callback, IntPtr data);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ClientToScreen(IntPtr hwnd, ref NativePoint point);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ScreenToClient(IntPtr hwnd, ref NativePoint point);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X; public int Y; }
    [StructLayout(LayoutKind.Sequential)]
    private struct ChangeFilter { public uint Size; public uint Status; }
    [DllImport("shell32.dll")]
    private static extern void DragAcceptFiles(IntPtr hwnd, [MarshalAs(UnmanagedType.Bool)] bool accept);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "DragQueryFileW")]
    private static extern uint DragQueryFile(IntPtr drop, uint index, StringBuilder? path, uint capacity);
    [DllImport("shell32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DragQueryPoint(IntPtr drop, out NativePoint point);
    [DllImport("shell32.dll")]
    private static extern void DragFinish(IntPtr drop);
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ChangeWindowMessageFilterEx(IntPtr hwnd, uint message, uint action, ref ChangeFilter change);
}
