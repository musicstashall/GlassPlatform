using GlassSettings.Core.Registry;

namespace GlassSettings.Services;

/// <summary>Применение настроек приложения к главному окну и открытому диалогу.</summary>
public static class AppPreferencesCoordinator
{
    private readonly record struct PreferencesSnapshot(
        AppThemeMode Theme,
        AppWindowBackdropMode Backdrop,
        WindowBusyOverlayMode BusyOverlay);

    private static readonly HashSet<string> PendingSources = new(StringComparer.Ordinal);
    private static bool _applyQueued;
    private static int _requestId;
    private static PreferencesSnapshot? _lastApplied;

    /// <summary>
    /// Применить последний снимок реестра одним проходом dispatcher. SelectionChanged у ComboBox
    /// приходит до закрытия его Popup; синхронная смена RequestedTheme внутри этого callback
    /// оставляла на кадр огромную поверхность старой темы. Очередь также схлопывает второй вызов
    /// от RegNotify после локальной записи настройки.
    /// </summary>
    public static void ApplyFromRegistry(string source = "unspecified")
    {
        var request = ++_requestId;
        PendingSources.Add(source);
        var window = App.ShellWindow;
        GlassSettingsDiagnosticLog.Write(
            "Preferences",
            $"request={request} source={source} queued={_applyQueued} window={(window is null ? "none" : "ready")}");

        if (window is null)
        {
            ApplyNow(TakeSources());
            return;
        }

        if (_applyQueued)
        {
            GlassSettingsDiagnosticLog.Write(
                "Preferences",
                $"request={request} coalesced sources={DescribeSources()}");
            return;
        }

        _applyQueued = true;
        if (!window.DispatcherQueue.TryEnqueue(() =>
            {
                _applyQueued = false;
                ApplyNow(TakeSources());
            }))
        {
            _applyQueued = false;
            GlassSettingsDiagnosticLog.Write("Preferences", $"request={request} dispatcher-enqueue-failed; applying synchronously");
            ApplyNow(TakeSources());
        }
    }

    private static void ApplyNow(string sources)
    {
        var snapshot = ReadSnapshot();
        if (App.ShellWindow is not null && _lastApplied == snapshot)
        {
            GlassSettingsDiagnosticLog.Write(
                "Preferences",
                $"apply:skip-duplicate sources={sources} snapshot={DescribeSnapshot(snapshot)}");
            return;
        }

        GlassSettingsDiagnosticLog.Write(
            "Preferences",
            $"apply:begin sources={sources} snapshot={DescribeSnapshot(snapshot)}");
        try
        {
            App.ShellWindow?.ApplyAppPreferencesFromRegistry(sources);
            AppSettingsDialogService.ApplyToActiveDialog();
            if (App.ShellWindow is not null)
                _lastApplied = snapshot;
            GlassSettingsDiagnosticLog.Write("Preferences", $"apply:end sources={sources}");
        }
        catch (Exception ex)
        {
            GlassSettingsDiagnosticLog.WriteException("Preferences", $"apply:failed sources={sources}", ex);
            throw;
        }
    }

    private static PreferencesSnapshot ReadSnapshot() => new(
        GlassSettingsRegistry.ReadAppTheme(),
        GlassSettingsRegistry.ReadWindowBackdrop().NormalizeForCurrentOs(),
        GlassSettingsRegistry.ReadWindowBusyOverlayMode());

    private static string DescribeSnapshot(PreferencesSnapshot snapshot) =>
        $"theme={snapshot.Theme};backdrop={snapshot.Backdrop};overlay={snapshot.BusyOverlay}";

    private static string TakeSources()
    {
        var sources = DescribeSources();
        PendingSources.Clear();
        return sources;
    }

    private static string DescribeSources() =>
        PendingSources.Count == 0
            ? "none"
            : string.Join(',', PendingSources.OrderBy(static source => source, StringComparer.Ordinal));
}
