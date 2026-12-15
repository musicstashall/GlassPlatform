using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace GlassSettings.Controls;

/// <summary>
/// Адаптивное тело hosted-диалога отчёта о падении (по образцу <see cref="FeedbackDialogBodyPanel"/>):
/// при нехватке высоты окна сначала сжимает поле текста отчёта до 200 px, а при дальнейшем
/// уменьшении высоты включает вертикальную прокрутку тела диалога, не подрезая футер.
/// </summary>
internal sealed class CrashDumpReportBodyPanel : Panel
{
    private readonly ContentPanel _content;
    private readonly ScrollViewer _scrollViewer;

    public CrashDumpReportBodyPanel(UIElement topContent, FrameworkElement previewHost)
    {
        _content = new ContentPanel(topContent, previewHost);
        _scrollViewer = new ScrollViewer
        {
            Content = _content,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Top,
        };
        Children.Add(_scrollViewer);
    }

    public void ResetScrollAndInvalidate()
    {
        _scrollViewer.ChangeView(null, 0, null, disableAnimation: true);
        _content.InvalidateMeasure();
        InvalidateMeasure();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        // Передаём реальную высоту viewport отдельно: ScrollViewer измеряет содержимое с ∞.
        _content.SetViewportHeight(availableSize.Height);
        _scrollViewer.Measure(availableSize);

        var width = double.IsInfinity(availableSize.Width)
            ? _scrollViewer.DesiredSize.Width
            : availableSize.Width;
        var height = double.IsInfinity(availableSize.Height)
            ? _scrollViewer.DesiredSize.Height
            : Math.Min(_scrollViewer.DesiredSize.Height, availableSize.Height);
        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        _scrollViewer.Arrange(new Rect(0, 0, finalSize.Width, finalSize.Height));
        return finalSize;
    }

    private sealed class ContentPanel : Panel
    {
        private const double Spacing = 12;
        private const double ScrollBarGutter = 20;
        private const double PreferredPreviewHeight = 360;
        private const double MinimumPreviewHeight = 200;

        private readonly UIElement _topContent;
        private readonly FrameworkElement _previewHost;
        private double _viewportHeight = double.PositiveInfinity;
        private double _previewHeight = PreferredPreviewHeight;
        private double _gutter;

        public ContentPanel(UIElement topContent, FrameworkElement previewHost)
        {
            _topContent = topContent;
            _previewHost = previewHost;
            _previewHost.Height = double.NaN;
            _previewHost.MinHeight = MinimumPreviewHeight;
            Children.Add(topContent);
            Children.Add(previewHost);
        }

        public void SetViewportHeight(double height)
        {
            if (_viewportHeight == height)
                return;
            _viewportHeight = height;
            InvalidateMeasure();
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            // Каждый раз пробуем полную ширину, чтобы при увеличении окна резерв под скроллбар исчезал.
            var size = MeasureContent(availableSize.Width);
            _gutter = !double.IsInfinity(_viewportHeight) && size.Height > _viewportHeight
                ? ScrollBarGutter
                : 0;
            if (_gutter > 0)
                size = MeasureContent(Math.Max(0, availableSize.Width - _gutter));

            var measuredWidth = double.IsInfinity(availableSize.Width)
                ? size.Width + _gutter
                : availableSize.Width;
            return new Size(measuredWidth, size.Height);
        }

        private Size MeasureContent(double width)
        {
            _topContent.Measure(new Size(width, double.PositiveInfinity));
            var topH = _topContent.DesiredSize.Height;

            if (_previewHost.Visibility != Visibility.Visible)
            {
                _previewHeight = 0;
                return new Size(_topContent.DesiredSize.Width, topH);
            }

            var remaining = double.IsInfinity(_viewportHeight)
                ? PreferredPreviewHeight
                : _viewportHeight - topH - Spacing;
            _previewHeight = Math.Clamp(remaining, MinimumPreviewHeight, PreferredPreviewHeight);
            _previewHost.Measure(new Size(width, _previewHeight));

            var totalW = Math.Max(_topContent.DesiredSize.Width, _previewHost.DesiredSize.Width);
            var totalH = topH + Spacing + _previewHeight;
            return new Size(totalW, totalH);
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            var width = Math.Max(0, finalSize.Width - _gutter);
            var topH = _topContent.DesiredSize.Height;
            _topContent.Arrange(new Rect(0, 0, width, topH));

            if (_previewHost.Visibility == Visibility.Visible)
                _previewHost.Arrange(new Rect(0, topH + Spacing, width, _previewHeight));

            return finalSize;
        }
    }
}
