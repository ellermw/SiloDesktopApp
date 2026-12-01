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
    [InlineData("SiloPlayer/Views/ItemDetailPage.xaml.cs", "Text = SiloPlayer.Core.Services.Admin.AdminPathText.Name(folderName),")]
    [InlineData("SiloPlayer/Views/ItemDetailPage.xaml.cs", "Text = \"/\", CharacterSpacing = 333,")]
    [InlineData("SiloPlayer/Views/ItemDetailPage.xaml.cs", "Text = SiloPlayer.Core.Services.Admin.AdminPathText.Name(fileName),")]
    [InlineData("SiloPlayer/Views/Admin/AdminBackupsPage.Restore.cs", "details.Children.Add(Text(AdminPathText.Whole(AdminBackupText.Plain(path, 400)), 12, true));")]
    [InlineData("SiloPlayer/Views/Admin/AdminBackupsPage.Restore.cs", "missingPaths.Select(path => AdminPathText.Whole(AdminBackupText.Plain(path, 400)))")]
    [InlineData("SiloPlayer/Views/Admin/AdminNodesPage.Dialogs.cs", "text.Children.Add(Mono(AdminPathText.Isolate(P(row.Path, 1024))));")]
    [InlineData("SiloPlayer/Views/Admin/AdminPlaybackSettingsPanel.Conditions.cs", "_devices.Children.Add(U.Text(AdminPathText.Whole(path), 12, true));")]
    [InlineData("SiloPlayer/Views/Admin/AdminPreparedFilesPage.Dialogs.cs", "Metric(T(LocKey + \".directory\"), AdminPathText.Whole(location.Dir ?? \"\"), mono: true)")]
    public void EachPathIsDrawnThroughTheSharedHelper(string file, string expected) =>
        Assert.Contains(expected, Source(file.Split('/')), StringComparison.Ordinal);

    [Fact]
    public void AMixedPathIsolatesEachFolderNameInsideOneLeftToRightUnit()
    {
        const string first = "أفلام", second = "عربي";
        Assert.Equal("/⁨mnt⁩/⁨" + first + "⁩/⁨" + second + "⁩", AdminPathText.Isolate("/mnt/" + first + "/" + second));
        Assert.Equal("⁦" + AdminPathText.Isolate("/mnt/" + first + "/" + second) + "⁩", AdminPathText.Whole("/mnt/" + first + "/" + second));
    }
}
