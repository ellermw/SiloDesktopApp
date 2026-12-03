namespace SiloPlayer.Tests;

/// <summary>
/// Official 39f7c7986 (#5706): in a right-to-left page a title from metadata takes its own direction and the words after it are cut first, so an
/// English title keeps its start. The page-level native checks measure where each part lands.
/// </summary>
public sealed class AdminCutTitleDirectionSourceTests
{
    private static string Source(params string[] parts) => File.ReadAllText(Path.Combine([TestRepository.Root, "src", .. parts]));

    [Theory]
    [InlineData("SiloPlayer/Views/Admin/Users/AdminUsersPage.Detail.cs", "heading: PlayTitleHeading(session)")]
    [InlineData("SiloPlayer/Views/Admin/Users/AdminUsersPage.Detail.cs", "heading: PlayTitleHeading(play)")]
    [InlineData("SiloPlayer/Views/Admin/Users/AdminUsersPage.Detail.cs", "new AdminPriorityLine(heading, after, firstKept: false)")]
    [InlineData("SiloPlayer/Views/Admin/Users/AdminUsersPage.Detail.cs", "after.TextReadingOrder = TextReadingOrder.UseFlowDirection; after.TextTrimming = TextTrimming.None;")]
    [InlineData("SiloPlayer/Views/Admin/AdminHomeSectionsPage.cs", "new AdminPriorityLine(name, rest, firstKept: true)")]
    [InlineData("SiloPlayer/Views/Admin/AdminHomeSectionsPage.cs", "if (typed) name.TextReadingOrder = TextReadingOrder.DetectFromContent;")]
    public void ACutTitleKeepsItsOwnDirectionAndItsTrailingWordsGoFirst(string file, string expected) =>
        Assert.Contains(expected, Source(file.Split('/')), StringComparison.Ordinal);

    [Fact]
    public void DeviceAndProfileNamesAreCutAsNamesInTheirOwnDirection()
    {
        var users = Source("SiloPlayer", "Views", "Admin", "Users", "AdminUsersUi.cs");
        Assert.Contains("TextReadingOrder = TextReadingOrder.DetectFromContent", users, StringComparison.Ordinal);
    }
}
