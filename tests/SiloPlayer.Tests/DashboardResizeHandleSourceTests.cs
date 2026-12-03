namespace SiloPlayer.Tests;

/// <summary>
/// Official 64a2903f4 (#5723): the Customize resize handle has the form-control edge, a 24px target around its 14px square, and the dashed outline turns
/// solid with the size badge while the handle has keyboard focus or is dragged. The badge sits at the widget's bottom start.
/// </summary>
public sealed class DashboardResizeHandleSourceTests
{
    private static readonly string Grid = File.ReadAllText(Path.Combine(TestRepository.Root, "src", "SiloPlayer", "Controls", "Admin", "DashboardGrid.cs"));

    [Theory]
    [InlineData("public const double ResizeTarget = 24;")]
    [InlineData("_handle = new Border { Width = 14, Height = 14,")]
    [InlineData("_handle.BorderBrush = active ? B(Primary) : B(InputBorder);")]
    [InlineData("_resize.GotFocus += (_, _) => { _handleFocused = _resize.FocusState == FocusState.Keyboard; UpdateResizeChrome(); };")]
    [InlineData("_resize.LostFocus += (_, _) => { _handleFocused = false; UpdateResizeChrome(); };")]
    [InlineData("var shown = resizing || _handleFocused;")]
    [InlineData("HorizontalAlignment = HorizontalAlignment.Left,\n            VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(12, 0, 0, -12)")]
    public void TheHandleAndItsBadgeFollowTheOfficialMetrics(string expected) =>
        Assert.Contains(expected.Replace("\n", Environment.NewLine), Grid.Replace("\r\n", "\n").Replace("\n", Environment.NewLine), StringComparison.Ordinal);

    [Fact]
    public void TheStrongerEdgeIsTheInputBorderToken()
    {
        var ui = File.ReadAllText(Path.Combine(TestRepository.Root, "src", "SiloPlayer", "Controls", "Admin", "DashboardUi.cs"));
        Assert.Contains("public static Color InputBorder => Res(\"InputBorderColor\", \"#6A6A74\");", ui, StringComparison.Ordinal);
    }
}
