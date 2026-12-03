namespace SiloPlayer.Tests;

/// <summary>
/// Official 1f994ec3f (#5704) and a7a35ed79 (#5724): a client IP address reads left to right in a right-to-left language, wherever the WebUI shows
/// one. WinUI draws no bidi isolate, so the address element's own FlowDirection carries it; the page-level native checks measure where it lands.
/// </summary>
public sealed class AdminAddressDirectionSourceTests
{
    private static string Source(params string[] parts) => File.ReadAllText(Path.Combine([TestRepository.Root, "src", .. parts]));

    [Theory]
    [InlineData("SiloPlayer/Views/Admin/AdminActivityPage.Rows.cs", "A.LinkButton(LogsNativeUi.LeftToRight(A.Text(ip, 11, A.Muted)), ip, A.Muted)")]
    [InlineData("SiloPlayer/Views/Admin/AdminLogsPage.cs", "LeftToRight(Cell(LogsPresentation.ClientIp(row.ClientIp), mono: true))")]
    [InlineData("SiloPlayer/Views/Admin/AdminLogsPage.cs", "ltr: key == \"clientIp\"")]
    [InlineData("SiloPlayer/Views/Admin/AdminPlaybackHistoryPage.Detail.cs", "(\"clientIp\", Address(Text(row.ClientIp ?? Dash, 11, mono: true)))")]
    [InlineData("SiloPlayer/Views/Admin/Users/AdminUsersPage.Detail.cs", "LogsNativeUi.Address(Mono(ip.Text(\"client_ip\"), 13))")]
    public void EveryClientAddressIsDrawnLeftToRight(string file, string expected) =>
        Assert.Contains(expected, Source(file.Split('/')), StringComparison.Ordinal);

    [Fact]
    public void AnAddressSetsItsOwnDirectionAndStaysOnThePagesStartSide()
    {
        var helpers = Source("SiloPlayer", "Views", "Admin", "LogsNativeUi.cs");
        Assert.Contains("element.FlowDirection = FlowDirection.LeftToRight", helpers, StringComparison.Ordinal);
        Assert.Contains("LeftToRight(text).HorizontalAlignment = HorizontalAlignment.Left", helpers, StringComparison.Ordinal);
    }

    [Fact]
    public void TheActivityHeaderAndItsRowsShareOneColumnTemplate()
    {
        var rows = Source("SiloPlayer", "Views", "Admin", "AdminActivityPage.Rows.cs");
        // The definition and the two callers: the header row and every body row are built from the one grid, so the columns line up.
        Assert.Equal(3, System.Text.RegularExpressions.Regex.Matches(rows, System.Text.RegularExpressions.Regex.Escape("TableGrid()")).Count);
        Assert.Contains("ActionsColumnWidth = 56", rows, StringComparison.Ordinal);
    }
}
