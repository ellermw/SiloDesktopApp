namespace SiloPlayer.Tests;

public sealed class UserDialogParitySourceTests
{
    [Fact]
    public void DownloadPickerKeepsTheDialogOpenUntilAFileIsActuallySaved()
    {
        var source = ReadRepoFile("src", "SiloPlayer", "Views", "ItemDetailPage.xaml.cs");
        var dialog = Slice(source, "private async Task ShowDirectDownloadPickerAsync", "private static Windows.Storage.Pickers.FileSavePicker CreateDirectDownloadPicker");
        var save = Slice(dialog, "async Task<bool> SaveDirectDownloadAsync", "var dialog =");
        var click = Slice(dialog, "versionButton.Click +=", "content.Children.Add(versionButton)");
        Assert.Contains("if (!Current()) { dialog.Hide(); return; }", click);
        var picker = Slice(click, "downloadInProgress = true;", "downloadInProgress = false;");

        Assert.Contains("foreach (var button in versionButtons) button.IsEnabled = false", picker);
        Assert.Contains("IsActive = true", picker);
        Assert.Contains("var saved = await SaveDirectDownloadAsync", picker);
        var savedCheck = picker.IndexOf("if (saved || !Current())", StringComparison.Ordinal);
        var hideDialog = picker.IndexOf("dialog.Hide();", StringComparison.Ordinal);
        Assert.True(savedCheck > picker.IndexOf("var saved = await SaveDirectDownloadAsync", StringComparison.Ordinal) && hideDialog > savedCheck);
        Assert.Contains("foreach (var button in versionButtons) button.IsEnabled = true", picker);
        Assert.Contains("if (destination == null || !Current()) return false", save);
        Assert.Contains("await DownloadFileTransfer.SaveAsync", save);
        Assert.Contains("toast.Success(\"Download saved\")", save);
        Assert.True(save.IndexOf("return true", StringComparison.Ordinal) > save.IndexOf("await DownloadFileTransfer.SaveAsync", StringComparison.Ordinal));
        Assert.Contains("return false", save);
    }

    [Fact]
    public void AddToCollectionUsesImmediatePersonalMembershipAndInlineCreation()
    {
        var source = ReadRepoFile("src", "SiloPlayer", "Controls", "AddToCollectionDialog.xaml.cs");
        var markup = ReadRepoFile("src", "SiloPlayer", "Controls", "AddToCollectionDialog.xaml");

        Assert.Contains("web.collections.addToCollection.loading", markup);
        Assert.Contains("web.collections.addToCollection.firstTitle", markup);
        Assert.Contains("<CheckBox", markup);
        Assert.Contains("<ItemsRepeater", markup);
        Assert.DoesNotContain("PrimaryButtonText=", markup);
        Assert.Contains("_api.GetMembershipsAsync", source);
        Assert.Contains("_api.SetMembershipAsync", source);
        Assert.Contains("_api.CreatePersonalManualAsync", source);
        Assert.Contains("MembershipChanged?.Invoke()", source);
        Assert.Contains("RetryAdd_Click", markup);
        Assert.Contains("_nameIme = ImeCompositionGuard.Attach(NewName)", source);
        var enter = Slice(source, "private void Name_KeyDown", "private async void Create_Click");
        Assert.Contains("if (_nameIme.ShouldIgnore(e) || e.Key != Windows.System.VirtualKey.Enter) return;", enter);
        Assert.True(enter.IndexOf("Create_Click(sender, e)", StringComparison.Ordinal) > enter.IndexOf("ShouldIgnore(e)", StringComparison.Ordinal));
        Assert.Contains("item.Contains = before", source);
        Assert.Contains("_client.IsCurrentIdentityContext(_owner)", source);
        Assert.DoesNotContain("AdminApi", source);
    }

    [Fact]
    public void MangaFileInspectorIncludesTheWebUiLoadingFailureAndEmptyStates()
    {
        var source = ReadRepoFile("src", "SiloPlayer", "Controls", "MangaFilesDialog.cs");

        Assert.Contains("Local files backing this series.", source);
        Assert.Contains("Couldn't load file details. Try again later.", source);
        Assert.Contains("No files found.", source);
        Assert.Contains("GetMangaSeriesFilesAsync", source);
        Assert.Contains("FolderPaths", source);
        Assert.Contains("FileRowLabel", source);
        Assert.Contains("FormatFileSize", source);
    }

    [Fact]
    public void ProfileEditorUsesTheCurrentWebUiSelectionAndPendingPatterns()
    {
        // PIN/save text moved behind explicit catalog keys (Task5); the keyed partial holds the state-dependent text.
        var source = ReadRepoFile("src", "SiloPlayer", "Views", "Dialogs", "ProfileEditorDialog.cs")
            + ReadRepoFile("src", "SiloPlayer", "Views", "Dialogs", "ProfileEditorDialog.Localization.cs");

        Assert.Contains("private FarmAvatarPicker? _avatarPicker", source);
        Assert.Contains("_avatarPicker?.Refresh()", source);
        Assert.Contains("private readonly Dictionary<int, ToggleSwitch> _libraryChecks", source);
        Assert.DoesNotContain("private readonly Dictionary<int, CheckBox> _libraryChecks", source);
        Assert.Contains("\"web.profiles.editor.pinRemoved\"", source);
        Assert.Contains("\"web.profiles.editor.keepPin\"", source);
        Assert.Contains("args.Cancel = _saving", source);
        Assert.Contains("sender.PrimaryButtonText = AppStrings.Get(\"web.profiles.editor.saving\")", source);
        Assert.Contains("\"web.profiles.editor.librariesRequired\"", source);
    }

    [Fact]
    public void ProfilePinPromptsAutoFocus()
    {
        var page = ReadRepoFile("src", "SiloPlayer", "Views", "ProfileSelectPage.xaml.cs");

        Assert.Contains("dialog.Opened += (_, _) => pinBox.Focus(FocusState.Programmatic)", page);
    }

    [Fact]
    public void ManualMatchKeepsResultsScrollableAndTheApplyActionPinned()
    {
        var markup = ReadRepoFile("src", "SiloPlayer", "Controls", "MatchItemDialog.xaml");
        var source = ReadRepoFile("src", "SiloPlayer", "Controls", "MatchItemDialog.xaml.cs");

        Assert.Contains("<ScrollViewer x:Name=\"MatchScroller\" Grid.Row=\"0\"", markup);
        Assert.Contains("x:Name=\"MatchBody\" MaxWidth=\"462\"", markup);
        Assert.DoesNotContain("MaxHeight=\"360\"", markup);
        Assert.Contains("MatchBody.MaxHeight", source);
        Assert.Contains("_selectedCandidate == null || _applying", source);
        Assert.Contains("x:Name=\"ApplyMatchButton\"", markup);
        Assert.Contains("Grid.Row=\"1\"", markup);
        Assert.Contains("No folder paths are available for this item.", source);
        Assert.Contains("Copied root path", source);
        Assert.Contains("Failed to copy path", source);
        Assert.Contains("if (_searching || _applying || !CanAct) return", source);
    }

    [Fact]
    public void PlayerSubtitleAiActionIsOnlyShownWhenTheCurrentWebUiWouldShowIt()
    {
        var service = ReadRepoFile("src", "SiloPlayer", "Services", "PlayerService.cs");
        var menu = ReadRepoFile("src", "SiloPlayer", "Services", "PlayerService.NativeSubtitles.cs");

        Assert.Contains("GetSubtitleAiStatusAsync(ct)", service);
        Assert.Contains("canTranslateTrack = status.Enabled", service);
        Assert.Contains("session?.SubtitleUrls.Any(IsTranslatableSubtitleSource) == true", service);
        Assert.Contains("canTranscribeAudio = status.TranscribeEnabled", service);
        Assert.Contains("currentVersion?.AudioTracks?.Count > 0", service);
        Assert.Contains("fileGeneration, canTranslateTrack, canTranscribeAudio)", service);
        Assert.Contains("CanTranslateTrack ? \"translate\" : CanTranscribeAudio ? \"generate\"", menu);
        Assert.Contains("ai.Visibility = NativeSubtitleAiAvailable ? Visibility.Visible : Visibility.Collapsed;", menu);
        Assert.Contains("if (id == \"ai\" && !NativeSubtitleAiAvailable) return;", menu);
    }

    [Fact]
    public void PlayerUtilityMenusUseOpaqueStructuredNativeSurfaces()
    {
        var menu = ReadRepoFile("src", "SiloPlayer", "Services", "PlaybackMenus", "PlaybackChoiceMenu.cs");
        var style = ReadRepoFile("src", "SiloPlayer", "Services", "PlaybackMenus", "PlaybackMenuStyle.cs");
        var dispatch = ReadRepoFile("src", "SiloPlayer", "Services", "PlayerService.NativeMenus.cs");
        var subtitles = ReadRepoFile("src", "SiloPlayer", "Services", "PlayerService.NativeSubtitles.cs");
        var player = ReadRepoFile("src", "SiloPlayer", "Services", "PlayerService.cs");
        var audiobook = ReadRepoFile("src", "SiloPlayer", "Controls", "AudiobookNowListening.xaml.cs");

        Assert.Contains("Background = PlaybackMenuStyle.Panel", menu);
        Assert.Contains("SleepButton.Flyout = sleep;", audiobook);
        Assert.Contains("_player.SetAudiobookSleepTimer(", audiobook);
        Assert.Contains("Brush Panel => Rgb(255, 16, 16, 19)", style);
        Assert.DoesNotContain("new MenuFlyout", menu);
        Assert.Contains("new PlaybackAudioChoice(index, title, metadata, VersionRanking.AudioTrackLabel(track), channels", dispatch);
        foreach (var kind in new[] { "Audio", "Subtitle", "Quality", "Speed" })
            Assert.Contains($"CreateNative{kind}Menu(owner, request, Finish)", dispatch);
        Assert.Contains("track.Codec?.ToUpperInvariant()", subtitles);
        Assert.Contains("var delayStatus = PlaybackMenuStyle.Label", subtitles);
        Assert.Contains("Subtitle delay 100ms earlier", subtitles);
        Assert.Contains("Subtitle delay 100ms later", subtitles);
        Assert.Contains("Reset subtitle delay", subtitles);
        Assert.Contains("ExecutedSubtitleIndex >= 0 && SubtitlePreferencesLoaded", subtitles);
        Assert.Contains("menu?.Close(PlaybackMenuCloseReason.Selection);", subtitles);
        Assert.Contains("HandoffNativeSubtitleDialogAsync(id, request, dialogOwner, InventoryCurrent)", subtitles);
        Assert.Contains("NotifySubtitleDialogClosed(owner, request);", subtitles);
        Assert.Contains("RestorePlaybackUiSnapshot(snapshot, restorePlayerInput);", player);
    }

    [Fact]
    public void PrePlaySubtitlePopoverShowsTheCurrentWebUiDownloadedLoadingState()
    {
        var source = ReadRepoFile("src", "SiloPlayer", "Views", "ItemDetailPage.xaml.cs");
        var player = ReadRepoFile("src", "SiloPlayer", "Services", "PlayerService.cs");

        Assert.Contains("private bool _loadingDownloadedSubtitles", source);
        Assert.Contains("Text = \"Loading downloaded...\"", source);
        Assert.Contains("AddDownloadedSubtitlesLoadingState", source);
        Assert.Contains("_loadingDownloadedSubtitles = false", source);
        Assert.Contains("Text = \"No subtitles available.\"", source);
        Assert.Contains("SelectedProfile?.Language", source);
        var selector = ReadRepoFile("src", "SiloPlayer.Core", "Services", "SubtitleAutoSelect.cs");
        Assert.Contains("var defaults = _initialSubtitleProfile ?? _authService.SelectedProfile;", player);
        Assert.Contains("return SubtitleAutoSelect.ForPlayback(watchDetail, version, session, defaults,", player);
        Assert.Contains("preferred, audioLanguage, profile?.Language, showForced,", selector);
    }

    [Fact]
    public void MediaInfoDialogRespondsToNarrowAndSnappedWindows()
    {
        var source = ReadRepoFile("src", "SiloPlayer", "Views", "ItemDetailPage.xaml.cs");
        var mediaInfo = Slice(source, "private async Task ShowMediaInfoDialogAsync", "private StackPanel BuildMediaInfoSpecSheet");

        Assert.Contains("Math.Clamp(availableWidth, 300, 640)", mediaInfo);
        Assert.Contains("Math.Clamp(availableHeight, 280, 680)", mediaInfo);
        Assert.DoesNotContain("MinWidth = 560", mediaInfo);
    }

    [Fact]
    public void HouseholdProfileSettingsKeepTheCurrentWebUiActiveStreamsLive()
    {
        var settings = ReadRepoFile("src", "SiloPlayer", "Views", "SettingsPage.xaml.cs");
        var authApi = ReadRepoFile("src", "SiloPlayer.Core", "Api", "AuthApi.cs");

        Assert.Contains("GetHouseholdSessionsAsync", authApi);
        Assert.Contains("/api/v2/profiles/household/sessions", authApi);
        Assert.Contains("StartHouseholdSessionsPolling", settings);
        Assert.Contains("TimeSpan.FromSeconds(10)", settings);
        Assert.Contains("LoadHouseholdSessionsAsync(showLoading: false)", settings);
        Assert.Contains("No one is streaming right now.", settings);
        Assert.Contains("Active streams", settings);
        Assert.Contains("Playback happening on any profile in this account.", settings);
        Assert.Contains("session.Client", settings);
        Assert.Contains("session.ClientIp", settings);
        Assert.Contains("session.NodeDisplayName", settings);
    }

    [Fact]
    public void OnlineSubtitleSearchFollowsTheServerProviderCapability()
    {
        var api = ReadRepoFile("src", "SiloPlayer.Core", "Api", "PlaybackApi.cs");
        var models = ReadRepoFile("src", "SiloPlayer.Core", "Models", "Playback", "SubtitleAiModels.cs");
        var dialog = ReadRepoFile("src", "SiloPlayer", "Controls", "SubtitleSearchDialog.xaml.cs");

        Assert.Contains("SubtitleProviderStatus", models);
        Assert.Contains("/api/v2/subtitles/providers/status", api);
        var capability = Slice(api, "public async Task<bool> CanSearchSubtitlesAsync(", "public Task<SubtitleAiStartResponse>");
        Assert.Contains("enabled = (await GetSubtitleProviderStatusAsync(ct))?.Enabled != false;", capability);
        Assert.Matches("catch \\(Exception\\)\\s*\\{\\s*enabled = true;", capability);
        Assert.Contains("CanSearchSubtitlesAsync(", dialog);
    }

    [Fact]
    public void CollectionTemplateImportsCarryTheCurrentDefaultSortChoice()
    {
        var models = ReadRepoFile("src", "SiloPlayer.Core", "Models", "Collections", "CollectionImports.cs");
        var viewModel = ReadRepoFile("src", "SiloPlayer", "ViewModels", "CollectionsViewModel.cs");
        var page = ReadRepoFile("src", "SiloPlayer", "Views", "CollectionEditorPage.Synced.cs");
        var editor = ReadRepoFile("src", "SiloPlayer", "ViewModels", "CollectionEditorViewModel.cs");

        Assert.Contains("public Dictionary<string, object>? SortConfig", models);
        Assert.Contains("SortConfig = request.SortConfig", viewModel);
        Assert.Contains("SortConfig = draft.SortConfig", viewModel);
        Assert.Contains("Field(\"web.collections.copy.fieldOrder\", \"Order\", ImportedDefaultSortCombo)", page); // keyed label (localization Task 5)
        Assert.Contains("SortConfig = ViewModel.CaptureSortConfig()", page);
        Assert.Contains("BuildCollectionSortConfig(DefaultSortValue)", editor);
        Assert.Contains("_storedSortConfig", editor);
    }

    private static string Slice(string source, string start, string end)
    {
        var startIndex = source.IndexOf(start, StringComparison.Ordinal);
        var endIndex = source.IndexOf(end, startIndex, StringComparison.Ordinal);
        Assert.True(startIndex >= 0 && endIndex > startIndex);
        return source[startIndex..endIndex];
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
