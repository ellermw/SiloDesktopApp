using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Tests;

/// <summary>
/// Official 493b23f09 (#5639): every path the WebUI now draws through PathText reads left to right, folder by folder, so two Arabic folder
/// names can't trade places. The desktop draws them all through the one AdminPathText helper.
/// </summary>
public sealed class BidiFolderPathsSourceTests
{
    private static string Source(params string[] parts) => File.ReadAllText(Path.Combine([TestRepository.Root, "src", .. parts]));

    [Theory]
    [InlineData("SiloPlayer/Views/Admin/AdminLibrariesPage.Editor.cs", "currentPath.Text = AdminPathText.Isolate(state.ResolvedPath);")]
    [InlineData("SiloPlayer/Views/Admin/AdminLibrariesPage.Editor.cs", "HorizontalScrollMode = ScrollMode.Enabled, FlowDirection = FlowDirection.LeftToRight });")]
    [InlineData("SiloPlayer/Views/ItemDetailPage.xaml.cs", "Text = SiloPlayer.Core.Services.Admin.AdminPathText.Folder(folderName) + SiloPlayer.Core.Services.Admin.AdminPathText.LeftToRightMark,")]
    [InlineData("SiloPlayer/Views/ItemDetailPage.xaml.cs", "Text = \"/\", CharacterSpacing = 333,")]
    [InlineData("SiloPlayer/Views/ItemDetailPage.xaml.cs", "Text = SiloPlayer.Core.Services.Admin.AdminPathText.LeftToRightMark + SiloPlayer.Core.Services.Admin.AdminPathText.Folder(fileName),")]
    [InlineData("SiloPlayer/Views/Admin/AdminBackupsPage.Restore.cs", "details.Children.Add(Text(AdminPathText.Whole(AdminBackupText.Plain(path, 400)), 12, true));")]
    [InlineData("SiloPlayer/Views/Admin/AdminBackupsPage.Restore.cs", "missingPaths.Select(path => AdminPathText.Whole(AdminBackupText.Plain(path, 400)))")]
    [InlineData("SiloPlayer/Views/Admin/AdminNodesPage.Dialogs.cs", "text.Children.Add(Mono(AdminPathText.Isolate(P(row.Path, 1024)))); ToolTipService.SetToolTip(text, row.Title); line.Children.Add(text);")]
    [InlineData("SiloPlayer/Views/Admin/AdminPlaybackSettingsPanel.Conditions.cs", "_devices.Children.Add(U.Text(AdminPathText.Whole(path), 12, true));")]
    [InlineData("SiloPlayer/Views/Admin/AdminPreparedFilesPage.Dialogs.cs", "Metric(T(LocKey + \".directory\"), AdminPathText.Whole(location.Dir ?? \"\"), mono: true)")]
    public void EachPathIsDrawnThroughTheSharedHelper(string file, string expected) =>
        Assert.Contains(expected, Source(file.Split('/')), StringComparison.Ordinal);

    [Fact]
    public void AMixedPathHoldsEachSeparatorBetweenLeftToRightMarks()
    {
        const string first = "\u0623\u0641\u0644\u0627\u0645", second = "\u0639\u0631\u0628\u064A", lrm = "\u200E", rle = "\u202B", lre = "\u202A", pdf = "\u202C";
        Assert.Equal($"{lrm}/{lrm}mnt{lrm}/{lrm}{rle}{first}{pdf}{lrm}/{lrm}{rle}{second}{pdf}", AdminPathText.Isolate("/mnt/" + first + "/" + second));
        Assert.Equal(lre + AdminPathText.Isolate("/mnt/" + first + "/" + second) + pdf, AdminPathText.Whole("/mnt/" + first + "/" + second));
        Assert.Equal(rle + "\u0631\u0648\u0627\u064A\u0629.m4b" + pdf, AdminPathText.Folder("\u0631\u0648\u0627\u064A\u0629.m4b"));
        Assert.Equal("Season 1", AdminPathText.Folder("Season 1"));
        Assert.Equal("2024", AdminPathText.Folder("2024"));
    }
}
