using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace SiloPlayer.Controls;

/// <summary>
/// A single line of two parts, each cut in its own box (official <c>flex</c> row of a <c>shrink-0 truncate</c> part and a part that takes what is
/// left): the kept part keeps its natural width up to the whole line, and the other part gets the rest and is the one cut with an ellipsis. The parts
/// are laid out in the page's direction, so in a right-to-left page the first one is at the right, and each part reads in its own direction.
/// </summary>
internal sealed class AdminPriorityLine : Panel
{
    private readonly FrameworkElement _first, _second;
    private readonly bool _firstKept;

    /// <param name="first">The part at the start of the line.</param>
    /// <param name="second">The part after it.</param>
    /// <param name="firstKept">True when the first part keeps its width and the second is cut first; false for the other way round.</param>
    public AdminPriorityLine(FrameworkElement first, FrameworkElement second, bool firstKept)
    {
        _first = first; _second = second; _firstKept = firstKept;
        Children.Add(first); Children.Add(second);
        // A part cut to nothing must not paint past the line.
        SizeChanged += (_, e) => Clip = new Microsoft.UI.Xaml.Media.RectangleGeometry { Rect = new Rect(0, 0, e.NewSize.Width + LayoutTolerance.Fit, e.NewSize.Height) };
    }

    protected override Size MeasureOverride(Size available)
    {
        var width = double.IsFinite(available.Width) ? available.Width : double.PositiveInfinity;
        var (kept, cut) = _firstKept ? (_first, _second) : (_second, _first);
        kept.Measure(new Size(width, available.Height));
        var room = double.IsInfinity(width) ? double.PositiveInfinity : Math.Max(0, width - kept.DesiredSize.Width);
        cut.Measure(new Size(room, available.Height));
        var used = kept.DesiredSize.Width + Math.Min(room, cut.DesiredSize.Width);
        return new Size(double.IsInfinity(width) ? used : Math.Min(width, used), Math.Max(_first.DesiredSize.Height, _second.DesiredSize.Height));
    }

    protected override Size ArrangeOverride(Size final)
    {
        var firstWidth = Math.Min(_first.DesiredSize.Width, final.Width);
        var secondWidth = Math.Min(_second.DesiredSize.Width, Math.Max(0, final.Width - firstWidth));
        _first.Arrange(new Rect(0, Math.Max(0, (final.Height - _first.DesiredSize.Height) / 2), firstWidth, _first.DesiredSize.Height));
        _second.Arrange(new Rect(firstWidth, Math.Max(0, (final.Height - _second.DesiredSize.Height) / 2), secondWidth, _second.DesiredSize.Height));
        return final;
    }
}
