namespace SiloPlayer.Tests;

public sealed class CurrentPeopleOnboardingParitySourceTests
{

    [Fact]
    public void PersonAndTasteSeedPagingCannotApplyAfterAReplacementRequest()
    {
        var person = ReadRepoFile("src", "SiloPlayer", "ViewModels", "PersonDetailViewModel.cs");
        var taste = ReadRepoFile("src", "SiloPlayer", "ViewModels", "TasteSeedViewModel.cs");

        Assert.Contains("Interlocked.Exchange(ref _filmographyCts, cts)", person);
        Assert.Contains("ReferenceEquals(_filmographyCts, cts)", person);
        Assert.Contains("ViewModel.Cancel();", ReadRepoFile("src", "SiloPlayer", "Views", "PersonDetailPage.xaml.cs"));
        // A new load retires the old reads and draws only its own session.
        Assert.Contains("Retire(Interlocked.Exchange(ref _loadCts, owner));", taste);
        Assert.Contains("if (_session != null) _session.Changed -= Sync;", taste);
        Assert.Contains("var session = _session = new TasteSeedSession(recommendationsApi);", taste);
    }

    [Fact]
    public void PersonDetailUsesCurrentBadgeHeaderAndResponsiveFilmographyGrid()
    {
        var xaml = ReadRepoFile("src", "SiloPlayer", "Views", "PersonDetailPage.xaml");
        var page = ReadRepoFile("src", "SiloPlayer", "Views", "PersonDetailPage.xaml.cs");
        var viewModel = ReadRepoFile("src", "SiloPlayer", "ViewModels", "PersonDetailViewModel.cs");
        var customization = ReadRepoFile("src", "SiloPlayer", "Services", "UICustomizationService.cs");

        Assert.Contains("x:Name=\"PersonContentShell\"", xaml);
        Assert.Contains("MaxWidth=\"1400\"", xaml);
        Assert.Contains("x:Name=\"PersonMetadataBadges\"", xaml);
        Assert.Contains("x:Name=\"BirthDateBadge\"", xaml);
        Assert.Contains("x:Name=\"DeathDateBadge\"", xaml);
        Assert.Contains("x:Name=\"BirthplaceBadge\"", xaml);
        Assert.Contains("FontSize=\"30\"", xaml);
        Assert.Contains("x:Name=\"FilmographyGridLayout\"", xaml);
        Assert.Contains("FilmographyRepeater_ElementPrepared", page);
        Assert.Contains("_uiCustomizationService.GetPosterColumnCount(SiloPlayer.Helpers.WebUiViewport.Width(this, width))", page);
        Assert.Contains("_ => viewportWidth >= 1280 ? 8", customization);
        Assert.Contains("nav.Navigate<HomePage>();", page);
        Assert.Contains("public string BirthDateDisplay", viewModel);
        Assert.Contains("public string DeathDateDisplay", viewModel);
    }

    [Fact]
    public void InvitationAndHouseholdSetupUseCurrentNativeContract()
    {
        var authApi = ReadRepoFile("src", "SiloPlayer.Core", "Api", "AuthApi.cs");
        var deepLink = ReadRepoFile("src", "SiloPlayer", "Helpers", "InviteDeepLink.cs");
        var invite = ReadRepoFile("src", "SiloPlayer", "Views", "InviteClaimPage.xaml");
        var household = ReadRepoFile("src", "SiloPlayer", "Views", "HouseholdSetupPage.xaml");
        var householdPage = ReadRepoFile("src", "SiloPlayer", "Views", "HouseholdSetupPage.xaml.cs");
        var installer = ReadRepoFile("installer", "SiloInstaller.iss");

        // Deprecated path forms remain for servers that predate token_in_body; the body forms are the contract.
        Assert.Contains("/api/v2/invitations/{Uri.EscapeDataString(token)}", authApi);
        Assert.Contains("/accept", authApi);
        Assert.Contains("\"/api/v2/invitations/lookup\"", authApi);
        Assert.Contains("\"/api/v2/invitations/accept\"", authApi);
        Assert.Contains("\"/api/v2/invitations/capabilities\"", authApi);
        Assert.Contains("TokenInBody", authApi);
        var shell = ReadRepoFile("src", "SiloPlayer", "MainWindow.xaml.cs");
        Assert.Contains("InviteDeepLink.TryParse(argument, _apiClient.BaseUrl, out var invitation)", shell);
        Assert.Contains("InviteDeepLink.IsServerLinkRoute(argument)", shell);
        Assert.Contains("PasswordRecovery.IsResetLinkRoute(argument)", shell);
        Assert.Contains("uri.Scheme, \"silo\"", deepLink);
        Assert.Contains("uri.Host, \"invite\"", deepLink);
        Assert.Contains("x:Name=\"WelcomeTitle\"", invite);
        Assert.Contains("Invitation expired", invite);
        Assert.Contains("Who’s watching?", household);
        Assert.Contains("ProfileEditorDialog.ShowAsync", householdPage);
        Assert.Contains("Software\\Classes\\silo", installer);
    }

    [Fact]
    public void ProfileSelectionEntersHomeWithoutAFavoritesLookup()
    {
        var viewModel = ReadRepoFile("src", "SiloPlayer", "ViewModels", "ProfileSelectViewModel.cs");
        var page = ReadRepoFile("src", "SiloPlayer", "Views", "ProfileSelectPage.xaml.cs");

        // Official #6219: choosing a profile with no favorites no longer opens the picker.
        Assert.Contains("ProfileSelected?.Invoke();", viewModel);
        Assert.DoesNotContain("GetFavoritesAsync", viewModel);
        Assert.DoesNotContain("TasteSeed", viewModel);
        Assert.DoesNotContain("TasteSeed", page);
        Assert.Contains("ViewModel.CancelProfileLoad();", page);
    }

    [Fact]
    public void TheFavoritesPickerIsOfferedByTheTourAndSettings()
    {
        var tour = ReadRepoFile("src", "SiloPlayer", "Views", "Dialogs", "FeatureTourDialog.cs");
        var settings = ReadRepoFile("src", "SiloPlayer", "Views", "SettingsPage.xaml.cs");
        var picker = ReadRepoFile("src", "SiloPlayer", "Views", "TasteSeedPage.xaml.cs").Replace("\r\n", "\n");

        Assert.Contains("case \"/taste-seed\": nav.Navigate<TasteSeedPage>(); break;", tour);
        Assert.Contains("typeof(TasteSeedPage), true, PageTransitionHelper.ForPageChange()", settings);
        Assert.DoesNotContain("TasteSeedDismissedProfileIds", picker);
        Assert.Contains("_returningFromSettings = e.Parameter is true;", picker);
        Assert.Contains("Cancel_Click(object sender, RoutedEventArgs e)\n        => ReturnFromPicker(completed: false);", picker);
        Assert.Contains("ReturnFromPicker(completed: true);", picker);
        Assert.Contains("if (_returningFromSettings)\n        {\n            App.Services.GetRequiredService<NavigationService>().NavigateImmediately(typeof(SettingsPage), \"Personalize\");", picker);
        Assert.Contains("else if (completed)\n        {\n            App.Services.GetRequiredService<NavigationService>().NavigateReplacingCurrentEntry<RecommendationsPage>();", picker);
        Assert.Contains("else\n        {\n            App.Services.GetRequiredService<NavigationService>().NavigateReplacingCurrentEntry<HomePage>();", picker);
    }

    [Fact]
    public void TasteSeedUsesCurrentWidthAndReturnsToPersonalizeSettings()
    {
        var markup = ReadRepoFile("src", "SiloPlayer", "Views", "TasteSeedPage.xaml");
        var page = ReadRepoFile("src", "SiloPlayer", "Views", "TasteSeedPage.xaml.cs");
        var viewModel = ReadRepoFile("src", "SiloPlayer", "ViewModels", "TasteSeedViewModel.cs");

        Assert.Contains("MaxWidth=\"1152\"", markup);
        Assert.Contains("MaximumRowsOrColumns=\"7\"", markup);
        Assert.Contains("That's everything popular on this server.", markup);
        Assert.Contains("ItemsSource=\"{x:Bind SkeletonItems}\"", markup);
        Assert.Contains("Enumerable.Range(0, 24)", page);
        var card = ReadRepoFile("src", "SiloPlayer", "Controls", "TasteSeedCard.cs");
        Assert.Contains("AutomationProperties.SetName(this, _card.AccessibleName);", card);
        Assert.Contains("web.home.tasteSeed.deselectTitle", viewModel);
        Assert.Contains("typeof(SettingsPage), \"Personalize\"", page);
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
