using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;

namespace GlassSettings.Services;

/// <summary>
/// Слой системного шума WinUI 3 (Microsoft.UI.Xaml\Assets\NoiseAsset_256x256_PNG.png) для
/// режима «Размытие» (SWCA ET3) на Windows 10.
/// Повторяет композитинг шума из WinUI 3 AcrylicBrush / Windows 11 DesktopAcrylicController:
/// бесшовная плитка 1:1 по физическим пикселям поверх размытой подложки с усиленной
/// непрозрачностью для ET3 и синхронным приглушением при деактивации окна.
/// Для Acrylic (ET4) не применяется — у него собственный системный слой шума DWM.
/// </summary>
internal sealed class Win10BlurNoiseOverlay : IDisposable
{
    private const double DefaultTilePhysicalSize = 256.0;
    private const int MaxGridDimension = 64;

    private readonly Grid _root;
    private readonly List<SpriteVisual> _tiles = [];
    private Border? _host;
    private XamlRoot? _trackedXamlRoot;
    private Compositor? _compositor;
    private LoadedImageSurface? _surface;
    private CompositionSurfaceBrush? _brush;
    private ContainerVisual? _container;
    private double _decodedPhysicalWidth = DefaultTilePhysicalSize;
    private double _decodedPhysicalHeight = DefaultTilePhysicalSize;
    private int _lastCols;
    private int _lastRows;
    private float _lastTileWidth;
    private float _lastTileHeight;
    private float _lastTargetOpacity;
    private bool _initAttempted;
    private bool _initSucceeded;
    private bool _disposed;

    public Win10BlurNoiseOverlay(Grid root) => _root = root;

    public void Update(bool blurActive, bool dark, bool windowActive, bool animate, uint durationMs)
    {
        if (_disposed)
            return;

        if (!blurActive)
        {
            if (!_initSucceeded || _container is null)
                return;

            _container.StopAnimation(nameof(Visual.Opacity));
            _container.Opacity = 0f;
            _container.IsVisible = false;
            _lastTargetOpacity = 0f;
            return;
        }

        if (!EnsureInitialized() || _container is null || _compositor is null)
            return;

        _container.IsVisible = true;
        RebuildTiles();

        var targetOpacity = Win10BackdropProfile.ResolveBlurNoiseOpacity(dark, windowActive);
        if (MathF.Abs(targetOpacity - _lastTargetOpacity) < 0.0001f)
            return;

        _lastTargetOpacity = targetOpacity;
        if (animate && durationMs > 0)
        {
            var anim = _compositor.CreateScalarKeyFrameAnimation();
            var easing = _compositor.CreateCubicBezierEasingFunction(
                new Vector2(0.215f, 0.61f),
                new Vector2(0.355f, 1f));
            anim.InsertKeyFrame(1f, targetOpacity, easing);
            anim.Duration = TimeSpan.FromMilliseconds(durationMs);
            _container.StartAnimation(nameof(Visual.Opacity), anim);
        }
        else
        {
            _container.StopAnimation(nameof(Visual.Opacity));
            _container.Opacity = targetOpacity;
        }
    }

    private bool EnsureInitialized()
    {
        if (_initAttempted)
            return _initSucceeded;

        _initAttempted = true;
        var assetPath = ResolveNoiseAssetPath();
        if (assetPath is null)
            return false;

        try
        {
            var host = new Border
            {
                IsHitTestVisible = false,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
            };
            _root.Children.Insert(0, host);

            var compositor = ElementCompositionPreview.GetElementVisual(host).Compositor;
            var surface = LoadedImageSurface.StartLoadFromUri(new Uri(assetPath));
            var brush = compositor.CreateSurfaceBrush(surface);
            brush.Stretch = CompositionStretch.Fill;
            brush.BitmapInterpolationMode = CompositionBitmapInterpolationMode.NearestNeighbor;

            var container = compositor.CreateContainerVisual();
            container.Clip = compositor.CreateInsetClip();
            container.Opacity = 0f;
            container.IsVisible = false;
            ElementCompositionPreview.SetElementChildVisual(host, container);

            _host = host;
            _compositor = compositor;
            _surface = surface;
            _brush = brush;
            _container = container;

            surface.LoadCompleted += OnSurfaceLoadCompleted;
            host.SizeChanged += OnHostSizeChanged;
            host.Loaded += OnHostLoaded;
            AttachXamlRootTracking();

            _initSucceeded = true;
            return true;
        }
        catch
        {
            CleanupComposition();
            return false;
        }
    }

    private static string? ResolveNoiseAssetPath()
    {
        var path = Path.Combine(
            AppContext.BaseDirectory,
            "Microsoft.UI.Xaml",
            "Assets",
            "NoiseAsset_256x256_PNG.png");
        return File.Exists(path) ? path : null;
    }

    private void AttachXamlRootTracking()
    {
        var xamlRoot = _host?.XamlRoot ?? _root.XamlRoot;
        if (ReferenceEquals(xamlRoot, _trackedXamlRoot))
            return;

        if (_trackedXamlRoot is not null)
            _trackedXamlRoot.Changed -= OnXamlRootChanged;

        _trackedXamlRoot = xamlRoot;
        if (_trackedXamlRoot is not null)
            _trackedXamlRoot.Changed += OnXamlRootChanged;
    }

    private void OnHostLoaded(object sender, RoutedEventArgs e)
    {
        if (_disposed)
            return;

        AttachXamlRootTracking();
        RebuildTiles();
    }

    private void OnHostSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_disposed)
            RebuildTiles();
    }

    private void OnXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        if (!_disposed)
            RebuildTiles();
    }

    private void OnSurfaceLoadCompleted(
        LoadedImageSurface sender,
        LoadedImageSourceLoadCompletedEventArgs args)
    {
        if (_disposed || args.Status != LoadedImageSourceLoadStatus.Success)
            return;

        var physical = sender.DecodedPhysicalSize;
        if (physical.Width > 0 && physical.Height > 0)
        {
            _decodedPhysicalWidth = physical.Width;
            _decodedPhysicalHeight = physical.Height;
            RebuildTiles();
        }
    }

    private void RebuildTiles()
    {
        if (!_initSucceeded || _host is null || _container is null || _compositor is null || _brush is null)
            return;

        var width = _host.ActualWidth > 0 ? _host.ActualWidth : _root.ActualWidth;
        var height = _host.ActualHeight > 0 ? _host.ActualHeight : _root.ActualHeight;
        if (width <= 0 || height <= 0)
            return;

        _container.Size = new Vector2((float)width, (float)height);

        var scale = (_host.XamlRoot ?? _root.XamlRoot)?.RasterizationScale ?? 1.0;
        if (scale <= 0)
            scale = 1.0;

        var tileW = (float)Math.Max(32.0, _decodedPhysicalWidth / scale);
        var tileH = (float)Math.Max(32.0, _decodedPhysicalHeight / scale);
        var cols = Math.Clamp((int)Math.Ceiling(width / tileW), 1, MaxGridDimension);
        var rows = Math.Clamp((int)Math.Ceiling(height / tileH), 1, MaxGridDimension);

        if (cols == _lastCols
            && rows == _lastRows
            && MathF.Abs(tileW - _lastTileWidth) < 0.01f
            && MathF.Abs(tileH - _lastTileHeight) < 0.01f)
        {
            return;
        }

        _lastCols = cols;
        _lastRows = rows;
        _lastTileWidth = tileW;
        _lastTileHeight = tileH;

        var needed = cols * rows;
        var children = _container.Children;
        while (_tiles.Count > needed)
        {
            var lastIndex = _tiles.Count - 1;
            var tile = _tiles[lastIndex];
            _tiles.RemoveAt(lastIndex);
            children.Remove(tile);
            tile.Dispose();
        }

        while (_tiles.Count < needed)
        {
            var tile = _compositor.CreateSpriteVisual();
            tile.Brush = _brush;
            children.InsertAtTop(tile);
            _tiles.Add(tile);
        }

        var tileSize = new Vector2(tileW, tileH);
        var index = 0;
        for (var row = 0; row < rows; row++)
        {
            var y = row * tileH;
            for (var col = 0; col < cols; col++)
            {
                var tile = _tiles[index++];
                tile.Size = tileSize;
                tile.Offset = new Vector3(col * tileW, y, 0f);
            }
        }
    }

    private void CleanupComposition()
    {
        if (_trackedXamlRoot is not null)
        {
            _trackedXamlRoot.Changed -= OnXamlRootChanged;
            _trackedXamlRoot = null;
        }

        if (_surface is not null)
            _surface.LoadCompleted -= OnSurfaceLoadCompleted;

        if (_host is not null)
        {
            _host.SizeChanged -= OnHostSizeChanged;
            _host.Loaded -= OnHostLoaded;
            try { ElementCompositionPreview.SetElementChildVisual(_host, null); }
            catch { /* best effort при закрытии окна */ }
            _root.Children.Remove(_host);
            _host = null;
        }

        foreach (var tile in _tiles)
            tile.Dispose();
        _tiles.Clear();

        _container?.Dispose();
        _container = null;
        _brush?.Dispose();
        _brush = null;
        _surface?.Dispose();
        _surface = null;
        _compositor = null;
        _lastCols = 0;
        _lastRows = 0;
        _lastTileWidth = 0f;
        _lastTileHeight = 0f;
        _lastTargetOpacity = 0f;
        _initSucceeded = false;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        CleanupComposition();
    }
}
