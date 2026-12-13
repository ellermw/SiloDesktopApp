namespace SiloPlayer.Tests;

public sealed class UserVisibleStateParitySourceTests
{
    [Fact]
    public void LibraryUnavailableStateMatchesCurrentWebUiAndLinksToVisibilitySettings()
    {
        var xaml = ReadRepoFile("src", "SiloPlayer", "Views", "LibraryPage.xaml");
        var code = ReadRepoFile("src", "SiloPlayer", "Views", "LibraryPage.xaml.cs");
        var flags = ReadRepoFile("src", "SiloPlayer", "Views", "LibraryPage.LibraryFlags.cs");

        Assert.Contains("This library is hidden or unavailable for your account.", xaml);
        Assert.Contains("Manage library visibility in Settings", xaml);
        Assert.Contains("if (current == null || !_stateSettings.IsCurrentSettingsIdentityContext(identity)) { ShowLibraryUnavailable(); return; }", flags);
        Assert.Contains("ViewModel.Library = null;", flags);
        Assert.Contains("LibraryUnavailableState.Visibility = Visibility.Visible;", flags);
        Assert.Contains("LibraryUnavailableState.Visibility = Visibility.Collapsed;", code);
        Assert.Contains("Click=\"ManageLibraryVisibility_Click\"", xaml);
        Assert.Contains("Navigate<SettingsPage>(\"Libraries\")", code);
    }

    [Fact]
    public void CollectionEditorSeparatesLoadingAndMissingCollectionStates()
    {
        var xaml = ReadRepoFile("src", "SiloPlayer", "Views", "CollectionEditorPage.xaml");
        var code = ReadRepoFile("src", "SiloPlayer", "Views", "CollectionEditorPage.xaml.cs");

        Assert.Contains("Loading collection editor...", xaml);
        Assert.Contains("Collection not found", xaml);
        Assert.Contains("The selected collection could not be loaded.", xaml);
        Assert.Contains("ViewModel.IsLoading || ViewModel.IsNotFound || ViewModel.IsLoadUnavailable ? Visibility.Collapsed : Visibility.Visible", code);
        Assert.Contains("UpdateRecoveryShell", code);
        Assert.Contains("RetryCollection_Click", code);
        Assert.Contains("AllCollections_Click", code);
    }

    [Fact]
    public void SmallerUserStatesUseCurrentWebUiWordingAndHierarchy()
    {
        var requests = ReadRepoFile("src", "SiloPlayer", "Views", "RequestBrowsePage.xaml");
        var activate = ReadRepoFile("src", "SiloPlayer", "Views", "ActivateDevicePage.xaml");
        var roomMarkup = ReadRepoFile("src", "SiloPlayer", "Views", "WatchTogetherRoomPage.xaml");
        var roomCode = ReadRepoFile("src", "SiloPlayer", "Views", "WatchTogetherRoomPage.xaml.cs");
        var person = ReadRepoFile("src", "SiloPlayer", "ViewModels", "PersonDetailViewModel.cs");

        Assert.Contains("Nothing matched. Try a different sort.", requests);
        Assert.Contains("Content=\"Sign in to approve\"", activate);
        Assert.Contains("x:Name=\"DrillDownSubtitle\"", roomMarkup);
        Assert.Contains("DrillDownSubtitle.Text = \"Pick a season\"", roomCode);
        Assert.Contains("web.person.notFoundTitle", person);
    }

    private static string ReadRepoFile(params string[] parts)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null)
        {
            var path = Path.Combine([directory.FullName, .. parts]);
            if (File.Exists(path)) return File.ReadAllText(path);
            directory = directory.Parent;
        }
        throw new FileNotFoundException(Path.Combine(parts));
    }
}
