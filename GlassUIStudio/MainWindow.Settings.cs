using System.Collections.Generic;
using GlassUIStudio.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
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
    // Тема в шапке — пара ToggleButton: программная установка флажков идёт под
    // этим guard, иначе Click/Checked шли бы обратно в сохранение.
    private bool _syncingThemeToggle;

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
            ParamPalette.ApplyTheme(RootGrid.ActualTheme == ElementTheme.Dark);
            SyncThemeHeaderToggle(theme switch
            {
                ElementTheme.Light => 1,
                ElementTheme.Dark => 2,
                _ => 0,
            });
        };
        SettingsPanel.BackdropChanged += ApplyStudioBackdrop;
        SettingsPanel.BusyOverlayChanged += _ => ApplyBusyOverlayFills();
        RootGrid.ActualThemeChanged += (_, _) =>
        {
            ApplyBusyOverlayFills();
            // Смена темы ОС в режиме «Системная»: цвета значений меняются на
            // месте, пересобирать строки не нужно.
            ParamPalette.ApplyTheme(RootGrid.ActualTheme == ElementTheme.Dark);
            // В режиме «Системная» переключение темы ОС — тоже повод переставить
            // флажки в шапке: они показывают действующую тему, а не режим.
            SyncThemeHeaderToggle(StudioTheme.Load());
        };
        SettingsPanel.LanguageChanged += () => ApplyLanguage(resetStatus: true);
        SettingsPanel.HotkeyChanged += (modifiers, vk) =>
        {
            _hotkeyModifiers = modifiers;
            _hotkeyVk = vk;
            _probe.SetHotkey(modifiers, vk);
            RefreshHotkeyTexts();
        };
    }

    // Тема в шапке — пара ToggleButton (солнце/луна) вместо комбобокса на три
    // значения. Обе кнопки показывают действующую тему, а не сохранённый режим:
    // у «Системной» своей кнопки нет, поэтому выбор стороны, совпавшей с
    // системной, и сохраняется как режим 0. Значения 0/1/2 — те же, что в
    // StudioSettingsPanel.ThemeCombo; сохранение и применение идёт через панель,
    // чтобы не было второго пути записи в реестр.
    private void RefreshThemeHeaderToggle()
    {
        _syncingThemeToggle = true;
        try
        {
            ToolTipService.SetToolTip(ThemeLightToggle, T("Settings_ThemeLight"));
            ToolTipService.SetToolTip(ThemeDarkToggle, T("Settings_ThemeDark"));
            AutomationProperties.SetName(ThemeLightToggle, T("Settings_ThemeLight"));
            AutomationProperties.SetName(ThemeDarkToggle, T("Settings_ThemeDark"));
            ApplyThemeHeaderToggleState(StudioTheme.Load());
        }
        finally
        {
            _syncingThemeToggle = false;
        }
    }

    // Режим 0 разворачивается в системную сторону, режимы 1/2 — сами в себя.
    // Подсветку рисует один «бегунок» за кнопками: красить сами кнопки нельзя —
    // два скруглённых фона вплотную дают рваный стык, а выключенная сторона
    // перестаёт сливаться с обоймой.
    private void ApplyThemeHeaderToggleState(int mode)
    {
        var effective = mode == 0 ? StudioTheme.SystemMode() : mode;
        ThemeLightToggle.IsChecked = effective == 1;
        ThemeDarkToggle.IsChecked = effective == 2;
        Grid.SetColumn(ThemeHeaderThumb, effective == 2 ? 1 : 0);
    }

    private void SyncThemeHeaderToggle(int mode)
    {
        _syncingThemeToggle = true;
        try
        {
            ApplyThemeHeaderToggleState(mode);
        }
        finally
        {
            _syncingThemeToggle = false;
        }
    }

    // Клик по стороне пары: тема, равная системной, сохраняется как «Системная»
    // (0), иначе — как явная светлая (1) или тёмная (2). Флажки выставляются
    // сразу, до сохранения: ToggleButton к этому моменту уже снял бы флажок
    // сам, а пара обязана показывать ровно одну действующую сторону.
    private void ThemeHeaderToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_syncingThemeToggle)
            return;
        var requested = ReferenceEquals(sender, ThemeDarkToggle) ? 2 : 1;
        var mode = requested == StudioTheme.SystemMode() ? 0 : requested;
        SyncThemeHeaderToggle(mode);
        SettingsPanel.SyncThemeSelection(mode);
        StudioLog.Info($"theme header: requested={requested} mode={mode}");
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
            ApplyBusyOverlayFill(ConfirmDialogScrim, dim);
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
        // Предел высоты ставим до показа: при первом открытии SizeChanged придёт
        // уже после раскладки.
        ApplySettingsDialogMaxHeight();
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

    // Своей высоты у диалога нет: он берёт её по содержимому (самая высокая
    // страница, см. StudioSettingsPanel) и центрируется в окне. Здесь только
    // предел на случай низкого окна — доступное место минус отступ от краёв, как
    // effectiveMaxHeight в HostedDialogBoundsHelper GlassSettings. Пока места
    // хватает (высота окна от ~756 px), предел не действует и диалог стоит
    // своей полной высотой; ниже — упирается в предел, и тело прокручивается.
    private void ApplySettingsDialogMaxHeight()
    {
        if (SettingsDialogPanel is null)
            return;
        var available = SettingsDialogHost.ActualHeight;
        if (available <= 1)
            available = RootGrid.ActualHeight;
        if (available <= 1)
            return;
        var ceiling = Math.Max(DialogMinHeight, available - DialogEdgeMargin * 2);
        if (Math.Abs(SettingsDialogPanel.MaxHeight - ceiling) > 0.5)
            SettingsDialogPanel.MaxHeight = ceiling;
    }

    private void SettingsDialogHost_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (Math.Abs(e.NewSize.Height - e.PreviousSize.Height) > 0.5 ||
            Math.Abs(e.NewSize.Width - e.PreviousSize.Width) > 0.5)
        {
            ApplySettingsDialogMaxHeight();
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
