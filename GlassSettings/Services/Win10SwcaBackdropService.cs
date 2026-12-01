using System.Diagnostics;
using System.Runtime.InteropServices;
using GlassSettings.Core.Platform;
using GlassSettings.Core.Registry;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.UI.ViewManagement;
using WinRT.Interop;

namespace GlassSettings.Services;

internal static class Win10SwcaBackdropService
{
    private enum MaterialOwner { None, WinUiController, NativeBlur }

    private readonly record struct BlurKey(uint Tint, int Width, int Height, uint Dpi, bool Maximized);

    private static readonly UIntPtr SubclassId = new(0x4753_5731);
    private static readonly Win32WindowSubclass.Proc SubclassProc = OnSubclassMessage;
    private static Window? _window;
    private static Grid? _root;
    private static IntPtr _hwnd;
    private static IntPtr _subclassFn;
    private static AppWindowBackdropMode _mode;
    private static AppWindowBackdropMode? _queuedMode;
    private static MaterialOwner _owner;
    private static bool? _solidDark;
    private static string? _policyBlock;
    private static bool _recoverAcrylic;
    private static bool _nativeBlurNeedsClear;
    private static bool _systemClearPending;
    private static bool _clearRetryQueued;
    private static BlurKey? _lastBlurAttempt;
    private static DispatcherQueueTimer? _reapplyTimer;
    private static bool _refreshClipPending;
    private static long _suppressUntil;
    private static bool _eventsEnabled;
    private static bool _sessionNotifications;
    private static bool _inSizeMove;
    private static bool _applying;

    private static bool HasPendingClear => _systemClearPending ||
        (_nativeBlurNeedsClear && _owner != MaterialOwner.NativeBlur);

    internal static string Owner => _owner.ToString();

    public static bool IsApplicable() => !WindowsOsHelper.IsWindows11OrGreater();

    public static void Attach(Window window, Grid root)
    {
        if (!IsApplicable() || _window is not null)
            return;

        var hwnd = WindowNative.GetWindowHandle(window);
        if (hwnd == IntPtr.Zero)
            return;

        _window = window;
        _root = root;
        _hwnd = hwnd;
        _mode = window.SystemBackdrop is GlassWindowBackdrop
            ? AppWindowBackdropMode.Acrylic
            : AppWindowBackdropMode.System;
        _policyBlock = ReadPolicyBlock();
    }

    public static void EnableWindowEvents()
    {
        if (_window is not { } window || _eventsEnabled)
            return;

        _eventsEnabled = true;
        if (Win32WindowSubclass.Install(_hwnd, SubclassProc, SubclassId, out var fn))
        {
            _subclassFn = fn;
            const uint notifyForThisSession = 0;
            _sessionNotifications = WTSRegisterSessionNotification(_hwnd, notifyForThisSession);
        }
        window.Activated += OnWindowActivated;
        window.AppWindow.Changed += OnAppWindowChanged;
    }

    public static void Detach()
    {
        CancelReapply();
        if (_window is not null)
            WindowBackdropDiagnostics.CancelWin10ModeTrace();
        if (_window is { } window && _eventsEnabled)
        {
            window.Activated -= OnWindowActivated;
            window.AppWindow.Changed -= OnAppWindowChanged;
        }
        if (_sessionNotifications)
            WTSUnRegisterSessionNotification(_hwnd);
        if (_subclassFn != IntPtr.Zero)
            Win32WindowSubclass.Remove(_hwnd, _subclassFn, SubclassId);

        _window = null;
        _root = null;
        _hwnd = IntPtr.Zero;
        _subclassFn = IntPtr.Zero;
        _queuedMode = null;
        _owner = MaterialOwner.None;
        _solidDark = null;
        _policyBlock = null;
        _recoverAcrylic = false;
        _nativeBlurNeedsClear = false;
        _systemClearPending = false;
        _clearRetryQueued = false;
        _lastBlurAttempt = null;
        _eventsEnabled = false;
        _sessionNotifications = false;
        _inSizeMove = false;
        _suppressUntil = 0;
    }

    public static bool ApplySplash()
    {
        if (_window is not { } window)
            return false;

        ApplyCurrent();
        WindowBackdropDiagnostics.TraceWin10Snapshot(window, _root, "backdrop:splash-active");
        return true;
    }

    public static void ApplyMode(AppWindowBackdropMode mode)
    {
        if (_window is not { } window)
            return;
        if (_applying)
        {
            var needsQueue = _queuedMode is null;
            _queuedMode = mode;
            if (needsQueue)
            {
                window.DispatcherQueue.TryEnqueue(() =>
                {
                    if (_window == window && _queuedMode is { } latest)
                        ApplyMode(latest);
                });
            }
            return;
        }

        _queuedMode = null;
        var changed = _mode != mode;
        if (changed)
        {
            CancelReapply();
            WindowBackdropDiagnostics.CancelWin10ModeTrace();
            _mode = mode;
            _recoverAcrylic = false;
            _systemClearPending = mode == AppWindowBackdropMode.System && window.SystemBackdrop is GlassWindowBackdrop;
            _clearRetryQueued = false;
            _lastBlurAttempt = null;
        }

        ApplyCurrent(refreshPolicy: true);
        if (changed)
            WindowBackdropDiagnostics.TraceWin10Mode(window, _root, mode);
    }

    public static void Refresh(bool materialPolicyChanged = false) =>
        ApplyCurrent(refreshPolicy: materialPolicyChanged || _mode == AppWindowBackdropMode.Blur);

    internal static void OnTargetChanged(GlassWindowBackdrop backdrop)
    {
        if (_window is not { } window)
            return;

        window.DispatcherQueue.TryEnqueue(() =>
        {
            if (_window == window && ReferenceEquals(window.SystemBackdrop, backdrop))
                ApplyCurrent(refreshPolicy: true);
        });
    }

    private static void ApplyCurrent(bool refreshPolicy = false, bool refreshClip = false)
    {
        if (_applying || _window is not { } window)
            return;

        _applying = true;
        var dark = _solidDark ?? false;
        try
        {
            dark = AppThemeVisualResolver.ResolveIsDarkMode();
            if (refreshPolicy)
                UpdatePolicy();
            if (_mode == AppWindowBackdropMode.Acrylic)
                ApplyAcrylic(window, dark);
            else if (_mode == AppWindowBackdropMode.Blur)
                ApplyBlur(window, dark, refreshClip);
            else
                ApplySystem(window, dark);
        }
        catch (Exception ex)
        {
            SetOwner(MaterialOwner.None, dark);
            WindowBackdropDiagnostics.WriteLine($"win10: {_mode} apply failed: 0x{ex.HResult:X8} {ex.GetType().Name}");
        }
        finally
        {
            _applying = false;
        }

        if (!HasPendingClear)
            _clearRetryQueued = false;
        else if (!_clearRetryQueued && _eventsEnabled && !_inSizeMove && window.AppWindow.IsVisible)
        {
            _clearRetryQueued = true;
            ScheduleReapply();
        }
    }

    private static void ApplyAcrylic(Window window, bool dark)
    {
        if (_nativeBlurNeedsClear && !ClearAccent(dark, "handoff-to-acrylic"))
        {
            SetOwner(MaterialOwner.None, dark);
            return;
        }

        var backdrop = EnsureBackdrop(window, AppWindowBackdropMode.Acrylic);
        var recover = _recoverAcrylic && backdrop.CanRecoverWin10Acrylic();
        _recoverAcrylic &= !recover;
        SetOwner(backdrop.TryApplyWin10Mode(AppWindowBackdropMode.Acrylic, recover)
            ? MaterialOwner.WinUiController : MaterialOwner.None, dark);
    }

    private static void ApplyBlur(Window window, bool dark, bool refreshClip)
    {
        if (_policyBlock is { } block)
        {
            SetOwner(MaterialOwner.None, dark);
            if (window.SystemBackdrop is GlassWindowBackdrop existing && !existing.TryApplyWin10Mode(_mode))
                return;
            if (_nativeBlurNeedsClear)
                ClearAccent(dark, block);
            return;
        }

        var backdrop = EnsureBackdrop(window, AppWindowBackdropMode.Blur);
        if (!backdrop.TryApplyWin10Mode(AppWindowBackdropMode.Blur))
        {
            SetOwner(MaterialOwner.None, dark);
            return;
        }
        if (!backdrop.IsTargetConnected)
        {
            SetOwner(MaterialOwner.None, dark);
            _lastBlurAttempt = null;
            if (_nativeBlurNeedsClear)
                ClearAccent(dark, "target-lost");
            return;
        }

        var tint = Win10BackdropProfile.ResolveTint(dark);
        var key = ReadBlurKey(window, tint);
        if (!refreshClip && _lastBlurAttempt == key)
        {
            if (HasPendingClear)
                ClearAccent(dark, "blur-rollback");
            return;
        }

        var result = WriteAccent(dark, Win10BackdropProfile.EffectTypeBlur, tint);
        _nativeBlurNeedsClear |= result.SetSucceeded != 0;
        var applied = result.IsApplied;
        _lastBlurAttempt = ReadBlurKey(window, tint);
        SetOwner(applied ? MaterialOwner.NativeBlur : MaterialOwner.None, dark);
        TraceWrite("blur", Win10BackdropProfile.EffectTypeBlur, result);
        if (!applied && _nativeBlurNeedsClear)
            ClearAccent(dark, "blur-rollback");
    }

    private static void ApplySystem(Window window, bool dark)
    {
        SetOwner(MaterialOwner.None, dark);
        if (window.SystemBackdrop is GlassWindowBackdrop backdrop && !backdrop.TryApplyWin10Mode(AppWindowBackdropMode.System))
            return;
        if (_systemClearPending || _nativeBlurNeedsClear)
            _systemClearPending = !ClearAccent(dark, "system");
    }

    private static GlassWindowBackdrop EnsureBackdrop(Window window, AppWindowBackdropMode mode)
    {
        if (window.SystemBackdrop is GlassWindowBackdrop existing)
            return existing;

        var backdrop = new GlassWindowBackdrop(mode);
        window.SystemBackdrop = backdrop;
        return backdrop;
    }

    private static bool ClearAccent(bool dark, string reason)
    {
        var result = WriteAccent(dark, Win10BackdropProfile.EffectTypeNone, 0);
        if (result.IsApplied)
            _nativeBlurNeedsClear = false;
        TraceWrite(reason, Win10BackdropProfile.EffectTypeNone, result);
        return result.IsApplied;
    }

    private static NativeHostInterop.WindowBackdropWriteResult WriteAccent(bool dark, int effectType, uint tint)
    {
        var result = NativeHostInterop.WriteWin10WindowBackdrop(_hwnd, dark, effectType, tint);
        _suppressUntil = Environment.TickCount64 + 400;
        return result;
    }

    private static void SetOwner(MaterialOwner owner, bool dark)
    {
        if (_root is { } root)
        {
            if (owner != MaterialOwner.None)
            {
                if (root.Background is not null)
                    root.Background = null;
                _solidDark = null;
            }
            else if (_solidDark != dark || root.Background is null)
            {
                WindowBackdropService.ApplySolidRootBackground(root);
                _solidDark = dark;
            }
        }
        _owner = owner;
    }

    private static void UpdatePolicy()
    {
        var block = ReadPolicyBlock();
        if (block is not null)
            _recoverAcrylic = false;
        else if (_policyBlock is not null && _mode == AppWindowBackdropMode.Acrylic)
            _recoverAcrylic = true;

        if (!string.Equals(block, _policyBlock, StringComparison.Ordinal))
        {
            _lastBlurAttempt = null;
            WindowBackdropDiagnostics.WriteLine($"win10: policy={block ?? "allowed"}");
        }
        _policyBlock = block;
    }

    private static string? ReadPolicyBlock()
    {
        if (!NativeHostInterop.TryReadWin10BackdropPolicy(out var policy))
            return "unavailable";
        if (policy.HighContrast == 1)
            return "high-contrast";
        if (policy.BatterySaver == 1)
            return "battery-saver";
        if (policy.RemoteSession == 1)
            return "remote-session";
        if (policy.TransparencyEnabled >= 0)
            return policy.TransparencyEnabled == 0 ? "transparency-off" : null;

        try { return new UISettings().AdvancedEffectsEnabled ? null : "transparency-off"; }
        catch { return "unavailable"; }
    }

    private static BlurKey ReadBlurKey(Window window, uint tint)
    {
        var size = window.AppWindow.Size;
        return new BlurKey(tint, size.Width, size.Height, GetDpiForWindow(_hwnd), IsZoomed(_hwnd));
    }

    private static void ScheduleReapply(bool refreshClip = false)
    {
        if (!_eventsEnabled || _window is not { } window ||
            (_mode == AppWindowBackdropMode.System && !HasPendingClear))
            return;

        _refreshClipPending |= refreshClip;
        if (_reapplyTimer is null)
        {
            _reapplyTimer = window.DispatcherQueue.CreateTimer();
            _reapplyTimer.IsRepeating = false;
            _reapplyTimer.Tick += OnReapplyTick;
        }
        _reapplyTimer.Stop();
        _reapplyTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(120, _suppressUntil - Environment.TickCount64));
        _reapplyTimer.Start();
    }

    private static void CancelReapply()
    {
        if (_reapplyTimer is { } timer)
        {
            timer.Stop();
            timer.Tick -= OnReapplyTick;
            _reapplyTimer = null;
        }
        _refreshClipPending = false;
    }

    private static void OnReapplyTick(DispatcherQueueTimer sender, object args)
    {
        if (sender != _reapplyTimer)
            return;
        if (_applying || Environment.TickCount64 < _suppressUntil)
        {
            ScheduleReapply();
            return;
        }
        if (_inSizeMove || _window?.AppWindow.IsVisible != true)
            return;

        var refreshClip = _refreshClipPending;
        _refreshClipPending = false;
        ApplyCurrent(refreshPolicy: true, refreshClip: refreshClip);
    }

    private static void OnWindowActivated(object? sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState != WindowActivationState.Deactivated)
            ScheduleReapply();
    }

    private static void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (_applying || _inSizeMove)
            return;
        if (args.DidVisibilityChange || ((_mode == AppWindowBackdropMode.Blur || HasPendingClear)
            && (args.DidSizeChange || args.DidPresenterChange)))
            ScheduleReapply(refreshClip: args.DidPresenterChange);
    }

    private static IntPtr OnSubclassMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam, UIntPtr id, UIntPtr data)
    {
        const uint WM_SETTINGCHANGE = 0x001A;
        const uint WM_ENTERSIZEMOVE = 0x0231;
        const uint WM_EXITSIZEMOVE = 0x0232;
        const uint WM_WTSSESSION_CHANGE = 0x02B1;
        const uint WM_DPICHANGED = 0x02E0;

        if (msg == WM_ENTERSIZEMOVE)
            _inSizeMove = true;
        if (msg == WM_EXITSIZEMOVE)
            _inSizeMove = false;
        if (!_applying && msg is (WM_EXITSIZEMOVE or WM_DPICHANGED or WM_WTSSESSION_CHANGE or WM_SETTINGCHANGE))
            ScheduleReapply(refreshClip: msg is WM_EXITSIZEMOVE or WM_DPICHANGED);

        return Win32WindowSubclass.CallDef(hwnd, msg, wParam, lParam);
    }

    [Conditional("DEBUG")]
    private static void TraceWrite(string reason, int effectType, NativeHostInterop.WindowBackdropWriteResult result)
    {
        var set = result.SetAttempted == 0 ? "unavailable" : result.SetSucceeded != 0 ? "ok" : "fail";
        var clip = result.ClipRequired == 0 ? "n/a" : $"0x{result.ClipResult:X8}";
        StartupPhaseTrace.Mark($"win10-swca:write hwnd=0x{_hwnd.ToInt64():X} reason={reason} et={effectType} "
            + $"set={set} setErr={result.SetError} state={result.AccentState} flags=0x{result.AccentFlags:X} tint=0x{result.TintAbgr:X8} "
            + $"clip={clip} owner={_owner} {WindowBackdropDiagnostics.DescribeRootBackground(_root)} | "
            + WindowBackdropDiagnostics.DescribeProbe(_window));
    }

    [DllImport("wtsapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSRegisterSessionNotification(IntPtr hwnd, uint flags);

    [DllImport("wtsapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSUnRegisterSessionNotification(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsZoomed(IntPtr hwnd);
}
