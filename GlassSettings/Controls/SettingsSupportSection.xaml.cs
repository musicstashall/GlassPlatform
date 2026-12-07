using GlassSettings.Services;
using GlassSettings.Strings;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace GlassSettings.Controls;

/// <summary>
/// Раздел «Связанная поддержка» внизу каждой страницы (замена кнопки «Справка» в титлбаре):
/// спойлер темы страницы с колонками «Как это работает» / «Как это настроить»,
/// спойлер ссылок на сайт и строки «Получить помощь» / «Отправить отзыв» / «Сделать донат».
/// </summary>
public sealed partial class SettingsSupportSection : UserControl
{
    /// <summary>До этой ширины группы идут одной колонкой.</summary>
    private const double TwoColumnBreakpoint = 720;

    private readonly List<StackPanel> _groupPanels = [];
    private bool _twoColumns;
    private bool _compactMode;

    public SettingsSupportSection()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        SizeChanged += (_, _) => ApplyGroupColumns();
    }

    /// <summary>«Обзор»: справка внутри карточки страницы, строки без доната, без заголовка раздела.</summary>
    public void SetCompactMode()
    {
        _compactMode = true;
        SectionTitle.Text = GlassSettingsResources.Get("Support_SectionTitle");
        SectionTitle.Visibility = Visibility.Collapsed;
        RootStack.Spacing = 8;
        TopicExpander.Margin = new Thickness(0);
        BuildActions(includeDonate: false);
    }

    /// <summary>Построить содержимое по типу страницы. Вызывается после навигации и при смене языка.</summary>
    public void ApplyPageContext(Type? pageType)
    {
        var topic = GlassSupportCatalog.ForPage(pageType);

        SectionTitle.Text = GlassSettingsResources.Get("Support_SectionTitle");
        TopicExpander.Title = GlassSettingsResources.Get(topic.Title);
        TopicExpander.HeaderGlyph = topic.IconGlyph;
        SiteExpander.Title = GlassSettingsResources.Get("Support_SiteExpander");
        SiteExpander.HeaderGlyph = "\uF6FA";

        BuildGroups(topic);
        BuildSiteLinks();
        BuildActions(includeDonate: !_compactMode);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (Equals(Tag, "compact-feedback-only"))
            _compactMode = true;

        ApplyPageContext(FindPageType());
        ApplyGroupColumns();
    }

    private Type? FindPageType()
    {
        DependencyObject? current = this;
        while (current is not null)
        {
            if (current is Microsoft.UI.Xaml.Controls.Page page)
                return page.GetType();
            current = VisualTreeHelper.GetParent(current);
        }

        return null;
    }

    private void BuildGroups(SupportTopic topic)
    {
        GroupsHost.Children.Clear();
        GroupsHost.RowDefinitions.Clear();
        _groupPanels.Clear();

        var works = CreateGroup("Support_GroupHowItWorks", topic.HowItWorks);
        var configure = CreateGroup("Support_GroupHowToConfigure", topic.HowToConfigure);
        _groupPanels.Add(works);
        _groupPanels.Add(configure);

        foreach (var panel in _groupPanels)
            GroupsHost.Children.Add(panel);

        for (var i = 0; i < _groupPanels.Count; i++)
            GroupsHost.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // Ширина ещё неизвестна при первом построении — раскладку досчитает SizeChanged/Loaded.
        DispatcherQueue.TryEnqueue(() => ApplyGroupColumns(force: true));
    }

    private void BuildSiteLinks()
    {
        SiteHost.Children.Clear();
        foreach (var link in GlassSupportCatalog.Site)
            SiteHost.Children.Add(CreateLinkButton(GlassSettingsResources.Get(link.Text), link.Url));
    }

    private StackPanel CreateGroup(string headerKey, IReadOnlyList<SupportLink> links)
    {
        var panel = new StackPanel { Spacing = 2 };
        panel.Children.Add(new TextBlock
        {
            Text = GlassSettingsResources.Get(headerKey),
            Margin = new Thickness(0, 0, 0, 4),
            Style = Application.Current.Resources["CaptionTextBlockStyle"] as Style,
            Foreground = AppThemeVisualResolver.ResolveThemeBrush("TextFillColorSecondaryBrush"),
            TextWrapping = TextWrapping.WrapWholeWords
        });

        foreach (var link in links)
            panel.Children.Add(CreateLinkButton(GlassSettingsResources.Get(link.Text), link.Url));

        return panel;
    }

    private HyperlinkButton CreateLinkButton(string text, string url)
    {
        // Длинные подписи в колонке переносятся, а не обрезаются многоточием.
        var button = new HyperlinkButton
        {
            Content = new TextBlock
            {
                Text = text,
                TextWrapping = TextWrapping.WrapWholeWords
            },
            Padding = new Thickness(0, 4, 0, 4),
            HorizontalAlignment = HorizontalAlignment.Left,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Tag = url
        };
        AutomationProperties.SetName(button, text);
        button.Click += (_, _) =>
        {
            if (button.Tag is string target)
                GlassSupportLinks.Open(target);
        };
        return button;
    }

    private void ApplyGroupColumns() => ApplyGroupColumns(force: false);

    /// <summary>
    /// Две колонки при достаточной ширине. Раскладка — Grid: в StackPanel cтроки идут по ширине
    /// содержимого, и половины ширины панели не получают.
    /// </summary>
    private void ApplyGroupColumns(bool force)
    {
        if (_groupPanels.Count == 0)
            return;

        var twoColumns = ActualWidth >= TwoColumnBreakpoint;
        if (!force && twoColumns == _twoColumns)
            return;

        _twoColumns = twoColumns;
        GroupsHost.ColumnDefinitions.Clear();
        GroupsHost.ColumnSpacing = twoColumns ? 32 : 0;

        if (twoColumns)
        {
            GroupsHost.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            GroupsHost.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        }
        else
        {
            GroupsHost.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        }

        for (var i = 0; i < _groupPanels.Count; i++)
        {
            var panel = _groupPanels[i];
            var column = twoColumns ? i : 0;
            var row = twoColumns ? 0 : i;
            Grid.SetColumn(panel, Math.Min(column, GroupsHost.ColumnDefinitions.Count - 1));
            Grid.SetRow(panel, row);
            panel.HorizontalAlignment = HorizontalAlignment.Stretch;
        }
    }

    private void BuildActions(bool includeDonate)
    {
        ActionsHost.Children.Clear();
        ActionsHost.Children.Add(CreateActionRow(
            GlassSettingsResources.Get("Support_GetHelp"),
            "\uE95B",
            () => GlassSupportLinks.Open(GlassSupportLinks.TelegramGroup)));
        // «Обзор»: отзыв — диалог с отправкой в Telegram-группу; прочие страницы — сайт отзывов.
        ActionsHost.Children.Add(CreateActionRow(
            GlassSettingsResources.Get("Support_SendFeedback"),
            "\uE939",
            _compactMode
                ? () => App.ShellWindow?.ShowFeedbackDialog()
                : () => GlassSupportLinks.Open(GlassSupportLinks.Reviews)));
        if (includeDonate)
        {
            ActionsHost.Children.Add(CreateActionRow(
                GlassSettingsResources.Get("Support_Donate"),
                "\uEB51",
                () => GlassSupportLinks.Open(GlassSupportLinks.Support)));
        }
    }

    private static Button CreateActionRow(string text, string glyph, Action invoke)
    {
        var content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 16,
            VerticalAlignment = VerticalAlignment.Center
        };
        content.Children.Add(new FontIcon
        {
            Glyph = glyph,
            FontSize = 16,
            VerticalAlignment = VerticalAlignment.Center
        });
        content.Children.Add(new TextBlock
        {
            Text = text,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.WrapWholeWords,
            Style = Application.Current.Resources["BodyTextBlockStyle"] as Style
        });

        // Строки-карточки как в системных «Параметрах»: заливка слоя + тонкая обводка.
        var button = new Button
        {
            Content = content,
            MinHeight = 44,
            Padding = new Thickness(16, 6, 16, 6),
            Margin = new Thickness(0, 0, 0, 2),
            CornerRadius = new CornerRadius(4),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Background = AppThemeVisualResolver.ResolveThemeBrush("LayerFillColorDefaultBrush"),
            BorderBrush = AppThemeVisualResolver.ResolveThemeBrush("CardStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(1)
        };
        AutomationProperties.SetName(button, text);
        button.Click += (_, _) => invoke();
        return button;
    }
}
