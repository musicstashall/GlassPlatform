using GlassSettings.Services;
using GlassSettings.Strings;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace GlassSettings.Controls;

public sealed partial class ReflectionImageTile : UserControl
{
    public static readonly DependencyProperty FilePathProperty =
        DependencyProperty.Register(
            nameof(FilePath),
            typeof(string),
            typeof(ReflectionImageTile),
            new PropertyMetadata(string.Empty, OnFilePathChanged));

    public static readonly DependencyProperty ImageProperty =
        DependencyProperty.Register(
            nameof(Image),
            typeof(ImageSource),
            typeof(ReflectionImageTile),
            new PropertyMetadata(null, OnImageChanged));

    public static readonly DependencyProperty TooltipTextProperty =
        DependencyProperty.Register(
            nameof(TooltipText),
            typeof(string),
            typeof(ReflectionImageTile),
            new PropertyMetadata(string.Empty, OnTooltipTextChanged));

    // Не Style: это имя занято FrameworkElement.Style, и XAML привязал бы базовое свойство.
    public static readonly DependencyProperty ImageStyleProperty =
        DependencyProperty.Register(
            nameof(ImageStyle),
            typeof(ThemeImageStyle),
            typeof(ReflectionImageTile),
            new PropertyMetadata(ThemeImageStyle.Catalog, OnImageStyleChanged));

    public static readonly DependencyProperty IsSelectedProperty =
        DependencyProperty.Register(
            nameof(IsSelected),
            typeof(bool),
            typeof(ReflectionImageTile),
            new PropertyMetadata(false, OnIsSelectedChanged));

    public static readonly DependencyProperty IsCloudDownloadProperty =
        DependencyProperty.Register(
            nameof(IsCloudDownload),
            typeof(bool),
            typeof(ReflectionImageTile),
            new PropertyMetadata(false, OnCloudDownloadChanged));

    public static readonly DependencyProperty DisplayTitleProperty =
        DependencyProperty.Register(
            nameof(DisplayTitle),
            typeof(string),
            typeof(ReflectionImageTile),
            new PropertyMetadata(string.Empty, OnDisplayTitleChanged));

    public static readonly DependencyProperty IsDownloadingProperty =
        DependencyProperty.Register(
            nameof(IsDownloading),
            typeof(bool),
            typeof(ReflectionImageTile),
            new PropertyMetadata(false, OnDownloadStateChanged));

    public static readonly DependencyProperty DownloadProgressProperty =
        DependencyProperty.Register(
            nameof(DownloadProgress),
            typeof(double),
            typeof(ReflectionImageTile),
            new PropertyMetadata(0.0, OnDownloadStateChanged));

    public static readonly DependencyProperty IsDownloadIndeterminateProperty =
        DependencyProperty.Register(
            nameof(IsDownloadIndeterminate),
            typeof(bool),
            typeof(ReflectionImageTile),
            new PropertyMetadata(false, OnDownloadStateChanged));

    public ReflectionImageTile()
    {
        InitializeComponent();
        var downloadAllTooltip = GlassSettingsResources.Get("Dwm_ResourceDownloadAllTooltip");
        GlassSettingsToolTipService.SetToolTip(CloudDownloadButton, downloadAllTooltip);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(CloudDownloadButton, downloadAllTooltip);
        Loaded += (_, _) =>
        {
            UpdateSelectionVisualState();
            ApplyCloudDownloadVisual();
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

    public string TooltipText
    {
        get => (string)GetValue(TooltipTextProperty);
        set => SetValue(TooltipTextProperty, value);
    }

    /// <summary>Откуда брать изображение: каталог, системное отражение или материал.</summary>
    public ThemeImageStyle ImageStyle
    {
        get => (ThemeImageStyle)GetValue(ImageStyleProperty);
        set => SetValue(ImageStyleProperty, value);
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

    private int _imageRevision;
    private bool _pointerOverRoot;
    private bool _pointerOverDownloadButton;

    // FilePath, Image and Style arrive as separate bindings and a recycled tile may keep
    // the previous picture; ApplyImage therefore always re-resolves from FilePath + Style.
    private static void OnFilePathChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ReflectionImageTile tile)
            tile.ApplyImage(tile.Image);
    }

    private static void OnImageChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ReflectionImageTile tile)
            tile.ApplyImage(e.NewValue as ImageSource);
    }

    private static void OnTooltipTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ReflectionImageTile tile)
            return;

        var text = e.NewValue as string ?? string.Empty;
        GlassSettingsToolTipService.SetToolTip(
            tile.RootBorder,
            string.IsNullOrEmpty(text) ? null : text);
    }

    private static void OnImageStyleChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ReflectionImageTile tile)
            tile.ApplyImage(tile.Image);
    }

    private static void OnIsSelectedChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ReflectionImageTile tile)
            tile.UpdateSelectionVisualState();
    }

    private static void OnCloudDownloadChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ReflectionImageTile tile)
            tile.ApplyCloudDownloadVisual();
    }

    private static void OnDisplayTitleChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ReflectionImageTile tile)
            tile.CloudTitleText.Text = e.NewValue as string ?? string.Empty;
    }

    private static void OnDownloadStateChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ReflectionImageTile tile)
            tile.ApplyDownloadProgressVisual();
    }

    private void ApplyCloudDownloadVisual()
    {
        CloudTitleText.Text = DisplayTitle ?? string.Empty;
        if (IsCloudDownload)
        {
            ++_imageRevision;
            PreviewImage.Source = null;
            PreviewImage.Visibility = Visibility.Collapsed;
            PreviewFallback.Visibility = Visibility.Collapsed;
            CloudDownloadHost.Visibility = Visibility.Visible;
            ApplyDownloadProgressVisual();
            return;
        }

        _pointerOverDownloadButton = false;
        CloudDownloadHost.Visibility = Visibility.Collapsed;
        ApplyDownloadProgressVisual();
        ApplyImage(Image);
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

    private async void ApplyImage(ImageSource? source)
    {
        if (IsCloudDownload)
        {
            ++_imageRevision;
            PreviewImage.Source = null;
            PreviewImage.Visibility = Visibility.Collapsed;
            PreviewFallback.Visibility = Visibility.Collapsed;
            CloudDownloadHost.Visibility = Visibility.Visible;
            return;
        }

        CloudDownloadHost.Visibility = Visibility.Collapsed;
        var revision = ++_imageRevision;
        if (ImageStyle == ThemeImageStyle.DefaultReflection)
        {
            // Ресурс OpenGlass извлекается один раз; плитка только показывает готовое.
            source = ThemeImageCatalog.TryGetDefaultReflectionImage();
        }
        else if (ImageStyle == ThemeImageStyle.DefaultMaterial)
        {
            // Системный материал декодируется один раз и кешируется в памяти.
            source = await ThemeImageCatalog.TryGetDefaultMaterialImageAsync();
            if (revision != _imageRevision) return;
        }
        else if (SvgReflectionRenderer.IsPattern(FilePath) ||
            ReflectionTextureService.IsTexture(FilePath))
        {
            PreviewImage.Source = null;
            PreviewImage.Visibility = Visibility.Collapsed;
            PreviewFallback.Visibility = Visibility.Visible;
            // Cached per file version: revisiting a tab does not rasterize again.
            source = await ReflectionImageCache.GetTileAsync(FilePath);
            // A recycled tile may now refer to another image or path.
            if (revision != _imageRevision) return;
        }
        else if (source is null)
        {
            // Каталог не декодирует обложки: чтение идёт из общего кеша, а байты
            // читаются вне UI-потока, чтобы плитка не подвешивала прокрутку.
            source = await ReflectionImageCache.LoadAsync(FilePath);
            if (revision != _imageRevision) return;
        }
        if (source is not null)
        {
            PreviewImage.Source = source;
            PreviewImage.Visibility = Visibility.Visible;
            PreviewFallback.Visibility = Visibility.Collapsed;
            return;
        }

        PreviewImage.Source = null;
        PreviewImage.Visibility = Visibility.Collapsed;
        PreviewFallback.Visibility = Visibility.Visible;
    }

    private void UpdateSelectionVisualState()
    {
        SelectionBorder.Visibility = IsSelected ? Visibility.Visible : Visibility.Collapsed;
        SelectionMark.Visibility = IsSelected ? Visibility.Visible : Visibility.Collapsed;
        VisualStateManager.GoToState(this, IsSelected ? "Active" : "Inactive", true);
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
