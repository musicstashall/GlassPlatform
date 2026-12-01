using GlassSettings.Core.Platform;
using GlassSettings.Core.Registry;
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.UI;

namespace GlassSettings.Services;

public sealed class GlassWindowBackdrop : SystemBackdrop
{
    private readonly bool _win10 = !WindowsOsHelper.IsWindows11OrGreater();
    private MicaController? _mica;
    private DesktopAcrylicController? _acrylic;
    private ICompositionSupportsSystemBackdrop? _target;
    private SystemBackdropConfiguration? _configuration;
    private AppWindowBackdropMode _mode;
    private bool _win10TargetRegistered;
    private bool _win10ControllerReady;
    private bool? _win10Dark;
#if DEBUG
    private TypedEventHandler<ISystemBackdropControllerWithTargets, object>? _win10StateHandler;
#endif

    public GlassWindowBackdrop(AppWindowBackdropMode mode) => _mode = mode;

    public AppWindowBackdropMode Mode => _mode;

    internal bool IsTargetConnected => _target is not null;

    internal bool NeedsSolidFallback => IsTargetConnected && !HasLiveController;

    internal bool HasLiveController => _win10 ? _win10ControllerReady : _mica is not null || _acrylic is not null;

    public static bool IsAnyMaterialSupported() => SafeMicaSupported() || SafeAcrylicSupported();

    protected override void OnTargetConnected(ICompositionSupportsSystemBackdrop connectedTarget, XamlRoot xamlRoot)
    {
        base.OnTargetConnected(connectedTarget, xamlRoot);
        _target = connectedTarget;
        _configuration = GetDefaultSystemBackdropConfiguration(connectedTarget, xamlRoot);
        if (_win10)
        {
            TryApplyWin10Mode(_mode);
            Win10SwcaBackdropService.OnTargetChanged(this);
        }
        else
        {
            RebuildController();
        }
        StartupPhaseTrace.Mark($"backdrop:target-connected {DescribeController()}");
    }

    protected override void OnTargetDisconnected(ICompositionSupportsSystemBackdrop disconnectedTarget)
    {
        base.OnTargetDisconnected(disconnectedTarget);
        if (_win10)
            ReleaseWin10Controller();
        else
            ReleaseController();
        _target = null;
        _configuration = null;
        if (_win10)
            Win10SwcaBackdropService.OnTargetChanged(this);
    }

    protected override void OnDefaultSystemBackdropConfigurationChanged(ICompositionSupportsSystemBackdrop target, XamlRoot xamlRoot)
    {
        base.OnDefaultSystemBackdropConfigurationChanged(target, xamlRoot);
        ApplyThemeColors();
    }

    public void RefreshThemeColors() => ApplyThemeColors();

    public bool TryApplyMode(AppWindowBackdropMode mode)
    {
        if (_win10)
            return TryApplyWin10Mode(mode);
        if (_mode == mode && (_mica is not null || _acrylic is not null || _target is null))
            return false;

        _mode = mode;
        RebuildController();
        StartupPhaseTrace.Mark($"backdrop:mode={mode} {DescribeController()}");
        return true;
    }

    internal void ReapplyMaterial()
    {
        if (_target is null || _configuration is null || HasLiveController)
            return;

        RebuildController();
        StartupPhaseTrace.Mark($"backdrop:reapply {DescribeController()}");
    }

    internal bool CanRecoverWin10Acrylic()
    {
        try
        {
            return _configuration is { IsInputActive: true, IsHighContrast: false };
        }
        catch
        {
            return false;
        }
    }

    internal bool TryApplyWin10Mode(AppWindowBackdropMode mode, bool recoverFallback = false)
    {
        if (mode == AppWindowBackdropMode.Acrylic && _win10ControllerReady && !(recoverFallback && IsAcrylicInFallback()))
        {
            ApplyThemeColors();
            return true;
        }

        if (!ReleaseWin10Controller())
            return false;

        _mode = mode;
        if (mode != AppWindowBackdropMode.Acrylic)
            return true;
        if (_target is not { } target || _configuration is not { } configuration || !SafeAcrylicSupported())
        {
            WindowBackdropDiagnostics.WriteLine("win10: acrylic target or controller unavailable");
            return false;
        }

        try
        {
            var controller = new DesktopAcrylicController();
            _acrylic = controller;
            SubscribeWin10State(controller);
            _win10TargetRegistered = controller.AddSystemBackdropTarget(target);
            if (_win10TargetRegistered)
            {
                controller.SetSystemBackdropConfiguration(configuration);
                _win10ControllerReady = true;
                ApplyThemeColors();
                return true;
            }
            WindowBackdropDiagnostics.WriteLine("win10: acrylic target rejected");
        }
        catch (Exception ex)
        {
            WindowBackdropDiagnostics.WriteLine($"win10: acrylic connect failed: 0x{ex.HResult:X8} {ex.GetType().Name}");
        }

        ReleaseWin10Controller();
        return false;
    }

    private bool IsAcrylicInFallback()
    {
        try
        {
            return _acrylic?.State == SystemBackdropState.Fallback;
        }
        catch (Exception ex)
        {
            WindowBackdropDiagnostics.WriteLine($"win10: acrylic state unavailable: 0x{ex.HResult:X8}");
            return false;
        }
    }

    private bool ReleaseWin10Controller()
    {
        if (_acrylic is not { } controller)
            return true;

        _win10ControllerReady = false;
        _win10Dark = null;
        UnsubscribeWin10State(controller);
        if (_win10TargetRegistered && _target is { } target)
        {
            try
            {
                if (controller.RemoveSystemBackdropTarget(target))
                    _win10TargetRegistered = false;
                else
                    WindowBackdropDiagnostics.WriteLine("win10: acrylic target not removed");
            }
            catch (Exception ex)
            {
                WindowBackdropDiagnostics.WriteLine($"win10: acrylic target removal failed: 0x{ex.HResult:X8}");
            }
        }

        try
        {
            controller.Dispose();
            _acrylic = null;
            _win10TargetRegistered = false;
            return true;
        }
        catch (Exception ex)
        {
            WindowBackdropDiagnostics.WriteLine($"win10: acrylic close failed: 0x{ex.HResult:X8}");
            return false;
        }
    }

    internal string DescribeWin10Acrylic()
    {
        try
        {
            var state = _win10ControllerReady ? _acrylic?.State.ToString() ?? "none" : "none";
            var input = _configuration?.IsInputActive;
            var highContrast = _configuration?.IsHighContrast;
            return $"acrylicState={state} inputActive={Flag(input)} configHc={Flag(highContrast)} "
                + $"configTheme={_configuration?.Theme.ToString() ?? "none"}";
        }
        catch (Exception ex)
        {
            return $"acrylicState=unavailable(0x{ex.HResult:X8})";
        }

        static string Flag(bool? value) => value is null ? "n/a" : value.Value ? "1" : "0";
    }

    [System.Diagnostics.Conditional("DEBUG")]
    private void SubscribeWin10State(DesktopAcrylicController controller)
    {
#if DEBUG
        try
        {
            var queue = DispatcherQueue;
            TypedEventHandler<ISystemBackdropControllerWithTargets, object> handler = (sender, _) =>
            {
                SystemBackdropState? signaled = null;
                try { signaled = sender.State; }
                catch { }
                queue.TryEnqueue(() =>
                {
                    if (_win10ControllerReady && ReferenceEquals(controller, _acrylic))
                        WindowBackdropDiagnostics.TraceWin10Controller(this, signaled);
                });
            };
            controller.StateChanged += handler;
            _win10StateHandler = handler;
        }
        catch (Exception ex)
        {
            WindowBackdropDiagnostics.WriteLine($"win10: acrylic state subscription failed: 0x{ex.HResult:X8}");
        }
#endif
    }

    [System.Diagnostics.Conditional("DEBUG")]
    private void UnsubscribeWin10State(DesktopAcrylicController controller)
    {
#if DEBUG
        if (_win10StateHandler is not { } handler)
            return;
        _win10StateHandler = null;
        try { controller.StateChanged -= handler; }
        catch (Exception ex)
        {
            WindowBackdropDiagnostics.WriteLine($"win10: acrylic state unsubscription failed: 0x{ex.HResult:X8}");
        }
#endif
    }

    private string DescribeController() =>
        _mica is not null ? $"mica kind={_mica.Kind}"
        : HasLiveController ? "acrylic"
        : "none(solid)";

    private void RebuildController()
    {
        ReleaseController();

        if (_target is null || _configuration is null)
            return;

        try
        {
            var wantMica = _mode is AppWindowBackdropMode.System
                or AppWindowBackdropMode.Mica
                or AppWindowBackdropMode.MicaAlt;

            if (wantMica && SafeMicaSupported())
            {
                _mica = new MicaController();
                _mica.Kind = _mode == AppWindowBackdropMode.MicaAlt ? MicaKind.BaseAlt : MicaKind.Base;
                if (_mica.AddSystemBackdropTarget(_target))
                    _mica.SetSystemBackdropConfiguration(_configuration);
                else
                    ReleaseController();
            }
            else if (SafeAcrylicSupported())
            {
                _acrylic = new DesktopAcrylicController();
                if (_acrylic.AddSystemBackdropTarget(_target))
                    _acrylic.SetSystemBackdropConfiguration(_configuration);
                else
                    ReleaseController();
            }
            else
            {
                WindowBackdropDiagnostics.WriteLine(
                    $"no material: mode={_mode} mica={SafeMicaSupported()} acrylic={SafeAcrylicSupported()} -> solid");
            }

            if (!HasLiveController)
                WindowBackdropDiagnostics.WriteLine($"target rejected: mode={_mode} -> solid");
            else if (wantMica && _mica is null)
                WindowBackdropDiagnostics.WriteLine($"mode={_mode} -> acrylic (mica unavailable)");
        }
        catch (Exception ex)
        {
            WindowBackdropDiagnostics.WriteLine($"controller failed: mode={_mode} {ex.GetType().Name}: {ex.Message}");
            ReleaseController();
            throw;
        }

        ApplyThemeColors();
    }

    private void ApplyThemeColors()
    {
        var dark = AppThemeVisualResolver.ResolveIsDarkMode();
        if (_win10 && _win10Dark == dark)
            return;

        var fallback = dark
            ? Color.FromArgb(255, 0x20, 0x20, 0x20)
            : Color.FromArgb(255, 0xF3, 0xF3, 0xF3);

        try
        {
            if (_mica is not null)
                _mica.FallbackColor = fallback;
            if (_acrylic is not null)
            {
                _acrylic.FallbackColor = fallback;
                if (_win10)
                {
                    var tint = Win10BackdropProfile.ResolveTint(dark);
                    _acrylic.TintColor = Color.FromArgb(255, (byte)tint, (byte)(tint >> 8), (byte)(tint >> 16));
                    _acrylic.TintOpacity = (tint >> 24) / 255f;
                    _win10Dark = dark;
                }
            }
        }
        catch
        {
        }
    }

    private void ReleaseController()
    {
        DisposeController(_mica);
        _mica = null;
        DisposeController(_acrylic);
        _acrylic = null;
    }

    private static void DisposeController(object? controller)
    {
        if (controller is null)
            return;

        try
        {
            (controller as IDisposable)?.Dispose();
        }
        catch
        {
        }
    }

    private static bool SafeMicaSupported()
    {
        try
        {
            return MicaController.IsSupported();
        }
        catch
        {
            return false;
        }
    }

    private static bool SafeAcrylicSupported()
    {
        try
        {
            return DesktopAcrylicController.IsSupported();
        }
        catch
        {
            return false;
        }
    }
}
