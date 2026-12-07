using GlassSettings.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;

namespace GlassSettings.Controls;

/// <summary>
/// Спойлер «Помощь с …» / «Помощь с сайтом» раздела «Связанная поддержка»:
/// карточка с иконкой, заголовком и телом (ссылки или две колонки групп).
/// </summary>
[ContentProperty(Name = nameof(BodyContent))]
public sealed partial class SettingsSupportExpander : UserControl
{
    public static readonly DependencyProperty TitleProperty =
        DependencyProperty.Register(nameof(Title), typeof(string), typeof(SettingsSupportExpander),
            new PropertyMetadata(string.Empty, (d, _) => ((SettingsSupportExpander)d).UpdateTitle()));

    public static readonly DependencyProperty HeaderGlyphProperty =
        DependencyProperty.Register(nameof(HeaderGlyph), typeof(string), typeof(SettingsSupportExpander),
            new PropertyMetadata("\uF6FA", (d, _) => ((SettingsSupportExpander)d).UpdateGlyph()));

    private bool _chromeApplied;

    public SettingsSupportExpander()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            ApplyChrome();
            UpdateTitle();
            UpdateGlyph();
        };
        RootExpander.RegisterPropertyChangedCallback(
            Expander.IsExpandedProperty,
            (_, _) => ApplyChrome());
    }

    public string Title
    {
        get => (string)GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    public string HeaderGlyph
    {
        get => (string)GetValue(HeaderGlyphProperty);
        set => SetValue(HeaderGlyphProperty, value);
    }

    public bool IsExpanded
    {
        get => RootExpander.IsExpanded;
        set => RootExpander.IsExpanded = value;
    }

    public object? BodyContent
    {
        get => BodyHost.Content;
        set => BodyHost.Content = value;
    }

    private void ApplyChrome()
    {
        if (_chromeApplied)
            return;

        SpoilerExpanderChrome.HideSystemChevron(RootExpander);
        if (SpoilerExpanderChrome.IsSystemChevronHidden(RootExpander))
            _chromeApplied = true;
    }

    private void UpdateTitle() => TitleText.Text = Title ?? string.Empty;

    private void UpdateGlyph()
    {
        HeaderIcon.Glyph = string.IsNullOrEmpty(HeaderGlyph) ? "\uF6FA" : HeaderGlyph;
    }
}
