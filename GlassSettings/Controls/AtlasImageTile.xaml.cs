using GlassSettings.Pages.Dwm;
using GlassSettings.Services;
using GlassSettings.Strings;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace GlassSettings.Controls;

public sealed partial class AtlasImageTile : UserControl
{
    public static readonly DependencyProperty FilePathProperty =
        DependencyProperty.Register(
            nameof(FilePath),
            typeof(string),
            typeof(AtlasImageTile),
            new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty ImageProperty =
        DependencyProperty.Register(
            nameof(Image),
            typeof(ImageSource),
            typeof(AtlasImageTile),
            new PropertyMetadata(null, OnImageChanged));

    public static readonly DependencyProperty PreviewStateProperty =
        DependencyProperty.Register(
            nameof(PreviewState),
            typeof(AtlasPreviewState),
            typeof(AtlasImageTile),
            new PropertyMetadata(AtlasPreviewState.Loading, OnPreviewStateChanged));

    public static readonly DependencyProperty TooltipTextProperty =
        DependencyProperty.Register(
            nameof(TooltipText),
            typeof(string),
            typeof(AtlasImageTile),
            new PropertyMetadata(string.Empty, OnTooltipTextChanged));

    public static readonly DependencyProperty IsSelectedProperty =
        DependencyProperty.Register(
            nameof(IsSelected),
            typeof(bool),
            typeof(AtlasImageTile),
            new PropertyMetadata(false, OnIsSelectedChanged));

    public static readonly DependencyProperty IsCloudDownloadProperty =
        DependencyProperty.Register(
            nameof(IsCloudDownload),
            typeof(bool),
            typeof(AtlasImageTile),
            new PropertyMetadata(false, OnCloudDownloadChanged));

    public static readonly DependencyProperty DisplayTitleProperty =
        DependencyProperty.Register(
            nameof(DisplayTitle),
            typeof(string),
            typeof(AtlasImageTile),
            new PropertyMetadata(string.Empty, OnDisplayTitleChanged));

    public static readonly DependencyProperty IsDownloadingProperty =
        DependencyProperty.Register(
            nameof(IsDownloading),
            typeof(bool),
            typeof(AtlasImageTile),
            new PropertyMetadata(false, OnDownloadStateChanged));

    public static readonly DependencyProperty DownloadProgressProperty =
        DependencyProperty.Register(
            nameof(DownloadProgress),
            typeof(double),
            typeof(AtlasImageTile),
            new PropertyMetadata(0.0, OnDownloadStateChanged));

    public static readonly DependencyProperty IsDownloadIndeterminateProperty =
        DependencyProperty.Register(
            nameof(IsDownloadIndeterminate),
            typeof(bool),
            typeof(AtlasImageTile),
            new PropertyMetadata(false, OnDownloadStateChanged));

    private bool _pointerOverRoot;
    private bool _pointerOverDownloadButton;

    public AtlasImageTile()
    {
        InitializeComponent();
        var downloadAllTooltip = GlassSettingsResources.Get("Dwm_ResourceDownloadAllTooltip");
        GlassSettingsToolTipService.SetToolTip(CloudDownloadButton, downloadAllTooltip);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(CloudDownloadButton, downloadAllTooltip);
        CheckerboardImage.Source = TransparencyCheckerboard.CreateImage(210, 106);
        Loaded += (_, _) =>
        {
            UpdateSelectionVisualState();
            ApplyPreviewVisual();
            ApplyDownloadProgressVisual();
        };
        RootBorder.ContextRequested += OnRootContextRequested;
    }

    public string FilePath
    {
        get => (string)GetValue(FilePathProperty);
        set => SetValue(FilePathProperty, value);
    }

    public ImageSource? Image
    {
        get => (ImageSource?)GetValue(ImageProperty);
        set => SetValue(ImageProperty, value);
    }

    public AtlasPreviewState PreviewState
    {
        get => (AtlasPreviewState)GetValue(PreviewStateProperty);
        set => SetValue(PreviewStateProperty, value);
    }

    public string TooltipText
    {
        get => (string)GetValue(TooltipTextProperty);
        set => SetValue(TooltipTextProperty, value);
    }

    public bool IsSelected
    {
        get => (bool)GetValue(IsSelectedProperty);
        set => SetValue(IsSelectedProperty, value);
    }

    public bool IsCloudDownload
    {
        get => (bool)GetValue(IsCloudDownloadProperty);
        set => SetValue(IsCloudDownloadProperty, value);
    }

    public string DisplayTitle
    {
        get => (string)GetValue(DisplayTitleProperty);
        set => SetValue(DisplayTitleProperty, value);
    }

    public bool IsDownloading
    {
        get => (bool)GetValue(IsDownloadingProperty);
        set => SetValue(IsDownloadingProperty, value);
    }

    public double DownloadProgress
    {
        get => (double)GetValue(DownloadProgressProperty);
        set => SetValue(DownloadProgressProperty, value);
    }

    public bool IsDownloadIndeterminate
    {
        get => (bool)GetValue(IsDownloadIndeterminateProperty);
        set => SetValue(IsDownloadIndeterminateProperty, value);
    }

    private static void OnImageChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is AtlasImageTile tile)
            tile.ApplyPreviewVisual();
    }

    private static void OnPreviewStateChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is AtlasImageTile tile)
            tile.ApplyPreviewVisual();
    }

    private static void OnTooltipTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not AtlasImageTile tile)
            return;

        var text = e.NewValue as string ?? string.Empty;
        GlassSettingsToolTipService.SetToolTip(
            tile.RootBorder,
            string.IsNullOrEmpty(text) ? null : text);
    }

    private static void OnIsSelectedChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is AtlasImageTile tile)
            tile.UpdateSelectionVisualState();
    }

    private static void OnCloudDownloadChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is AtlasImageTile tile)
            tile.ApplyPreviewVisual();
    }

    private static void OnDisplayTitleChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is AtlasImageTile tile)
            tile.CloudTitleText.Text = e.NewValue as string ?? string.Empty;
    }

    private static void OnDownloadStateChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is AtlasImageTile tile)
            tile.ApplyDownloadProgressVisual();
    }

    private void ApplyPreviewVisual()
    {
        CloudTitleText.Text = DisplayTitle ?? string.Empty;
        if (IsCloudDownload)
        {
            PreviewContentHost.Visibility = Visibility.Collapsed;
            ErrorHost.Visibility = Visibility.Collapsed;
            CloudDownloadHost.Visibility = Visibility.Visible;
            ApplyDownloadProgressVisual();
            return;
        }

        _pointerOverDownloadButton = false;
        CloudDownloadHost.Visibility = Visibility.Collapsed;
        ApplyDownloadProgressVisual();

        if (PreviewState == AtlasPreviewState.Failed)
        {
            PreviewContentHost.Visibility = Visibility.Collapsed;
            ErrorHost.Visibility = Visibility.Visible;
            return;
        }

        ErrorHost.Visibility = Visibility.Collapsed;
        PreviewContentHost.Visibility = Visibility.Visible;

        if (Image is not null)
        {
            PreviewImage.Source = Image;
            PreviewImage.Visibility = Visibility.Visible;
            return;
        }

        PreviewImage.Source = null;
        PreviewImage.Visibility = Visibility.Collapsed;
    }

    private void ApplyDownloadProgressVisual()
    {
        var active = IsCloudDownload && IsDownloading;
        CloudDownloadButton.IsEnabled = !active;
        CloudDownloadProgressBar.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        CloudDownloadProgressBar.IsIndeterminate = active && IsDownloadIndeterminate;
        CloudDownloadProgressBar.Value = active ? Math.Clamp(DownloadProgress, 0.0, 100.0) : 0.0;
        UpdatePointerHoverVisual();
    }

    private void UpdateSelectionVisualState()
    {
        SelectionBorder.Visibility = IsSelected ? Visibility.Visible : Visibility.Collapsed;
        SelectionMark.Visibility = IsSelected ? Visibility.Visible : Visibility.Collapsed;
        VisualStateManager.GoToState(this, IsSelected ? "Active" : "Inactive", true);
    }

    private void OnRootContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        if (IsCloudDownload || IsDownloading)
            return;

        if (!args.TryGetPosition(RootBorder, out var position))
            return;

        var flyout = new MenuFlyout();
        var deleteItem = new MenuFlyoutItem
        {
            Text = GlassSettingsResources.Get("Attach_MenuDelete")
        };
        deleteItem.Click += (_, _) =>
        {
            if (Tag is IThemeImageTileModel model)
                model.RequestDelete();
        };
        flyout.Items.Add(deleteItem);
        flyout.ShowAt(RootBorder, position);
        args.Handled = true;
    }

    private void CloudDownloadButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (!IsCloudDownload || IsDownloading)
            return;
        if (Tag is IThemeImageTileModel model)
            model.RequestDownloadAll();
    }

    private void CloudDownloadButton_OnTapped(object sender, TappedRoutedEventArgs e) =>
        e.Handled = true;

    private void CloudDownloadButton_OnPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _pointerOverDownloadButton = true;
        UpdatePointerHoverVisual();
    }

    private void CloudDownloadButton_OnPointerExited(object sender, PointerRoutedEventArgs e)
    {
        _pointerOverDownloadButton = false;
        UpdatePointerHoverVisual();
    }

    private void RootBorder_OnPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _pointerOverRoot = true;
        UpdatePointerHoverVisual();
    }

    private void RootBorder_OnPointerExited(object sender, PointerRoutedEventArgs e)
    {
        _pointerOverRoot = false;
        _pointerOverDownloadButton = false;
        UpdatePointerHoverVisual();
    }

    private void UpdatePointerHoverVisual()
    {
        var showTileHover = _pointerOverRoot && !_pointerOverDownloadButton && !IsDownloading;
        VisualStateManager.GoToState(this, showTileHover ? "PointerOver" : "Normal", true);
    }
}
