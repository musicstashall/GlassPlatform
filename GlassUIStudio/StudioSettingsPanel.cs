using CommunityToolkit.WinUI.Controls;
using GlassUIStudio.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using System;

namespace GlassUIStudio;

/// <summary>
/// Панель настроек студии (тема, язык, горячая клавиша зонда) по образцу
/// GlassSettings.Controls.AppSettingsPanel: локализация и заполнение —
/// отдельными шагами, значения применяются сразу и хранятся в реестре.
/// Живёт в hosted-диалоге главного окна, событиями сообщает главному окну.
/// </summary>
public sealed partial class StudioSettingsPanel : UserControl
{
    public event Action<ElementTheme>? ThemeChanged;
    public event Action<StudioBackdropMode>? BackdropChanged;
    public event Action<StudioBusyOverlayMode>? BusyOverlayChanged;
    public event Action? LanguageChanged;
    public event Action<uint, uint>? HotkeyChanged;

    private bool _loading;
    private bool _probeHotkeyRegistered;
    private bool _probeHudEnabled;
    private uint _hotkeyModifiers;
    private uint _hotkeyVk;

    public StudioSettingsPanel()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        HotkeyProbeBox.CombinationCaptured += ApplyHotkey;
        RefreshLocalizedContent();
    }

    private void OnLoaded(object? sender, RoutedEventArgs e) => RefreshLocalizedContent();

    // Полоса вкладок только выбирает страницу: контент живёт вне TabView, как в
    // ThreadTabHost, а высоту диалога задаёт окно (MainWindow.Settings.cs).
    // Поэтому страница с любым содержимым не меняет габарит, а длинная
    // прокручивается телом под полосой вкладок.
    private void SettingsTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // Событие приходит и из InitializeComponent, когда страницы ещё не созданы.
        if (GeneralPage is null || HotkeysPage is null || TracePage is null)
            return;
        ApplyPageVisibility();
    }

    private void ApplyPageVisibility()
    {
        // Без выбора (SelectedIndex = -1) показываем первую страницу: пустой
        // панели быть не должно.
        var index = SettingsTabs.SelectedIndex < 0 ? 0 : SettingsTabs.SelectedIndex;
        SetPageActive(GeneralPage, index == 0);
        SetPageActive(HotkeysPage, index == 1);
        SetPageActive(TracePage, index == 2);
    }

    // Неактивная страница остаётся в раскладке, но прозрачна и неинтерактивна:
    // так общая область всегда высотой с самую высокую страницу — диалог держит
    // свою полную высоту при переключении вкладок, без замера и без чисел.
    // Параметр — Control, а не FrameworkElement: IsEnabled объявлен только у
    // Control (у панелей его нет), и без него Tab заводил бы фокус в прозрачную
    // страницу. Поэтому страницы в XAML обёрнуты в ContentControl.
    private static void SetPageActive(Control page, bool active)
    {
        page.Opacity = active ? 1 : 0;
        page.IsHitTestVisible = active;
        page.IsEnabled = active;
        // Прозрачная страница не должна попадать и в дерево доступности.
        AutomationProperties.SetAccessibilityView(page,
            active ? AccessibilityView.Content : AccessibilityView.Raw);
    }

    public void RefreshLocalizedContent()
    {
        ApplyLocalizedStrings();
        PopulateCombos();
        LoadFromRegistry();
    }

    /// <summary>Перечитать значения из реестра (открытие диалога настроек).</summary>
    public void RefreshFromRegistry() => LoadFromRegistry();

    /// <summary>Идёт запись сочетания — Esc в этот момент отменяет запись, а не закрывает диалог.</summary>
    public bool IsCapturingHotkey => HotkeyProbeBox.IsCapturing;

    // Зонд докладывает, удалось ли зарегистрировать текущее сочетание, и включён
    // ли HUD: клавиша регистрируется только у владельца HUD, поэтому при
    // выключенном HUD «не зарегистрирована» — это норма, а не занятость.
    public void SetProbeHotkeyRegistered(bool registered, bool hudEnabled)
    {
        _probeHotkeyRegistered = registered;
        _probeHudEnabled = hudEnabled;
        RefreshHotkeyStatus();
    }

    private static string G(string key) => StudioResources.Get(key);

    private void ApplyLocalizedStrings()
    {
        ApplySettingsCardHeader(ThemeCard, "Settings_Theme", "Settings_ThemeDescription");
        ApplySettingsCardHeader(BackdropCard, "Settings_BackdropHeader", "Settings_BackdropDescription");
        BackdropCombo.Header = G("Settings_BackdropTypeLabel");
        ApplySettingsCardHeader(BusyOverlayCard, "Settings_BusyOverlayHeader", "Settings_BusyOverlayDescription");
        BusyOverlaySwitch.OnContent = G("Settings_BusyOverlayModeAcrylic");
        BusyOverlaySwitch.OffContent = G("Settings_BusyOverlayModeDim");
        ApplySettingsCardHeader(FileAssociationCard, "Settings_FileAssociationHeader",
            "Settings_FileAssociationDescription");
        FileAssociationSwitch.OnContent = G("Settings_FileAssociationOn");
        FileAssociationSwitch.OffContent = G("Settings_FileAssociationOff");
        ApplySettingsCardHeader(HotkeyCard, "Settings_Hotkeys", "Settings_HotkeyProbe");
        HotkeyProbeResetButton.Content = G("Settings_HotkeyReset");
        HotkeyProbeBox.PromptText = G("Settings_HotkeyPrompt");
        HotkeyProbeBox.NoneText = G("Settings_HotkeyNone");
        HotkeyProbeBox.RefreshText();

        GeneralTab.Header = G("Settings_TabGeneral");
        HotkeysTab.Header = G("Settings_TabHotkeys");
        TraceTab.Header = G("Settings_TabTrace");
        ApplySettingsCardHeader(TraceLimitCard, "Settings_TraceLimitHeader", "Settings_TraceLimitDescription");
        TraceLimitBox.Header = G("Settings_TraceLimitLabel");

        LanguageLabel.Text = G("Settings_Language");
        LanguageDescription.Text = G("Settings_LanguageDescription");
        RefreshHotkeyStatus();
    }

    private void ApplySettingsCardHeader(SettingsCard card, string headerKey, string descriptionKey)
    {
        card.Header = CreateCardHeader(G(headerKey));
        card.Description = CreateCardDescription(G(descriptionKey));
    }

    private static TextBlock CreateCardHeader(string text) => new()
    {
        Text = text,
        Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"]
    };

    private TextBlock CreateCardDescription(string text) => new()
    {
        Text = text,
        Style = (Style)Resources["SecondaryCaptionTextStyle"],
        TextWrapping = TextWrapping.Wrap
    };

    private void PopulateCombos()
    {
        ThemeCombo.Items.Clear();
        AddThemeItem(0, G("Settings_ThemeSystem"));
        AddThemeItem(1, G("Settings_ThemeLight"));
        AddThemeItem(2, G("Settings_ThemeDark"));

        BackdropCombo.Items.Clear();
        AddBackdropItem(StudioBackdropMode.Acrylic, G("Settings_BackdropAcrylic"));
        if (StudioBackdrop.IsWindows11OrGreater())
        {
            AddBackdropItem(StudioBackdropMode.Mica, G("Settings_BackdropMica"));
            AddBackdropItem(StudioBackdropMode.MicaAlt, G("Settings_BackdropMicaAlt"));
        }
        AddBackdropItem(StudioBackdropMode.System, G("Settings_BackdropSystem"));

        LanguageCombo.ItemsSource = StudioResources.Languages;
        LanguageCombo.DisplayMemberPath = "DisplayName";
    }

    private void LoadFromRegistry()
    {
        _loading = true;
        try
        {
            // Ассоциация живёт в HKCU и зависит от пути студии: состояние читаем
            // каждый раз, а не храним рядом с настройками.
            FileAssociationSwitch.IsOn = StudioFileAssociation.IsRegistered();
            FileAssociationHint.Visibility = Visibility.Collapsed;
            StudioHotkey.Load(out _hotkeyModifiers, out _hotkeyVk);
            HotkeyProbeBox.SetCombination(_hotkeyModifiers, _hotkeyVk);
            SelectTheme(StudioTheme.Load());
            SelectBackdrop(StudioBackdrop.Load());
            BusyOverlaySwitch.IsOn = StudioBusyOverlay.Load() == StudioBusyOverlayMode.AcrylicChrome;
            SelectCurrentLanguage();
            TraceLimitBox.Value = StudioTraceLimit.Load();
            RefreshHotkeyStatus();
        }
        finally
        {
            _loading = false;
        }
    }

    private void ThemeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || ThemeCombo.SelectedItem is not ComboBoxItem { Tag: int mode })
            return;
        StudioTheme.Save(mode);
        var theme = mode switch
        {
            1 => ElementTheme.Light,
            2 => ElementTheme.Dark,
            _ => ElementTheme.Default,
        };
        ThemeChanged?.Invoke(theme);
        StudioLog.Info($"settings theme changed mode={mode}");
    }

    private void BackdropCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || BackdropCombo.SelectedItem is not ComboBoxItem { Tag: StudioBackdropMode mode })
            return;
        StudioBackdrop.Save(mode);
        BackdropChanged?.Invoke(mode);
        StudioLog.Info($"settings backdrop changed mode={mode}");
    }

    // Переключатель ассоциации: пишем/снимаем ключи в HKCU\Software\Classes и
    // просим проводник перечитать их. Ошибка возвращает переключатель назад и
    // объясняет причину подсказкой под карточкой.
    private void FileAssociationSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading)
            return;
        if (FileAssociationSwitch.IsOn)
        {
            if (!StudioFileAssociation.Register(out var error))
            {
                SetFileAssociationSwitch(on: false);
                ShowFileAssociationHint(G("Settings_FileAssociationFailed") + " " + error);
                return;
            }
            ShowFileAssociationHint(G("Settings_FileAssociationRegistered"));
            return;
        }
        StudioFileAssociation.Unregister();
        ShowFileAssociationHint(G("Settings_FileAssociationRemoved"));
    }

    private void SetFileAssociationSwitch(bool on)
    {
        _loading = true;
        try
        {
            FileAssociationSwitch.IsOn = on;
        }
        finally
        {
            _loading = false;
        }
    }

    private void ShowFileAssociationHint(string text)
    {
        FileAssociationHint.Text = text;
        FileAssociationHint.Visibility = Visibility.Visible;
    }

    private void BusyOverlaySwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading)
            return;
        var mode = BusyOverlaySwitch.IsOn
            ? StudioBusyOverlayMode.AcrylicChrome
            : StudioBusyOverlayMode.Dim;
        StudioBusyOverlay.Save(mode);
        BusyOverlayChanged?.Invoke(mode);
        StudioLog.Info($"settings busy overlay changed mode={mode}");
    }

    private void TraceLimitBox_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_loading)
            return;
        // Значение нормализуется (шаг 100, диапазон) и сохраняется; NumberBox
        // показывает нормализованное значение.
        var value = StudioTraceLimit.Normalize(args.NewValue);
        StudioTraceLimit.Save(value);
        if (!double.IsNaN(args.NewValue) && Math.Abs(sender.Value - value) > 0.5)
        {
            _loading = true;
            try { sender.Value = value; }
            finally { _loading = false; }
        }
    }

    private void LanguageCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || LanguageCombo.SelectedItem is not StudioResources.LanguageOption option)
            return;
        if (string.Equals(option.Tag, StudioResources.CurrentLanguageTag, StringComparison.OrdinalIgnoreCase))
            return;
        StudioResources.SetLanguage(option.Tag, persist: true);
        StudioLog.Info("language changed to " + StudioResources.CurrentLanguageTag);
        RefreshLocalizedContent();
        LanguageChanged?.Invoke();
    }

    // ── Горячие клавиши ──────────────────────────────────────────────────

    private void RefreshHotkeyStatus()
    {
        HotkeyStatusText.Text = _hotkeyVk == 0 || _probeHudEnabled ? (
            _hotkeyVk != 0 && !_probeHotkeyRegistered
                ? G("Settings_HotkeyBusyHint")
                : G("Settings_HotkeyCaptureHint"))
            : G("Settings_HotkeyHudHint");
    }

    private void ApplyHotkey(uint modifiers, uint vk)
    {
        _hotkeyModifiers = modifiers;
        _hotkeyVk = vk;
        StudioHotkey.Save(modifiers, vk);
        HotkeyProbeBox.SetCombination(modifiers, vk);
        RefreshHotkeyStatus();
        HotkeyChanged?.Invoke(modifiers, vk);
        StudioLog.Info($"probe hotkey set: mod=0x{modifiers:X} vk=0x{vk:X} " +
                       $"text='{StudioHotkey.Describe(modifiers, vk)}'");
    }

    private void HotkeyProbeReset_Click(object sender, RoutedEventArgs e)
    {
        ApplyHotkey(StudioHotkey.DefaultModifiers, StudioHotkey.DefaultVk);
    }

    /// <summary>Синхронизация извне (дубль комбобокса темы в шапке главного окна):
    /// без _loading — обработчик панели сохранит значение и вызовет ThemeChanged общим путём.</summary>
    public void SyncThemeSelection(int mode) => SelectTheme(mode);

    private void SelectTheme(int mode)
    {
        foreach (var item in ThemeCombo.Items)
        {
            if (item is ComboBoxItem { Tag: int tag } && tag == mode)
            {
                ThemeCombo.SelectedItem = item;
                return;
            }
        }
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

    private void AddThemeItem(int mode, string label) =>
        ThemeCombo.Items.Add(new ComboBoxItem { Content = label, Tag = mode });

    private void SelectBackdrop(StudioBackdropMode mode)
    {
        ComboBoxItem? fallback = null;
        foreach (var item in BackdropCombo.Items)
        {
            if (item is not ComboBoxItem { Tag: StudioBackdropMode tag } comboItem)
                continue;
            if (tag == mode)
            {
                BackdropCombo.SelectedItem = comboItem;
                return;
            }
            if (tag == StudioBackdropMode.System)
                fallback = comboItem;
        }
        if (fallback is not null)
            BackdropCombo.SelectedItem = fallback;
    }

    private void AddBackdropItem(StudioBackdropMode mode, string label) =>
        BackdropCombo.Items.Add(new ComboBoxItem { Content = label, Tag = mode });
}
