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
    private readonly FrameworkElement? _viewport;
    private readonly Func<bool> _canAccept;
    private readonly Func<IReadOnlyList<string>, Task> _addFiles;
    private readonly FeedbackDropTrace _trace;
    private sealed record WindowHook(IntPtr Hwnd, IntPtr Function, Win32WindowSubclass.Proc Callback,
        bool AcceptedFiles, List<uint> ChangedFilters);
    private readonly List<WindowHook> _hooks = [];
    private bool _disposed;

    public FeedbackFileDropTarget(FrameworkElement surface, Func<bool> canAccept,
        Func<IReadOnlyList<string>, Task> addFiles, FeedbackDropTrace trace, FrameworkElement? viewport = null)
    {
        _surface = surface;
        _viewport = viewport;
        _canAccept = canAccept;
        _addFiles = addFiles;
        _trace = trace;
        _hwnd = App.ShellWindow is { } window ? WindowNative.GetWindowHandle(window) : IntPtr.Zero;
        _trace.Write("native.init", $"main=0x{_hwnd.ToInt64():X} uiThread={GetCurrentThreadId()}");
        AttachWindows();
        // XAML может создать дочерний input HWND после открытия hosted-диалога.
        _surface.Loaded += OnSurfaceLoaded;
    }

    private void OnSurfaceLoaded(object sender, RoutedEventArgs e)
    {
        _trace.Write("surface.loaded", $"width={_surface.ActualWidth:F1} height={_surface.ActualHeight:F1} root={_surface.XamlRoot is not null}");
        AttachWindows();
    }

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
        var enumerated = EnumChildWindows(_hwnd, enumerate, IntPtr.Zero);
        _trace.Write("native.enumerate", $"result={enumerated} hooks={_hooks.Count}");
    }

    private void AttachWindow(IntPtr hwnd)
    {
        if (_hooks.Any(hook => hook.Hwnd == hwnd))
            return;
        // Отдельный delegate на HWND: Win32WindowSubclass хранит pin по function pointer.
        Win32WindowSubclass.Proc callback = (window, message, wParam, lParam, id, data) =>
            OnMessage(hwnd, message, wParam, lParam, id, data);
        var windowThread = GetWindowThreadProcessId(hwnd, out var process);
        var className = new StringBuilder(256);
        _ = GetClassName(hwnd, className, className.Capacity);
        var installed = Win32WindowSubclass.Install(hwnd, callback, SubclassId, out var function);
        var installError = installed ? 0 : Marshal.GetLastWin32Error();
        _trace.Write("native.subclass", $"hwnd=0x{hwnd.ToInt64():X} class={className} pid={process} " +
            $"windowThread={windowThread} currentThread={GetCurrentThreadId()} installed={installed} error={installError}");
        if (!installed)
            return;

        var wasAccepting = (GetWindowLong(hwnd, -20) & 0x10) != 0; // GWL_EXSTYLE / WS_EX_ACCEPTFILES
        var changed = new List<uint>();
        // Не разрешаем WM_COPYDATA: он используется другими командами приложения.
        foreach (var message in new[] { WmDropFiles, WmCopyGlobalData })
        {
            var change = new ChangeFilter { Size = (uint)Marshal.SizeOf<ChangeFilter>() };
            var allowed = ChangeWindowMessageFilterEx(hwnd, message, 1, ref change);
            var error = allowed ? 0 : Marshal.GetLastWin32Error();
            _trace.Write("native.filter", $"hwnd=0x{hwnd.ToInt64():X} message=0x{message:X} allowed={allowed} status={change.Status} error={error}");
            if (allowed && change.Status is not (1 or 3))
                changed.Add(message);
        }
        _hooks.Add(new WindowHook(hwnd, function, callback, wasAccepting, changed));
        DragAcceptFiles(hwnd, true);
        _trace.Write("native.accept", $"hwnd=0x{hwnd.ToInt64():X} previous={wasAccepting} current={(GetWindowLong(hwnd, -20) & 0x10) != 0}");
    }

    private IntPtr OnMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam, UIntPtr id, UIntPtr data)
    {
        if (message is WmCopyGlobalData or 0x004A)
            _trace.Changed("native.message", $"hwnd=0x{hwnd.ToInt64():X} message=0x{message:X}"); // без payload
        if (message == 0x0082)
        {
            var hook = _hooks.FirstOrDefault(entry => entry.Hwnd == hwnd);
            if (hook is not null)
            {
                _hooks.Remove(hook);
                var removed = Win32WindowSubclass.Remove(hwnd, hook.Function, SubclassId);
                _trace.Write("native.destroy", $"hwnd=0x{hwnd.ToInt64():X} removed={removed}");
            }
        }
        if (message != WmDropFiles)
            return Win32WindowSubclass.CallDef(hwnd, message, wParam, lParam);
        _trace.Write("native.drop.enter", $"hwnd=0x{hwnd.ToInt64():X} disposed={_disposed}");
        try
        {
            var canAccept = !_disposed && _canAccept();
            if (!canAccept || _surface.XamlRoot is not { } root)
            {
                _trace.Write("native.drop.reject", $"reason=stateOrRoot accept={canAccept} root={_surface.XamlRoot is not null}");
                return IntPtr.Zero;
            }
            var inClient = DragQueryPoint(wParam, out var point);
            _trace.Write("native.drop.point", $"client={inClient} x={point.X} y={point.Y}");
            // FALSE — не ошибка API: DROPFILES.fNC сообщает экранные координаты.
            // WinUI/custom chrome может доставить такой drop внутри видимого body.
            // Для client-point сначала переходим к экрану; screen-point уже готов.
            // В обоих случаях ниже проверяем реальные bounds диалога, а не флаг fNC.
            var toScreen = !inClient || ClientToScreen(hwnd, ref point);
            var toScreenError = toScreen ? 0 : Marshal.GetLastWin32Error();
            var toClient = toScreen && ScreenToClient(_hwnd, ref point);
            var toClientError = toClient || !toScreen ? 0 : Marshal.GetLastWin32Error();
            _trace.Write("native.drop.map", $"screenInput={!inClient} toScreen={toScreen} screenError={toScreenError} toMain={toClient} clientError={toClientError} x={point.X} y={point.Y}");
            if (!toClient)
                return IntPtr.Zero;
            var scale = root.RasterizationScale;
            var bounds = _surface.TransformToVisual(root.Content).TransformBounds(
                new Rect(0, 0, _surface.ActualWidth, _surface.ActualHeight));
            var inside = bounds.Contains(new Point(point.X / scale, point.Y / scale));
            _trace.Write("native.drop.bounds", FormattableString.Invariant(
                $"dpiScale={scale:F3} bounds={bounds.X:F1},{bounds.Y:F1},{bounds.Width:F1},{bounds.Height:F1} point={point.X / scale:F1},{point.Y / scale:F1} inside={inside}"));
            // Поле может частично уйти за viewport при прокрутке: скрытую часть не принимаем.
            if (_viewport is { XamlRoot: not null } viewport)
            {
                var viewportBounds = viewport.TransformToVisual(root.Content).TransformBounds(
                    new Rect(0, 0, viewport.ActualWidth, viewport.ActualHeight));
                var visible = viewportBounds.Contains(new Point(point.X / scale, point.Y / scale));
                _trace.Write("native.drop.viewport", $"inside={visible}");
                inside &= visible;
            }
            if (!inside)
            {
                _trace.Write("native.drop.reject", "reason=outsideDropSurface");
                return IntPtr.Zero;
            }

            var paths = new List<string>();
            var count = DragQueryFile(wParam, uint.MaxValue, null, 0);
            _trace.Write("native.drop.files", $"reported={count}");
            for (uint i = 0; i < count; i++)
            {
                var length = DragQueryFile(wParam, i, null, 0);
                if (length is 0 or > 32767)
                {
                    _trace.Write("native.drop.file", $"index={i} length={length} skipped=invalidLength");
                    continue;
                }
                var buffer = new StringBuilder((int)length + 1);
                var read = DragQueryFile(wParam, i, buffer, (uint)buffer.Capacity);
                var exists = read > 0 && File.Exists(buffer.ToString());
                _trace.Write("native.drop.file", $"index={i} length={length} read={read} exists={exists}");
                if (exists)
                    paths.Add(buffer.ToString());
            }
            _trace.Write("native.drop.paths", $"accepted={paths.Count}");
            if (paths.Count > 0)
            {
                var queued = _surface.DispatcherQueue.TryEnqueue(async () =>
                {
                    try
                    {
                        var allowed = !_disposed && _canAccept();
                        _trace.Write("native.dispatch.run", $"allowed={allowed} paths={paths.Count}");
                        if (allowed)
                        {
                            await _addFiles(paths);
                            _trace.Write("native.dispatch.complete", "returned=true");
                        }
                    }
                    catch (Exception ex) { _trace.Error("native.dispatch.error", ex); }
                });
                _trace.Write("native.dispatch.queue", $"queued={queued} paths={paths.Count}");
            }
        }
        catch (Exception ex) { _trace.Error("native.drop.error", ex); }
        finally
        {
            DragFinish(wParam);
            _trace.Write("native.drop.finish", "released=true");
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _trace.Write("native.dispose", $"hooks={_hooks.Count}");
        _disposed = true;
        _surface.Loaded -= OnSurfaceLoaded;
        foreach (var hook in _hooks)
        {
            DragAcceptFiles(hook.Hwnd, hook.AcceptedFiles);
            foreach (var message in hook.ChangedFilters)
            {
                var change = new ChangeFilter { Size = (uint)Marshal.SizeOf<ChangeFilter>() };
                var reset = ChangeWindowMessageFilterEx(hook.Hwnd, message, 0, ref change);
                var error = reset ? 0 : Marshal.GetLastWin32Error();
                _trace.Write("native.filter.reset", $"hwnd=0x{hook.Hwnd.ToInt64():X} message=0x{message:X} result={reset} error={error}");
            }
            var removed = Win32WindowSubclass.Remove(hook.Hwnd, hook.Function, SubclassId);
            _trace.Write("native.detach", $"hwnd=0x{hook.Hwnd.ToInt64():X} removed={removed} acceptRestored={hook.AcceptedFiles}");
        }
        _hooks.Clear();
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr data);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumChildWindows(IntPtr hwnd, EnumWindowsProc callback, IntPtr data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetClassNameW")]
    private static extern int GetClassName(IntPtr hwnd, StringBuilder className, int maxCount);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);
    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ClientToScreen(IntPtr hwnd, ref NativePoint point);
    [DllImport("user32.dll", SetLastError = true)]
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
