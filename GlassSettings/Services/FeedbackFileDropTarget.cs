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
    private readonly Win32WindowSubclass.Proc _proc;
    private readonly List<uint> _changedFilters = [];
    private IntPtr _function;
    private bool _disposed;

    public FeedbackFileDropTarget(FrameworkElement surface, Func<bool> canAccept,
        Func<IReadOnlyList<string>, Task> addFiles)
    {
        _surface = surface;
        _canAccept = canAccept;
        _addFiles = addFiles;
        _proc = OnMessage;
        _hwnd = App.ShellWindow is { } window ? WindowNative.GetWindowHandle(window) : IntPtr.Zero;
        if (_hwnd == IntPtr.Zero || !Win32WindowSubclass.Install(_hwnd, _proc, SubclassId, out var function))
            return;
        _function = function;

        // Не разрешаем WM_COPYDATA: он используется другими командами приложения.
        foreach (var message in new[] { WmDropFiles, WmCopyGlobalData })
        {
            var change = new ChangeFilter { Size = (uint)Marshal.SizeOf<ChangeFilter>() };
            if (ChangeWindowMessageFilterEx(_hwnd, message, 1, ref change)
                && change.Status is not (1 or 3)) // не менять уже разрешённые фильтры при очистке
                _changedFilters.Add(message);
        }
        DragAcceptFiles(_hwnd, true);
    }

    private IntPtr OnMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam, UIntPtr id, UIntPtr data)
    {
        if (message != WmDropFiles)
            return Win32WindowSubclass.CallDef(hwnd, message, wParam, lParam);
        try
        {
            if (_disposed || !_canAccept() || _surface.XamlRoot is not { } root
                || !DragQueryPoint(wParam, out var point))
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
        if (_function == IntPtr.Zero)
            return;
        DragAcceptFiles(_hwnd, false);
        foreach (var message in _changedFilters)
        {
            var change = new ChangeFilter { Size = (uint)Marshal.SizeOf<ChangeFilter>() };
            _ = ChangeWindowMessageFilterEx(_hwnd, message, 0, ref change);
        }
        Win32WindowSubclass.Remove(_hwnd, _function, SubclassId);
        _function = IntPtr.Zero;
    }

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
