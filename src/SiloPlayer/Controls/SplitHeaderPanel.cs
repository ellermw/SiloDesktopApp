using Windows.Foundation;

namespace SiloPlayer.Controls;

/// <summary>
/// A heading, what stands beside it, and a last child held at the end of the line, which moves to a line of its own
/// where everything does not fit: the web's <c>flex flex-wrap justify-between gap-3</c> header row.
/// </summary>
public sealed class SplitHeaderPanel : Panel
{
    private const double Gap = 12;

    protected override Size MeasureOverride(Size availableSize)
    {
        foreach (var child in Children) child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var lines = Lines(availableSize.Width);
        var width = double.IsInfinity(availableSize.Width)
            ? lines.Select(line => line.Sum(child => child.DesiredSize.Width) + Gap * (line.Count - 1)).DefaultIfEmpty().Max()
            : availableSize.Width;
        var height = lines.Sum(line => line.Max(child => child.DesiredSize.Height)) + Gap * Math.Max(0, lines.Count - 1);
        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var lines = Lines(finalSize.Width);
        var last = Children.LastOrDefault(child => child.Visibility == Visibility.Visible);
        var top = 0d;
        foreach (var line in lines)
        {
            var height = line.Max(child => child.DesiredSize.Height);
            var left = 0d;
            foreach (var child in line)
            {
                var size = child.DesiredSize;
                // The last child ends the line it shares; alone on a line it starts it.
                var x = child == last && line.Count > 1 ? Math.Max(left, finalSize.Width - size.Width) : left;
                child.Arrange(new Rect(x, top + (height - size.Height) / 2, size.Width, size.Height));
                left = x + size.Width + Gap;
            }
            top += height + Gap;
        }
        return finalSize;
    }

    private List<List<UIElement>> Lines(double width)
    {
        var lines = new List<List<UIElement>>();
        var used = 0d;
        foreach (var child in Children.Where(child => child.Visibility == Visibility.Visible))
        {
            var wanted = child.DesiredSize.Width;
            if (lines.Count > 0 && used + Gap + wanted <= width + .5)
            {
                lines[^1].Add(child);
                used += Gap + wanted;
            }
            else
            {
                lines.Add([child]);
                used = wanted;
            }
        }
        return lines;
    }
}
