namespace SiloPlayer.Tests;

/// <summary>
/// Official 375a41785 (#5753): a Viewing hours cell shows an inset ring on hover and focus instead of scaling up past the scrolling grid, and its day,
/// hour, plays and watch time open at once in a floating card anchored to the cell. The page-level native check opens the card and measures it.
/// </summary>
public sealed class DashboardViewingHeatmapSourceTests
{
    private static readonly string Source = File.ReadAllText(Path.Combine(TestRepository.Root, "src", "SiloPlayer", "Controls", "Admin", "DashboardViewingHeatmap.cs"));

    [Theory]
    [InlineData("swatch.BorderThickness = new Thickness(hovered || focused ? 2 : 0);")]
    [InlineData("swatch.BorderBrush = focused ? B(Res(\"RingColor\", \"#E8E8EC\")) : hovered ? B(Foreground, 0.7) : null;")]
    [InlineData("cell.PointerEntered += (_, _) => { hovered = true; Ring(); readout.Show(cell, title, rows); };")]
    [InlineData("if (focused) readout.Show(cell, title, rows);")]
    [InlineData("private readonly Popup _popup = new() { IsHitTestVisible = false, IsLightDismissEnabled = false };")]
    [InlineData("DashboardChartChrome.Tooltip(title, rows)")]
    [InlineData("var title = weekdays[day] + \" \u00B7 \" + hours[hour];")]
    public void ACellHasAnInsetRingAndAFloatingReadout(string expected) => Assert.Contains(expected, Source, StringComparison.Ordinal);

    [Theory]
    [InlineData("ScaleTransform")]
    [InlineData("ToolTipService.SetToolTip")]
    public void ACellNoLongerScalesUpOrUsesTheDelayedNativeTooltip(string removed) => Assert.DoesNotContain(removed, Source, StringComparison.Ordinal);
}
