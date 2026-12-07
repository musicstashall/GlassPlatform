using GlassSettings.Services;
using GlassSettings.Strings;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace GlassSettings.Controls;

/// <summary>
/// QR-плитки донатов в карточке «Обзора»: картинки грузятся с сайта проекта и кэшируются,
/// клик по плитке и ссылка ведут на <c>#support</c>. Нет ни сети, ни кэша — остаётся ссылка.
/// </summary>
public sealed partial class DonationQrTiles : UserControl
{
    private const double TileSize = 96;
    private bool _loadStarted;

    public DonationQrTiles()
    {
        InitializeComponent();
        Loaded += OnLoaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_loadStarted)
            return;

        _loadStarted = true;
        ApplyTexts();

        IReadOnlyList<BitmapImage> images;
        try
        {
            images = await DonationQrCache.LoadAsync(DispatcherQueue).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"GlassSettings donation QR load failed: {ex}");
            images = [];
        }

        if (images.Count == 0)
        {
            // Деградация до варианта «только ссылка»: пустых рамок не показываем.
            TilesHost.Visibility = Visibility.Collapsed;
            CaptionText.Visibility = Visibility.Collapsed;
            HintText.Visibility = Visibility.Collapsed;
            return;
        }

        TilesHost.Children.Clear();
        for (var i = 0; i < images.Count && i < DonationQrCache.Tiles.Count; i++)
            TilesHost.Children.Add(CreateTile(images[i], DonationQrCache.Tiles[i]));
    }

    private void ApplyTexts()
    {
        CaptionText.Text = GlassSettingsResources.Get("Home_QrCaption");
        HintText.Text = GlassSettingsResources.Get("Home_QrHint");
        SiteLink.Content = GlassSettingsResources.Get("Home_QrOpenSite");
    }

    private Button CreateTile(BitmapImage image, DonationQrTile tile)
    {
        var label = GlassSettingsResources.Get(tile.ResourceKey);

        var panel = new StackPanel { Spacing = 6, HorizontalAlignment = HorizontalAlignment.Center };
        panel.Children.Add(new Image
        {
            Source = image,
            Width = TileSize,
            Height = TileSize,
            Stretch = Stretch.UniformToFill
        });
        panel.Children.Add(new TextBlock
        {
            Text = label,
            HorizontalAlignment = HorizontalAlignment.Center,
            Style = Application.Current.Resources["CaptionTextBlockStyle"] as Style
        });

        var button = new Button
        {
            Content = panel,
            Padding = new Thickness(8),
            Background = AppThemeVisualResolver.ResolveThemeBrush("SubtleFillColorSecondaryBrush"),
            BorderThickness = new Thickness(0)
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, label);
        ToolTipService.SetToolTip(button, GlassSettingsResources.Get("Home_QrToolTip"));
        button.Click += (_, _) => GlassSupportLinks.Open(GlassSupportLinks.Support);
        return button;
    }

    private void SiteLink_OnClick(object sender, RoutedEventArgs e) =>
        GlassSupportLinks.Open(GlassSupportLinks.Support);
}
