using System.Net;
using System.Reflection;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;
using SiloPlayer.Views;

internal static class Oct24TrackChoicesNativeFixture
{
    internal static async Task RunAsync(StackPanel parent)
    {
        var slot = typeof(SiloPlayer.App).GetField("_services", BindingFlags.NonPublic | BindingFlags.Static)!;
        var previous = (IServiceProvider)slot.GetValue(null)!;
        using var wire = new Wire(); using var http = new HttpClient(wire);
        var api = new SiloApiClient(http); api.SetBaseUrl("https://oct24-track-choices.invalid"); api.SetProfile("fixture");
        var playback = new PlaybackApi(api);
        slot.SetValue(null, new Services(previous, api, new CatalogApi(api), playback));
        var page = new ItemDetailPage { Width = 900, Height = 700 };
        Set(page, "_detailNetwork", (Func<(string, bool, string)>)(() => ("fixture", false, "ethernet")));
        var version = new FileVersion
        {
            FileId = 42, EffectiveAudioTrackIndex = 0,
            AudioTracks = [new() { Language = "en", Default = true }, new() { Language = "jpn", Title = "Main", EmbeddedTitle = "Original", Codec = "flac", Channels = 6, Layout = "5.1" }],
            SubtitleTracks = [new() { Index = 0, Language = "eng", Codec = "srt" }, new() { Index = 1, Language = "spa", Codec = "srt" }],
        };
        var detail = new WatchDetailResponse { ContentId = "episode", SeriesId = "series", Versions = [version], EffectiveSubtitleLanguage = "es", EffectiveSubtitleMode = "auto", EffectiveShowForcedSubtitles = true };
        Set(page, "_selectedVersion", version); Set(page, "_watchDetail", detail);
        parent.Children.Add(page);
        try
        {
            await Task.Delay(100);
            bool VersionPinned() => (bool)typeof(ItemDetailPage).GetProperty("IsSelectedVersionPinned", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page)!;
            Require(!VersionPinned(), "Detail's automatic default version was treated as a viewer pin.");
            var otherVersion = new FileVersion { FileId = 43, Resolution = "720p", AudioTracks = [new() { Language = "en", Default = true }] };
            var versions = new List<FileVersion> { otherVersion, version };
            Call(page, "BuildVersionFlyout", versions, false, null, null);
            var versionFlyout = (MenuFlyout)page.FindName("VersionFlyout"); versionFlyout.ShowAt(page); await Task.Delay(60);
            ((IInvokeProvider)new MenuFlyoutItemAutomationPeer(versionFlyout.Items.OfType<MenuFlyoutItem>().Single(item => item.Tag is int id && id == 43)).GetPattern(PatternInterface.Invoke)).Invoke();
            Require(VersionPinned() && Get<FileVersion>(page, "_selectedVersion")?.FileId == 43,
                "Actual detail version picker did not record an explicit viewer choice.");
            Require(((FileVersion)Call(page, "RetainExplicitVersion", versions, version)!).FileId == 43,
                "A later automatic watch response replaced the viewer's explicit version.");
            versionFlyout.ShowAt(page); await Task.Delay(60);
            ((IInvokeProvider)new MenuFlyoutItemAutomationPeer(versionFlyout.Items.OfType<MenuFlyoutItem>().Single(item => item.Tag is string tag && tag == "auto")).GetPattern(PatternInterface.Invoke)).Invoke();
            Require(!VersionPinned() && ((TextBlock)page.FindName("VersionSummaryText")).Text.StartsWith("Auto ·", StringComparison.Ordinal),
                "Actual Auto menu command did not clear the viewer pin and show automatic quality.");
            Call(page, "SelectExplicitVersion", otherVersion);
            api.SetProfile("replacement");
            Require(!VersionPinned(), "A previous profile's version pin leaked into a new owner.");
            api.SetProfile("fixture"); Set(page, "_selectedVersion", version);
            Call(page, "RetainExplicitVersion", new List<FileVersion> { version }, version);
            Require(!VersionPinned(), "An automatic default after owner retirement retained an old pin.");
            Program.Log("PASS: detail automatic default stays adaptable; real version picker pins; asynchronous default refresh preserves the pick; profile retirement clears its authority.");
            Call(page, "BuildAudioTracksFlyout", version);
            var flyout = (Flyout)page.FindName("AudioTracksFlyout");
            var panel = (StackPanel)page.FindName("AudioTracksFlyoutContent");
            var subtitleSummary = (TextBlock)page.FindName("SubtitlesSummary");
            detail.EffectiveSubtitleLanguage = "nl";
            detail.EffectiveSubtitleFallbackLanguage = "en";
            Call(page, "BuildSubtitlesPopoverFlyout", version, false);
            Require(subtitleSummary.Text.Contains("Off"), "English audio did not suppress the English fallback.");
            flyout.ShowAt((FrameworkElement)page.FindName("AudioTracksButton")); await Task.Delay(60);
            Invoke(panel.Children.OfType<Button>().ElementAt(2));
            await Until(() => wire.Audio.Count == 1 && Get<int?>(page, "_selectedAudioTrackIndex") == 1);
            Require(subtitleSummary.Text.Contains("English"), "Japanese audio did not reveal the English fallback.");
            Call(page, "BuildAudioTracksFlyout", version);
            Require(Get<int?>(page, "_selectedAudioTrackIndex") == 1, "Same-file repaint erased the explicit audio choice.");
            var put = wire.Audio[0]; Require(put.Method == HttpMethod.Put && put.Body!.Value.GetProperty("track_signature").GetProperty("embedded_title").GetString() == "Original", "Actual detail audio click did not save the selected signature.");
            flyout.ShowAt((FrameworkElement)page.FindName("AudioTracksButton")); await Task.Delay(60);
            Invoke(panel.Children.OfType<Button>().First());
            await Until(() => wire.Audio.Count == 2 && Get<int?>(page, "_selectedAudioTrackIndex") == null);
            Require(subtitleSummary.Text.Contains("Off"), "Returning to English audio left a stale fallback.");
            Require(wire.Audio[1].Method == HttpMethod.Delete && ((TextBlock)page.FindName("AudioTracksSummary")).Text.StartsWith("Auto:", StringComparison.Ordinal), "Actual Auto audio click did not delete the saved preference.");
            wire.FailNext = true;
            flyout.ShowAt((FrameworkElement)page.FindName("AudioTracksButton")); await Task.Delay(60);
            Invoke(panel.Children.OfType<Button>().ElementAt(2));
            await Until(() => wire.Audio.Count == 3 && Get<int?>(page, "_selectedAudioTrackIndex") == null);
            Require(((TextBlock)page.FindName("AudioTracksSummary")).Text.StartsWith("Auto:", StringComparison.Ordinal), "Failed native audio write left an unsaved selection visible.");
            Require(subtitleSummary.Text.Contains("Off"), "Failed audio write did not roll the fallback preview back.");
            flyout.ShowAt((FrameworkElement)page.FindName("AudioTracksButton")); await Task.Delay(60);
            Invoke(panel.Children.OfType<Button>().ElementAt(2));
            await Until(() => wire.Audio.Count == 4 && Get<int?>(page, "_selectedAudioTrackIndex") == 1);
            Call(page, "BuildAudioTracksFlyout", otherVersion);
            Require(Get<int?>(page, "_selectedAudioTrackIndex") == null, "Different-file repaint retained an invalid audio index.");
            Call(page, "BuildAudioTracksFlyout", version);
            detail.EffectiveSubtitleLanguage = "es";
            detail.EffectiveSubtitleFallbackLanguage = null;

            var automatic = (VersionSubtitleTrack?)Call(page, "ResolveAutoSubtitle", version.SubtitleTracks);
            Require(automatic?.Language == "spa", "Native Auto preview compared English profile/audio instead of Spanish subtitle preference.");
            detail.EffectiveSubtitleLanguage = "";
            Require(Call(page, "ResolveAutoSubtitle", version.SubtitleTracks) == null, "Explicit empty subtitle language was replaced by profile defaults.");
            detail.EffectiveSubtitleLanguage = "es";
            await CaptureSubtitleAutoAsync(parent, page, version, detail);
            var signature = new SubtitleTrackSignature { Source = "embedded", Language = "spa", Codec = "srt", Label = "Spanish" };
            await (Task)Call(page, "PersistPrePlaySubtitlePreferenceAsync", signature, 1, "always")!;
            Require(wire.Subtitles.Count == 1 && !wire.Subtitles[0].TryGetProperty("show_forced_subtitles", out _), "Detail subtitle pick pinned inherited forced-subtitle state.");
            wire.GlobalForced = false;
            Require(!wire.EffectiveForced, "A later global forced-subtitle change did not reach a series without an override.");
            await playback.SaveSubtitlePrefsAsync("series", new() { SubtitleMode = "always", SubtitleTrackIndex = 1, ShowForcedSubtitles = true });
            await (Task)Call(page, "PersistPrePlaySubtitlePreferenceAsync", signature, 1, "always")!;
            Require(wire.EffectiveForced, "A subtitle pick removed a deliberate forced-subtitle override.");
            await VerifyUntaggedChoiceAsync(parent, page, version, detail, playback, wire);
            Set(page, "_selectedSubtitleIndex", (int?)1);
            Set(page, "_selectedSubtitleSignature", signature);
            Call(page, "BuildSubtitlesPopoverFlyout", version, true);
            Require(Get<int?>(page, "_selectedSubtitleIndex") == 1, "Same-file repaint erased an explicit subtitle choice.");
            version.Resolution = "2160p"; version.EditionKey = "";
            otherVersion.EditionKey = "";
            var extended = new FileVersion { FileId = 44, Resolution = "1080p", EditionKey = "extended" };
            var allFiles = new List<FileVersion> { version, otherVersion, extended };
            var variants = new List<PlaybackVariant>
            {
                new() { EditionKey = "", Parts = [new() { PartIndex = 0, Versions = [version, otherVersion] }] },
                new() { EditionKey = "extended", EditionRaw = "Extended", Parts = [new() { PartIndex = 0, Versions = [extended] }] },
            };
            detail.Versions = allFiles; detail.PlaybackVariants = variants;
            Call(page, "EnsureDetailVersionOwner");
            var selection = Get<DetailVersionSelection>(page, "_detailVersions")!;
            selection.SetQuality("720p", true);
            Call(page, "ConfigureVersionSelectors", allFiles, new List<PlaybackVariant> { variants[1], variants[0] }, version, false);
            var editions = (MenuFlyout)page.FindName("EditionFlyout");
            Require(editions.Items.OfType<MenuFlyoutItem>().Select(item => item.Tag).SequenceEqual(new[] { "extended", "" }),
                "The Edition picker reordered the server's editions.");
            await CaptureVersionPickersAsync(parent, editions, versionFlyout);
            Call(page, "ConfigureVersionSelectors", allFiles, variants, version, false);
            editions.ShowAt(page); await Task.Delay(60);
            ((IInvokeProvider)new MenuFlyoutItemAutomationPeer(editions.Items.OfType<MenuFlyoutItem>().Single(item => item.Tag is string key && key == "extended")).GetPattern(PatternInterface.Invoke)).Invoke();
            Require(!VersionPinned() && Get<FileVersion>(page, "_selectedVersion")?.FileId == 44 && selection.EditionKey == "extended",
                $"Choosing an edition failed: pinned={VersionPinned()}, file={Get<FileVersion>(page, "_selectedVersion")?.FileId}, edition={selection.EditionKey}, current={ReferenceEquals(selection, Get<DetailVersionSelection>(page, "_detailVersions"))}.");
            Require(Get<int?>(page, "_selectedSubtitleIndex") == null, "Edition change retained the previous file's subtitle index.");
            editions.ShowAt(page); await Task.Delay(60);
            ((IInvokeProvider)new MenuFlyoutItemAutomationPeer(editions.Items.OfType<MenuFlyoutItem>().Single(item => item.Tag is string key && key == "")).GetPattern(PatternInterface.Invoke)).Invoke();
            Require(!VersionPinned() && Get<FileVersion>(page, "_selectedVersion")?.FileId == 43,
                "Standard-edition Auto ignored the resolution cap.");
            selection.SetQuality("auto", true);
            Call(page, "UpdatePlayButton");
            Require(Get<FileVersion>(page, "_selectedVersion")?.FileId == 42 && selection.EditionKey == "",
                "A quality refresh changed the selected edition instead of its Auto file.");
            Program.Log("PASS: real Auto and edition menu commands preserve edition without pinning; capped Auto refreshes its file; same-file track choices survive and changed-file choices reset.");
            Set(page, "_playableContentId", "episode");
            await (Task)Call(page, "RefreshWatchDetailPresentationAsync", detail)!;
            var inventoryBefore = wire.InventoryReads;
            wire.HasDownloadedSubtitle = true;
            Set(page, "_selectedSubtitleIndex", (int?)1);
            Set(page, "_selectedSubtitleSignature", signature);
            await (Task)Call(page, "RefreshWatchDetailPresentationAsync", detail)!;
            Require(wire.InventoryReads == inventoryBefore + 1 && Get<List<SubtitleEntry>>(page, "_downloadedSubtitles")?.Single().Id == 901,
                "Same-file watch refresh did not fetch the newly downloaded subtitle.");
            Require(Get<int?>(page, "_selectedSubtitleIndex") == 1, "Inventory refresh erased the current pre-play subtitle choice.");
            Set(page, "_selectedAudioTrackIndex", (int?)1);
            Call(page, "RetirePrePlayTrackChoices");
            await (Task)Call(page, "RefreshWatchDetailPresentationAsync", detail)!;
            Require(Get<int?>(page, "_selectedAudioTrackIndex") == null && Get<int?>(page, "_selectedSubtitleIndex") == null,
                "Playback return retained stale pre-play track overrides.");
            Require(((string)Call(page, "DetailVersionSummary", new FileVersion { FileId = 99 })!).EndsWith("99", StringComparison.Ordinal),
                "Metadata-free Auto summary ended in an empty separator.");
            var originalItem = page.ViewModel.Item;
            page.ViewModel.Item = new SiloPlayer.Core.Models.Catalog.MediaItemDetail
            {
                ContentId = "episode", Type = "movie", Versions = allFiles,
                EffectiveSubtitleMode = "auto", EffectiveSubtitleLanguage = "nl", EffectiveSubtitleFallbackLanguage = "es",
                UserData = new() { PositionSeconds = 42, DurationSeconds = 200 },
            };
            Set(page, "_watchDetail", null);
            Call(page, "ChooseDetailAuto", allFiles, variants, "");
            Require(subtitleSummary.Text.Contains("Spanish"), "Pre-watch version choice ignored the catalog fallback.");
            Require(((MenuFlyout)page.FindName("VersionFlyout")).Items.OfType<MenuFlyoutItem>().Any(item => item.Text == "Play from Start"),
                "Pre-watch Auto selection dropped the catalog resume action.");
            page.ViewModel.Item = new SiloPlayer.Core.Models.Catalog.MediaItemDetail { ContentId = "book", Type = "audiobook" };
            ((FrameworkElement)page.FindName("QualityBadgesPanel")).Visibility = Visibility.Collapsed;
            Call(page, "RepaintDetailVersions");
            Require(((FrameworkElement)page.FindName("QualityBadgesPanel")).Visibility == Visibility.Collapsed,
                "Quality refresh exposed movie badges on the audiobook surface.");
            page.ViewModel.Item = originalItem;
            Set(page, "_watchDetail", detail);
            var laterPart = new FileVersion { FileId = 45, Resolution = "1080p", EditionKey = "" };
            variants[0].Parts.Add(new() { PartIndex = 1, Versions = [laterPart] });
            detail.Versions.Add(laterPart);
            detail.UserData = new() { LastFileId = 45, LastEditionKey = "", PositionSeconds = 42, Played = true };
            Call(page, "UpdatePlayButton");
            Require(Get<FileVersion>(page, "_selectedVersion")?.FileId == 45,
                "Actual Resume detail lost the saved later multipart file during a rewatch.");
            Require(DetailVersionRanking.StartVersion(laterPart, variants, "auto")?.FileId == 42
                && DetailVersionRanking.DownloadFiles(laterPart, variants, "auto").Select(file => file.FileId).SequenceEqual(new[] { 42, 45 }),
                "Multipart Start Over or download ordering did not begin with the first part.");
            Program.Log("PASS: saved later-part Resume stays on its part; Start Over and downloads resolve the presentation in play order.");
            await VerifyQualityReadsAsync(page, api, wire);
            Program.Log("PASS: same-file download inventory refreshes without losing choices; playback return retires them; catalog resume and metadata-free Auto labels remain usable; audiobook badges stay hidden; real settings reads reject stale revisions, content and owners and recover after failure.");
            var range = typeof(ItemDetailPage).GetMethod("FormatTrackDynamicRange", BindingFlags.NonPublic | BindingFlags.Static)!
                .Invoke(null, [new VersionVideoTrack { DolbyVision = "Profile 8", VideoRangeType = "DOVIWithHDR10Plus", Hdr10Plus = true }]) as string;
            Require(range?.Contains("HDR10 compatible", StringComparison.Ordinal) == true && range.Contains("HDR10+", StringComparison.Ordinal), "Dolby Vision/HDR10+ detail omits HDR10 compatibility.");
            Program.Log("PASS: actual native audio click saves signature, Auto deletes, failed save rolls back; subtitle preview respects Spanish/empty preferences; detail save omits inherited forced state and preserves intentional override; DV/HDR10+ detail includes HDR10 compatibility.");

            // Scrollbar gutter: the audio popover fits two tracks at its full 320px width and scrolls sixteen clear of its bar,
            // at default and Extra Large text.
            var audioButton = (FrameworkElement)page.FindName("AudioTracksButton");
            ScrollViewer audioScroller = null!;
            ScrollViewer FindAudioScroller() { DependencyObject node = panel; while (node is not null and not ScrollViewer) node = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(node); return (ScrollViewer?)node ?? throw new InvalidOperationException("the audio popover's scroller is not in the open flyout"); }
            // A flyout opens in its own popup window, which cannot be captured: after the checks in the open popover, the same scroller
            // (its rows, text size and gutter unchanged) is checked again and captured in the app window, on the popover's surface.
            async Task CaptureInWindowAsync(string name, string label, bool overflowing)
            {
                flyout.Hide(); await Task.Delay(150);
                var content = (UIElement)flyout.Content; flyout.Content = null;
                var surface = new Border { Background = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["PopoverBrush"], BorderBrush = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["BorderBrush"], BorderThickness = new(1), CornerRadius = new(12), Padding = new(8), HorizontalAlignment = HorizontalAlignment.Left, Child = content };
                parent.Children.Add(surface);
                try
                {
                    surface.UpdateLayout(); await Task.Delay(250); surface.UpdateLayout();
                    if (overflowing)
                    {
                        audioScroller.ChangeView(null, 0, null, true); await Task.Delay(150);
                        await ScrollbarGutterProbe.OverflowAsync(audioScroller, true, label + " (in window)");
                        audioScroller.ChangeView(null, audioScroller.ScrollableHeight / 2, null, true); await Task.Delay(200);
                        ScrollbarGutterProbe.ShowBars(audioScroller);
                    }
                    else ScrollbarGutterProbe.Fits(audioScroller, true, 0, label + " (in window)");
                    await MediaParityNativeFixture.CaptureAsync(surface, name);
                }
                finally { surface.Child = null; parent.Children.Remove(surface); flyout.Content = content; }
            }
            var few = new FileVersion { FileId = 50, EffectiveAudioTrackIndex = 0, AudioTracks = [new() { Language = "en", Default = true }, new() { Language = "fr", Codec = "ac3", Channels = 6, Layout = "5.1" }] };
            Call(page, "BuildAudioTracksFlyout", few); flyout.ShowAt(audioButton); await Task.Delay(300);
            audioScroller = FindAudioScroller();
            ScrollbarGutterProbe.Fits(audioScroller, true, 0, "Item Detail audio popover, two tracks");
            await CaptureInWindowAsync("gutter-detail-audio-fits.png", "Item Detail audio popover, two tracks", overflowing: false);
            var languages = new[] { "en", "fr", "de", "es", "it", "ja", "ko", "pt", "ru", "zh", "nl", "sv", "pl", "tr", "hi", "ar" };
            var many = new FileVersion
            {
                FileId = 51, EffectiveAudioTrackIndex = 0,
                AudioTracks = languages.Select((language, i) => new AudioTrackInfo { Language = language, Title = i % 2 == 0 ? "Commentary with the director and cast" : null, Codec = i % 3 == 0 ? "truehd" : "eac3", Channels = 8, Layout = "7.1", Default = i == 0 }).ToList(),
            };
            foreach (var size in new[] { "default", "x-large" })
            {
                Call(page, "BuildAudioTracksFlyout", many); flyout.ShowAt(audioButton); await Task.Delay(300);
                audioScroller = FindAudioScroller();
                ScrollbarGutterProbe.TextSize(audioScroller, size); audioScroller.ChangeView(null, 0, null, true); await Task.Delay(150);
                await ScrollbarGutterProbe.OverflowAsync(audioScroller, true, $"Item Detail audio popover, sixteen tracks, {size}");
                await CaptureInWindowAsync($"gutter-detail-audio-{size}.png", $"Item Detail audio popover, sixteen tracks, {size}", overflowing: true);
                ScrollbarGutterProbe.TextSize(audioScroller, "default");
            }

            // Text size: the version menu (Auto and four files) at Large and Extra Large text: no item cuts its label.
            var menuVersions = new List<FileVersion>
            {
                version, otherVersion,
                new() { FileId = 61, Resolution = "1080p", EditionKey = "", AudioTracks = [new() { Language = "en", Default = true }] },
                new() { FileId = 62, Resolution = "480p", EditionKey = "", AudioTracks = [new() { Language = "en", Default = true }] },
            };
            Call(page, "BuildVersionFlyout", menuVersions, false, null, null);
            var menu = (MenuFlyout)page.FindName("VersionFlyout");
            Require(menu.Items.OfType<MenuFlyoutItem>().Count() >= 4, "the version menu lists Auto and the files: " + menu.Items.Count);
            foreach (var size in new[] { "large", "x-large" })
            {
                menu.ShowAt(page); await Task.Delay(300);
                var presenter = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(page.XamlRoot).Select(popup => popup.Child).Where(child => child != null)
                    .SelectMany(child => TextClipProbe.Descendants(child!).Prepend(child!)).OfType<MenuFlyoutPresenter>().First();
                TextClipProbe.TextSize(presenter, size); await Task.Delay(150); presenter.UpdateLayout();
                TextClipProbe.NotCut(presenter, $"Version menu, {size}");
                foreach (var menuItem in TextClipProbe.Descendants(presenter).OfType<MenuFlyoutItem>())
                    Require(menuItem.ActualHeight + .5 >= menuItem.DesiredSize.Height, $"menu item '{menuItem.Text}' is shorter than its content at {size}");
                TextClipProbe.TextSize(presenter, "default"); menu.Hide(); await Task.Delay(200);
                // A menu opens in a popup window a capture cannot render: the same labels in the app's menu-item style are checked again
                // and captured on a menu presenter in the app window.
                var copy = new MenuFlyoutPresenter { HorizontalAlignment = HorizontalAlignment.Left };
                foreach (var source in menu.Items)
                    copy.Items.Add(source switch
                    {
                        ToggleMenuFlyoutItem toggle => new ToggleMenuFlyoutItem { Text = toggle.Text, IsChecked = toggle.IsChecked },
                        MenuFlyoutItem item => new MenuFlyoutItem { Text = item.Text },
                        _ => new MenuFlyoutSeparator(),
                    });
                parent.Children.Add(copy);
                try
                {
                    copy.UpdateLayout(); await Task.Delay(200);
                    TextClipProbe.TextSize(copy, size); await Task.Delay(150); copy.UpdateLayout();
                    TextClipProbe.NotCut(copy, $"Version menu in the window, {size}");
                    await MediaParityNativeFixture.CaptureAsync(copy, $"clip-version-menu-{size}.png");
                }
                finally { parent.Children.Remove(copy); }
            }

            // Text size: Item Detail season and episode headings at 460px with their counts, Large and Extra Large: neither is cut and
            // the heading never runs under its count.
            var seasonsCount = (TextBlock)page.FindName("SeasonsTotalText"); var episodesCount = (TextBlock)page.FindName("EpisodesTotalText");
            var episodesHeading = (TextBlock)page.FindName("EpisodesHeader");
            var seasonsHeading = ((Grid)seasonsCount.Parent).Children.OfType<TextBlock>().First(text => !ReferenceEquals(text, seasonsCount));
            var shownSections = new List<UIElement>();
            foreach (var section in new[] { (UIElement)page.FindName("SeasonsSection"), (UIElement)page.FindName("EpisodesSection") })
                for (DependencyObject? node = section; node != null && !ReferenceEquals(node, page); node = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(node))
                    if (node is UIElement hidden && hidden.Visibility == Visibility.Collapsed) { hidden.Visibility = Visibility.Visible; shownSections.Add(hidden); }
            seasonsCount.Text = "12 seasons"; episodesCount.Text = "24 episodes";
            episodesHeading.Text = "Season 4: The Long Way Home Through the Northern Mountains";
            var detailWidth = page.Width; page.Width = 460; page.UpdateLayout(); await Task.Delay(200);
            foreach (var size in new[] { "large", "x-large" })
            {
                TextClipProbe.TextSize((DependencyObject)seasonsCount.Parent, size); TextClipProbe.TextSize((DependencyObject)episodesCount.Parent, size);
                page.UpdateLayout(); await Task.Delay(150);
                TextClipProbe.NotCut((DependencyObject)seasonsCount.Parent, $"Seasons heading and count at 460px, {size}");
                TextClipProbe.NotCut((DependencyObject)episodesCount.Parent, $"Episodes heading and count at 460px, {size}");
                TextClipProbe.Apart(seasonsHeading, seasonsCount, page, $"Seasons heading and its count at 460px, {size}");
                TextClipProbe.Apart(episodesHeading, episodesCount, page, $"Episodes heading and its count at 460px, {size}");
                ((FrameworkElement)page.FindName("SeasonsSection")).StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false, VerticalAlignmentRatio = 0 });
                await Task.Delay(200);
                await MediaParityNativeFixture.CaptureAsync(page, $"clip-detail-season-episode-headings-{size}.png");
            }
            TextClipProbe.TextSize((DependencyObject)seasonsCount.Parent, "default"); TextClipProbe.TextSize((DependencyObject)episodesCount.Parent, "default");
            foreach (var hidden in shownSections) hidden.Visibility = Visibility.Collapsed;
            page.Width = detailWidth;
        }
        finally
        {
            ((Flyout)page.FindName("AudioTracksFlyout")).Hide(); parent.Children.Remove(page); slot.SetValue(null, previous);
        }
    }

    private static async Task VerifyUntaggedChoiceAsync(StackPanel parent, ItemDetailPage page, FileVersion version,
        WatchDetailResponse detail, PlaybackApi playback, Wire wire)
    {
        var originalTracks = version.SubtitleTracks;
        var originalLanguage = detail.EffectiveSubtitleLanguage;
        var originalFallback = detail.EffectiveSubtitleFallbackLanguage;
        var originalMode = detail.EffectiveSubtitleMode;
        var originalSignature = detail.EffectiveSubtitleTrackSignature;
        var originalIndex = detail.SavedSubtitleTrackIndex;
        var originalDownloads = Get<List<SubtitleEntry>>(page, "_downloadedSubtitles");
        var invalidations = new List<string>();
        playback.SubtitlePreferenceChanged += invalidations.Add;
        var flyout = (Flyout)page.FindName("SubtitlesPopoverFlyout");
        var content = (UIElement)flyout.Content;
        var surface = new Border { Height = 440, Width = 460, Padding = new Thickness(8),
            Background = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["PopoverBrush"] };
        var rows = (StackPanel)page.FindName("SubtitlesPopoverContent");
        Button[] Choices() => rows.Children.OfType<Button>().Take(4).ToArray();
        bool Checked(Button row) => row.Content is Grid grid && grid.Children.OfType<FontIcon>().Any();
        try
        {
            version.SubtitleTracks = [new() { Index = 16, Codec = "srt", Language = "unknown" },
                new() { Index = 27, Codec = "srt", Language = "unknown" }];
            detail.EffectiveSubtitleLanguage = "";
            detail.EffectiveSubtitleTrackSignature = new() { Source = "embedded", Language = "", Codec = "srt", Label = "" };
            Call(page, "BuildSubtitlesPopoverFlyout", version, false);
            flyout.Content = null;
            surface.Child = content;
            parent.Children.Insert(0, surface);
            await Until(() => Choices().Length == 4 && Choices()[3].IsLoaded);
            Require(Choices().Count(Checked) == 1 && Checked(Choices()[2]), "An anonymous preference must restore only one catalog row.");
            Invoke(Choices()[3]);
            await Until(() => invalidations.Count == 1 && Get<int?>(page, "_selectedSubtitleIndex") == 1 && Checked(Choices()[3]));
            var request = wire.Subtitles.Last();
            var signature = request.GetProperty("track_signature");
            Require(Get<SubtitleTrackSignature>(page, "_selectedSubtitleSignature")?.ExplicitStream == (version.FileId, 27) &&
                !signature.TryGetProperty("explicit_stream", out _), "The file-bound stream must remain local to the explicit pick.");
            Require(request.GetProperty("subtitle_track_index").GetInt32() == 27 &&
                request.GetProperty("subtitle_language").GetString() == "" &&
                signature.GetProperty("language").GetString() == "" && signature.GetProperty("label").GetString() == "" &&
                Choices().Count(Checked) == 1, "The second untagged subtitle lost its identity or wrote a display label.");
            await Task.Delay(160);
            await MediaParityNativeFixture.CaptureAsync(surface, "subtitle-untagged-460.png");
            var summary = (TextBlock)page.FindName("SubtitlesSummary");
            var selectedSummary = summary.Text;
            version.SubtitleTracks.Reverse();
            Call(page, "BuildSubtitlesPopoverFlyout", version, false);
            Require(Get<int?>(page, "_selectedSubtitleIndex") == 0 && Checked(Choices()[2]) &&
                Choices().Count(Checked) == 1 && summary.Text == selectedSummary,
                "Reordering anonymous streams detached the checkmark or summary from stream 27.");
            version.SubtitleTracks[0] = new() { Index = 35, Codec = "srt", Language = "unknown" };
            Call(page, "BuildSubtitlesPopoverFlyout", version, false);
            Require(Get<int?>(page, "_selectedSubtitleIndex") == null && !Choices().Any(Checked) &&
                Get<SubtitleTrackSignature>(page, "_selectedSubtitleSignature")?.ExplicitStream == (version.FileId, 27) &&
                summary.Text == SiloPlayer.Core.Localization.AppStrings.Get("web.detail.page.notFoundTitle"),
                "A replacement anonymous row inherited the missing stream's selection or summary.");
            version.SubtitleTracks[0].Index = version.SubtitleTracks[1].Index = 27;
            Call(page, "BuildSubtitlesPopoverFlyout", version, false);
            Require(!Choices().Any(Checked) && Get<int?>(page, "_selectedSubtitleIndex") == null,
                "An ambiguous stream identity must not select either duplicate.");
            version.SubtitleTracks[0].Index = 16;
            Call(page, "BuildSubtitlesPopoverFlyout", version, false);
            Require(Checked(Choices()[3]) && Choices().Count(Checked) == 1 && summary.Text == selectedSummary,
                "The returning unique stream did not recover its explicit choice.");
            var embeddedPick = Get<SubtitleTrackSignature>(page, "_selectedSubtitleSignature")!;
            var session = new PlaybackStartResponse { MediaFileId = version.FileId, SubtitleUrls = [
                new() { Index = 0, StreamIndex = 27, Source = "embedded", Codec = "srt", NativeTitle = "Signs" }] };
            version.SubtitleTracks[1].Title = "Signs";
            Call(page, "BuildSubtitlesPopoverFlyout", version, false);
            Require(Get<int?>(page, "_selectedSubtitleIndex") == 1 && Choices().Count(Checked) == 1 && summary.Text.Contains("Signs") &&
                SubtitleAutoSelect.ResolveExplicit(version, session, 1, embeddedPick) == session.SubtitleUrls[0],
                "Enriching an anonymous stream's title disagreed between picker and playback.");
            version.SubtitleTracks[1].Codec = session.SubtitleUrls[0].Codec = "subrip";
            Call(page, "BuildSubtitlesPopoverFlyout", version, false);
            Require(Get<int?>(page, "_selectedSubtitleIndex") == 1 && Choices().Count(Checked) == 1 && summary.Text.Contains("SRT") &&
                SubtitleAutoSelect.ResolveExplicit(version, session, 1, embeddedPick) == session.SubtitleUrls[0],
                "The picker and playback did not both recognize the SubRip alias.");
            version.SubtitleTracks[1].Language = "en";
            Call(page, "BuildSubtitlesPopoverFlyout", version, false);
            Require(Get<int?>(page, "_selectedSubtitleIndex") == null && !Choices().Any(Checked) &&
                summary.Text == SiloPlayer.Core.Localization.AppStrings.Get("web.detail.page.notFoundTitle") &&
                SubtitleAutoSelect.ResolveExplicit(version, session, 1, embeddedPick) == null,
                "Incompatible refreshed metadata must retire the row even if playback still lists the old stream.");
            Call(page, "RetirePrePlayTrackChoices");
            var fresh = await playback.GetWatchDetailAsync("episode");
            var file = fresh.Versions.Single();
            Set(page, "_watchDetail", fresh);
            Set(page, "_selectedVersion", file);
            Call(page, "BuildSubtitlesPopoverFlyout", file, false);
            await Until(() => Choices().Length == 4 && Choices()[3].IsLoaded);
            Require(Choices().Count(Checked) == 1 && Checked(Choices()[3]) && fresh.SavedSubtitleTrackIndex == 27,
                "A fresh watch detail restored the first anonymous track instead of the saved second one.");
            fresh.EffectiveSubtitleFallbackLanguage = "de";
            fresh.PreparedLibraryId = 7;
            fresh.PreparedFileId = 42;
            Invoke(Choices()[0]);
            await Until(() => invalidations.Count == 2 && fresh.EffectiveSubtitleTrackSignature == null && fresh.SavedSubtitleTrackIndex == null && fresh.EffectiveSubtitleLanguage == "nl");
            Require(fresh.EffectiveSubtitleLanguage == "nl" && fresh.EffectiveSubtitleFallbackLanguage == "es" &&
                fresh.EffectiveShowForcedSubtitles == false && wire.ResetQuery == "?library_id=7&file_id=42",
                "Reset kept the deleted series languages or lost the original watch scope.");
            Program.Log("PASS: Auto refreshes both inherited languages and forced visibility for the same library and file.");
            Require(invalidations.SequenceEqual(new[] { "series", "series" }), "Saving and resetting must retire the series prefetch.");
            await VerifyDelayedSubtitleWritesAsync(page, file, fresh, rows, wire);
            Set(page, "_watchDetail", detail);
            Set(page, "_selectedVersion", version);
            version.SubtitleTracks = [new() { External = true, Codec = "srt" }, new() { External = true, Index = 1, Codec = "srt" }];
            Call(page, "BuildSubtitlesPopoverFlyout", version, false);
            await Until(() => Choices().Length == 4 && Choices()[3].IsLoaded);
            Invoke(Choices()[3]);
            await Until(() => detail.SavedSubtitleTrackIndex == 1 && Checked(Choices()[3]));
            var externalPick = Get<SubtitleTrackSignature>(page, "_selectedSubtitleSignature")!;
            Require(externalPick.ExplicitStream == (version.FileId, 1) &&
                !wire.Subtitles.Last().GetProperty("track_signature").TryGetProperty("explicit_stream", out _),
                "The external click identity must be file-bound and local.");
            session.SubtitleUrls = [new() { Index = 0, Source = "external", Codec = "srt" },
                new() { Index = 1, Source = "external", Codec = "srt" }];
            version.SubtitleTracks.Reverse();
            Call(page, "BuildSubtitlesPopoverFlyout", version, false);
            Require(Get<int?>(page, "_selectedSubtitleIndex") == 0 && Checked(Choices()[2]) && Choices().Count(Checked) == 1 &&
                SubtitleAutoSelect.ResolveExplicit(version, session, 1, externalPick) == session.SubtitleUrls[1],
                "A refreshed external position replaced the anonymous sidecar that was clicked.");
            await Until(() => Choices()[1].IsLoaded);
            wire.FailNext = true;
            Invoke(Choices()[1]);
            await Until(() => !wire.FailNext && Get<int?>(page, "_selectedSubtitleIndex") == 0 && Checked(Choices()[2]));
            version.SubtitleTracks.RemoveAt(0);
            Call(page, "BuildSubtitlesPopoverFlyout", version, false);
            Require(Get<int?>(page, "_selectedSubtitleIndex") == null && !Choices().Any(Checked) &&
                summary.Text == SiloPlayer.Core.Localization.AppStrings.Get("web.detail.page.notFoundTitle") &&
                SubtitleAutoSelect.ResolveExplicit(version, session, 0, externalPick) == null,
                "A removed sidecar's replacement inherited the rolled-back external choice.");
            version.SubtitleTracks.Insert(0, new() { Index = 16, Codec = "srt" });
            Call(page, "BuildSubtitlesPopoverFlyout", version, false);
            await Until(() => Choices()[3].IsLoaded);
            Invoke(Choices()[3]);
            await Until(() => detail.SavedSubtitleTrackIndex == 0 && Checked(Choices()[3]));
            Require(wire.Subtitles.Last().GetProperty("subtitle_track_index").GetInt32() == 0 &&
                Get<SubtitleTrackSignature>(page, "_selectedSubtitleSignature")?.ExplicitStream == (version.FileId, 0),
                "The first sidecar saved its absolute catalog position instead of external index zero.");
            Call(page, "RetirePrePlayTrackChoices");
            Call(page, "BuildSubtitlesPopoverFlyout", version, false);
            var downloaded = new List<SubtitleEntry> { new() { Id = 12, Language = "es", Format = "srt" } };
            Set(page, "_downloadedSubtitles", downloaded);
            detail.EffectiveSubtitleTrackSignature = null;
            detail.EffectiveSubtitleMode = "auto";
            detail.EffectiveSubtitleLanguage = "nl";
            detail.EffectiveSubtitleFallbackLanguage = "es";
            version.SubtitleTracks = [];
            Call(page, "BuildSubtitlesPopoverFlyout", version, false);
            Require(summary.Text.Contains("Spanish") && ReferenceEquals(Call(page, "ResolveAutoSubtitle", version.SubtitleTracks), downloaded[0]),
                "Auto ignored a downloaded-only fallback.");
            downloaded[0] = new() { Id = 13, Language = "nl", Format = "srt" };
            version.SubtitleTracks = [new() { Index = 0, Language = "es", Codec = "srt" }];
            Call(page, "BuildSubtitlesPopoverFlyout", version, false);
            Require(summary.Text.Contains("Dutch") && ReferenceEquals(Call(page, "ResolveAutoSubtitle", version.SubtitleTracks), downloaded[0]),
                "An embedded fallback beat a downloaded preferred track.");
            downloaded[0] = new() { Id = 12, Language = "en", Format = "srt", ReleaseName = "Downloaded captions" };
            version.SubtitleTracks = [new() { Index = 0, Language = "en", Codec = "srt" }];
            detail.EffectiveSubtitleFallbackLanguage = originalFallback;
            detail.EffectiveSubtitleMode = "always";
            detail.EffectiveSubtitleLanguage = "en";
            detail.EffectiveSubtitleTrackSignature = new() { Source = "downloaded", Language = "en", Codec = "srt", Label = "Downloaded captions" };
            Call(page, "BuildSubtitlesPopoverFlyout", version, false);
            Require(Choices().Length == 4 && Checked(Choices()[3]) && Choices().Count(Checked) == 1,
                "The saved download and same-language embedded subtitle were both selected.");
            Program.Log("PASS: one saved unnamed row, real second-row choice, empty language and label, and series invalidation after save and reset.");
        }
        finally
        {
            playback.SubtitlePreferenceChanged -= invalidations.Add;
            Set(page, "_watchDetail", detail);
            Set(page, "_selectedVersion", version);
            Set(page, "_downloadedSubtitles", originalDownloads);
            surface.Child = null;
            parent.Children.Remove(surface);
            flyout.Content = content;
            version.SubtitleTracks = originalTracks;
            detail.EffectiveSubtitleLanguage = originalLanguage;
            detail.EffectiveSubtitleFallbackLanguage = originalFallback;
            detail.EffectiveSubtitleMode = originalMode;
            detail.EffectiveSubtitleTrackSignature = originalSignature;
            detail.SavedSubtitleTrackIndex = originalIndex;
            Call(page, "BuildSubtitlesPopoverFlyout", version, false);
        }
    }

    private static async Task VerifyDelayedSubtitleWritesAsync(ItemDetailPage page, FileVersion file,
        WatchDetailResponse detail, StackPanel rows, Wire wire)
    {
        Button[] Choices() => rows.Children.OfType<Button>().ToArray();
        int? Selected() => Get<int?>(page, "_selectedSubtitleIndex");
        void RefreshDetail(WatchDetailResponse snapshot)
        {
            detail = new WatchDetailResponse
            {
                ContentId = snapshot.ContentId, SeriesId = snapshot.SeriesId, Versions = [file],
                PreparedLibraryId = snapshot.PreparedLibraryId, PreparedFileId = snapshot.PreparedFileId,
                EffectiveSubtitleMode = snapshot.EffectiveSubtitleMode,
                EffectiveSubtitleLanguage = snapshot.EffectiveSubtitleLanguage,
                EffectiveSubtitleFallbackLanguage = snapshot.EffectiveSubtitleFallbackLanguage,
                EffectiveShowForcedSubtitles = snapshot.EffectiveShowForcedSubtitles,
                EffectiveSubtitleTrackSignature = snapshot.EffectiveSubtitleTrackSignature,
                SavedSubtitleTrackIndex = snapshot.SavedSubtitleTrackIndex,
            };
            Set(page, "_watchDetail", detail);
            Call(page, "BuildSubtitlesPopoverFlyout", file, false);
        }
        async Task<TaskCompletionSource> HoldAsync(int button)
        {
            await Until(() => Choices()[button].IsLoaded);
            var release = wire.HeldSubtitleWrite = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Invoke(Choices()[button]);
            await Until(() => wire.HeldSubtitleWrite == null);
            return release;
        }
        async Task FinishAsync(TaskCompletionSource release)
        {
            release.SetResult();
            await Until(() => Get<SemaphoreSlim>(page, "_prePlaySubtitleWrites")!.CurrentCount == 1);
            await Task.Yield();
        }

        await Until(() => Choices()[1].IsLoaded);
        Invoke(Choices()[1]);
        await Until(() => Selected() == -1 && detail.EffectiveSubtitleMode == "off");
        var first = await HoldAsync(3);
        wire.FailNext = true;
        Invoke(Choices()[2]);
        await Until(() => Selected() == 0);
        await FinishAsync(first);
        Require(Selected() == 1 && detail.SavedSubtitleTrackIndex == 27,
            "A failed overlapping PUT rolled back past the previous successful choice.");

        var beforeReorder = await HoldAsync(3);
        wire.FailNext = true;
        Invoke(Choices()[1]);
        await Until(() => Selected() == -1);
        file.SubtitleTracks!.Reverse();
        Call(page, "BuildSubtitlesPopoverFlyout", file, false);
        await FinishAsync(beforeReorder);
        Require(Selected() == 0 && file.SubtitleTracks[0].Index == 27 && detail.SavedSubtitleTrackIndex == 27 &&
            Choices()[2].Content is Grid selectedRow && selectedRow.Children.OfType<FontIcon>().Any(),
            "A failed Off restored the acknowledged position instead of its stream after refresh.");
        file.SubtitleTracks.Reverse();
        Call(page, "BuildSubtitlesPopoverFlyout", file, false);

        var reset = await HoldAsync(0);
        wire.FailNext = true;
        Invoke(Choices()[1]);
        await Until(() => Selected() == -1);
        await FinishAsync(reset);
        Require(Selected() == null && detail.EffectiveSubtitleMode == "auto" && detail.SavedSubtitleTrackIndex == null,
            "A failed overlapping Off ignored the acknowledged Auto reset.");

        var refresh = await HoldAsync(2);
        Set(page, "_downloadedSubtitles", new List<SubtitleEntry> { new() { Id = 901, Language = "es", Format = "srt" } });
        RefreshDetail(detail);
        await FinishAsync(refresh);
        Require(Choices().Length == 5 && Selected() == 0, "A delayed PUT discarded the new same-file inventory.");
        Require(detail.SavedSubtitleTrackIndex == 16 && detail.EffectiveSubtitleTrackSignature != null,
            "A delayed PUT did not update the replacement watch detail.");

        wire.FailNext = true;
        var failed = await HoldAsync(3);
        RefreshDetail(detail);
        await FinishAsync(failed);
        Require(Selected() == 0 && detail.SavedSubtitleTrackIndex == 16,
            "A failed PUT after a detail refresh did not restore the last acknowledged track.");

        var resetRead = wire.HeldResetRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var delayedReset = await HoldAsync(0);
        var beforeReset = detail;
        RefreshDetail(beforeReset);
        await FinishAsync(delayedReset);
        await Until(() => wire.HeldResetRead == null);
        Require(detail.EffectiveSubtitleTrackSignature == null && detail.SavedSubtitleTrackIndex == null,
            "A delayed DELETE left the override on the replacement watch detail.");
        RefreshDetail(beforeReset);
        resetRead.SetResult();
        await Until(() => detail.EffectiveSubtitleFallbackLanguage == "es");
        Require(detail.EffectiveSubtitleTrackSignature == null && detail.SavedSubtitleTrackIndex == null &&
            detail.EffectiveSubtitleLanguage == "nl" && Selected() == null,
            "A refresh during the inherited read restored the deleted track or lost the defaults.");
        await Until(() => Choices()[2].IsLoaded);
        Invoke(Choices()[2]);
        await Until(() => detail.SavedSubtitleTrackIndex == 16);

        var heldRead = wire.HeldResetRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await Until(() => Choices()[0].IsLoaded);
        Invoke(Choices()[0]);
        await Until(() => wire.HeldResetRead == null && Choices()[2].IsLoaded);
        try
        {
            Require(detail.EffectiveSubtitleTrackSignature == null && detail.SavedSubtitleTrackIndex == null,
                "DELETE left the deleted track active during the inherited settings read.");
            var before = wire.Subtitles.Count;
            Invoke(Choices()[2]);
            await Until(() => wire.Subtitles.Count == before + 1 && detail.SavedSubtitleTrackIndex == 16);
        }
        finally { heldRead.TrySetResult(); }

        var stale = await HoldAsync(3);
        var other = new FileVersion { FileId = 43, SubtitleTracks = [new() { Language = "fr", Codec = "ass" }] };
        Set(page, "_selectedVersion", other);
        Call(page, "BuildSubtitlesPopoverFlyout", other, false);
        await FinishAsync(stale);
        Require(Choices().Length == 3 && Selected() == null && detail.SavedSubtitleTrackIndex == 16,
            "A delayed PUT restored another file's rows or choice.");

        var versionRead = wire.HeldResetRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await Until(() => Choices()[0].IsLoaded);
        Invoke(Choices()[0]);
        await Until(() => wire.HeldResetRead == null);
        var next = new FileVersion { FileId = 44, SubtitleTracks = [new() { Language = "es", Codec = "srt" }] };
        Set(page, "_selectedVersion", next);
        Call(page, "BuildSubtitlesPopoverFlyout", next, false);
        versionRead.SetResult();
        await Until(() => detail.EffectiveSubtitleFallbackLanguage == "es");
        Require(wire.ResetQuery == "?library_id=7&file_id=44" && detail.EffectiveSubtitleTrackSignature == null &&
            ((TextBlock)page.FindName("SubtitlesSummary")).Text.Contains("Spanish"),
            "A version switch during reset retained the deleted override or lost the new file's fallback.");
    }

    private static async Task CaptureSubtitleAutoAsync(StackPanel parent, ItemDetailPage page, FileVersion version, WatchDetailResponse detail)
    {
        var originalTracks = version.SubtitleTracks;
        var originalLanguage = detail.EffectiveSubtitleLanguage;
        var originalFallback = detail.EffectiveSubtitleFallbackLanguage;
        var flyout = (Flyout)page.FindName("SubtitlesPopoverFlyout");
        var content = (FrameworkElement)flyout.Content;
        var surface = new Border
        {
            Height = 320, Padding = new Thickness(8),
            Background = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["PopoverBrush"],
        };
        try
        {
            detail.EffectiveSubtitleLanguage = "de";
            version.SubtitleTracks = [.. originalTracks!, new() { Index = 2, Language = "en", Codec = "srt", Forced = true }];
            Call(page, "BuildSubtitlesPopoverFlyout", version, false);
            Require(((VersionSubtitleTrack?)Call(page, "ResolveAutoSubtitle", version.SubtitleTracks))?.Index == 2,
                "Auto preview did not find forced subtitles for the active audio after missing the preferred language.");
            Require(((TextBlock)page.FindName("SubtitlesSummary")).Text.Contains("Forced", StringComparison.Ordinal),
                "Auto preview did not name the selected forced track.");
            flyout.Content = null;
            surface.Child = content;
            parent.Children.Insert(0, surface);
            foreach (var width in new[] { 1440, 460 })
            {
                surface.Width = width;
                parent.UpdateLayout();
                await Task.Delay(200);
                await MediaParityNativeFixture.CaptureAsync(surface, $"subtitle-auto-forced-{width}.png");
                var bounds = (content.ActualWidth, content.ActualHeight);
                detail.EffectiveSubtitleFallbackLanguage = "es-MX";
                Call(page, "BuildSubtitlesPopoverFlyout", version, false);
                await Until(() => ((TextBlock)page.FindName("SubtitlesSummary")).Text.Contains("Spanish", StringComparison.Ordinal)
                    && content.IsLoaded && content.ActualHeight > 0);
                Require(((VersionSubtitleTrack?)Call(page, "ResolveAutoSubtitle", version.SubtitleTracks))?.Index == 1,
                    "Auto preview missed the full Spanish fallback after the German preference was unavailable.");
                await MediaParityNativeFixture.CaptureAsync(surface, $"subtitle-auto-fallback-{width}.png");
                Require(bounds == (content.ActualWidth, content.ActualHeight), "Fallback selection resized the subtitle popover.");
                detail.EffectiveSubtitleFallbackLanguage = originalFallback;
                Call(page, "BuildSubtitlesPopoverFlyout", version, false);
            }
            Program.Log("PASS: Auto preview selects the regional fallback without resizing the popover at 1440 and 460.");
            Program.Log("PASS: native Auto preview shows the selected forced audio-language track after a preferred-language miss.");
        }
        finally
        {
            parent.Children.Remove(surface);
            surface.Child = null;
            flyout.Content = content;
            version.SubtitleTracks = originalTracks;
            detail.EffectiveSubtitleLanguage = originalLanguage;
            detail.EffectiveSubtitleFallbackLanguage = originalFallback;
            Call(page, "BuildSubtitlesPopoverFlyout", version, false);
        }
    }

    private static async Task CaptureVersionPickersAsync(StackPanel parent, params MenuFlyout[] flyouts)
    {
        var surface = new StackPanel
        {
            Height = 300, Padding = new Thickness(12), Spacing = 10,
            Background = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["PopoverBrush"],
        };
        foreach (var flyout in flyouts)
        {
            var presenter = new MenuFlyoutPresenter { HorizontalAlignment = HorizontalAlignment.Left };
            foreach (var source in flyout.Items)
                presenter.Items.Add(source switch
                {
                    ToggleMenuFlyoutItem toggle => new ToggleMenuFlyoutItem { Text = toggle.Text, IsChecked = toggle.IsChecked },
                    MenuFlyoutItem item => new MenuFlyoutItem { Text = item.Text, Icon = item.Icon is SymbolIcon icon ? new SymbolIcon(icon.Symbol) : null },
                    _ => new MenuFlyoutSeparator(),
                });
            surface.Children.Add(presenter);
        }
        // Keep the capture inside the visible layout slot of the fixture window.
        parent.Children.Insert(0, surface);
        try
        {
            foreach (var width in new[] { 1440, 460 })
            {
                surface.Width = width;
                parent.UpdateLayout();
                await Task.Delay(200);
                await MediaParityNativeFixture.CaptureAsync(surface, $"server-order-version-pickers-{width}.png");
            }
        }
        finally { parent.Children.Remove(surface); }
    }

    private static async Task VerifyQualityReadsAsync(ItemDetailPage page, SiloApiClient api, Wire wire)
    {
        Call(page, "StopObservingVersionSelection");
        using var navigation = new CancellationTokenSource();
        Set(page, "_navigationCts", navigation);
        Set(page, "_currentContentId", "episode");
        DetailVersionSelection Fresh()
        {
            Call(page, "EnsureDetailVersionOwner");
            var state = new DetailVersionSelection();
            Set(page, "_detailVersions", state);
            return state;
        }
        Task Refresh() => (Task)Call(page, "RefreshVersionQualityAsync")!;
        TaskCompletionSource<HttpResponseMessage> Queue()
        {
            var response = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            wire.QualityReads.Enqueue(response);
            return response;
        }
        try
        {
            var state = Fresh();
            var failed = Queue(); failed.SetResult(new(HttpStatusCode.BadRequest) { Content = new StringContent("{}") });
            await Refresh(); Require(!state.QualitySettled && state.EditionKey == null, "Failed settings read fixed an edition.");
            var recovered = Queue(); recovered.SetResult(QualityResponse("1080p"));
            await Refresh(); Require(state.QualitySettled && state.Quality == "1080p", "Successful settings retry did not settle quality.");

            state = Fresh();
            var old = Queue(); var older = Refresh();
            var latest = Queue(); latest.SetResult(QualityResponse("720p"));
            await Refresh(); old.SetResult(QualityResponse("2160p")); await older;
            Require(state.Quality == "720p", "Older settings revision replaced the latest quality.");

            state = Fresh();
            var retiredContent = Queue(); var loadingContent = Refresh();
            Set(page, "_currentContentId", "replacement");
            retiredContent.SetResult(QualityResponse("2160p")); await loadingContent;
            Require(!state.QualitySettled, "Retired content accepted a late settings response.");
            Set(page, "_currentContentId", "episode");

            state = Fresh();
            var retiredOwner = Queue(); var loadingOwner = Refresh();
            api.SetProfile("another-profile");
            retiredOwner.SetResult(QualityResponse("2160p")); await loadingOwner;
            Require(!state.QualitySettled, "Retired profile accepted a late settings response.");
            api.SetProfile("fixture");
            var metered = false;
            Set(page, "_detailNetwork", (Func<(string, bool, string)>)(() => (metered ? "mobile" : "wired", metered, metered ? "cellular" : "ethernet")));
            state = Fresh(); state.SelectEdition("extended");
            var main = Queue(); main.SetResult(QualityResponse("2160p")); await Refresh();
            Require(state.Quality == "2160p", "Unmetered detail did not use main quality.");
            metered = true; var mobile = Queue(); mobile.SetResult(QualityResponse("2160p"));
            Call(page, "VersionNetworkChanged", new object());
            await Until(() => state.QualitySettled && state.Quality == "720p");
            Require(state.EditionKey == "extended", "Metered transition replaced the selected edition.");
            var cellularSetting = Queue(); cellularSetting.SetResult(QualityResponse("2160p", "480p"));
            Call(page, "VersionSettingChanged", "playback.cellular_preferred_quality");
            await Until(() => state.QualitySettled && state.Quality == "480p");
            state.SelectFile(new FileVersion { FileId = 55, EditionKey = "extended" });
            metered = false; var back = Queue(); back.SetResult(QualityResponse("2160p"));
            Call(page, "VersionNetworkChanged", new object());
            await Until(() => state.QualitySettled && state.Quality == "2160p");
            Require(state.ManualFileId == 55 && state.EditionKey == "extended", "Network transition discarded an explicit file pin.");
            state = Fresh(); var retiredNetwork = Queue(); var loadingNetwork = Refresh();
            metered = true; retiredNetwork.SetResult(QualityResponse("2160p")); await loadingNetwork;
            Require(!state.QualitySettled, "A settings response from a departed network was accepted.");
            Program.Log("PASS: real network/settings handlers switch main/cellular limits, retain edition and manual pin, and reject a departed-network response.");
        }
        finally { Set(page, "_navigationCts", null); }
    }
    private static HttpResponseMessage QualityResponse(string quality, string cellular = "720p") => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(new { items = new[] { new { key = "playback.preferred_quality", value = quality }, new { key = "playback.cellular_preferred_quality", value = cellular } } })),
    };
    private static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
    private static async Task Until(Func<bool> ready)
    { for (var i = 0; i < 150 && !ready(); i++) await Task.Delay(20); Require(ready(), "Native track choice did not settle."); }
    private static void Invoke(Button button) => ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
    private static object? Call(object target, string method, params object?[] args) => target.GetType().GetMethod(method, BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(target, args);
    private static void Set(object target, string name, object? value) => target.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(target, value);
    private static T? Get<T>(object target, string name) => (T?)target.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(target);
    private sealed class Services(IServiceProvider fallback, SiloApiClient api, CatalogApi catalog, PlaybackApi playback) : IServiceProvider
    { public object? GetService(Type type) => type == typeof(SiloApiClient) ? api : type == typeof(CatalogApi) ? catalog : type == typeof(PlaybackApi) ? playback : fallback.GetService(type); }
    private sealed class Wire : HttpMessageHandler
    {
        public List<(HttpMethod Method, JsonElement? Body)> Audio = [];
        public List<JsonElement> Subtitles = [];
        public TaskCompletionSource? HeldSubtitleWrite;
        public TaskCompletionSource? HeldResetRead;
        private bool _reset;
        public string? ResetQuery;
        public bool FailNext, GlobalForced = true;
        public bool HasDownloadedSubtitle;
        public int InventoryReads;
        public Queue<TaskCompletionSource<HttpResponseMessage>> QualityReads = new();
        private bool? _forcedOverride;
        public bool EffectiveForced => _forcedOverride ?? GlobalForced;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri?.Host != "oct24-track-choices.invalid") throw new InvalidOperationException("Native track fixture attempted external networking.");
            var path = request.RequestUri.AbsolutePath;
            JsonElement? body = request.Content == null ? null : JsonDocument.Parse(await request.Content.ReadAsStringAsync(ct)).RootElement.Clone();
            if (path == "/api/v2/settings/contract/capabilities")
                return new(HttpStatusCode.OK) { Content = new StringContent("""{"api_version":1,"manifest_revision":20,"supports_batched_effective":true}""") };
            if (path == "/api/v2/settings/values/effective")
                return QualityReads.Count > 0 ? await QualityReads.Dequeue().Task.WaitAsync(ct) : QualityResponse("auto");
            if (request.Method == HttpMethod.Get && path.StartsWith("/api/v2/subtitles/", StringComparison.Ordinal))
            {
                InventoryReads++;
                return new(HttpStatusCode.OK) { Content = new StringContent(HasDownloadedSubtitle
                    ? "{\"subtitles\":[{\"id\":901,\"media_file_id\":42,\"language\":\"es\",\"format\":\"srt\",\"release_name\":\"Fresh subtitle\"}]}" : "{\"subtitles\":[]}") };
            }
            if (path.Contains("/audio-prefs/", StringComparison.Ordinal))
            {
                Audio.Add((request.Method, body));
                if (FailNext) { FailNext = false; return new(HttpStatusCode.BadRequest) { Content = new StringContent("{\"error\":{\"code\":\"fixture_refused\",\"message\":\"Fixture refused\"}}") }; }
            }
            if (path == "/api/v2/watch/episode" && request.Method == HttpMethod.Get && _reset)
            {
                ResetQuery = request.RequestUri.Query;
                if (HeldResetRead is { } held) { HeldResetRead = null; await held.Task.WaitAsync(ct); }
                return new(HttpStatusCode.OK) { Content = new StringContent("""
                    {"content_id":"episode","series_id":"series","effective_subtitle_mode":"auto",
                     "effective_subtitle_language":"nl","effective_subtitle_fallback_language":"es","effective_show_forced_subtitles":false}
                    """) };
            }
            if (path == "/api/v2/watch/episode" && request.Method == HttpMethod.Get)
                return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new
                {
                    content_id = "episode", series_id = "series", effective_subtitle_mode = "always", effective_subtitle_language = "",
                    effective_subtitle_track_signature = Subtitles.Last().GetProperty("track_signature"),
                    versions = new[] { new { file_id = "42", subtitle_tracks = new[] { new { index = 16, codec = "srt" }, new { index = 27, codec = "srt" } } } },
                })) };
            if (path == "/api/v2/subtitle-prefs/series" && request.Method == HttpMethod.Get)
                return new(HttpStatusCode.OK) { Content = new StringContent(Subtitles.Last().GetRawText()) };
            if (path.Contains("/subtitle-prefs/", StringComparison.Ordinal))
            {
                var fail = FailNext;
                FailNext = false;
                if (HeldSubtitleWrite is { } held) { HeldSubtitleWrite = null; await held.Task.WaitAsync(ct); }
                if (fail) return new(HttpStatusCode.BadRequest) { Content = new StringContent("{}") };
                _reset = request.Method == HttpMethod.Delete;
                if (!body.HasValue) return new(HttpStatusCode.NoContent);
                Subtitles.Add(body.Value);
                if (body.Value.TryGetProperty("show_forced_subtitles", out var forced)) _forcedOverride = forced.GetBoolean();
            }
            return new(HttpStatusCode.OK) { Content = new StringContent("{}") };
        }
    }
}
