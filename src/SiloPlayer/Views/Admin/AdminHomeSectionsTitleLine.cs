using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SiloPlayer.Controls;
using Windows.Foundation;

namespace SiloPlayer.Views.Admin;

/// <summary>
/// A picker card's title and its tag (KindCard): the tag ends the title's line when both fit on it, and otherwise drops under the title,
/// no wider than the line. The first child is the title, the second the tag.
/// </summary>
internal sealed class AdminHomeSectionsTitleLine : Panel
{
    private const double Gap = 8, RowGap = 4, MinLine = 20;
    private bool _stacked;

    protected override Size MeasureOverride(Size availableSize)
    {
        var title = Children[0]; var tag = Children[1];
        var free = new Size(double.PositiveInfinity, double.PositiveInfinity);
        title.Measure(free); tag.Measure(free);
        var both = title.DesiredSize.Width + Gap + tag.DesiredSize.Width;
        _stacked = both > availableSize.Width + LayoutTolerance.Fit;
        if (!_stacked) return new(both, Math.Max(MinLine, Math.Max(title.DesiredSize.Height, tag.DesiredSize.Height)));
        var line = new Size(availableSize.Width, double.PositiveInfinity);
        title.Measure(line); tag.Measure(line);
        return new(Math.Max(title.DesiredSize.Width, tag.DesiredSize.Width), Math.Max(MinLine, title.DesiredSize.Height) + RowGap + tag.DesiredSize.Height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var title = (FrameworkElement)Children[0]; var tag = (FrameworkElement)Children[1];
        var tagWidth = Math.Min(tag.DesiredSize.Width, finalSize.Width);
        if (_stacked)
        {
            var first = Math.Max(MinLine, title.DesiredSize.Height);
            title.Arrange(new(0, (first - title.DesiredSize.Height) / 2, finalSize.Width, title.DesiredSize.Height));
            tag.Arrange(new(0, first + RowGap, tagWidth, tag.DesiredSize.Height));
        }
        else
        {
            title.Arrange(new(0, (finalSize.Height - title.DesiredSize.Height) / 2, Math.Max(0, finalSize.Width - tagWidth - Gap), title.DesiredSize.Height));
            tag.Arrange(new(Math.Max(0, finalSize.Width - tagWidth), (finalSize.Height - tag.DesiredSize.Height) / 2, tagWidth, tag.DesiredSize.Height));
        }
        return finalSize;
    }
}
