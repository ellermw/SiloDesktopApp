using Microsoft.Extensions.DependencyInjection;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using Windows.Foundation;

namespace SiloPlayer.Controls;

/// <summary>
/// The header every plain page opens with (official <c>PageHeader</c>, #6752). The first child is the title block
/// (heading and optional subtitle), the optional second child the page's actions: level with the title at the right,
/// or, when they do not fit beside the title's own width, on the next line, still at the right.
/// </summary>
public sealed class PageHeaderPanel : Panel
{
    private const double ColumnGap = 24;
    private const double RowGap = 12;
    // MainServerActivityButton: 20 from the edge, 36 wide, plus an 8px gap.
    private const double ActivityInset = 20 + 36 + 8;
    private double _actionInset;
    private bool _stacked;

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Children.Count == 0) return default;
        var title = Children[0];
        var actions = Children.Count > 1 ? Children[1] : null;
        var width = availableSize.Width;
        // Reserve the corner even while idle: activity can appear after the header scrolls.
        // Detached pages and the narrow shell (button in the toolbar) need no extra space.
        var viewport = WebUiViewport.Width(this, 0);
        _actionInset = viewport >= 1024 ? Math.Max(0, ActivityInset - PageHeaderMetrics.Gutter(viewport)) : 0;
        var rowWidth = Math.Max(0, width - _actionInset);
        actions?.Measure(new(rowWidth, double.PositiveInfinity));
        var actionsSize = actions?.DesiredSize ?? default;
        if (actionsSize.Width <= 0 || double.IsInfinity(width))
        {
            _stacked = false;
            title.Measure(new(width, double.PositiveInfinity));
            var total = title.DesiredSize.Width + (actionsSize.Width > 0 ? ColumnGap + actionsSize.Width + _actionInset : 0);
            return new(double.IsInfinity(width) ? total : width, Math.Max(title.DesiredSize.Height, actionsSize.Height));
        }

        title.Measure(new(double.PositiveInfinity, double.PositiveInfinity));
        _stacked = title.DesiredSize.Width + ColumnGap + actionsSize.Width > rowWidth;
        title.Measure(new(_stacked ? width : Math.Max(0, rowWidth - actionsSize.Width - ColumnGap), double.PositiveInfinity));
        return new(width, _stacked
            ? title.DesiredSize.Height + RowGap + actionsSize.Height
            : Math.Max(title.DesiredSize.Height, actionsSize.Height));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Children.Count == 0) return finalSize;
        var title = Children[0];
        var actions = Children.Count > 1 ? Children[1] : null;
        var actionsSize = actions?.DesiredSize ?? default;
        var rowWidth = Math.Max(0, finalSize.Width - _actionInset);
        var titleWidth = _stacked || actionsSize.Width <= 0
            ? finalSize.Width : Math.Max(0, rowWidth - actionsSize.Width - ColumnGap);
        title.Arrange(new(0, 0, titleWidth, title.DesiredSize.Height));
        var actionsWidth = Math.Min(actionsSize.Width, rowWidth);
        actions?.Arrange(new(rowWidth - actionsWidth,
            _stacked ? title.DesiredSize.Height + RowGap : 0, actionsWidth, actionsSize.Height));
        return finalSize;
    }

    /// <summary>Gives a page title the header's size for the viewport width, at the profile's text size.</summary>
    public static void SizeTitle(TextBlock title, double viewportWidth)
    {
        var size = PageHeaderMetrics.TitleSize(viewportWidth);
        var line = PageHeaderMetrics.TitleLineHeight(viewportWidth);
        if (App.Services.GetService<AccessibilityService>() is { } accessibility)
        {
            accessibility.SetLayoutTextSize(title, size, line);
            return;
        }
        title.FontSize = size;
        title.LineHeight = line;
    }
}
