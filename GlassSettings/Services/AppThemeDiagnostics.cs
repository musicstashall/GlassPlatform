using GlassSettings.Core.Registry;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace GlassSettings.Services;

/// <summary>Диагностика runtime-переключения светлой/тёмной темы самого GlassSettings.</summary>
internal static class AppThemeDiagnostics
{
    private static int _transitionId;
    private static Action? _cancelTransitionTrace;

    public static void Trace(string phase, FrameworkElement? root = null, string? extra = null)
    {
        var suffix = string.IsNullOrWhiteSpace(extra) ? string.Empty : " | " + extra;
        GlassSettingsDiagnosticLog.Write("Theme", $"{phase} | {Describe(root)}{suffix}");
    }

    public static void TraceDetailed(string phase, FrameworkElement? root, string? extra = null)
    {
        var details = root is Panel panel
            ? WindowBackdropDiagnostics.DescribeRootAndTheme(panel, phase)
            : $"{phase} | rootPanel=none";
        var suffix = string.IsNullOrWhiteSpace(extra) ? string.Empty : " | " + extra;
        GlassSettingsDiagnosticLog.Write("Theme", $"{Describe(root)} | {details}{suffix}");
    }

    /// <summary>
    /// Снимки первого кадра и settled-состояния после смены AppTheme. Предыдущая незавершённая
    /// серия отменяется, чтобы быстрое переключение не смешивало разные темы в одном логе.
    /// </summary>
    public static void ScheduleTransitionTrace(
        Window window,
        FrameworkElement root,
        string reason,
        Func<string>? describeExtra = null)
    {
        _cancelTransitionTrace?.Invoke();
        _cancelTransitionTrace = null;

        var id = ++_transitionId;
        var active = true;
        var timer = window.DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(500);
        timer.IsRepeating = false;
        timer.Tick += OnDelayed;
        CompositionTarget.Rendered += OnRendered;
        _cancelTransitionTrace = CancelTrace;
        timer.Start();
        Trace($"transition:{id}:scheduled reason={reason}", root, SafeExtra(describeExtra));

        void OnRendered(object? sender, RenderedEventArgs args)
        {
            if (!active || root.XamlRoot?.IsHostVisible != true)
                return;

            CompositionTarget.Rendered -= OnRendered;
            TraceDetailed($"theme:transition:{id}:frame reason={reason}", root, SafeExtra(describeExtra));
        }

        void OnDelayed(DispatcherQueueTimer sender, object args)
        {
            if (!active)
                return;

            CancelTrace();
            if (_transitionId == id)
                _cancelTransitionTrace = null;
            TraceDetailed($"theme:transition:{id}:settled reason={reason}", root, SafeExtra(describeExtra));
        }

        void CancelTrace()
        {
            if (!active)
                return;

            active = false;
            CompositionTarget.Rendered -= OnRendered;
            timer.Tick -= OnDelayed;
            timer.Stop();
        }
    }

    public static string Describe(FrameworkElement? root)
    {
        var mode = SafeRead(() => GlassSettingsRegistry.ReadAppTheme().ToString());
        var resolved = SafeRead(() => AppThemeVisualResolver.ResolveIsDarkMode() ? "Dark" : "Light");
        var windowsApps = SafeRead(() => WindowsPersonalizationService.ReadAppsUseLightTheme() ? "Light" : "Dark");
        var windowsSystem = SafeRead(() => WindowsPersonalizationService.ReadSystemUsesLightTheme() ? "Light" : "Dark");
        var appRequested = SafeRead(() => Application.Current.RequestedTheme.ToString());
        var rootRequested = SafeRead(() => root?.RequestedTheme.ToString() ?? "none");
        var rootActual = SafeRead(() => root?.ActualTheme.ToString() ?? "none");
        var loaded = SafeRead(() => root?.IsLoaded == true ? "1" : "0");
        var visible = SafeRead(() => root?.XamlRoot?.IsHostVisible == true ? "1" : "0");
        return $"gsMode={mode} resolved={resolved} windowsApps={windowsApps} "
            + $"windowsSystem={windowsSystem} appRequested={appRequested} "
            + $"rootRequested={rootRequested} rootActual={rootActual} "
            + $"rootLoaded={loaded} hostVisible={visible}";
    }

    public static string DescribeBrush(Brush? brush) =>
        brush switch
        {
            null => "null",
            SolidColorBrush solid =>
                $"solid:#{solid.Color.A:X2}{solid.Color.R:X2}{solid.Color.G:X2}{solid.Color.B:X2}",
            AcrylicBrush acrylic =>
                $"acrylic:tint=#{acrylic.TintColor.A:X2}{acrylic.TintColor.R:X2}"
                + $"{acrylic.TintColor.G:X2}{acrylic.TintColor.B:X2}"
                + $" opacity={acrylic.TintOpacity:0.###} fallback=#{acrylic.FallbackColor.A:X2}"
                + $"{acrylic.FallbackColor.R:X2}{acrylic.FallbackColor.G:X2}{acrylic.FallbackColor.B:X2}",
            _ => brush.GetType().Name
        };

    private static string? SafeExtra(Func<string>? describeExtra)
    {
        if (describeExtra is null)
            return null;

        try { return describeExtra(); }
        catch (Exception ex) { return $"extra=failed(0x{ex.HResult:X8},{ex.GetType().Name})"; }
    }

    private static string SafeRead(Func<string> read)
    {
        try { return read(); }
        catch (Exception ex) { return $"unavailable(0x{ex.HResult:X8})"; }
    }
}
