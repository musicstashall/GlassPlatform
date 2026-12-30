using System.Collections.Generic;
using GlassUIStudio.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI;

namespace GlassUIStudio;

// Hosted-диалог настроек студии по образцу GlassSettings: оверлей в текущем
// окне (SettingsDialogHost в MainWindow.xaml), а не отдельное Window.
// Панель — StudioSettingsPanel (наследница AppSettingsPanel GlassSettings).
public sealed partial class MainWindow : Window
{
    // Дублирующий комбобокс темы в шапке: программные выборы идут под этим guard.
    private bool _syncingThemeCombo;

    // Отступ диалога настроек от краёв окна и нижняя граница высоты (на случай
    // крошечного окна: диалог не схлопывается в полоску).
    private const double DialogEdgeMargin = 20;
    private const double DialogMinHeight = 280;

    // Подписка на события панели — один раз из конструктора главного окна.
    private void WireSettingsPanel()
    {
        SettingsPanel.ThemeChanged += theme =>
        {
            RootGrid.RequestedTheme = theme;
            ApplyBusyOverlayFills();
            SyncThemeHeaderCombo(theme switch
            {
                ElementTheme.Light => 1,
                ElementTheme.Dark => 2,
                _ => 0,
            });
        };
        SettingsPanel.BackdropChanged += ApplyStudioBackdrop;
        SettingsPanel.BusyOverlayChanged += _ => ApplyBusyOverlayFills();
        RootGrid.ActualThemeChanged += (_, _) => ApplyBusyOverlayFills();
        SettingsPanel.LanguageChanged += () => ApplyLanguage(resetStatus: true);
        SettingsPanel.HotkeyChanged += (modifiers, vk) =>
        {
            _hotkeyModifiers = modifiers;
            _hotkeyVk = vk;
            _probe.SetHotkey(modifiers, vk);
            RefreshHotkeyTexts();
        };
    }

    // Дубль комбобокса темы слева от кнопки настроек: те же значения
    // (0/1/2), что в StudioSettingsPanel.ThemeCombo. Выбор делегируется
    // панели — она сохранит значение и вернёт ThemeChanged единым путём,
    // а синхронизация обратно сюда идёт под _syncingThemeCombo.
    private void RefreshThemeHeaderCombo()
    {
        _syncingThemeCombo = true;
        try
        {
            ThemeHeaderCombo.Items.Clear();
            ThemeHeaderCombo.Items.Add(new ComboBoxItem { Content = T("Settings_ThemeSystem"), Tag = 0 });
            ThemeHeaderCombo.Items.Add(new ComboBoxItem { Content = T("Settings_ThemeLight"), Tag = 1 });
            ThemeHeaderCombo.Items.Add(new ComboBoxItem { Content = T("Settings_ThemeDark"), Tag = 2 });
            SelectThemeHeaderCombo(StudioTheme.Load());
        }
        finally
        {
            _syncingThemeCombo = false;
        }
    }

    private void SyncThemeHeaderCombo(int mode)
    {
        _syncingThemeCombo = true;
        try
        {
            SelectThemeHeaderCombo(mode);
        }
        finally
        {
            _syncingThemeCombo = false;
        }
    }

    private void SelectThemeHeaderCombo(int mode)
    {
        foreach (var item in ThemeHeaderCombo.Items)
        {
            if (item is ComboBoxItem { Tag: int tag } && tag == mode)
            {
                ThemeHeaderCombo.SelectedItem = item;
                return;
            }
        }
    }

    private void ThemeHeaderCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingThemeCombo || ThemeHeaderCombo.SelectedItem is not ComboBoxItem { Tag: int mode })
            return;
        SettingsPanel.SyncThemeSelection(mode);
    }

    // Backdrop окна студии: System — без эффекта (обычный фон), далее акрил/mica.
    private void ApplyStudioBackdrop(StudioBackdropMode mode)
    {
        try
        {
            var normalized = StudioBackdrop.Normalize(mode);
            SystemBackdrop = normalized == StudioBackdropMode.System
                ? null
                : new StudioWindowBackdrop(normalized, RootGrid);
        }
        catch (Exception ex)
        {
            StudioLog.Warn("studio backdrop apply failed: " + ex.Message);
        }
    }

    // Шторки по образцу GlassSettings WindowBusyOverlayService: один режим
    // (реестр WindowBusyOverlayMode) на все шторки студии — сбор трассы,
    // завершение работы и штору hosted-диалога настроек.
    private void ApplyBusyOverlayFills()
    {
        // Вызывающие (ActualThemeChanged, смена темы) идут без guard:
        // сбой заливки шторок не должен ронять студию при смене темы.
        try
        {
            var dim = StudioBusyOverlay.Load() == StudioBusyOverlayMode.Dim;
            ApplyBusyOverlayFill(TraceAnalysisShroudFill, dim);
            ApplyBusyOverlayFill(ShutdownShroudFill, dim);
            ApplyBusyOverlayFill(SettingsDialogScrim, dim);
        }
        catch (Exception ex)
        {
            StudioLog.Warn("busy overlay fills apply failed: " + ex.Message);
        }
    }

    private void ApplyBusyOverlayFill(Rectangle fill, bool dim)
    {
        if (dim)
        {
            fill.Fill = ResolveThemeBrush("AcrylicInAppFillColorDefaultBrush")
                ?? ResolveThemeBrush("LayerFillColorDefaultBrush");
            fill.Opacity = 0.58;
            return;
        }
        var dark = RootGrid.ActualTheme == ElementTheme.Dark;
        var tint = dark
            ? Color.FromArgb(255, 0x20, 0x20, 0x20)
            : Color.FromArgb(255, 0xF3, 0xF3, 0xF3);
        fill.Fill = new AcrylicBrush
        {
            TintColor = tint,
            TintOpacity = 0.48,
            FallbackColor = Color.FromArgb(0xE6, tint.R, tint.G, tint.B),
        };
        fill.Opacity = 1.0;
    }

    // WinUI 3 не даёт TryFindResource на элементе: тема-кисть резолвится
    // обходом ThemeDictionaries по фактической теме корня — как
    // AppThemeVisualResolver.ResolveThemeResourceBrush в GlassSettings.
    private Brush? ResolveThemeBrush(string key)
    {
        var dark = RootGrid.ActualTheme == ElementTheme.Dark ||
                   (RootGrid.ActualTheme == ElementTheme.Default &&
                    Application.Current?.RequestedTheme == ApplicationTheme.Dark);
        return FindThemeBrush(Application.Current?.Resources, key, dark)
            ?? FindThemeBrush(RootGrid.Resources, key, dark);
    }

    private static Brush? FindThemeBrush(ResourceDictionary? resources, string key, bool dark) =>
        FindThemeBrush(resources, key, dark, new HashSet<ResourceDictionary>(ReferenceEqualityComparer.Instance));

    private static Brush? FindThemeBrush(ResourceDictionary? resources, string key, bool dark, HashSet<ResourceDictionary> visited)
    {
        // Merged-словари фреймворка могут ссылаться друг на друга по кругу:
        // без visited рекурсия умирает переполнением стека.
        if (resources is null || !visited.Add(resources))
            return null;
        var themeKeys = dark
            ? new object[] { "Dark", ElementTheme.Dark, "Default" }
            : new object[] { "Light", ElementTheme.Light, "Default" };
        foreach (var themeKey in themeKeys)
        {
            if (resources.ThemeDictionaries.TryGetValue(themeKey, out var dictObj) &&
                dictObj is ResourceDictionary theme &&
                theme.TryGetValue(key, out var value) &&
                CoerceBrush(value) is { } themed)
                return themed;
        }
        if (resources.TryGetValue(key, out var raw) && CoerceBrush(raw) is { } direct)
            return direct;
        foreach (var merged in resources.MergedDictionaries)
        {
            if (FindThemeBrush(merged, key, dark, visited) is { } found)
                return found;
        }
        return null;
    }

    private static Brush? CoerceBrush(object? value) => value switch
    {
        Brush brush => brush,
        Color color => new SolidColorBrush(color),
        _ => null,
    };

    private void Settings_Click(object sender, RoutedEventArgs e) => ShowSettingsDialog();

    private void ShowSettingsDialog()
    {
        // Высоту ставим до показа: при первом открытии SizeChanged придёт уже
        // после раскладки, и без этого диалог мигнул бы высотой по содержимому.
        ApplySettingsDialogHeight();
        SettingsPanel.RefreshFromRegistry();
        SettingsPanel.SetProbeHotkeyRegistered(_probe.HotkeyRegistered, HudToggle.IsChecked == true);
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

    // Высота диалога — это доступная высота главного окна минус отступ от краёв:
    // диалог вытягивается на всё место, которое ему даёт окно, и не зависит от
    // страницы. Ширина остаётся в диапазоне GlassSettings (580..660, см. XAML).
    // Что не влезло по высоте — прокручивает ScrollViewer тела, поэтому нижняя
    // карточка всегда достижима, а переключение вкладок не меняет габарит.
    private void ApplySettingsDialogHeight()
    {
        if (SettingsDialogPanel is null)
            return;
        var available = SettingsDialogHost.ActualHeight;
        if (available <= 1)
            available = RootGrid.ActualHeight;
        if (available <= 1)
            return;
        var height = Math.Max(DialogMinHeight, available - DialogEdgeMargin * 2);
        if (double.IsNaN(SettingsDialogPanel.Height) ||
            Math.Abs(SettingsDialogPanel.Height - height) > 0.5)
        {
            SettingsDialogPanel.Height = height;
        }
    }

    private void SettingsDialogHost_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (Math.Abs(e.NewSize.Height - e.PreviousSize.Height) > 0.5 ||
            Math.Abs(e.NewSize.Width - e.PreviousSize.Width) > 0.5)
        {
            ApplySettingsDialogHeight();
        }
    }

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
