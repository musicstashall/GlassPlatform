using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace GlassSettings.Controls;

/// <summary>Карточки вложений естественной ширины с переносом по ширине поля сообщения.</summary>
internal sealed class FeedbackAttachmentPanel : Panel
{
    private const double ColumnSpacing = 6;
    private const double RowSpacing = 4;

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = 0d;
        var rowWidth = 0d;
        var rowHeight = 0d;
        var height = 0d;
        foreach (var child in Children)
        {
            if (child.Visibility == Visibility.Collapsed)
                continue;

            // Сначала естественная ширина: короткая карточка не растягивается на весь ряд.
            child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            if (child.DesiredSize.Width > availableSize.Width)
                child.Measure(new Size(availableSize.Width, double.PositiveInfinity));
            var size = child.DesiredSize;
            var gap = rowWidth > 0 ? ColumnSpacing : 0;
            if (rowWidth > 0 && rowWidth + gap + size.Width > availableSize.Width)
            {
                width = Math.Max(width, rowWidth);
                height += rowHeight + RowSpacing;
                rowWidth = rowHeight = 0;
                gap = 0;
            }
            rowWidth += gap + size.Width;
            rowHeight = Math.Max(rowHeight, size.Height);
        }
        return new Size(Math.Max(width, rowWidth), height + rowHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var x = 0d;
        var y = 0d;
        var rowHeight = 0d;
        foreach (var child in Children)
        {
            if (child.Visibility == Visibility.Collapsed)
                continue;

            var width = Math.Min(child.DesiredSize.Width, finalSize.Width);
            var gap = x > 0 ? ColumnSpacing : 0;
            if (x > 0 && x + gap + width > finalSize.Width)
            {
                y += rowHeight + RowSpacing;
                x = rowHeight = 0;
                gap = 0;
            }
            x += gap;
            child.Arrange(new Rect(x, y, width, child.DesiredSize.Height));
            x += width;
            rowHeight = Math.Max(rowHeight, child.DesiredSize.Height);
        }
        return finalSize;
    }
}
