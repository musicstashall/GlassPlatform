using GlassUIStudio.Services;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;
using Windows.UI.Core;

namespace GlassUIStudio;

/// <summary>
/// Окно настроек студии (по образцу GlassSettings): тема, язык и горячие
/// клавиши команд. Все значения хранятся в реестре студии и применяются
/// к живому окну студии через события.
/// </summary>
public sealed partial class SettingsWindow : Window
{
    public event Action<ElementTheme>? ThemeChanged;
    public event Action? LanguageChanged;
    public event Action<uint, uint>? HotkeyChanged;

    private bool _loading;
    private bool _capturingHotkey;
    private bool _probeHotkeyRegistered;
    private uint _hotkeyModifiers;
    private uint _hotkeyVk;

    public SettingsWindow()
    {
        InitializeComponent();
        StudioHotkey.Load(out _hotkeyModifiers, out _hotkeyVk);
        RootGrid.RequestedTheme = StudioTheme.Load() switch
        {
            1 => ElementTheme.Light,
            2 => ElementTheme.Dark,
            _ => ElementTheme.Default,
        };
        _loading = true;
        ThemeCombo.SelectedIndex = StudioTheme.Load();
        LanguageCombo.ItemsSource = StudioResources.Languages;
        LanguageCombo.DisplayMemberPath = "DisplayName";
        SelectCurrentLanguage();
        _loading = false;
        ApplyTexts();
        try
        {
            AppWindow.Resize(new Windows.Graphics.SizeInt32(680, 620));
        }
        catch (Exception ex)
        {
            StudioLog.Warn("settings window resize failed: " + ex.Message);
        }
    }

    // Зонд докладывает, удалось ли зарегистрировать текущее сочетание:
    // занятое другим приложением — остаёмся только на HUD.
    public void SetProbeHotkeyRegistered(bool registered)
    {
        _probeHotkeyRegistered = registered;
        RefreshHotkeyStatus();
    }

    private static string G(string key) => StudioResources.Get(key);

    private void ApplyTexts()
    {
        Title = G("Settings_Title");
        TitleText.Text = G("Settings_Title");
        AppearanceTitleText.Text = G("Settings_Appearance");
        ThemeLabelText.Text = G("Settings_Theme");
        ThemeSystemItem.Content = G("Settings_ThemeSystem");
        ThemeLightItem.Content = G("Settings_ThemeLight");
        ThemeDarkItem.Content = G("Settings_ThemeDark");
        LanguageLabelText.Text = G("Settings_Language");
        HotkeysTitleText.Text = G("Settings_Hotkeys");
        HotkeyProbeLabelText.Text = G("Settings_HotkeyProbe");
        HotkeyProbeResetButton.Content = G("Settings_HotkeyReset");
        HotkeyProbeBox.PlaceholderText = G("Settings_HotkeyCaptureHint");
        RefreshHotkeyBoxText();
        RefreshHotkeyStatus();
    }

    private void SelectCurrentLanguage()
    {
        foreach (var option in StudioResources.Languages)
        {
            if (string.Equals(option.Tag, StudioResources.CurrentLanguageTag, StringComparison.OrdinalIgnoreCase))
            {
                LanguageCombo.SelectedItem = option;
                return;
            }
        }
        LanguageCombo.SelectedIndex = 0;
    }

    private void ThemeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || ThemeCombo.SelectedIndex < 0)
            return;
        var mode = ThemeCombo.SelectedIndex;
        StudioTheme.Save(mode);
        var theme = mode switch
        {
            1 => ElementTheme.Light,
            2 => ElementTheme.Dark,
            _ => ElementTheme.Default,
        };
        RootGrid.RequestedTheme = theme;
        ThemeChanged?.Invoke(theme);
        StudioLog.Info($"settings theme changed mode={mode}");
    }

    private void LanguageCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || LanguageCombo.SelectedItem is not StudioResources.LanguageOption option)
            return;
        if (string.Equals(option.Tag, StudioResources.CurrentLanguageTag, StringComparison.OrdinalIgnoreCase))
            return;
        StudioResources.SetLanguage(option.Tag, persist: true);
        StudioLog.Info("language changed to " + StudioResources.CurrentLanguageTag);
        ApplyTexts();
        LanguageChanged?.Invoke();
    }

    // ── Горячие клавиши ──────────────────────────────────────────────────

    private void RefreshHotkeyBoxText()
    {
        HotkeyProbeBox.Text = _hotkeyVk == 0
            ? G("Settings_HotkeyNone")
            : StudioHotkey.Describe(_hotkeyModifiers, _hotkeyVk);
    }

    private void RefreshHotkeyStatus()
    {
        HotkeyStatusText.Text = _hotkeyVk != 0 && !_probeHotkeyRegistered
            ? G("Settings_HotkeyBusyHint")
            : G("Settings_HotkeyCaptureHint");
    }

    private void ApplyHotkey(uint modifiers, uint vk)
    {
        _hotkeyModifiers = modifiers;
        _hotkeyVk = vk;
        StudioHotkey.Save(modifiers, vk);
        RefreshHotkeyBoxText();
        RefreshHotkeyStatus();
        HotkeyChanged?.Invoke(modifiers, vk);
        StudioLog.Info($"probe hotkey set: mod=0x{modifiers:X} vk=0x{vk:X} " +
                       $"text='{StudioHotkey.Describe(modifiers, vk)}'");
    }

    private void HotkeyProbeBox_GotFocus(object sender, RoutedEventArgs e)
    {
        _capturingHotkey = true;
    }

    private void HotkeyProbeBox_LostFocus(object sender, RoutedEventArgs e)
    {
        _capturingHotkey = false;
        RefreshHotkeyBoxText();
    }

    private void HotkeyProbeBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!_capturingHotkey)
            return;
        if (e.Key == VirtualKey.Escape)
        {
            _capturingHotkey = false;
            RefreshHotkeyBoxText();
            e.Handled = true;
            return;
        }
        if (IsModifierKey(e.Key))
            return; // ждём основную клавишу комбинации
        var modifiers = CurrentModifiers();
        // Одиночные клавиши и Shift-комбинации перехватывать нельзя:
        // нужна хотя бы одна из Ctrl/Alt/Win.
        if ((modifiers & (StudioHotkey.ModControl | StudioHotkey.ModAlt | StudioHotkey.ModWin)) == 0)
            return;
        ApplyHotkey(modifiers, (uint)e.Key);
        _capturingHotkey = false;
        e.Handled = true;
    }

    private void HotkeyProbeReset_Click(object sender, RoutedEventArgs e)
    {
        ApplyHotkey(StudioHotkey.DefaultModifiers, StudioHotkey.DefaultVk);
    }

    private static bool IsModifierKey(VirtualKey key) => key is
        VirtualKey.Control or VirtualKey.LeftControl or VirtualKey.RightControl or
        VirtualKey.Shift or VirtualKey.LeftShift or VirtualKey.RightShift or
        VirtualKey.Menu or VirtualKey.LeftWindows or VirtualKey.RightWindows;

    private static uint CurrentModifiers()
    {
        uint modifiers = 0;
        if (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control) == CoreVirtualKeyStates.Down)
            modifiers |= StudioHotkey.ModControl;
        if (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu) == CoreVirtualKeyStates.Down)
            modifiers |= StudioHotkey.ModAlt;
        if (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift) == CoreVirtualKeyStates.Down)
            modifiers |= StudioHotkey.ModShift;
        if (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.LeftWindows) == CoreVirtualKeyStates.Down ||
            InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.RightWindows) == CoreVirtualKeyStates.Down)
            modifiers |= StudioHotkey.ModWin;
        return modifiers;
    }
}
