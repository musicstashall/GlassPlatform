using System.Runtime.InteropServices;
using GlassSettings.Core.Registry;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using Windows.UI.ViewManagement;
using WinRT.Interop;

namespace GlassSettings.Services;

/// <summary>
/// Per-window Win10 acrylic owner for auxiliary windows. It mirrors the main-window SWCA path,
/// but its mode is always Acrylic and never follows the WindowBackdrop preference.
/// </summary>
internal sealed class Win10AcrylicWindowBackdropService : IDisposable
{
    private readonly record struct AccentKey(
        uint Tint,
        int Width,
        int Height,
        uint Dpi,
        bool Maximized);

    private static readonly UIntPtr SubclassId = new(0x4753_5741); // GSWA
    private static readonly IntPtr SwcaTintTimerId = new(0x4751);

    private readonly Window _window;
    private readonly Grid _root;
    private readonly FrameworkElement _themeRoot;
    private readonly Win32WindowSubclass.Proc _subclassProc;
    private readonly IntPtr _hwnd;
    private readonly GlassWindowBackdrop _backdrop;
    private readonly DispatcherQueueTimer _reapplyTimer;
    private DesktopEnvironmentWatcher? _environmentWatcher;
    private IntPtr _subclassFn;
    private bool _sessionNotifications;
    private bool _disposed;
    private bool _applying;
    private bool _inSizeMove;
    private bool _accentApplied;
    private bool _visibleCompositionCommitPending;
    private bool _forceWritePending;
    private bool _firstFramePending = true;
    private bool _isWindowActive = true;
    private AccentKey? _lastAccentAttempt;

    private Win10AcrylicWindowBackdropService(
        Window window,
        Grid root,
        FrameworkElement themeRoot)
    {
        _window = window;
        _root = root;
        _themeRoot = themeRoot;
        _hwnd = WindowNative.GetWindowHandle(window);
        _subclassProc = OnSubclassMessage;

        _reapplyTimer = window.DispatcherQueue.CreateTimer();
        _reapplyTimer.Interval = TimeSpan.FromMilliseconds(120);
        _reapplyTimer.IsRepeating = false;
        _reapplyTimer.Tick += OnReapplyTick;

        _backdrop = new GlassWindowBackdrop(AppWindowBackdropMode.Acrylic);
        _backdrop.TargetConnectionChanged += OnBackdropTargetConnectionChanged;
    }

    public static Win10AcrylicWindowBackdropService? TryAttach(
        Window window,
        Grid root,
        FrameworkElement themeRoot)
    {
        if (!Win10SwcaBackdropService.IsApplicable())
            return null;

        var service = new Win10AcrylicWindowBackdropService(window, root, themeRoot);
        if (service._hwnd == IntPtr.Zero)
        {
            service.Dispose();
            return null;
        }

        try
        {
            service.Attach();
            return service;
        }
        catch
        {
            service.Dispose();
            return null;
        }
    }

    /// <summary>Re-read theme/policy and reapply fixed Acrylic without consulting WindowBackdrop.</summary>
    public void Refresh(bool forceNativeWrite = false)
    {
        if (_disposed)
            return;

        if (forceNativeWrite)
            _lastAccentAttempt = null;
        ApplyCurrent(forceNativeWrite, allowTintAnimation: !forceNativeWrite);
    }

    private void Attach()
    {
        if (_hwnd == IntPtr.Zero)
            return;

        // Acrylic needs an alpha-capable composition root on Win10. Controls keep their actual
        // application theme in the nested scene root owned by the window.
        // Сначала composition root, затем UI scene: обратный порядок на Win10 оставлял
        // ThemeResource-кисти дочерней сцены в Dark после принудительной темы родителя.
        _root.RequestedTheme = ElementTheme.Dark;
        AppThemeService.ApplyFromRegistry(_themeRoot);
        SetSolidFallback();

        _window.Activated += OnWindowActivated;
        _window.AppWindow.Changed += OnAppWindowChanged;
        CompositionTarget.Rendered += OnFirstFrameRendered;

        if (Win32WindowSubclass.Install(_hwnd, _subclassProc, SubclassId, out var fn))
        {
            _subclassFn = fn;
            const uint notifyForThisSession = 0;
            _sessionNotifications = WTSRegisterSessionNotification(_hwnd, notifyForThisSession);
        }

        _environmentWatcher = DesktopEnvironmentWatcher.Current;
        if (_environmentWatcher is not null)
            _environmentWatcher.Changed += OnDesktopEnvironmentChanged;

        _window.SystemBackdrop = _backdrop;
        ApplyCurrent();
    }

    private void ApplyCurrent(bool forceNativeWrite = false, bool allowTintAnimation = false)
    {
        if (_disposed || _applying || _hwnd == IntPtr.Zero)
            return;

        _applying = true;
        try
        {
            var dark = AppThemeVisualResolver.ResolveIsDarkMode();
            _backdrop.RefreshThemeColors();

            if (!_backdrop.TryApplyWin10Mode(AppWindowBackdropMode.Acrylic) || IsMaterialBlocked())
            {
                ClearAccent(dark);
                SetSolidFallback(dark);
                return;
            }

            var tint = Win10BackdropProfile.ResolveTint(
                dark,
                Win10BackdropProfile.EffectTypeAcrylic,
                _isWindowActive);
            var key = ReadAccentKey(tint);
            var visible = IsWindowVisible(_hwnd);

            if (!forceNativeWrite && _accentApplied && _lastAccentAttempt == key)
            {
                if (_visibleCompositionCommitPending && visible)
                {
                    var committed = NativeHostInterop.CommitWin10WindowBackdrop(_hwnd, flush: true);
                    _visibleCompositionCommitPending = !committed;
                }
                SetTransparentRoot();
                return;
            }

            var canAnimateTint = allowTintAnimation
                && !forceNativeWrite
                && !_inSizeMove
                && !_visibleCompositionCommitPending
                && _accentApplied
                && visible;
            if (canAnimateTint
                && NativeHostInterop.TryAnimateWin10WindowTint(
                    _hwnd,
                    dark,
                    Win10BackdropProfile.EffectTypeAcrylic,
                    tint,
                    Win10BackdropProfile.StateTransitionDurationFromRegistry))
            {
                _lastAccentAttempt = ReadAccentKey(tint);
                SetTransparentRoot();
                return;
            }

            var result = NativeHostInterop.WriteWin10WindowBackdrop(
                _hwnd,
                dark,
                Win10BackdropProfile.EffectTypeAcrylic,
                tint);
            _lastAccentAttempt = ReadAccentKey(tint);
            _accentApplied = result.IsApplied;

            if (!_accentApplied)
            {
                if (result.SetSucceeded != 0)
                    ClearAccent(dark);
                SetSolidFallback(dark);
                return;
            }

            SetTransparentRoot();
            if (forceNativeWrite || visible)
            {
                var committed = NativeHostInterop.CommitWin10WindowBackdrop(
                    _hwnd,
                    flush: visible);
                _visibleCompositionCommitPending = !committed;
            }
            else
            {
                _visibleCompositionCommitPending = true;
            }
        }
        catch
        {
            _accentApplied = false;
            _lastAccentAttempt = null;
            SetSolidFallback();
        }
        finally
        {
            _applying = false;
        }
    }

    private bool IsMaterialBlocked()
    {
        if (!NativeHostInterop.TryReadWin10BackdropPolicy(out var policy))
            return true;
        if (policy.HighContrast == 1 || policy.BatterySaver == 1 || policy.RemoteSession == 1)
            return true;
        if (policy.TransparencyEnabled >= 0)
            return policy.TransparencyEnabled == 0;

        try { return !new UISettings().AdvancedEffectsEnabled; }
        catch { return true; }
    }

    private void ClearAccent(bool dark)
    {
        if (!_accentApplied && _lastAccentAttempt is null)
            return;

        var result = NativeHostInterop.WriteWin10WindowBackdrop(
            _hwnd,
            dark,
            Win10BackdropProfile.EffectTypeNone,
            0);
        if (result.IsApplied)
        {
            _accentApplied = false;
            _lastAccentAttempt = null;
            _visibleCompositionCommitPending = false;
        }
    }

    private void SetTransparentRoot()
    {
        if (_root.Background is not SolidColorBrush brush
            || brush.Color.A != 0 || brush.Color.R != 0
            || brush.Color.G != 0 || brush.Color.B != 0)
        {
            _root.Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));
        }
    }

    private void SetSolidFallback(bool? dark = null) =>
        WindowBackdropService.ApplySolidRootBackground(_root, dark);

    private AccentKey ReadAccentKey(uint tint)
    {
        var size = _window.AppWindow.Size;
        return new AccentKey(tint, size.Width, size.Height, GetDpiForWindow(_hwnd), IsZoomed(_hwnd));
    }

    private void ScheduleReapply(bool forceNativeWrite = false)
    {
        if (_disposed)
            return;

        _forceWritePending |= forceNativeWrite;
        _reapplyTimer.Stop();
        _reapplyTimer.Start();
    }

    private void OnReapplyTick(DispatcherQueueTimer sender, object args)
    {
        if (_disposed || _inSizeMove || !_window.AppWindow.IsVisible)
            return;

        var force = _forceWritePending;
        _forceWritePending = false;
        ApplyCurrent(force, allowTintAnimation: !force);
    }

    private void OnWindowActivated(object? sender, WindowActivatedEventArgs args)
    {
        var nowActive = args.WindowActivationState != WindowActivationState.Deactivated;
        var changed = _isWindowActive != nowActive;
        _isWindowActive = nowActive;

        // Первый visible write соответствует post-Activate подтверждению главного окна.
        if (_firstFramePending)
        {
            if (nowActive)
                ApplyCurrent(forceNativeWrite: true);
            return;
        }

        if (changed && !_inSizeMove)
        {
            if (_applying)
                ScheduleReapply();
            else
                ApplyCurrent(allowTintAnimation: true);
            return;
        }

        if (nowActive)
            ScheduleReapply();
    }

    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (_applying || _inSizeMove)
            return;

        if (args.DidVisibilityChange || args.DidSizeChange || args.DidPresenterChange)
            ScheduleReapply(forceNativeWrite: args.DidPresenterChange);
    }

    private void OnBackdropTargetConnectionChanged(object? sender, EventArgs args)
    {
        if (!_disposed)
            _window.DispatcherQueue.TryEnqueue(() => Refresh(forceNativeWrite: true));
    }

    private void OnFirstFrameRendered(object? sender, RenderedEventArgs args)
    {
        if (!_firstFramePending || !_root.IsLoaded || _root.ActualWidth <= 0 || _root.ActualHeight <= 0
            || _root.XamlRoot?.IsHostVisible != true)
        {
            return;
        }

        _firstFramePending = false;
        CompositionTarget.Rendered -= OnFirstFrameRendered;
        _window.DispatcherQueue.TryEnqueue(() => Refresh(forceNativeWrite: true));
    }

    private void OnDesktopEnvironmentChanged(object? sender, DesktopEnvironmentChangedEventArgs args)
    {
        if (args.ThemeChanged)
            AppThemeService.ApplyFromRegistry(_themeRoot);
        if (args.ThemeChanged || args.MaterialPolicyChanged)
            ScheduleReapply(forceNativeWrite: args.MaterialPolicyChanged);
    }

    private IntPtr OnSubclassMessage(
        IntPtr hwnd,
        uint msg,
        IntPtr wParam,
        IntPtr lParam,
        UIntPtr id,
        UIntPtr data)
    {
        const uint WM_SIZE = 0x0005;
        const uint WM_WINDOWPOSCHANGED = 0x0047;
        const uint WM_NCDESTROY = 0x0082;
        const uint WM_TIMER = 0x0113;
        const uint WM_ENTERSIZEMOVE = 0x0231;
        const uint WM_EXITSIZEMOVE = 0x0232;
        const uint WM_WTSSESSION_CHANGE = 0x02B1;
        const uint WM_DPICHANGED = 0x02E0;

        // Подавляем синтетический 1px шаг высоты (h ↔ h-1) при SWCA Acrylic kick/анимации
        // и обрабатываем таймер интерполяции тинта (0x4751) до DefSubclassProc.
        if ((msg == WM_WINDOWPOSCHANGED
                || msg == WM_SIZE
                || msg == WM_NCDESTROY
                || (msg == WM_TIMER && wParam == SwcaTintTimerId))
            && NativeHostInterop.TryHandleWin10BackdropMessage(hwnd, msg, wParam))
        {
            return IntPtr.Zero;
        }

        if (msg == WM_ENTERSIZEMOVE)
        {
            _inSizeMove = true;
            if (_accentApplied)
            {
                _ = NativeHostInterop.SyncWin10WindowBackdropGeometry(
                    hwnd,
                    NativeHostInterop.Win10BackdropGeometryPhase.EnterSizeMove);
            }
        }

        if (msg == WM_WINDOWPOSCHANGED)
        {
            var result = Win32WindowSubclass.CallDef(hwnd, msg, wParam, lParam);
            if (_accentApplied)
            {
                _ = NativeHostInterop.SyncWin10WindowBackdropGeometry(
                    hwnd,
                    NativeHostInterop.Win10BackdropGeometryPhase.WindowPosChanged);
            }
            return result;
        }

        if (msg == WM_EXITSIZEMOVE)
        {
            var result = Win32WindowSubclass.CallDef(hwnd, msg, wParam, lParam);
            _inSizeMove = false;
            if (_accentApplied)
            {
                _ = NativeHostInterop.SyncWin10WindowBackdropGeometry(
                    hwnd,
                    NativeHostInterop.Win10BackdropGeometryPhase.ExitSizeMove);
            }
            ScheduleReapply(forceNativeWrite: true);
            return result;
        }

        if (msg is (WM_DPICHANGED or WM_WTSSESSION_CHANGE))
            ScheduleReapply(forceNativeWrite: true);

        return Win32WindowSubclass.CallDef(hwnd, msg, wParam, lParam);
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _reapplyTimer.Stop();
        _reapplyTimer.Tick -= OnReapplyTick;
        CompositionTarget.Rendered -= OnFirstFrameRendered;
        _window.Activated -= OnWindowActivated;
        _window.AppWindow.Changed -= OnAppWindowChanged;
        _backdrop.TargetConnectionChanged -= OnBackdropTargetConnectionChanged;

        if (_environmentWatcher is not null)
        {
            _environmentWatcher.Changed -= OnDesktopEnvironmentChanged;
            _environmentWatcher = null;
        }

        if (_accentApplied)
        {
            _ = NativeHostInterop.WriteWin10WindowBackdrop(
                _hwnd,
                AppThemeVisualResolver.ResolveIsDarkMode(),
                Win10BackdropProfile.EffectTypeNone,
                0);
        }
        NativeHostInterop.CancelWin10WindowTintAnimation(_hwnd, clearCache: true);

        if (_sessionNotifications)
            WTSUnRegisterSessionNotification(_hwnd);
        if (_subclassFn != IntPtr.Zero)
            Win32WindowSubclass.Remove(_hwnd, _subclassFn, SubclassId);

        _sessionNotifications = false;
        _subclassFn = IntPtr.Zero;
        _accentApplied = false;
        _lastAccentAttempt = null;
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

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hwnd);
}
