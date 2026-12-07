using GlassSettings.Services;
using GlassSettings.Strings;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace GlassSettings.Controls;

/// <summary>Один штатный спойлер поддержки и четыре текстовые строки-ссылки.</summary>
public sealed partial class SettingsSupportSection : UserControl
{
    private const double TwoColumnBreakpoint = 720;

    private readonly List<FrameworkElement> _groupPanels = [];
    private bool _twoColumns;

    public SettingsSupportSection()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        SizeChanged += (_, _) => ApplyGroupColumns();
    }

    /// <summary>Компактный режим для «Обзора»: оставить ссылки, но скрыть заголовок секции.</summary>
    public void SetCompactMode()
    {
        SectionTitle.Text = GlassSettingsResources.Get("Support_SectionTitle");
        SectionTitle.Visibility = Visibility.Collapsed;
        TopicExpander.Visibility = Visibility.Collapsed;
        RootStack.Spacing = 8;
        BuildActions();
    }

    /// <summary>Построить содержимое по типу страницы.</summary>
    public void ApplyPageContext(Type? pageType)
    {
        SectionTitle.Text = GlassSettingsResources.Get("Support_SectionTitle");
        if (TopicExpander.Visibility == Visibility.Collapsed)
        {
            BuildActions();
            return;
        }

        var topic = GlassSupportCatalog.ForPage(pageType);
        TopicExpander.Title = GlassSettingsResources.Get(topic.Title);
        TopicExpander.IconGlyph = "\uF6FA";
        TopicExpander.IsExpanded = true;
        BuildGroups(topic);
        BuildActions();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        ApplyPageContext(FindPageType());
        ApplyGroupColumns(force: true);
    }

    private Type? FindPageType()
    {
        DependencyObject? current = this;
        while (current is not null)
        {
            if (current is Page page)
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

        var topicLinks = CreateGroup("Support_GroupHowItWorks", topic.HowItWorks);
        var websiteLinks = CreateGroup("Support_SiteExpander", GlassSupportCatalog.Site);
        topicLinks.Children.Add(websiteLinks);
        websiteLinks.Margin = new Thickness(0, 16, 0, 0);

        var configureLinks = CreateGroup("Support_GroupHowToConfigure", topic.HowToConfigure);
        _groupPanels.Add(topicLinks);
        _groupPanels.Add(configureLinks);

        foreach (var panel in _groupPanels)
            GroupsHost.Children.Add(panel);

        for (var i = 0; i < _groupPanels.Count; i++)
            GroupsHost.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        DispatcherQueue.TryEnqueue(() => ApplyGroupColumns(force: true));
    }

    private StackPanel CreateGroup(string headerKey, IReadOnlyList<SupportLink> links)
    {
        var panel = new StackPanel { Spacing = 2, HorizontalAlignment = HorizontalAlignment.Stretch };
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
        var button = new HyperlinkButton
        {
            Content = new TextBlock { Text = text, TextWrapping = TextWrapping.WrapWholeWords },
            Padding = new Thickness(0),
            MinHeight = 0,
            MinWidth = 0,
            HorizontalAlignment = HorizontalAlignment.Stretch,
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
            Grid.SetColumn(panel, twoColumns ? i : 0);
            Grid.SetRow(panel, twoColumns ? 0 : i);
            panel.HorizontalAlignment = HorizontalAlignment.Stretch;
        }
    }

    private void BuildActions()
    {
        ActionsHost.Children.Clear();
        AddAction(GlassSettingsResources.Get("Support_GetHelp"), "\uE95B", () =>
        {
            GlassSupportLinks.Open(GlassSupportLinks.TelegramGroup);
            return Task.CompletedTask;
        }, 0);
        AddAction(GlassSettingsResources.Get("Support_SendFeedback"), "\uE939", () =>
        {
            GlassSupportLinks.Open(GlassSupportLinks.Reviews);
            return Task.CompletedTask;
        }, 1);
        AddAction(GlassSettingsResources.Get("Support_Donate"), "\uEB51", async () =>
        {
            if (XamlRoot is not null)
                await DonationDialogService.ShowAsync(XamlRoot);
        }, 2);
        AddAction(GlassSettingsResources.Get("Support_ReportProblem"), "\uE939", () =>
        {
            App.ShellWindow?.ShowFeedbackDialog();
            return Task.CompletedTask;
        }, 3);
    }

    private void AddAction(string text, string glyph, Func<Task> invoke, int index)
    {
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 16,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        row.Children.Add(new FontIcon
        {
            Glyph = glyph,
            FontSize = 16,
            VerticalAlignment = VerticalAlignment.Center
        });

        var link = new HyperlinkButton
        {
            Content = new TextBlock
            {
                Text = text,
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.WrapWholeWords,
                Style = Application.Current.Resources["BodyTextBlockStyle"] as Style
            },
            Padding = new Thickness(0),
            MinHeight = 0,
            MinWidth = 0,
            HorizontalAlignment = HorizontalAlignment.Left,
            HorizontalContentAlignment = HorizontalAlignment.Left
        };
        AutomationProperties.SetName(link, text);
        link.Click += async (_, _) => await invoke();
        row.Children.Add(link);

        Grid.SetColumn(row, index % 2);
        Grid.SetRow(row, index / 2);
        ActionsHost.Children.Add(row);
    }
}
