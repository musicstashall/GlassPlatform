using GlassSettings.Core.Registry;

namespace GlassSettings.Services;

/// <summary>Применение настроек приложения к главному окну и открытому диалогу.</summary>
public static class AppPreferencesCoordinator
{
    private readonly record struct PreferencesSnapshot(
        AppThemeMode Theme,
        AppWindowBackdropMode Backdrop,
        WindowBusyOverlayMode BusyOverlay);

    private static bool _applyQueued;
    private static PreferencesSnapshot? _lastApplied;

    /// <summary>
    /// Применить последний снимок реестра одним проходом dispatcher. SelectionChanged у ComboBox
    /// приходит до закрытия его Popup; отложенный проход не оставляет поверхность прежней темы
    /// в кадре и схлопывает повторный RegNotify после локальной записи.
    /// </summary>
    public static void ApplyFromRegistry()
    {
        var window = App.ShellWindow;
        if (window is null)
        {
            ApplyNow();
            return;
        }

        if (_applyQueued)
            return;

        _applyQueued = true;
        if (!window.DispatcherQueue.TryEnqueue(() =>
            {
                _applyQueued = false;
                ApplyNow();
            }))
        {
            _applyQueued = false;
            ApplyNow();
        }
    }

    private static void ApplyNow()
    {
        var snapshot = ReadSnapshot();
        if (App.ShellWindow is not null && _lastApplied == snapshot)
            return;

        App.ShellWindow?.ApplyAppPreferencesFromRegistry();
        AppSettingsDialogService.ApplyToActiveDialog();
        if (App.ShellWindow is not null)
            _lastApplied = snapshot;
    }

    private static PreferencesSnapshot ReadSnapshot() => new(
        GlassSettingsRegistry.ReadAppTheme(),
        GlassSettingsRegistry.ReadWindowBackdrop().NormalizeForCurrentOs(),
        GlassSettingsRegistry.ReadWindowBusyOverlayMode());
}
