using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

public sealed class UpgradeAuthenticationRegressionTests
{
    [Theory]
    [InlineData("https://Example.COM:443/silo/?token=secret#fragment", "https://example.com/silo")]
    [InlineData("http://localhost:8096/", "http://localhost:8096")]
    public void ServerUrlIdentity_TryNormalizeHttpOriginAcceptsOnlyCredentialSafeOrigins(
        string input,
        string expected)
    {
        Assert.True(ServerUrlIdentity.TryNormalizeHttpOrigin(input, out var normalized));
        Assert.Equal(expected, normalized);
    }

    [Theory]
    [InlineData("file:///C:/media")]
    [InlineData("javascript:alert(1)")]
    [InlineData("https://user:password@example.com")]
    [InlineData("not a url")]
    [InlineData("")]
    public void ServerUrlIdentity_TryNormalizeHttpOriginRejectsUnsafeServerAddresses(string input)
    {
        Assert.False(ServerUrlIdentity.TryNormalizeHttpOrigin(input, out _));
    }

    [Theory]
    [InlineData(" HTTPS://Example.COM/ ", "https://example.com")]
    [InlineData("https://Example.COM:443/silo/", "https://example.com/silo")]
    [InlineData("http://Example.COM:80/", "http://example.com")]
    public void ServerUrlIdentity_NormalizesCredentialScope(string input, string expected)
    {
        Assert.Equal(expected, ServerUrlIdentity.Normalize(input));
    }

    [Fact]
    public void SavedSessionResolver_MigratesLegacyUrlScopedCredentialsWithoutLosingProfile()
    {
        var credentials = new MemoryCredentialStore();
        const string legacy = "HTTPS://Example.COM/";
        credentials.SaveCredential(legacy, "refresh_token", "refresh-value");
        credentials.SaveCredential(legacy, "profile_id", "profile-id");
        credentials.SaveCredential(legacy, "profile_token", "profile-token");
        credentials.SaveCredential(legacy, "access_token", "legacy-access");

        var resolved = new SavedSessionCredentialResolver(credentials).Resolve(legacy);

        Assert.NotNull(resolved);
        Assert.Equal("https://example.com", resolved.ServerUrl);
        Assert.Equal("refresh-value", resolved.RefreshToken);
        Assert.True(resolved.MigratedLegacyCredential);
        Assert.Equal("refresh-value", credentials.LoadCredential(resolved.ServerUrl, "refresh_token"));
        Assert.Equal("profile-id", credentials.LoadCredential(resolved.ServerUrl, "profile_id"));
        Assert.Equal("profile-token", credentials.LoadCredential(resolved.ServerUrl, "profile_token"));
        Assert.Null(credentials.LoadCredential(legacy, "refresh_token"));
        Assert.Null(credentials.LoadCredential(legacy, "access_token"));
    }

    [Fact]
    public void UnauthenticatedShellCannotRevealStaleServerNavigation()
    {
        var mainWindow = ReadRepoFile("src", "SiloPlayer", "MainWindow.xaml.cs");
        var sidebarPublication = ReadRepoFile("src", "SiloPlayer", "MainWindow.SidebarPublication.cs");
        var hideStart = mainWindow.IndexOf("public void HideMainNavigation()", StringComparison.Ordinal);
        var hideEnd = mainWindow.IndexOf("private void NavView_PaneClosing", hideStart, StringComparison.Ordinal);
        var retireStart = sidebarPublication.IndexOf("private void RetireSidebarNavigation(", StringComparison.Ordinal);
        var retireEnd = sidebarPublication.IndexOf("private void PublishSidebar()", retireStart, StringComparison.Ordinal);
        var retirement = sidebarPublication[retireStart..retireEnd];

        Assert.Contains("private bool CanExposeAuthenticatedNavigation", mainWindow);
        Assert.Contains("_authService.IsLoggedIn", mainWindow);
        Assert.Contains("!string.IsNullOrWhiteSpace(_authService.SelectedProfileId)", mainWindow);
        Assert.Contains("NavView.IsPaneOpen = false;", mainWindow);
        Assert.Contains("RetireSidebarNavigation();", mainWindow[hideStart..hideEnd]);
        Assert.Contains("RemoveDynamicLibraryNavItems();", retirement);
        Assert.Contains("NavView.IsPaneVisible = CanExposeAuthenticatedNavigation;", mainWindow);
        Assert.Contains("if (!CanExposeAuthenticatedNavigation)", mainWindow);
        // Null retires the snapshot; an empty list is a successful plugin read.
        Assert.Contains("BuildPluginApps(null);", retirement);
        Assert.Contains("if (installations == null || !CanExposeAuthenticatedNavigation)", mainWindow);
    }

    [Fact]
    public void UpgradeClosesOldProcessAndApplicationRejectsConcurrentSessionOwner()
    {
        var installer = ReadRepoFile("installer", "SiloInstaller.iss");
        var installerBuild = ReadRepoFile("installer", "build.ps1");
        var app = ReadRepoFile("src", "SiloPlayer", "App.xaml.cs");
        var instanceNames = ReadRepoFile("src", "SiloPlayer.Core", "Services", "AppInstanceNames.cs");

        Assert.Contains("CloseApplications=force", installer);
        Assert.Contains("RestartApplications=no", installer);
        Assert.Contains("SiloInstaller-Windows-x64.exe", installerBuild);
        Assert.Contains("Stable installer alias does not match", installerBuild);
        Assert.Contains("AppInstanceNames.Create(Environment.GetEnvironmentVariable(\"SILO_QA_INSTANCE_ID\"))", app);
        Assert.Contains("SiloDesktopPlayer-6F4EE0EA-4DA3-49D0-940D-461F977BA343", instanceNames);
        Assert.Contains("secondary_instance_blocked", app);
    }

    [Fact]
    public void QaBuildDoesNotApplySelfSignedSignaturesUnlessExplicitlyOverridden()
    {
        var installerBuild = ReadRepoFile("installer", "build.ps1");

        Assert.Contains("[switch]$AllowSelfSignedSignatures", installerBuild);
        Assert.Contains("$isSelfSigned = $SigningCertificate.Subject -eq $SigningCertificate.Issuer", installerBuild);
        Assert.Contains("$isSelfSigned -and -not $AllowSelfSignedSignatures", installerBuild);
        Assert.Contains("$SigningCertificate = $null", installerBuild);
    }

    [Fact]
    public void StartupRestoreSearchesSavedServersAndRetriesTransientFailures()
    {
        var mainWindow = ReadRepoFile("src", "SiloPlayer", "MainWindow.xaml.cs");
        var hardenedStart = mainWindow.IndexOf("private async Task TryAutoLoginAsync()", StringComparison.Ordinal);
        var hardenedEnd = mainWindow.IndexOf("private bool _navInitialized", StringComparison.Ordinal);
        var hardened = mainWindow[hardenedStart..hardenedEnd];

        Assert.Contains("settings.Servers.OrderByDescending(entry => entry.LastUsed)", hardened);
        Assert.Contains("new SavedSessionCredentialResolver(_credentialStore)", hardened);
        Assert.Contains("attempt <= 2", hardened);
        Assert.Contains("refresh_terminal", hardened);
        Assert.Contains("CompleteAutoLoginAsync", hardened);
    }

    [Fact]
    public void ProfileTransitionCannotBeBlockedBySupplementalShellInitialization()
    {
        var mainWindow = ReadRepoFile("src", "SiloPlayer", "MainWindow.xaml.cs");
        var profilePage = ReadRepoFile("src", "SiloPlayer", "Views", "ProfileSelectPage.xaml.cs");
        var showStart = mainWindow.IndexOf("public void ShowMainNavigation()", StringComparison.Ordinal);
        var showEnd = mainWindow.IndexOf("private void AudiobookAccelerator_Invoked", StringComparison.Ordinal);
        var showNavigation = mainWindow[showStart..showEnd];

        Assert.Contains("TryEnterAuthenticatedPage", mainWindow);
        Assert.Contains("RunShellWorkAsync", showNavigation);
        Assert.Contains("TryShellAction", showNavigation);
        Assert.Contains("LoadShellNavigationAsync", showNavigation);
        Assert.DoesNotContain("_ = Task.Run", showNavigation);
        Assert.Contains("navigation_errors.txt", mainWindow);
        Assert.Contains("TryShellAction(\"shared_appearance_reset\", _themeService.ResetSharedAppearance)", showNavigation);
        Assert.Contains("TryEnterAuthenticatedPage(typeof(HomePage)", profilePage);
        // Official #6219: entering a profile never redirects from Home to the favorites picker.
        Assert.DoesNotContain("TasteSeed", profilePage);
        Assert.Contains("navigation_errors.txt", profilePage);
        Assert.DoesNotContain("ex.StackTrace", profilePage);
    }

    [Fact]
    public void SuccessfulProfileTransitionRestoresTheUserControlledNavigationPane()
    {
        var mainWindow = ReadRepoFile("src", "SiloPlayer", "MainWindow.xaml.cs");
        var showStart = mainWindow.IndexOf("public void ShowMainNavigation()", StringComparison.Ordinal);
        var showEnd = mainWindow.IndexOf("private async Task LoadShellNavigationAsync", StringComparison.Ordinal);
        var showNavigation = mainWindow[showStart..showEnd];
        var restoreStart = mainWindow.IndexOf("public void RestoreMainPane()", StringComparison.Ordinal);
        var restoreEnd = mainWindow.IndexOf("private void OnPlayerStateChanged", StringComparison.Ordinal);
        var restoreNavigation = mainWindow[restoreStart..restoreEnd];

        Assert.Contains("NavView.IsPaneVisible = true;", showNavigation);
        Assert.Contains("var desiredPaneOpen = !_isNarrowShell && DesktopSidebarIsOpen;", showNavigation);
        Assert.Contains("if (NavView.IsPaneOpen != desiredPaneOpen)", showNavigation);
        Assert.Contains("NavView.IsPaneOpen = desiredPaneOpen;", showNavigation);
        Assert.True(
            showNavigation.IndexOf("NavView.IsPaneOpen = desiredPaneOpen;", StringComparison.Ordinal) <
            showNavigation.IndexOf("NavView.IsPaneVisible = true;", StringComparison.Ordinal),
            "The persisted open state must be applied before the pane becomes visible.");
        Assert.DoesNotContain("NavView.IsPaneOpen = true;", restoreNavigation);
        Assert.Contains("ApplyResponsiveShellLayout();", restoreNavigation);
        Assert.DoesNotContain("!IsDetailPage(pageType)", showNavigation);
        Assert.Contains("UpdateSidebarPanePresentation(NavView.IsPaneOpen)", showNavigation);
    }

    [Fact]
    public void ThemeSynchronizationCannotBlockSessionRestoreOrProfileSelection()
    {
        var mainWindow = ReadRepoFile("src", "SiloPlayer", "MainWindow.xaml.cs");
        var profileViewModel = ReadRepoFile("src", "SiloPlayer", "ViewModels", "ProfileSelectViewModel.cs");
        var restoreStart = mainWindow.IndexOf("private async Task<bool> CompleteAutoLoginAsync", StringComparison.Ordinal);
        var restoreEnd = mainWindow.IndexOf("private bool _navInitialized", StringComparison.Ordinal);
        var restore = mainWindow[restoreStart..restoreEnd];
        var activateStart = profileViewModel.IndexOf("private async Task ActivateProfileAsync", StringComparison.Ordinal);
        var activate = profileViewModel[activateStart..];

        Assert.DoesNotContain("SyncFromServerAsync", restore);
        Assert.DoesNotContain("SyncFromServerAsync", activate);
        Assert.Contains("TryEnterAuthenticatedPage", restore);
        Assert.Contains("home_navigation_failed", restore);
        Assert.DoesNotContain("The authenticated home page could not be opened", restore);
        Assert.Contains("SyncThemeAfterNavigationAsync", mainWindow);
        Assert.Contains("RunShellWorkAsync(\"theme_sync\"", mainWindow);
    }

    [Fact]
    public void AuthenticatedRouteChangesDoNotRehydrateTheEntireShell()
    {
        var mainWindow = ReadRepoFile("src", "SiloPlayer", "MainWindow.xaml.cs");
        var routeStart = mainWindow.IndexOf("public bool TryEnterAuthenticatedPage", StringComparison.Ordinal);
        var routeEnd = mainWindow.IndexOf("private async Task SyncThemeAfterNavigationAsync", routeStart, StringComparison.Ordinal);
        var routeTransition = mainWindow[routeStart..routeEnd];
        var showStart = mainWindow.IndexOf("public void ShowMainNavigation()", StringComparison.Ordinal);
        var showEnd = mainWindow.IndexOf("private async Task LoadShellNavigationAsync", showStart, StringComparison.Ordinal);
        var showNavigation = mainWindow[showStart..showEnd];

        Assert.Contains("ShowMainNavigation();", routeTransition);
        Assert.DoesNotContain("LoadShellNavigationAsync", routeTransition);
        Assert.DoesNotContain("RefreshPluginAppsAsync", routeTransition);
        Assert.DoesNotContain("RefreshUserNavigationCapabilitiesAsync", routeTransition);
        Assert.DoesNotContain("RunShellWorkAsync(\"theme_sync\"", routeTransition);
        Assert.Contains("shouldHydrateShell", showNavigation);
        Assert.Contains("if (shouldHydrateShell)", showNavigation);
        Assert.Contains("_hydratedShellKey = null;", mainWindow);
    }

    private static string ReadRepoFile(params string[] parts)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null &&
               (!Directory.Exists(Path.Combine(root.FullName, "src")) ||
                !Directory.Exists(Path.Combine(root.FullName, "installer"))))
        {
            root = root.Parent;
        }

        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine([root.FullName, .. parts]));
    }

    private sealed class MemoryCredentialStore : ICredentialStore
    {
        private readonly Dictionary<(string Server, string Key), string> _values = [];

        public void SaveCredential(string serverUrl, string key, string value) =>
            _values[(serverUrl, key)] = value;

        public string? LoadCredential(string serverUrl, string key) =>
            _values.TryGetValue((serverUrl, key), out var value) ? value : null;

        public void DeleteCredential(string serverUrl, string key) =>
            _values.Remove((serverUrl, key));

        public void DeleteAllForServer(string serverUrl)
        {
            foreach (var key in _values.Keys.Where(item => item.Server == serverUrl).ToList())
                _values.Remove(key);
        }
    }
}
