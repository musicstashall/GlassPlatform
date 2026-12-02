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
    private static string _lastCompositionCommit = "n/a";
    private static bool _startupShowArmed;
    private static bool _startupShowApplying;
    private static bool _startupShowApplied;

    private static bool HasPendingClear => _systemClearPending ||
        (_nativeAccentNeedsClear && _owner == MaterialOwner.None);

    internal static string Owner => _owner.ToString();

    private static string StartupShowState => _startupShowApplying
        ? "applying"
        : _startupShowApplied
            ? "applied"
            : _startupShowArmed ? "armed" : "idle";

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
        // Заставка сразу получает именно сохранённый режим, а не временный Acrylic.
        _mode = GlassSettingsRegistry.ReadWindowBackdrop().NormalizeForCurrentOs();
        _policyBlock = ReadPolicyBlock();
    }

    public static void EnableWindowEvents()
    {
        if (_window is not { } window || _eventsEnabled)
            return;

        _eventsEnabled = true;
        if (EnsureWindowSubclass())
        {
            const uint notifyForThisSession = 0;
            _sessionNotifications = WTSRegisterSessionNotification(_hwnd, notifyForThisSession);
        }
        window.Activated += OnWindowActivated;
        window.AppWindow.Changed += OnAppWindowChanged;
    }

    private static bool EnsureWindowSubclass()
    {
        if (_subclassFn != IntPtr.Zero)
            return true;
        if (!Win32WindowSubclass.Install(_hwnd, SubclassProc, SubclassId, out var fn))
            return false;

        _subclassFn = fn;
        return true;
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
        _lastCompositionCommit = "n/a";
        _startupShowArmed = false;
        _startupShowApplying = false;
        _startupShowApplied = false;
    }

    /// <summary>
    /// Во время скрытого startup только ставит непрозрачно-чёрный root и ранний subclass.
    /// Сам SWCA write выполняется синхронно из <c>WM_SHOWWINDOW(TRUE)</c>: ShowWindow уже начал
    /// транзакцию показа, но ещё не вернул управление и окно не представлено пользователю.
    /// </summary>
    public static bool ArmSplashBeforeShow(string phase = "backdrop:splash-armed-before-show")
    {
        if (_window is not { } window || window.AppWindow.IsVisible || !EnsureWindowSubclass())
            return false;

        SetStartupBlackBackground();
        _startupShowArmed = true;
        _startupShowApplied = false;
        StartupPhaseTrace.Mark(
            $"backdrop:startup-black showHook=armed | "
            + $"{WindowBackdropDiagnostics.DescribeRootBackground(_root)} | "
            + WindowBackdropDiagnostics.DescribeProbe(window));
        WindowBackdropDiagnostics.TraceWin10Snapshot(window, _root, phase);
        return true;
    }

    private static void ApplyStartupMaterialDuringShow(string trigger)
    {
        if (!_startupShowArmed || _startupShowApplying || _window is not { } window)
            return;

        _startupShowArmed = false;
        _startupShowApplying = true;
        try
        {
            _lastAccentAttempt = null;
            ApplyCurrent(refreshPolicy: true);

            // WM_SHOWWINDOW продолжит штатную visibility/composition transaction после callback.
            // Не оставляем pending commit, иначе первый dedup после показа снова включит эффект поздно.
            _visibleCompositionCommitPending = false;
            _lastCompositionCommit = "show-window";
            _startupShowApplied = true;
            StartupPhaseTrace.Mark(
                $"win10-swca:applied-in-show trigger={trigger} commit={_lastCompositionCommit} owner={_owner} "
                + $"{WindowBackdropDiagnostics.DescribeRootBackground(_root)} | "
                + WindowBackdropDiagnostics.DescribeProbe(window));
            WindowBackdropDiagnostics.TraceWin10Snapshot(
                window,
                _root,
                "backdrop:splash-applied-in-show");
        }
        finally
        {
            _startupShowApplying = false;
        }
    }

    private static void SetStartupBlackBackground()
    {
        if (_root is not { } root)
            return;

        if (root.Background is not SolidColorBrush brush
            || brush.Color.A != 255 || brush.Color.R != 0
            || brush.Color.G != 0 || brush.Color.B != 0)
        {
            root.Background = new SolidColorBrush(Color.FromArgb(255, 0, 0, 0));
        }
        _solidDark = true;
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
            WindowBackdropDiagnostics.CancelWin10ModeTrace();
            _mode = mode;
            _systemClearPending = mode == AppWindowBackdropMode.System
                && (_nativeAccentNeedsClear || _owner != MaterialOwner.None);
            _clearRetryQueued = false;
            _lastAccentAttempt = null;
        }
        else if (forceNativeWrite)
        {
            // Splash и shell используют разные XAML-сцены. Даже если mode/tint/size те же,
            // после раскрытия shell accent надо подтвердить до его первого кадра.
            _lastAccentAttempt = null;
            WindowBackdropDiagnostics.WriteLine($"win10: force-native-write mode={mode} phase=shell-reveal");
        }

        // ApplyMode — единственный атомарный проход UI для выбора темы/backdrop. Если запись
        // реально нужна (dedup проверяется ниже), завершаем её size+flush commit: на 18363
        // ET3 при смене tint и ET3↔ET4 иначе могут остаться на поверхности прошлого кадра.
        ApplyCurrent(
            refreshPolicy: true,
            forceCompositionCommit: true,
            flushCompositionCommit: true);
        if (changed)
            WindowBackdropDiagnostics.TraceWin10Mode(window, _root, mode);
    }

    public static void Refresh(bool materialPolicyChanged = false)
    {
        // Startup до reveal не переписывает уже primed policy на видимом HWND.
        // После reveal EnableWindowEvents разрешает обычные runtime refresh/reapply.
        if (!_eventsEnabled)
            return;
        ApplyCurrent(refreshPolicy: materialPolicyChanged || _mode != AppWindowBackdropMode.System);
    }

    internal static void OnTargetChanged(GlassWindowBackdrop backdrop)
    {
        // До reveal startup policy уже записан на скрытый HWND. Configuration callback от
        // первого Activate не должен превращаться в запоздалый visible SWCA write.
        if (!_eventsEnabled || _window is not { } window)
            return;

        window.DispatcherQueue.TryEnqueue(() =>
        {
            if (_eventsEnabled && _window == window && ReferenceEquals(window.SystemBackdrop, backdrop))
                ApplyCurrent(refreshPolicy: true);
        });
    }

    private static void ApplyCurrent(
        bool refreshPolicy = false,
        bool refreshClip = false,
        bool forceCompositionCommit = false,
        bool flushCompositionCommit = false)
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
                        flushCompositionCommit);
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
                        flushCompositionCommit);
                    break;
                default:
                    ApplySystem(window, dark);
                    break;
            }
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

    private static void ApplyNativeMaterial(
        Window window,
        bool dark,
        AppWindowBackdropMode mode,
        int effectType,
        MaterialOwner owner,
        bool refreshClip,
        bool forceCompositionCommit,
        bool flushCompositionCommit)
    {
        var backdrop = EnsureBackdrop(window, mode);
        if (!backdrop.TryApplyWin10Mode(mode) || !backdrop.IsTargetConnected)
        {
            SetOwner(MaterialOwner.None, dark);
            _lastAccentAttempt = null;
            if (_nativeAccentNeedsClear)
                ClearAccent(dark, "target-lost");
            return;
        }

        if (_policyBlock is { } block)
        {
            SetOwner(MaterialOwner.None, dark);
            _lastAccentAttempt = null;
            if (_nativeAccentNeedsClear)
                ClearAccent(dark, block);
            return;
        }

        var tint = Win10BackdropProfile.ResolveTint(dark, effectType);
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
                _lastCompositionCommit = committed
                    ? (flush ? "ok(flush,dedup)" : "ok(dedup)")
                    : "fail(dedup)";
                TraceWrite("commit-dedup", effectType, default);
            }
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
        TraceWrite(mode == AppWindowBackdropMode.Acrylic ? "acrylic" : "blur", effectType, result);

        if (!result.IsApplied && _nativeAccentNeedsClear)
            ClearAccent(dark, "material-rollback");
    }

    private static void ApplySystem(Window window, bool dark)
    {
        SetOwner(MaterialOwner.None, dark);
        _lastAccentAttempt = null;
        if (window.SystemBackdrop is GlassWindowBackdrop backdrop)
            _ = backdrop.TryApplyWin10Mode(AppWindowBackdropMode.System);
        if (_systemClearPending || _nativeAccentNeedsClear)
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
        {
            _nativeAccentNeedsClear = false;
            _lastAccentAttempt = null;
        }
        TraceWrite(reason, Win10BackdropProfile.EffectTypeNone, result);
        return result.IsApplied;
    }

    private static NativeHostInterop.WindowBackdropWriteResult WriteAccent(
        bool dark,
        int effectType,
        uint tint,
        bool forceCompositionCommit = false,
        bool flushCompositionCommit = false)
    {
        var result = NativeHostInterop.WriteWin10WindowBackdrop(
            _hwnd,
            dark,
            effectType,
            tint,
            beforeShow: _startupShowApplying);
        _lastCompositionCommit = "n/a";
        var materialApplied = (effectType == Win10BackdropProfile.EffectTypeBlur
            || effectType == Win10BackdropProfile.EffectTypeAcrylic) && result.IsApplied;

        // В WM_SHOWWINDOW visibility bit на разных Win10 builds может уже читаться как TRUE,
        // но ShowWindow ещё не представил окно. Не запускаем здесь 1px/DwmFlush: policy должен
        // попасть в продолжающуюся штатную show transaction, а не создавать отдельный кадр.
        var visible = !_startupShowApplying && IsWindowVisible(_hwnd);
        if (materialApplied && !visible)
            _visibleCompositionCommitPending = true;

        // Любая реальная ET3/ET4 запись на уже видимом HWND требует commit. Это не общий
        // flush для reapply: AccentKey-dedup выше не допускает сюда неизменившиеся записи.
        if ((forceCompositionCommit || visible) && materialApplied)
        {
            var flush = flushCompositionCommit || visible;
            var committed = NativeHostInterop.CommitWin10WindowBackdrop(_hwnd, flush);
            _visibleCompositionCommitPending = !committed;
            _lastCompositionCommit = committed
                ? (flush ? "ok(flush)" : "ok")
                : "fail";
        }
        else if (effectType == Win10BackdropProfile.EffectTypeNone && result.IsApplied)
        {
            _visibleCompositionCommitPending = false;
        }

        _suppressUntil = Environment.TickCount64 + 400;
        return result;
    }

    private static void SetOwner(MaterialOwner owner, bool dark)
    {
        if (_root is { } root)
        {
            if (owner != MaterialOwner.None)
            {
                // null оставляет WinUI право очистить корневую content-surface цветом темы.
                // На 18363 это даёт ровно белый Light splash/кадр поверх исправного SWCA.
                // AC18 доказал, что alpha=1 именно на XAML root Light не исправляет, поэтому
                // возвращаем одинаковый premultiplied transparent-black без побочного tint.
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
    }

    private static void UpdatePolicy()
    {
        var block = ReadPolicyBlock();
        if (!string.Equals(block, _policyBlock, StringComparison.Ordinal))
        {
            _lastAccentAttempt = null;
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
        if (args.DidVisibilityChange || ((_mode != AppWindowBackdropMode.System || HasPendingClear)
            && (args.DidSizeChange || args.DidPresenterChange)))
        {
            ScheduleReapply(refreshClip: args.DidPresenterChange);
        }
    }

    private static bool HasWindowPosFlag(IntPtr lParam, uint flag)
    {
        if (lParam == IntPtr.Zero)
            return false;
        try { return (Marshal.PtrToStructure<WindowPos>(lParam).Flags & flag) != 0; }
        catch { return false; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowPos
    {
        public IntPtr Hwnd;
        public IntPtr HwndInsertAfter;
        public int X;
        public int Y;
        public int Width;
        public int Height;
        public uint Flags;
    }

    private static IntPtr OnSubclassMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam, UIntPtr id, UIntPtr data)
    {
        const uint WM_SHOWWINDOW = 0x0018;
        const uint WM_WINDOWPOSCHANGING = 0x0046;
        const uint WM_ENTERSIZEMOVE = 0x0231;
        const uint WM_EXITSIZEMOVE = 0x0232;
        const uint WM_WTSSESSION_CHANGE = 0x02B1;
        const uint WM_DPICHANGED = 0x02E0;
        const uint SWP_SHOWWINDOW = 0x0040;

        // TRUE приходит синхронно из первого ShowWindow внутри Activate. Policy ставим до
        // DefSubclassProc: root ещё чёрный, а фактическое представление окна ещё не выполнено.
        // SWP_SHOWWINDOW — запасной эквивалент для builds, не приславших WM_SHOWWINDOW.
        if (_startupShowArmed)
        {
            if (msg == WM_SHOWWINDOW && wParam != IntPtr.Zero)
                ApplyStartupMaterialDuringShow("wm-showwindow");
            else if (msg == WM_WINDOWPOSCHANGING && HasWindowPosFlag(lParam, SWP_SHOWWINDOW))
                ApplyStartupMaterialDuringShow("swp-showwindow");
        }

        if (msg == WM_ENTERSIZEMOVE)
            _inSizeMove = true;
        if (msg == WM_EXITSIZEMOVE)
            _inSizeMove = false;
        if (!_applying && msg is (WM_EXITSIZEMOVE or WM_DPICHANGED or WM_WTSSESSION_CHANGE))
        {
            if (msg == WM_WTSSESSION_CHANGE)
                _lastAccentAttempt = null;
            ScheduleReapply(refreshClip: msg is WM_EXITSIZEMOVE or WM_DPICHANGED);
        }
        // WM_SETTINGCHANGE здесь намеренно не обрабатывается. DesktopEnvironmentWatcher
        // дебаунсит тему/акцент/прозрачность и сначала синхронизирует RootGrid. Прямой reapply
        // раньше читал AppsUseLightTheme между двумя registry-записями, ставил светлый tint
        // под ещё тёмный XAML и создавал второй нативный переход во время WM_THEMECHANGED.

        return Win32WindowSubclass.CallDef(hwnd, msg, wParam, lParam);
    }

    private static void TraceWrite(string reason, int effectType, NativeHostInterop.WindowBackdropWriteResult result)
    {
        var set = result.SetAttempted == 0 ? "unavailable" : result.SetSucceeded != 0 ? "ok" : "fail";
        var clip = result.ClipRequired == 0 ? "n/a" : $"0x{result.ClipResult:X8}";
        StartupPhaseTrace.Mark($"win10-swca:write hwnd=0x{_hwnd.ToInt64():X} reason={reason} et={effectType} "
            + $"set={set} setErr={result.SetError} state={result.AccentState} flags=0x{result.AccentFlags:X} tint=0x{result.TintAbgr:X8} "
            + $"clip={clip} commit={_lastCompositionCommit} startupShow={StartupShowState} owner={_owner} "
            + $"{WindowBackdropDiagnostics.DescribeRootBackground(_root)} | "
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

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hwnd);
}
