using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace RedlightShell;

// Keep action labels at their measured width and move whole buttons to the next line.
internal sealed class ActionWrapPanel : Panel
{
    private const double Gap = 8;
    internal UIElement? TrailingAction { get; init; }

    protected override Size MeasureOverride(Size availableSize)
    {
        foreach (var child in Children)
            child.Measure(availableSize);
        return Layout(availableSize.Width, arrange: false);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        Layout(finalSize.Width, arrange: true);
        return finalSize;
    }

    private Size Layout(double width, bool arrange)
    {
        double x = 0, y = 0, rowHeight = 0, desiredWidth = 0;
        foreach (var child in Children)
        {
            if (child.Visibility == Visibility.Collapsed)
                continue;
            var size = child.DesiredSize;
            if (x > 0 && x + Gap + size.Width > width)
            {
                x = 0;
                y += rowHeight + Gap;
                rowHeight = 0;
            }
            if (x > 0)
                x += Gap;
            if (arrange)
            {
                var left = child == TrailingAction ? Math.Max(x, width - size.Width) : x;
                child.Arrange(new Rect(left, y, size.Width, size.Height));
            }
            x += size.Width;
            desiredWidth = Math.Max(desiredWidth, x);
            rowHeight = Math.Max(rowHeight, size.Height);
        }
        return new Size(desiredWidth, y + rowHeight);
    }
}
