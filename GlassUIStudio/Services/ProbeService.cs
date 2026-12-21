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
    public enum ProbeState { Idle, Armed, Locked }

    private enum FrameKind { Hover = 0, Locked = 1, Selected = 2 }

    private const uint WM_PROBE_TOGGLE = 0x8000 + 1;
    private const uint WM_PROBE_SET_HIGHLIGHT = 0x8000 + 2;
    private const uint WM_PROBE_CANCEL = 0x8000 + 3;
    private const uint WM_PROBE_QUIT = 0x8000 + 4;
    private const uint WM_PROBE_LOCK_AT = 0x8000 + 10;

    private const int HotkeyId = 1;
    private static readonly UIntPtr PollTimerId = new(1);
    private const string WindowClassName = "GlassUIStudio.ProbeOverlay";
    private const int HudSize = 54;
    private const int ReticleSize = 30;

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
    private IntPtr _reticle;
    private IntPtr _mouseHook;
    private IntPtr _keyboardHook;
    private bool _classRegistered;
    private bool _hotkeyRegistered;
    private ProbeState _state = ProbeState.Idle;
    private WindowElement? _hover;
    private WindowElement? _locked;
    private IntPtr _lastHoverHwnd;
    private NativeMethods.RECT _lastMenuRect;
    private int _lastMenuItem = -1;
    private IntPtr _staticHwnd;
    private IntPtr _frameTarget;
    private NativeMethods.RECT _frameRect;
    private FrameKind _frameKind = FrameKind.Hover;
    private bool _frameShown;
    private bool _suppressLeftUp;
    private bool _lockRequested;
    private bool _disposed;

    public event Action<bool>? ArmedChanged;
    public event Action<WindowElement?>? HoverChanged;
    public event Action<WindowElement>? Locked;
    public event Action? Cancelled;
    public event Action<string>? Faulted;

    public bool HotkeyRegistered => _hotkeyRegistered;
    public ProbeState State => _state;

    public ProbeService(DispatcherQueue dispatcher)
    {
        _dispatcher = dispatcher;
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

    public void CancelProbe()
    {
        if (_hidden != IntPtr.Zero)
            NativeMethods.PostMessageW(_hidden, WM_PROBE_CANCEL, IntPtr.Zero, IntPtr.Zero);
    }

    public void SetHighlight(IntPtr hwnd)
    {
        if (_hidden != IntPtr.Zero)
            NativeMethods.PostMessageW(_hidden, WM_PROBE_SET_HIGHLIGHT, hwnd, IntPtr.Zero);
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
                NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE,
                WindowClassName, "ProbeFrame", NativeMethods.WS_POPUP,
                0, 0, 10, 10, IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);
            _hud = NativeMethods.CreateWindowExW(
                NativeMethods.WS_EX_LAYERED | NativeMethods.WS_EX_TOOLWINDOW |
                NativeMethods.WS_EX_NOACTIVATE | NativeMethods.WS_EX_TOPMOST,
                WindowClassName, "ProbeHud", NativeMethods.WS_POPUP,
                0, 0, HudSize, HudSize, IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);
            _reticle = NativeMethods.CreateWindowExW(
                NativeMethods.WS_EX_LAYERED | NativeMethods.WS_EX_TRANSPARENT |
                NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE | NativeMethods.WS_EX_TOPMOST,
                WindowClassName, "ProbeReticle", NativeMethods.WS_POPUP,
                0, 0, ReticleSize, ReticleSize, IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);

            if (_hidden == IntPtr.Zero || _frame == IntPtr.Zero || _hud == IntPtr.Zero || _reticle == IntPtr.Zero)
            {
                PostFault("failed to create probe overlay windows");
            }
            else
            {
                _hotkeyRegistered = NativeMethods.RegisterHotKey(
                    _hidden, HotkeyId,
                    NativeMethods.MOD_CONTROL | NativeMethods.MOD_ALT | NativeMethods.MOD_SHIFT | NativeMethods.MOD_NOREPEAT,
                    0x50); // P
                var screenW = NativeMethods.GetSystemMetrics(0);
                RenderHud();
                NativeMethods.SetWindowPos(_hud, NativeMethods.HWND_TOPMOST, Math.Max(0, screenW - HudSize - 28), 28,
                    HudSize, HudSize, NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);
                NativeMethods.ShowWindow(_hud, NativeMethods.SW_SHOWNOACTIVATE);
                RenderReticle();
            }
            _ready?.Set();

            while (NativeMethods.GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                NativeMethods.TranslateMessage(ref msg);
                NativeMethods.DispatchMessageW(ref msg);
            }
        }
        catch (Exception ex)
        {
            PostFault("probe thread failed: " + ex.Message);
            _ready?.Set();
        }
        finally
        {
            Cleanup();
            if (ReferenceEquals(s_instance, this))
                s_instance = null;
        }
    }

    private static IntPtr StaticWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam) =>
        s_instance is null
            ? NativeMethods.DefWindowProcW(hwnd, msg, wParam, lParam)
            : s_instance.HandleWindowMessage(hwnd, msg, wParam, lParam);

    private IntPtr HandleWindowMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (hwnd == _hud)
        {
            if (msg == NativeMethods.WM_MOUSEACTIVATE)
                return new IntPtr(NativeMethods.MA_NOACTIVATE);
            if (msg == NativeMethods.WM_LBUTTONDOWN)
            {
                if (_state == ProbeState.Idle)
                    Arm();
                return IntPtr.Zero;
            }
            return NativeMethods.DefWindowProcW(hwnd, msg, wParam, lParam);
        }

        if (hwnd == _frame || hwnd == _reticle)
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
                {
                    if (_state == ProbeState.Idle)
                        Arm();
                    else
                        CancelSession();
                }
                return IntPtr.Zero;
            case WM_PROBE_TOGGLE:
                if (_state == ProbeState.Idle)
                    Arm();
                else
                    CancelSession();
                return IntPtr.Zero;
            case WM_PROBE_SET_HIGHLIGHT:
                HandleSetHighlight(wParam);
                return IntPtr.Zero;
            case WM_PROBE_CANCEL:
                CancelSession();
                return IntPtr.Zero;
            case WM_PROBE_QUIT:
                CancelSession();
                NativeMethods.UnregisterHotKey(_hidden, HotkeyId);
                _hotkeyRegistered = false;
                NativeMethods.DestroyWindow(_reticle);
                _reticle = IntPtr.Zero;
                NativeMethods.DestroyWindow(_hud);
                _hud = IntPtr.Zero;
                NativeMethods.DestroyWindow(_frame);
                _frame = IntPtr.Zero;
                NativeMethods.DestroyWindow(_hidden);
                _hidden = IntPtr.Zero;
                NativeMethods.PostQuitMessage(0);
                return IntPtr.Zero;
            case WM_PROBE_LOCK_AT:
                if (_state == ProbeState.Armed)
                {
                    _lockRequested = false;
                    LockAt(new NativeMethods.POINT { X = wParam.ToInt32(), Y = lParam.ToInt32() });
                }
                return IntPtr.Zero;
            case NativeMethods.WM_TIMER:
                if (wParam.ToInt64() == (long)PollTimerId.ToUInt64())
                {
                    if (_state == ProbeState.Armed)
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

    private void Arm()
    {
        if (_state != ProbeState.Idle)
            return;
        _state = ProbeState.Armed;
        _hover = null;
        _locked = null;
        _lastHoverHwnd = IntPtr.Zero;
        _lastMenuItem = -1;
        _lastMenuRect = default;
        _suppressLeftUp = false;
        _lockRequested = false;
        _staticHwnd = IntPtr.Zero;
        HideFrame();
        if (_hud != IntPtr.Zero)
            NativeMethods.ShowWindow(_hud, NativeMethods.SW_HIDE);
        InstallHooks();
        NativeMethods.ShowWindow(_reticle, NativeMethods.SW_SHOWNOACTIVATE);
        NativeMethods.SetTimer(_hidden, PollTimerId, 35, IntPtr.Zero);
        PollArmed();
        PostToUi(() => ArmedChanged?.Invoke(true));
    }

    private void LockAt(NativeMethods.POINT pt)
    {
        var hwnd = HitTestTarget(pt);
        if (hwnd == IntPtr.Zero)
            return;
        var info = WindowProbe.Describe(hwnd, pt);
        _state = ProbeState.Locked;
        _locked = info;
        _hover = info;
        // Mouse hook stays until the suppressed button-up is swallowed, otherwise
        // the menu item under the cursor could activate on release.
        if (_reticle != IntPtr.Zero)
            NativeMethods.ShowWindow(_reticle, NativeMethods.SW_HIDE);
        RenderFrame(info.HighlightRect, FrameKind.Locked, info.Hwnd);
        NativeMethods.SetTimer(_hidden, PollTimerId, 60, IntPtr.Zero);
        PostToUi(() => Locked?.Invoke(info));
    }

    private void CancelSession()
    {
        var wasActive = _state != ProbeState.Idle || _staticHwnd != IntPtr.Zero;
        _state = ProbeState.Idle;
        _hover = null;
        _locked = null;
        _lastHoverHwnd = IntPtr.Zero;
        _staticHwnd = IntPtr.Zero;
        _suppressLeftUp = false;
        _lockRequested = false;
        if (_hidden != IntPtr.Zero)
            NativeMethods.KillTimer(_hidden, PollTimerId);
        UninstallHooks();
        HideFrame();
        if (_reticle != IntPtr.Zero)
            NativeMethods.ShowWindow(_reticle, NativeMethods.SW_HIDE);
        if (_hud != IntPtr.Zero)
            NativeMethods.ShowWindow(_hud, NativeMethods.SW_SHOWNOACTIVATE);
        if (wasActive)
        {
            PostToUi(() =>
            {
                ArmedChanged?.Invoke(false);
                Cancelled?.Invoke();
            });
        }
    }

    private void HandleSetHighlight(IntPtr hwnd)
    {
        if (_state == ProbeState.Armed)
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
        var rect = WindowProbe.WindowRect(hwnd);
        RenderFrame(rect, FrameKind.Selected, hwnd);
        if (_state == ProbeState.Idle)
            NativeMethods.SetTimer(_hidden, PollTimerId, 60, IntPtr.Zero);
    }

    private void PollArmed()
    {
        if (_state != ProbeState.Armed)
            return;
        if (!NativeMethods.GetCursorPos(out var cursor))
            return;
        if (_reticle != IntPtr.Zero)
        {
            NativeMethods.SetWindowPos(_reticle, NativeMethods.HWND_TOPMOST,
                cursor.X - ReticleSize / 2, cursor.Y - ReticleSize / 2, ReticleSize, ReticleSize,
                NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);
        }

        var hwnd = HitTestTarget(cursor);
        if (hwnd == IntPtr.Zero)
        {
            if (_hover is not null)
            {
                _hover = null;
                _lastHoverHwnd = IntPtr.Zero;
                _lastMenuItem = -1;
                HideFrame();
                PostToUi(() => HoverChanged?.Invoke(null));
            }
            return;
        }

        var cls = WindowProbe.ClassNameOf(hwnd);
        var isMenu = string.Equals(cls, "#32768", StringComparison.OrdinalIgnoreCase);
        if (hwnd == _lastHoverHwnd && !isMenu && _hover is not null)
            return;

        var info = WindowProbe.Describe(hwnd, cursor);
        var changed = _hover is null || _hover.Hwnd != info.Hwnd ||
                      _hover.MenuItemIndex != info.MenuItemIndex ||
                      !RectEquals(_hover.HighlightRect, info.HighlightRect);
        _lastHoverHwnd = hwnd;
        if (!changed)
            return;
        _hover = info;
        _lastMenuItem = info.MenuItemIndex;
        _lastMenuRect = info.HighlightRect;
        RenderFrame(info.HighlightRect, FrameKind.Hover, info.Hwnd);
        PostToUi(() => HoverChanged?.Invoke(info));
    }

    private void TrackFrame()
    {
        if (_state == ProbeState.Armed)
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
                if (!_locked.IsMenu)
                {
                    var rect = WindowProbe.WindowRect(_locked.Hwnd);
                    if (!RectEquals(rect, _frameRect))
                        RenderFrame(rect, FrameKind.Locked, _locked.Hwnd);
                }
                return;
            }
            return;
        }

        // Idle with a selected tree node: keep the frame attached to the element.
        if (_staticHwnd != IntPtr.Zero)
        {
            if (!NativeMethods.IsWindow(_staticHwnd))
            {
                _staticHwnd = IntPtr.Zero;
                HideFrame();
                NativeMethods.KillTimer(_hidden, PollTimerId);
                return;
            }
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

    private static IntPtr HitTestTarget(NativeMethods.POINT pt)
    {
        var hwnd = NativeMethods.WindowFromPoint(pt);
        if (hwnd == IntPtr.Zero || WindowProbe.IsOwnWindow(hwnd) || !NativeMethods.IsWindowVisible(hwnd))
            return IntPtr.Zero;
        var cls = WindowProbe.ClassNameOf(hwnd);
        if (cls is "Progman" or "WorkerW")
            return IntPtr.Zero;
        return hwnd;
    }

    // ── hooks ────────────────────────────────────────────────────────────────
    private void InstallHooks()
    {
        var module = NativeMethods.GetModuleHandleW(null);
        if (_keyboardHook == IntPtr.Zero)
            _keyboardHook = NativeMethods.SetWindowsHookExW(NativeMethods.WH_KEYBOARD_LL, _keyboardProc, module, 0);
        if (_mouseHook == IntPtr.Zero)
            _mouseHook = NativeMethods.SetWindowsHookExW(NativeMethods.WH_MOUSE_LL, _mouseProc, module, 0);
    }

    private void UninstallMouseHook()
    {
        if (_mouseHook != IntPtr.Zero)
        {
            NativeMethods.UnhookWindowsHookEx(_mouseHook);
            _mouseHook = IntPtr.Zero;
        }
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
        if (nCode < 0)
            return NativeMethods.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
        var msg = (uint)wParam.ToInt64();
        if (_state == ProbeState.Locked)
        {
            if (_suppressLeftUp && msg == NativeMethods.WM_LBUTTONUP)
            {
                _suppressLeftUp = false;
                return new IntPtr(1);
            }
            return NativeMethods.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
        }
        if (_state != ProbeState.Armed)
            return NativeMethods.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
        if (msg == NativeMethods.WM_MOUSEMOVE)
            return NativeMethods.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
        var info = Marshal.PtrToStructure<NativeMethods.MSLLHOOKSTRUCT>(lParam);
        if (msg == NativeMethods.WM_LBUTTONDOWN)
        {
            if (_lockRequested || HitTestTarget(info.pt) == IntPtr.Zero)
                return NativeMethods.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
            _lockRequested = true;
            _suppressLeftUp = true;
            NativeMethods.PostMessageW(_hidden, WM_PROBE_LOCK_AT, new IntPtr(info.pt.X), new IntPtr(info.pt.Y));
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
        if (nCode < 0 || (_state != ProbeState.Armed && _state != ProbeState.Locked))
            return NativeMethods.CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
        var info = Marshal.PtrToStructure<NativeMethods.KBDLLHOOKSTRUCT>(lParam);
        var msg = (uint)wParam.ToInt64();
        if (info.vkCode == NativeMethods.VK_ESCAPE &&
            (msg == NativeMethods.WM_KEYDOWN || msg == NativeMethods.WM_SYSKEYDOWN ||
             msg == NativeMethods.WM_KEYUP || msg == NativeMethods.WM_SYSKEYUP))
        {
            if (msg is NativeMethods.WM_KEYDOWN or NativeMethods.WM_SYSKEYDOWN)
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
            return;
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

        // Z-order: above the target root, but not over unrelated windows that are above it;
        // topmost/popup/tooltip targets require a topmost frame.
        var root = NativeMethods.GetAncestor(targetHwnd, NativeMethods.GA_ROOT);
        if (root == IntPtr.Zero)
            root = targetHwnd;
        var rootClass = WindowProbe.ClassNameOf(root);
        var rootEx = (uint)NativeMethods.GetWindowLong32(root, NativeMethods.GWL_EXSTYLE);
        var topmost = (rootEx & NativeMethods.WS_EX_TOPMOST) != 0 ||
                      rootClass.Equals("#32768", StringComparison.OrdinalIgnoreCase) ||
                      rootClass.Equals("tooltips_class32", StringComparison.OrdinalIgnoreCase);
        IntPtr insertAfter;
        if (topmost)
        {
            insertAfter = NativeMethods.HWND_TOPMOST;
        }
        else
        {
            var above = NativeMethods.GetWindow(root, NativeMethods.GW_HWNDPREV);
            if (above != IntPtr.Zero &&
                (NativeMethods.GetWindowLong32(above, NativeMethods.GWL_EXSTYLE) & NativeMethods.WS_EX_TOPMOST) == 0)
                insertAfter = above;
            else
                insertAfter = NativeMethods.HWND_TOP;
        }
        NativeMethods.SetWindowPos(_frame, insertAfter, 0, 0, 0, 0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);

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

    private void RenderHud()
    {
        if (_hud == IntPtr.Zero)
            return;
        const int size = HudSize;
        var pixels = new byte[size * size * 4];
        var c = size / 2.0;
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
                var baseR = 18.0 + (226.0 - 18.0) * ringWeight;
                var baseG = 24.0 + (241.0 - 24.0) * ringWeight;
                var baseB = 33.0 + (255.0 - 33.0) * ringWeight;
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

    private void RenderReticle()
    {
        if (_reticle == IntPtr.Zero)
            return;
        const int size = ReticleSize;
        var pixels = new byte[size * size * 4];
        var c = size / 2.0;
        for (var y = 0; y < size; ++y)
        {
            for (var x = 0; x < size; ++x)
            {
                var dx = x + 0.5 - c;
                var dy = y + 0.5 - c;
                var r = Math.Sqrt(dx * dx + dy * dy);
                var ring = Math.Clamp(1.9 - Math.Abs(r - 6.5), 0.0, 1.0);
                var tick = 0.0;
                if (r >= 7.0 && r <= 13.5)
                {
                    tick = Math.Max(
                        Math.Abs(dx) <= 1.15 ? Math.Clamp(1.6 - Math.Abs(dx) + 0.4, 0.0, 1.0) : 0.0,
                        Math.Abs(dy) <= 1.15 ? Math.Clamp(1.6 - Math.Abs(dy) + 0.4, 0.0, 1.0) : 0.0);
                }
                var alpha = Math.Clamp(Math.Max(ring, tick), 0.0, 1.0) * 0.96;
                if (alpha <= 0.004)
                    continue;
                var offset = (y * size + x) * 4;
                pixels[offset + 0] = (byte)Math.Round(255.0 * alpha);
                pixels[offset + 1] = (byte)Math.Round(205.0 * alpha);
                pixels[offset + 2] = (byte)Math.Round(96.0 * alpha);
                pixels[offset + 3] = (byte)Math.Round(alpha * 255.0);
            }
        }
        PresentLayered(_reticle, pixels, size, size, 0, 0, 255, showNoActivate: false);
    }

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
            NativeMethods.UpdateLayeredWindow(hwnd, IntPtr.Zero, ref dst, ref size, screenDc, ref src, 0, ref blend,
                NativeMethods.ULW_ALPHA);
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
        foreach (var hwnd in new[] { _reticle, _hud, _frame, _hidden })
        {
            if (hwnd != IntPtr.Zero)
                NativeMethods.DestroyWindow(hwnd);
        }
        _reticle = _hud = _frame = _hidden = IntPtr.Zero;
    }

    private void PostToUi(Action action)
    {
        if (_dispatcher.HasThreadAccess)
            action();
        else
            _dispatcher.TryEnqueue(() => action());
    }

    private void PostFault(string message)
    {
        if (_dispatcher.HasThreadAccess)
            Faulted?.Invoke(message);
        else
            _dispatcher.TryEnqueue(() => Faulted?.Invoke(message));
    }
}
