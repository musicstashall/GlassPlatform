namespace GlassSettings.Services;

/// <summary>Применение настроек приложения к главному окну и открытому диалогу.</summary>
public static class AppPreferencesCoordinator
{
    private static bool _applyQueued;

    /// <summary>
    /// Применить последний снимок реестра одним проходом dispatcher. SelectionChanged у ComboBox
    /// приходит до закрытия его Popup; синхронная смена RequestedTheme внутри этого callback
    /// оставляла на кадр огромную поверхность старой темы. Очередь также схлопывает второй вызов
    /// от RegNotify после локальной записи настройки.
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
        App.ShellWindow?.ApplyAppPreferencesFromRegistry();
        AppSettingsDialogService.ApplyToActiveDialog();
    }
}
