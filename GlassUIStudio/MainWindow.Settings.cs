using GlassUIStudio.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace GlassUIStudio;

// Hosted-диалог настроек студии по образцу GlassSettings: оверлей в текущем
// окне (SettingsDialogHost в MainWindow.xaml), а не отдельное Window.
// Панель — StudioSettingsPanel (наследница AppSettingsPanel GlassSettings).
public sealed partial class MainWindow : Window
{
    // Подписка на события панели — один раз из конструктора главного окна.
    private void WireSettingsPanel()
    {
        SettingsPanel.ThemeChanged += theme => RootGrid.RequestedTheme = theme;
        SettingsPanel.BackdropChanged += ApplyStudioBackdrop;
        SettingsPanel.LanguageChanged += () => ApplyLanguage(resetStatus: true);
        SettingsPanel.HotkeyChanged += (modifiers, vk) =>
        {
            _hotkeyModifiers = modifiers;
            _hotkeyVk = vk;
            _probe.SetHotkey(modifiers, vk);
            RefreshHotkeyTexts();
        };
    }

    // Backdrop окна студии: System — без эффекта (обычный фон), далее акрил/mica.
    private void ApplyStudioBackdrop(StudioBackdropMode mode)
    {
        try
        {
            SystemBackdrop = StudioBackdrop.Normalize(mode) switch
            {
                StudioBackdropMode.Acrylic => new DesktopAcrylicBackdrop(),
                StudioBackdropMode.Mica => new MicaBackdrop(),
                StudioBackdropMode.MicaAlt => new MicaBackdrop { Kind = MicaKind.BaseAlt },
                _ => null,
            };
        }
        catch (Exception ex)
        {
            StudioLog.Warn("studio backdrop apply failed: " + ex.Message);
        }
    }

    private void Settings_Click(object sender, RoutedEventArgs e) => ShowSettingsDialog();

    private void ShowSettingsDialog()
    {
        SettingsPanel.RefreshFromRegistry();
        SettingsPanel.SetProbeHotkeyRegistered(_probe.HotkeyRegistered);
        SettingsDialogHost.Visibility = Visibility.Visible;
        SettingsDialogPrimaryButton.Focus(FocusState.Programmatic);
    }

    private void HideSettingsDialog()
    {
        if (SettingsDialogHost.Visibility != Visibility.Visible)
            return;
        SettingsDialogHost.Visibility = Visibility.Collapsed;
        SettingsButton.Focus(FocusState.Programmatic);
    }

    private void SettingsDialogClose_Click(object sender, RoutedEventArgs e) => HideSettingsDialog();

    // Primary футера: настройки применяются сразу, кнопка только закрывает диалог.
    private void SettingsDialogPrimary_Click(object sender, RoutedEventArgs e) => HideSettingsDialog();

    // Клик по шторе закрывает диалог; клик по самой панели — нет
    // (панель поверх шторы и ловит свои нажатия раньше).
    private void SettingsScrim_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, SettingsDialogScrim))
            HideSettingsDialog();
    }
}
