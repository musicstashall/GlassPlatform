using System.Runtime.InteropServices;
using GlassSettings.Core.Platform;
using GlassSettings.Core.Registry;
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace GlassSettings.Services;

/// <summary>
/// Composition host окна и системные контроллеры backdrop.
/// На Windows 10 объект нужен только для прозрачности XAML-island: материалом единолично
/// владеет <see cref="Win10SwcaBackdropService"/> через WCA_ACCENT_POLICY. На Windows 11
/// материалом по-прежнему владеют штатные Mica/DesktopAcrylicController.
/// </summary>
public sealed class GlassWindowBackdrop : SystemBackdrop
{
    private readonly bool _win10 = !WindowsOsHelper.IsWindows11OrGreater();
    private MicaController? _mica;
    private DesktopAcrylicController? _acrylic;
    private ICompositionSupportsSystemBackdrop? _target;
    private SystemBackdropConfiguration? _configuration;
    private Windows.UI.Composition.CompositionColorBrush? _win10TransparentBrush;
    private AppWindowBackdropMode _mode;

    // ICompositionSupportsSystemBackdrop принимает кисть системного compositor, а не
    // Microsoft.UI.Composition. WinUI DispatcherQueue для него недостаточно: на Win10
    // нужен Windows.System.DispatcherQueue на UI-потоке. Controller и compositor живут
    // до конца процесса, чтобы прозрачный target не потерял устройство между темами.
    private static Windows.UI.Composition.Compositor? _win10Compositor;
    private static IntPtr _windowsDispatcherQueueController;

    public GlassWindowBackdrop(AppWindowBackdropMode mode) => _mode = mode;

    public AppWindowBackdropMode Mode => _mode;

    internal bool IsTargetConnected => _target is not null;

    // На Win10 отсутствие контроллера штатно, но composition host-кисть обязательна:
    // без неё XAML-island сохраняет белую поверхность стартовой Application-theme. Обычно
    // кисть прозрачна; только Light Blur получает управляемый полупрозрачный tint.
    internal bool NeedsSolidFallback => _win10
        ? IsTargetConnected && _win10TransparentBrush is null
        : IsTargetConnected && !HasLiveController;

    internal bool HasLiveController => !_win10 && (_mica is not null || _acrylic is not null);

    public static bool IsAnyMaterialSupported() => SafeMicaSupported() || SafeAcrylicSupported();

    protected override void OnTargetConnected(ICompositionSupportsSystemBackdrop connectedTarget, XamlRoot xamlRoot)
    {
        base.OnTargetConnected(connectedTarget, xamlRoot);
        _target = connectedTarget;
        _configuration = GetDefaultSystemBackdropConfiguration(connectedTarget, xamlRoot);

        if (_win10)
        {
            AttachWin10TransparentHost(connectedTarget);
            SynchronizeConfigurationTheme();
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
        ReleaseController();
        if (_win10)
            DetachWin10TransparentHost(disconnectedTarget);
        _target = null;
        _configuration = null;
        base.OnTargetDisconnected(disconnectedTarget);
        StartupPhaseTrace.Mark($"backdrop:target-disconnected mode={_mode} {DescribeController()}");

        if (_win10)
            Win10SwcaBackdropService.OnTargetChanged(this);
    }

    protected override void OnDefaultSystemBackdropConfigurationChanged(
        ICompositionSupportsSystemBackdrop target,
        XamlRoot xamlRoot)
    {
        base.OnDefaultSystemBackdropConfigurationChanged(target, xamlRoot);

        if (_win10)
        {
            SynchronizeConfigurationTheme();
            UpdateWin10HostBrush();
            Win10SwcaBackdropService.OnTargetChanged(this);
        }
        else
        {
            ApplyThemeColors();
        }

        StartupPhaseTrace.Mark(
            $"backdrop:configuration-changed mode={_mode} {DescribeController()} {DescribeWin10Host()}");
    }

    public void RefreshThemeColors()
    {
        if (_win10)
        {
            SynchronizeConfigurationTheme();
            UpdateWin10HostBrush();
        }
        else
        {
            ApplyThemeColors();
        }
    }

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
        if (_win10 || _target is null || _configuration is null || HasLiveController)
            return;

        RebuildController();
        StartupPhaseTrace.Mark($"backdrop:reapply {DescribeController()}");
    }

    /// <summary>
    /// На Win10 контроллер намеренно не создаётся: DesktopAcrylicController и ручной SWCA
    /// пишут в один WCA_ACCENT_POLICY и затирают друг друга. Метод только синхронизирует режим
    /// host-объекта, его tint-кисть и подтверждает, что composition target подключена.
    /// </summary>
    internal bool TryApplyWin10Mode(AppWindowBackdropMode mode)
    {
        _mode = mode;
        ReleaseController();
        SynchronizeConfigurationTheme();
        UpdateWin10HostBrush();
        return _target is not null && _win10TransparentBrush is not null;
    }

    internal string DescribeWin10Host()
    {
        try
        {
            var input = _configuration?.IsInputActive;
            var highContrast = _configuration?.IsHighContrast;
            var brush = _win10TransparentBrush is null
                ? "none"
                : DescribeColor(_win10TransparentBrush.Color);
            return $"host={(_target is null ? "disconnected" : "connected")} "
                + $"brush={brush} "
                + $"inputActive={Flag(input)} configHc={Flag(highContrast)} "
                + $"configTheme={_configuration?.Theme.ToString() ?? "none"}";
        }
        catch (Exception ex)
        {
            return $"host=unavailable(0x{ex.HResult:X8})";
        }

        static string Flag(bool? value) => value is null ? "n/a" : value.Value ? "1" : "0";
        static string DescribeColor(Color color) =>
            $"#{color.A:X2}{color.R:X2}{color.G:X2}{color.B:X2}";
    }

    private string DescribeController()
    {
        if (_win10)
            return "host(win10,native-accent)";
        if (_mica is not null)
            return $"mica kind={_mica.Kind}";
        return _acrylic is not null ? "acrylic" : "none(solid)";
    }

    private void AttachWin10TransparentHost(ICompositionSupportsSystemBackdrop target)
    {
        DetachWin10TransparentHost(target);
        try
        {
            var compositor = GetWin10Compositor();
            var color = ResolveWin10HostBrushColor();
            _win10TransparentBrush = compositor.CreateColorBrush(color);
            target.SystemBackdrop = _win10TransparentBrush;
            StartupPhaseTrace.Mark(
                $"backdrop:win10-host-brush=#{color.A:X2}{color.R:X2}{color.G:X2}{color.B:X2}");
        }
        catch (Exception ex)
        {
            _win10TransparentBrush = null;
            WindowBackdropDiagnostics.WriteLine(
                $"win10 composition host failed: 0x{ex.HResult:X8} {ex.GetType().Name}: {ex.Message}");
        }
    }

    private void UpdateWin10HostBrush()
    {
        if (_win10TransparentBrush is null)
            return;

        try
        {
            var color = ResolveWin10HostBrushColor();
            if (_win10TransparentBrush.Color != color)
                _win10TransparentBrush.Color = color;
        }
        catch (Exception ex)
        {
            WindowBackdropDiagnostics.WriteLine(
                $"win10 host brush update failed: 0x{ex.HResult:X8} {ex.GetType().Name}");
        }
    }

    private Color ResolveWin10HostBrushColor()
    {
        var lightBlur = _mode == AppWindowBackdropMode.Blur
            && !AppThemeVisualResolver.ResolveIsDarkMode();
        return lightBlur
            ? Color.FromArgb(Win10LightBlurHostTintAlpha, 255, 255, 255)
            : Color.FromArgb(0, 0, 0, 0);
    }

    private const byte Win10LightBlurHostTintAlpha = 0x33;

    private void DetachWin10TransparentHost(ICompositionSupportsSystemBackdrop target)
    {
        try { target.SystemBackdrop = null; }
        catch { /* target может уже быть отключён compositor-ом */ }
        try { _win10TransparentBrush?.Dispose(); }
        catch { /* best effort */ }
        _win10TransparentBrush = null;
    }

    private static Windows.UI.Composition.Compositor GetWin10Compositor()
    {
        if (_win10Compositor is not null)
            return _win10Compositor;

        if (Windows.System.DispatcherQueue.GetForCurrentThread() is null)
        {
            var options = new DispatcherQueueOptions
            {
                Size = Marshal.SizeOf<DispatcherQueueOptions>(),
                ThreadType = 2,    // DQTYPE_THREAD_CURRENT
                ApartmentType = 2, // DQTAT_COM_STA
            };
            var hr = CreateDispatcherQueueController(in options, out _windowsDispatcherQueueController);
            Marshal.ThrowExceptionForHR(hr);
        }

        return _win10Compositor = new Windows.UI.Composition.Compositor();
    }

    private void SynchronizeConfigurationTheme()
    {
        if (_configuration is null)
            return;

        try
        {
            var theme = AppThemeVisualResolver.ResolveIsDarkMode()
                ? SystemBackdropTheme.Dark
                : SystemBackdropTheme.Light;
            if (_configuration.Theme != theme)
                _configuration.Theme = theme;
        }
        catch (Exception ex)
        {
            WindowBackdropDiagnostics.WriteLine(
                $"win10 configuration theme failed: 0x{ex.HResult:X8} {ex.GetType().Name}");
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DispatcherQueueOptions
    {
        public int Size;
        public int ThreadType;
        public int ApartmentType;
    }

    [DllImport("CoreMessaging.dll", ExactSpelling = true)]
    private static extern int CreateDispatcherQueueController(
        in DispatcherQueueOptions options,
        out IntPtr dispatcherQueueController);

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
                _mica = new MicaController
                {
                    Kind = _mode == AppWindowBackdropMode.MicaAlt ? MicaKind.BaseAlt : MicaKind.Base
                };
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
        var fallback = dark
            ? Color.FromArgb(255, 0x20, 0x20, 0x20)
            : Color.FromArgb(255, 0xF3, 0xF3, 0xF3);

        try
        {
            if (_mica is not null)
                _mica.FallbackColor = fallback;
            if (_acrylic is not null)
                _acrylic.FallbackColor = fallback;
        }
        catch
        {
            // Кастомизация fallback не должна ронять окно.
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
        try { return MicaController.IsSupported(); }
        catch { return false; }
    }

    private static bool SafeAcrylicSupported()
    {
        try { return DesktopAcrylicController.IsSupported(); }
        catch { return false; }
    }
}
