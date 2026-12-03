using System.Runtime.InteropServices;
using GlassSettings.Core.Platform;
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
/// Единственный владелец WCA_ACCENT_POLICY окна GlassSettings на Windows 10.
/// Acrylic = native SWCA ET4, Blur = native SWCA ET3, System = ET0 + solid-фон.
/// WinUI DesktopAcrylicController здесь намеренно не участвует: на Win10 он пишет в тот же
/// WCA_ACCENT_POLICY, поэтому совместное использование неизбежно переводило контроллер в Fallback.
/// </summary>
internal static class Win10SwcaBackdropService
{
    private enum MaterialOwner { None, NativeAcrylic, NativeBlur }

    private readonly record struct AccentKey(
        int EffectType,
        uint Tint,
        int Width,
        int Height,
        uint Dpi,
        bool Maximized);

    private static readonly UIntPtr SubclassId = new(0x4753_5731);
    private static readonly IntPtr SwcaTintTimerId = new(0x4751);
    private static readonly Win32WindowSubclass.Proc SubclassProc = OnSubclassMessage;
    private static Window? _window;
    private static Grid? _root;
    private static IntPtr _hwnd;
    private static IntPtr _subclassFn;
    private static AppWindowBackdropMode _mode;
    private static AppWindowBackdropMode? _queuedMode;
    private static bool _queuedForceNativeWrite;
    private static MaterialOwner _owner;
    private static bool? _solidDark;
    private static string? _policyBlock;
    private static bool _nativeAccentNeedsClear;
    private static bool _systemClearPending;
    private static bool _clearRetryQueued;
    private static AccentKey? _lastAccentAttempt;
    private static DispatcherQueueTimer? _reapplyTimer;
    private static bool _refreshClipPending;
    private static long _suppressUntil;
    private static bool _eventsEnabled;
    private static bool _sessionNotifications;
    private static bool _inSizeMove;
    private static bool _applying;
    private static bool _visibleCompositionCommitPending;
    private static bool _isWindowActive = true;
    private static Win10BlurNoiseOverlay? _blurNoiseOverlay;

    private static bool HasPendingClear => _systemClearPending ||
        (_nativeAccentNeedsClear && _owner == MaterialOwner.None);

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
        _isWindowActive = true;
        _blurNoiseOverlay = new Win10BlurNoiseOverlay(root);
        // Заставка сразу получает именно сохранённый режим, а не временный Acrylic.
        _mode = GlassSettingsRegistry.ReadWindowBackdrop().NormalizeForCurrentOs();
        _policyBlock = ReadPolicyBlock();
    }

    public static void EnableWindowEvents()
    {
        if (_window is not { } window || _eventsEnabled)
            return;

        _eventsEnabled = true;
        _isWindowActive = !IsWindowVisible(_hwnd) || GetForegroundWindow() == _hwnd;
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
        _blurNoiseOverlay?.Dispose();
        _blurNoiseOverlay = null;
        if (_hwnd != IntPtr.Zero)
            NativeHostInterop.CancelWin10WindowTintAnimation(_hwnd, clearCache: true);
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
        _queuedForceNativeWrite = false;
        _owner = MaterialOwner.None;
        _solidDark = null;
        _policyBlock = null;
        _nativeAccentNeedsClear = false;
        _systemClearPending = false;
        _clearRetryQueued = false;
        _lastAccentAttempt = null;
        _eventsEnabled = false;
        _sessionNotifications = false;
        _inSizeMove = false;
        _suppressUntil = 0;
        _visibleCompositionCommitPending = false;
        _isWindowActive = true;
    }

    public static void ApplySplash(bool forceNativeWrite = false)
    {
        if (_window is null)
            return;

        // Первый policy ставится на скрытый HWND; после Activate() запись подтверждается
        // на видимой composition target.
        if (forceNativeWrite)
            _lastAccentAttempt = null;
        ApplyCurrent(
            forceCompositionCommit: forceNativeWrite,
            flushCompositionCommit: forceNativeWrite);
    }

    public static void ApplyMode(AppWindowBackdropMode mode, bool forceNativeWrite = false)
    {
        if (_window is not { } window)
            return;
        if (_applying)
        {
            var needsQueue = _queuedMode is null;
            _queuedMode = mode;
            _queuedForceNativeWrite |= forceNativeWrite;
            if (needsQueue)
            {
                window.DispatcherQueue.TryEnqueue(() =>
                {
                    if (_window != window || _queuedMode is not { } latest)
                        return;
                    var force = _queuedForceNativeWrite;
                    _queuedMode = null;
                    _queuedForceNativeWrite = false;
                    ApplyMode(latest, force);
                });
            }
            return;
        }

        _queuedMode = null;
        _queuedForceNativeWrite = false;
        var changed = _mode != mode;
        if (changed)
        {
            CancelReapply();
            _mode = mode;
            _systemClearPending = mode == AppWindowBackdropMode.System
                && (_nativeAccentNeedsClear || _owner != MaterialOwner.None);
            _clearRetryQueued = false;
            _lastAccentAttempt = null;
        }
        else if (forceNativeWrite)
        {
            // Splash и shell используют разные XAML-сцены, поэтому accent подтверждается
            // перед первым кадром раскрытого shell.
            _lastAccentAttempt = null;
        }

        // ApplyMode — единственный атомарный проход UI для выбора темы/backdrop. Если запись
        // реально нужна (dedup проверяется ниже), завершаем её size+flush commit: на 18363
        // ET3 при смене tint и ET3↔ET4 иначе могут остаться на поверхности прошлого кадра.
        ApplyCurrent(
            refreshPolicy: true,
            forceCompositionCommit: true,
            flushCompositionCommit: true,
            allowTintAnimation: !changed && !forceNativeWrite);
    }

    public static void Refresh(bool materialPolicyChanged = false) =>
        ApplyCurrent(
            refreshPolicy: materialPolicyChanged || _mode != AppWindowBackdropMode.System,
            allowTintAnimation: !materialPolicyChanged);

    /// <summary>
    /// Подтвердить материал после первого XAML-кадра: на Windows 10 18363 создание
    /// accent-compatible surface завершается только после этого кадра.
    /// </summary>
    public static void ReassertStartupSplashAfterFrame()
    {
        if (_window is not { } window || !window.AppWindow.IsVisible
            || _mode == AppWindowBackdropMode.System)
        {
            return;
        }

        _lastAccentAttempt = null;
        ApplyCurrent(
            refreshPolicy: true,
            forceCompositionCommit: true,
            flushCompositionCommit: true);
    }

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

    private static void ApplyCurrent(
        bool refreshPolicy = false,
        bool refreshClip = false,
        bool forceCompositionCommit = false,
        bool flushCompositionCommit = false,
        bool allowTintAnimation = false)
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

            switch (_mode)
            {
                case AppWindowBackdropMode.Acrylic:
                    ApplyNativeMaterial(
                        window,
                        dark,
                        AppWindowBackdropMode.Acrylic,
                        Win10BackdropProfile.EffectTypeAcrylic,
                        MaterialOwner.NativeAcrylic,
                        refreshClip,
                        forceCompositionCommit,
                        flushCompositionCommit,
                        allowTintAnimation);
                    break;
                case AppWindowBackdropMode.Blur:
                    ApplyNativeMaterial(
                        window,
                        dark,
                        AppWindowBackdropMode.Blur,
                        Win10BackdropProfile.EffectTypeBlur,
                        MaterialOwner.NativeBlur,
                        refreshClip,
                        forceCompositionCommit,
                        flushCompositionCommit,
                        allowTintAnimation);
                    break;
                default:
                    ApplySystem(window, dark);
                    break;
            }
        }
        catch
        {
            SetOwner(MaterialOwner.None, dark);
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

    private static void ApplyNativeMaterial(
        Window window,
        bool dark,
        AppWindowBackdropMode mode,
        int effectType,
        MaterialOwner owner,
        bool refreshClip,
        bool forceCompositionCommit,
        bool flushCompositionCommit,
        bool allowTintAnimation)
    {
        var backdrop = EnsureBackdrop(window, mode);
        if (!backdrop.TryApplyWin10Mode(mode) || !backdrop.IsTargetConnected)
        {
            SetOwner(MaterialOwner.None, dark);
            _lastAccentAttempt = null;
            if (_nativeAccentNeedsClear)
                ClearAccent(dark);
            return;
        }

        if (_policyBlock is not null)
        {
            SetOwner(MaterialOwner.None, dark);
            _lastAccentAttempt = null;
            if (_nativeAccentNeedsClear)
                ClearAccent(dark);
            return;
        }

        var tint = Win10BackdropProfile.ResolveTint(dark, effectType, _isWindowActive);
        var key = ReadAccentKey(window, effectType, tint);
        if (!refreshClip && _lastAccentAttempt == key && _owner == owner)
        {
            // Hidden prime уже записал policy, но не мог commit-нуть невидимый HWND. При
            // visible confirmation SWCA write дедуплицируем, а DWM size commit всё равно нужен.
            var visible = IsWindowVisible(_hwnd);
            if (_visibleCompositionCommitPending && (forceCompositionCommit || visible))
            {
                var flush = flushCompositionCommit || visible;
                var committed = NativeHostInterop.CommitWin10WindowBackdrop(_hwnd, flush);
                _visibleCompositionCommitPending = !committed;
            }
            return;
        }

        var needsVisibleCommit = _visibleCompositionCommitPending
            && !(effectType == Win10BackdropProfile.EffectTypeBlur && IsZoomed(_hwnd));
        var canAnimateTint = allowTintAnimation
            && !refreshClip
            && !_inSizeMove
            && !needsVisibleCommit
            && _owner == owner
            && IsWindowVisible(_hwnd);
        if (canAnimateTint
            && NativeHostInterop.TryAnimateWin10WindowTint(
                _hwnd,
                dark,
                effectType,
                tint,
                Win10BackdropProfile.StateTransitionDurationFromRegistry))
        {
            _nativeAccentNeedsClear = true;
            _lastAccentAttempt = ReadAccentKey(window, effectType, tint);
            SetOwner(owner, dark, animateNoise: true);
            return;
        }

        var result = WriteAccent(
            dark,
            effectType,
            tint,
            forceCompositionCommit,
            flushCompositionCommit);
        _nativeAccentNeedsClear |= result.SetSucceeded != 0;
        _lastAccentAttempt = ReadAccentKey(window, effectType, tint);
        SetOwner(result.IsApplied ? owner : MaterialOwner.None, dark);

        if (!result.IsApplied && _nativeAccentNeedsClear)
            ClearAccent(dark);
    }

    private static void ApplySystem(Window window, bool dark)
    {
        SetOwner(MaterialOwner.None, dark);
        _lastAccentAttempt = null;
        if (window.SystemBackdrop is GlassWindowBackdrop backdrop)
            _ = backdrop.TryApplyWin10Mode(AppWindowBackdropMode.System);
        if (_systemClearPending || _nativeAccentNeedsClear)
            _systemClearPending = !ClearAccent(dark);
    }

    private static GlassWindowBackdrop EnsureBackdrop(Window window, AppWindowBackdropMode mode)
    {
        if (window.SystemBackdrop is GlassWindowBackdrop existing)
            return existing;

        var backdrop = new GlassWindowBackdrop(mode);
        window.SystemBackdrop = backdrop;
        return backdrop;
    }

    private static bool ClearAccent(bool dark)
    {
        var result = WriteAccent(dark, Win10BackdropProfile.EffectTypeNone, 0);
        if (result.IsApplied)
        {
            _nativeAccentNeedsClear = false;
            _lastAccentAttempt = null;
        }
        return result.IsApplied;
    }

    private static NativeHostInterop.WindowBackdropWriteResult WriteAccent(
        bool dark,
        int effectType,
        uint tint,
        bool forceCompositionCommit = false,
        bool flushCompositionCommit = false)
    {
        var result = NativeHostInterop.WriteWin10WindowBackdrop(_hwnd, dark, effectType, tint);
        var materialApplied = (effectType == Win10BackdropProfile.EffectTypeBlur
            || effectType == Win10BackdropProfile.EffectTypeAcrylic) && result.IsApplied;

        var visible = IsWindowVisible(_hwnd);
        if (materialApplied && !visible)
            _visibleCompositionCommitPending = true;

        // Любая реальная ET3/ET4 запись на уже видимом HWND требует commit. Это не общий
        // flush для reapply: AccentKey-dedup выше не допускает сюда неизменившиеся записи.
        if ((forceCompositionCommit || visible) && materialApplied)
        {
            var flush = flushCompositionCommit || visible;
            var committed = NativeHostInterop.CommitWin10WindowBackdrop(_hwnd, flush);
            _visibleCompositionCommitPending = !committed;
        }
        else if (effectType == Win10BackdropProfile.EffectTypeNone && result.IsApplied)
        {
            _visibleCompositionCommitPending = false;
        }

        _suppressUntil = Environment.TickCount64 + 400;
        return result;
    }

    private static void SetOwner(MaterialOwner owner, bool dark, bool animateNoise = false)
    {
        if (_root is { } root)
        {
            if (owner != MaterialOwner.None)
            {
                // Явный premultiplied transparent-black не позволяет WinUI заменить
                // прозрачную content surface непрозрачным цветом светлой темы.
                if (root.Background is not SolidColorBrush brush
                    || brush.Color.A != 0 || brush.Color.R != 0
                    || brush.Color.G != 0 || brush.Color.B != 0)
                {
                    root.Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));
                }
                _solidDark = null;
            }
            else if (_solidDark != dark || root.Background is null)
            {
                WindowBackdropService.ApplySolidRootBackground(root, dark);
                _solidDark = dark;
            }
        }
        _owner = owner;
        _blurNoiseOverlay?.Update(
            blurActive: owner == MaterialOwner.NativeBlur,
            dark: dark,
            windowActive: _isWindowActive,
            animate: animateNoise,
            durationMs: animateNoise ? Win10BackdropProfile.ReadStateTransitionDurationMs() : 0u);
    }

    private static void UpdatePolicy()
    {
        var block = ReadPolicyBlock();
        if (!string.Equals(block, _policyBlock, StringComparison.Ordinal))
            _lastAccentAttempt = null;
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

    private static AccentKey ReadAccentKey(Window window, int effectType, uint tint)
    {
        var size = window.AppWindow.Size;
        return new AccentKey(effectType, tint, size.Width, size.Height, GetDpiForWindow(_hwnd), IsZoomed(_hwnd));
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
        ApplyCurrent(refreshPolicy: true, refreshClip: refreshClip, allowTintAnimation: !refreshClip);
    }

    private static void OnWindowActivated(object? sender, WindowActivatedEventArgs args)
    {
        var nowActive = args.WindowActivationState != WindowActivationState.Deactivated;
        var changed = _isWindowActive != nowActive;
        _isWindowActive = nowActive;

        if (changed && !_inSizeMove && _mode != AppWindowBackdropMode.System)
        {
            if (_applying)
                ScheduleReapply();
            else
                ApplyCurrent(refreshPolicy: false, allowTintAnimation: true);
            return;
        }

        if (nowActive)
            ScheduleReapply();
    }

    private static void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (_applying || _inSizeMove)
            return;
        if (args.DidVisibilityChange || ((_mode != AppWindowBackdropMode.System || HasPendingClear)
            && (args.DidSizeChange || args.DidPresenterChange)))
        {
            ScheduleReapply(refreshClip: args.DidPresenterChange);
        }
    }

    private static IntPtr OnSubclassMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam, UIntPtr id, UIntPtr data)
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
            if (_owner != MaterialOwner.None)
            {
                _ = NativeHostInterop.SyncWin10WindowBackdropGeometry(
                    hwnd,
                    NativeHostInterop.Win10BackdropGeometryPhase.EnterSizeMove);
            }
        }

        // Client blur rect — приватная DWM-геометрия флагов 0x200/0x202. Она не растёт
        // автоматически вместе с HWND, поэтому обновляем её после DefSubclassProc на каждом
        // live-size кадре. Сам ET3/ET4 здесь не переписывается и composition kick не запускается.
        if (msg == WM_WINDOWPOSCHANGED)
        {
            var result = Win32WindowSubclass.CallDef(hwnd, msg, wParam, lParam);
            if (_owner != MaterialOwner.None)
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
            _ = NativeHostInterop.SyncWin10WindowBackdropGeometry(
                hwnd,
                NativeHostInterop.Win10BackdropGeometryPhase.ExitSizeMove);
            if (!_applying)
                ScheduleReapply(refreshClip: true);
            return result;
        }

        if (!_applying && msg is (WM_DPICHANGED or WM_WTSSESSION_CHANGE))
        {
            if (msg == WM_WTSSESSION_CHANGE)
                _lastAccentAttempt = null;
            ScheduleReapply(refreshClip: msg == WM_DPICHANGED);
        }
        // WM_SETTINGCHANGE здесь намеренно не обрабатывается. DesktopEnvironmentWatcher
        // дебаунсит тему/акцент/прозрачность и сначала синхронизирует RootGrid. Прямой reapply
        // раньше читал AppsUseLightTheme между двумя registry-записями, ставил светлый tint
        // под ещё тёмный XAML и создавал второй нативный переход во время WM_THEMECHANGED.

        return Win32WindowSubclass.CallDef(hwnd, msg, wParam, lParam);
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
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsZoomed(IntPtr hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hwnd);
}
