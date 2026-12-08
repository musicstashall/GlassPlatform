using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace GlassSettings.Controls;

/// <summary>Сначала сжимает поле до 100 px, затем прокручивает переполненный body.</summary>
internal sealed class FeedbackDialogBodyPanel : Panel
{
    private readonly ContentPanel _content;
    private readonly ScrollViewer _scrollViewer;

    public FeedbackDialogBodyPanel(UIElement header, FrameworkElement message, UIElement attachments)
    {
        _content = new ContentPanel(header, message, attachments);
        _scrollViewer = new ScrollViewer
        {
            Content = _content,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Top
        };
        Children.Add(_scrollViewer);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        // ScrollViewer измеряет содержимое с бесконечной высотой. Для сжатия поля
        // передаём реальную высоту viewport отдельно, иначе оно всегда было бы 214 px.
        _content.SetViewportHeight(availableSize.Height);
        _scrollViewer.Measure(availableSize);
        return _scrollViewer.DesiredSize;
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
        private const double PreferredMessageHeight = 214;
        private const double MinimumMessageHeight = 100;
        private readonly UIElement _header;
        private readonly FrameworkElement _message;
        private readonly UIElement _attachments;
        private double _viewportHeight = double.PositiveInfinity;
        private double _messageHeight = PreferredMessageHeight;
        private double _gutter;

        public ContentPanel(UIElement header, FrameworkElement message, UIElement attachments)
        {
            _header = header;
            _message = message;
            _attachments = attachments;
            _message.Height = double.NaN;
            _message.MinHeight = MinimumMessageHeight;
            Children.Add(header);
            Children.Add(message);
            Children.Add(attachments);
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
            // Каждый раз пробуем полную ширину. Иначе переносы от уже выделенного
            // отступа могли бы удерживать полосу после удаления файлов/увеличения окна.
            var size = MeasureContent(availableSize.Width);
            _gutter = size.Height > _viewportHeight ? ScrollBarGutter : 0;
            if (_gutter > 0)
                size = MeasureContent(Math.Max(0, availableSize.Width - _gutter));

            // ScrollViewer получает полный extent по высоте, а не усечённый viewport.
            return new Size(size.Width + _gutter, size.Height);
        }

        private Size MeasureContent(double width)
        {
            _header.Measure(new Size(width, double.PositiveInfinity));
            _attachments.Measure(new Size(width, double.PositiveInfinity));
            _messageHeight = Math.Clamp(
                _viewportHeight - _header.DesiredSize.Height - _attachments.DesiredSize.Height - 2 * Spacing,
                MinimumMessageHeight, PreferredMessageHeight);
            _message.Measure(new Size(width, _messageHeight));
            return new Size(Math.Max(_header.DesiredSize.Width,
                    Math.Max(_message.DesiredSize.Width, _attachments.DesiredSize.Width)),
                _header.DesiredSize.Height + _messageHeight + _attachments.DesiredSize.Height + 2 * Spacing);
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            var width = Math.Max(0, finalSize.Width - _gutter);
            var y = _header.DesiredSize.Height;
            _header.Arrange(new Rect(0, 0, width, y));
            y += Spacing;
            _message.Arrange(new Rect(0, y, width, _messageHeight));
            y += _messageHeight + Spacing;
            _attachments.Arrange(new Rect(0, y, width, _attachments.DesiredSize.Height));
            return finalSize;
        }
    }
}
