using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SiloPlayer.Core.Services;

/// <summary>
/// The shared viewer page header (official PageHeader, #6752): on every plain page the title starts at the page gutter
/// and the page's top offset for the width, at the header's title size. Fails the calling fixture and saves a capture.
/// </summary>
internal static class PageHeaderNativeCheck
{
    internal static async Task RequireAsync(Page page, string titleName, bool fullBleed, string capture)
    {
        page.UpdateLayout(); await Task.Delay(200); page.UpdateLayout();
        // With no main window in the fixture host, the breakpoints follow the page's own width.
        var width = page.ActualWidth;
        var title = (TextBlock)page.FindName(titleName);
        var origin = title.TransformToVisual(page).TransformPoint(default);
        var gutter = PageHeaderMetrics.Gutter(width);
        var top = fullBleed ? PageHeaderMetrics.FullBleedTop(width) : PageHeaderMetrics.PaddedTop(width);
        Program.Log($"Page header {capture} at {width:0}: title x={origin.X:0.#} y={origin.Y:0.#} size={title.FontSize:0.#} (gutter {gutter}, top {top}).");
        await MediaParityNativeFixture.CaptureAsync(page, capture);
        if (Math.Abs(origin.X - gutter) > 1 || Math.Abs(origin.Y - top) > 1 || Math.Abs(title.FontSize - PageHeaderMetrics.TitleSize(width)) > .01)
            throw new InvalidOperationException(
                $"{capture}: the page title sits at {origin.X:0.#},{origin.Y:0.#} size {title.FontSize}; expected {gutter},{top} size {PageHeaderMetrics.TitleSize(width)} at width {width:0}.");
    }
}
