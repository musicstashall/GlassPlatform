using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace GlassSettings.Controls;

/// <summary>Сжимает поле сообщения до 100 px, затем обрезает нижний контент без прокрутки.</summary>
internal sealed class FeedbackDialogBodyPanel : Panel
{
    private const double Spacing = 12;
    private const double PreferredMessageHeight = 214;
    private const double MinimumMessageHeight = 100;
    private readonly UIElement _header;
    private readonly FrameworkElement _message;
    private readonly UIElement _attachments;

    public FeedbackDialogBodyPanel(UIElement header, FrameworkElement message, UIElement attachments)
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

    private double MessageHeight(double height) => Math.Clamp(
        height - _header.DesiredSize.Height - _attachments.DesiredSize.Height - 2 * Spacing,
        MinimumMessageHeight, PreferredMessageHeight);

    protected override Size MeasureOverride(Size availableSize)
    {
        _header.Measure(new Size(availableSize.Width, double.PositiveInfinity));
        _attachments.Measure(new Size(availableSize.Width, double.PositiveInfinity));
        var messageHeight = MessageHeight(availableSize.Height);
        _message.Measure(new Size(availableSize.Width, messageHeight));
        var height = _header.DesiredSize.Height + messageHeight + _attachments.DesiredSize.Height + 2 * Spacing;
        return new Size(Math.Max(_header.DesiredSize.Width,
                Math.Max(_message.DesiredSize.Width, _attachments.DesiredSize.Width)),
            Math.Min(height, availableSize.Height));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        // Clip также исключает обрезанные карточки/кнопку из hit testing за границами body.
        Clip = new RectangleGeometry { Rect = new Rect(0, 0, finalSize.Width, finalSize.Height) };
        var messageHeight = MessageHeight(finalSize.Height);
        var y = _header.DesiredSize.Height;
        _header.Arrange(new Rect(0, 0, finalSize.Width, y));
        y += Spacing;
        _message.Arrange(new Rect(0, y, finalSize.Width, messageHeight));
        y += messageHeight + Spacing;
        _attachments.Arrange(new Rect(0, y, finalSize.Width, _attachments.DesiredSize.Height));
        return finalSize;
    }
}
