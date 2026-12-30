using CommunityToolkit.Mvvm.Messaging;
using SiloPlayer.Messaging;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.Player;
using SiloPlayer.Services;
using SiloPlayer.ViewModels;
using SiloPlayer.Views;

internal static class SeriesScreenNativeFixture
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    internal static async Task RunAsync(StackPanel host)
    {
        var servicesField = typeof(SiloPlayer.App).GetField("_services", BindingFlags.Static | BindingFlags.NonPublic)!;
        var original = (IServiceProvider)servicesField.GetValue(null)!;
        using var fixture = new Services(original);
        var frame = new Frame { Width = 1200, Height = 850 };
        host.Children.Add(frame);
        servicesField.SetValue(null, fixture);
        try
        {
            Program.Log("Series screen fixture is opening the multi-season route.");
            frame.Navigate(typeof(Page), null, PageTransitionHelper.ForPageChange());
            frame.Navigate(typeof(ItemDetailPage), new ItemDetailNavigationArgs("series-long", 73), PageTransitionHelper.ForPageChange());
            var page = (ItemDetailPage)frame.Content;
            await Until(() => RailItems(page) == 50 && Pills(page).Children.Count == 2, "first 50 episodes and two season pills");
            var rail = Field<ScrollViewer>(page, "_seriesRail");
            var repeater = (ItemsRepeater)rail.Content;
            await Until(() => Find<CardWatchStatusIndicator>(repeater, "SeriesEpisodeWatchedCheck") is { ActualWidth: > 0 }, "visible virtualized episode cards");
            Check(repeater.TryGetElement(25) == null, "Distant episode card realized outside the visible viewport.");
            Check(Find<CardWatchStatusIndicator>(repeater, "SeriesEpisodeWatchedCheck")?.Visibility == Visibility.Visible,
                "The first played episode is missing the still check.");
            Check(((FrameworkElement)page.FindName("HeroPosterContainer")).Visibility == Visibility.Collapsed,
                "The series hero contains a portrait.");
            await Until(() => ((TextBlock)page.FindName("PlayButtonText")).Text.Contains("S01E01"), "series play target code");
            await Until(() => page.ViewModel.SimilarItems.Count == 1 && page.ViewModel.AlsoIn != null, "series companion rows");
            Check(Find<EpisodeCardCaption>(repeater, "EpisodeCardCaption") is { } headed && headed.Presentation.Title.StartsWith("S01E01", StringComparison.Ordinal)
                && !headed.Presentation.Title.Contains("Episode", StringComparison.Ordinal) && !headed.Presentation.Title.Contains('·'),
                "An untitled episode's card is headed by its code alone.");
            var artwork = (BackdropImage)page.FindName("BackdropImage");
            await Until(() => artwork.Source != null, "series backdrop");
            Program.Log("PASS: multi-season route, play code and visible episode still.");
            var seriesArtwork = artwork.Source;
            var companionReads = fixture.Transport.SeriesCompanionReads();
            await MediaParityNativeFixture.CaptureAsync(frame, "series-multiple-seasons-wide.png");

            Invoke(Field<Button>(page, "_seriesSearch"));
            ContentDialog? picker = null;
            await Until(() => NativeDialogs.IsRealized(picker = VisualTreeHelper.GetOpenPopupsForXamlRoot(page.XamlRoot)
                .Select(popup => popup.Child).OfType<DependencyObject>().SelectMany(Descendants<ContentDialog>)
                .FirstOrDefault(dialog => Find<TextBox>(dialog, "SeriesEpisodeSearch") != null)), "episode range and search dialog");
            var search = Find<TextBox>(picker!, "SeriesEpisodeSearch")!;
            search.Text = "S01E53";
            await Until(() => Descendants<Button>(picker!).Any(button => button.Content is string text && text.Contains("S01E53") && !text.Contains("Episode")),
                "search matches an episode in a later range, and an untitled one shows its code alone");
            await MediaParityNativeFixture.CaptureAsync(picker!, "series-episode-search-wide.png");
            picker!.Hide();
            await Until(() => Field<ContentDialog>(page, "_seriesPicker") == null, "search dismissed");
            Program.Log("PASS: the episode range dialog searches across all ranges without opening an episode.");

            var rangeNext = Field<Button>(page, "_seriesNextRange");
            Invoke(rangeNext);
            await Until(() => RailItems(page) == 5, "second page of the 55-episode season");
            await MediaParityNativeFixture.CaptureAsync(Field<StackPanel>(page, "_seriesNavigationPanel"), "series-second-range-wide.png");
            Invoke(Field<Button>(page, "_seriesPreviousRange"));
            await Until(() => RailItems(page) == 50 && Find<CardWatchStatusIndicator>(repeater, "SeriesEpisodeWatchedCheck") != null,
                "returned first episode card");
            await Until(() => repeater.TryGetElement(0) is FrameworkElement cell && Descendants<Button>(cell)
                .Any(button => button.Content is FontIcon { Glyph: "\uE768" }), "unscoped file enables Quick Play on the scoped card");
            var first = (FrameworkElement)repeater.TryGetElement(0);
            var firstButton = Descendants<Button>(first).First(button => Equals(button.Tag, "e1"));
            var firstEpisode = ((SeriesEpisodeCard[])repeater.ItemsSource)[0].Episode;
            Check(firstEpisode.Files.Count == 0, "Playback inventory replaced the scoped display row.");
            var history = frame.BackStackDepth;
            await Until(() => Volatile.Read(ref fixture.Transport.FirstSeasonUnavailableReads) == 1, "unavailable read held after playable cards appear");
            Invoke(firstButton);
            await Until(() => page.ViewModel.Item?.ContentId == "e1" &&
                Descendants<Button>(page).Any(button => button.Content is string text && text.Contains("Back to The Long Series")),
                "in-place episode hero and back to series");
            Check(ReferenceEquals(frame.Content, page) && frame.BackStackDepth == history,
                "Episode selection added a navigation entry or replaced the page.");
            Check(page.ViewModel.LibraryId == null && RailItems(page) == 50,
                "An episode with no file in the current library did not open unscoped while preserving the scoped rail.");
            await Until(() => Find<Border>(repeater, "SelectedSeriesEpisodeOutline") != null, "selected episode outline");
            await Until(() => Volatile.Read(ref fixture.Transport.FirstSeasonUnavailableReads) == 2, "unavailable read resumed under episode route");
            Check(fixture.Transport.FirstSeasonEpisodeReads == 1, "Switching while unavailable episodes loaded refetched playable rows.");
            fixture.Transport.UnavailableRelease.TrySetResult();
            Check(ReferenceEquals(seriesArtwork, artwork.Source), "Series backdrop was replaced before the selected episode artwork loaded.");
            fixture.Transport.EpisodeArtRelease.TrySetResult();
            await Until(() => artwork.Source != null && !ReferenceEquals(seriesArtwork, artwork.Source), "selected episode backdrop");
            await Until(() => ((TextBlock)page.FindName("TitleText")).Text.Contains("S01E01\u2013E02"), "multi-part hero range code");
            Check(((FrameworkElement)page.FindName("SimilarSection")).Visibility == Visibility.Visible,
                "Selecting an episode hid the existing series recommendations.");
            Check(fixture.Transport.SeriesCompanionReads() == companionReads, "An in-place episode selection re-read series companions.");
            await MediaParityNativeFixture.CaptureAsync(frame, "series-episode-selected-wide.png");
            Invoke(rangeNext);
            await Until(() => RailItems(page) == 5, "second range while an episode is selected");
            typeof(ItemDetailPage).GetMethod("OpenSeriesEpisode", Private)!.Invoke(page, [firstEpisode, "e1"]);
            await Until(() => RailItems(page) == 50 && rail.HorizontalOffset < 1, "reselecting the open episode reveals its rail position");
            Check(page.ViewModel.Item?.ContentId == "e1" && frame.BackStackDepth == history,
                "Revealing the current episode navigated to a different route.");
            var switchDetail = typeof(ItemDetailPage).GetMethod("SwitchSeriesDetailAsync", Private)!;
            var earlier = (Task)switchDetail.Invoke(page, ["e2", 73, null])!;
            await Until(() => fixture.Transport.SecondEpisodeEntered.Task.IsCompleted, "first rapid selection is pending");
            await (Task)switchDetail.Invoke(page, ["e1-part", null, null])!;
            fixture.Transport.SecondEpisodeRelease.TrySetResult();
            await earlier;
            bool LaterTabSelected() => Descendants<Microsoft.UI.Xaml.Controls.Primitives.ToggleButton>((FrameworkElement)page.FindName("EpisodePartsTabs"))
                .Any(tab => tab.Tag is SpannedEpisode { ContentId: "e1-part" } && tab.IsChecked == true);
            var overview = (ExpandableDescription)page.FindName("OverviewText");
            await Until(() => page.ViewModel.Item?.ContentId == "e1-part" && LaterTabSelected()
                && overview.Text == "A different chapter.", "later part wins rapid selection and shows its resolved detail");
            var selectPart = typeof(ItemDetailPage).GetMethod("SelectEpisodePart", Private)!;
            var resolvePlayback = typeof(ItemDetailPage).GetMethod("ResolvePlayableContentIdForPlaybackAsync", Private)!;
            selectPart.Invoke(page, [0]);
            Check(overview.Text == firstEpisode.Overview && !LaterTabSelected(), "The first tab showed the linked part's overview.");
            Check(await (Task<string?>)resolvePlayback.Invoke(page, null)! == "e1",
                "Play from the first tab used the mounted linked episode.");
            selectPart.Invoke(page, [1]);
            Check(LaterTabSelected() && overview.Text == "A different chapter.", "The linked tab showed the list overview instead of the detail.");
            Check(await (Task<string?>)resolvePlayback.Invoke(page, null)! == "e1-part",
                "Play from the linked tab used the first episode.");
            Invoke((HyperlinkButton)page.FindName("EpisodePartOfLink"));
            await Until(() => page.ViewModel.Item?.ContentId == "e1"
                && Field<SpannedEpisode>(page, "_selectedEpisodePart") == null
                && Descendants<Microsoft.UI.Xaml.Controls.Primitives.ToggleButton>((FrameworkElement)page.FindName("EpisodePartsTabs"))
                    .FirstOrDefault(tab => tab.Tag is SpannedEpisode { ContentId: "e1" })?.IsChecked == true, "Part of opens the first part tab");
            Program.Log("PASS: switching during an optional read preserves the playable rail, newer selections win, and the linked part becomes active.");

            var settlement = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            fixture.Cache.TrackProgressSave(settlement.Task, "e1-part");
            var snapshot = fixture.Transport.PartSnapshot = new Wire.Held();
            double? committedPosition = null;
            void ObserveCommit(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
            {
                if (args.PropertyName == nameof(ItemDetailViewModel.Item) && page.ViewModel.Item is { ContentId: "e1-part" } part)
                    committedPosition ??= part.UserData?.PositionSeconds;
            }
            page.ViewModel.PropertyChanged += ObserveCommit;
            var committing = (Task)switchDetail.Invoke(page, ["e1-part", null, null])!;
            await Until(() => snapshot.Entered.Task.IsCompleted, "prepared detail read while the save is pending");
            snapshot.Release.TrySetResult();
            await Until(() => (bool)typeof(ItemDetailPage).GetField("_seriesSwitchCommitting", Private)!.GetValue(page)!,
                "episode switch is committing while progress settles");
            try
            {
                await (Task)switchDetail.Invoke(page, ["e1", null, null])!;
                await (Task)switchDetail.Invoke(page, ["e2x1", 73, null])!;
            }
            finally { fixture.Transport.PartPosition = 42; settlement.TrySetResult(); }
            await committing;
            page.ViewModel.PropertyChanged -= ObserveCommit;
            Check(committedPosition == 42, "The committed detail used the position read before final progress settled.");
            await Until(() => page.ViewModel.Item?.ContentId == "e2x1" && RailItems(page) > 0, "newest queued episode opens after settlement");
            frame.Width = 390;
            await Until(() => page.ActualWidth is > 0 and < 640, "narrow episode hero");
            var back = Field<Button>(page, "_seriesBackToSeries");
            Check(back.Margin.Top == ((Button)page.FindName("BackButton")).Margin.Top, "The narrow Back pill and Back button do not align.");
            await MediaParityNativeFixture.CaptureAsync(frame, "series-episode-back-narrow.png");
            frame.Width = 1200;
            Invoke(Pills(page).Children.OfType<Button>().Single(button => Equals(button.Content, "Season 2")));
            await Until(() => page.ViewModel.Item?.ContentId == "series-long", "series hero restored");
            Program.Log("PASS: the latest selection survives progress settlement, and the active season pill returns to the series hero.");
            Check(page.ViewModel.LibraryId == 73, "Returning to the series lost its originating library.");
            Check(((FrameworkElement)page.FindName("EpisodePartsHeader")).Visibility == Visibility.Collapsed
                && ((Panel)page.FindName("EpisodePartsTabs")).Children.Count == 0
                && Field<Border>(page, "_episodeHeroRangeBadge") == null,
                "Returning to the series retained the episode's part tabs or range badge.");

            Invoke(Pills(page).Children.OfType<Button>().Single(button => Equals(button.Content, "Season 1")));
            await Until(() => RailItems(page) == 50, "first season before the skeleton check");
            fixture.Transport.HoldSecondSeason = true;
            Invoke(Pills(page).Children.OfType<Button>().Single(button => Equals(button.Content, "Season 2")));
            await Until(() => fixture.Transport.SecondSeasonEntered.Task.IsCompleted, "the new season list is held");
            Check(Field<StackPanel>(page, "_seriesSkeleton").Visibility == Visibility.Visible && RailItems(page) == 0,
                "Selecting a new season with a pending list must show a skeleton.");
            Invoke(Pills(page).Children.OfType<Button>().Single(button => Equals(button.Content, "Season 1")));
            await Until(() => RailItems(page) == 50, "the newer season selection wins");
            Invoke(Pills(page).Children.OfType<Button>().Single(button => Equals(button.Content, "Season 2")));
            fixture.Transport.SecondSeasonRelease.TrySetResult();
            await Until(() => RailItems(page) == 3 && Find<StackPanel>(repeater, "SeriesMissingStack") != null,
                "second season with a folded missing run and upcoming episode");
            Check(fixture.Transport.SeriesCompanionReads() == companionReads && fixture.Transport.CapabilityReads == 1
                && fixture.Transport.FirstEpisodeDetailReads == 1, "A season change re-read the play target or series companions.");
            Program.Log("PASS: episode and season switches reuse the series companion reads and capability.");
            await Until(() => Find<Button>(repeater, "SeriesSeasonRequest") is { IsEnabled: true }, "season-scoped request offer");
            await MediaParityNativeFixture.CaptureAsync(frame, "series-missing-upcoming-wide.png");
            Invoke(Find<Button>(repeater, "SeriesMissingStackToggle")!);
            await Until(() => RailItems(page) == 6, "expanded missing stack");
            await Until(() => Find<Button>(repeater, "SeriesMissingStackToggle") != null, "fold buttons after expansion");
            Invoke(Find<Button>(repeater, "SeriesMissingStackToggle")!);
            await Until(() => RailItems(page) == 3, "refolded missing stack");
            await Until(() => Find<Button>(repeater, "SeriesSeasonRequest") is { IsEnabled: true }, "request chip on folded stack");
            Invoke(Find<Button>(repeater, "SeriesSeasonRequest")!);
            await Until(() => fixture.Transport.RequestPosts == 1, "season request POST entered");
            var departing = page;
            frame.GoBack(PageTransitionHelper.ForPageChange());
            frame.Navigate(typeof(ItemDetailPage), new ItemDetailNavigationArgs("season-2", 73), PageTransitionHelper.ForPageChange());
            page = (ItemDetailPage)frame.Content;
            Check(!ReferenceEquals(departing, page), "The request fixture must return on a new page.");
            await Until(() => RailItems(page) == 3 && Find<Button>(page, "SeriesSeasonRequest") is { IsEnabled: false } pending
                && pending.Content?.ToString()?.StartsWith("Requesting", StringComparison.Ordinal) == true, "a new page shows the pending request");
            rail = Field<ScrollViewer>(page, "_seriesRail");
            repeater = (ItemsRepeater)rail.Content;
            fixture.Transport.RequestRelease.TrySetResult();
            await Until(() => fixture.Transport.RequestPosts == 1 &&
                Find<Button>(repeater, "SeriesSeasonRequest") is { Content: "Requested", IsEnabled: false }, "409 reloads the season offer");
            Check(fixture.Transport.RequestFinished, "Leaving the hero cancelled the accepted season write.");
            Program.Log("PASS: a new page shows the pending request and refreshes when the departed page's write settles.");

            frame.Width = 390;
            await Until(() => page.ActualWidth is > 0 and < 640, "narrow width");
            await MediaParityNativeFixture.CaptureAsync(frame, "series-missing-upcoming-narrow.png");
            await MediaParityNativeFixture.CaptureAsync(Field<StackPanel>(page, "_seriesNavigationPanel"), "series-navigation-narrow.png");
            rail.ChangeView(rail.ScrollableWidth / 2, null, null, disableAnimation: true);
            await Until(() => rail.HorizontalOffset > 0 && Find<StackPanel>(repeater, "SeriesMissingStack") != null,
                "missing stack scrolled into the narrow viewport");
            await MediaParityNativeFixture.CaptureAsync(frame, "series-missing-stack-narrow.png");
            rail.ChangeView(rail.ScrollableWidth, null, null, disableAnimation: true);
            await Until(() => rail.HorizontalOffset >= rail.ScrollableWidth - 1, "upcoming episode at the end of the narrow rail");
            await MediaParityNativeFixture.CaptureAsync(frame, "series-upcoming-narrow.png");
            rail.ChangeView(0, null, null, disableAnimation: true);
            Invoke(Field<Button>(page, "_seriesMore"));
            await Until(() => Field<Border>(page, "_seriesSeasonPanel").Child is ItemDetailPage season
                && season.ViewModel.Item?.ContentId == "season-2", "season details panel");
            await MediaParityNativeFixture.CaptureAsync(Field<Border>(page, "_seriesSeasonPanel"), "series-season-panel-narrow.png");
            Program.Log("Series screen fixture is leaving the series with the season panel open.");
            frame.GoBack(PageTransitionHelper.ForPageChange());
            Check(frame.Content is Page and not ItemDetailPage, "Back did not leave the series after in-page switches.");
            frame.GoForward();
            page = (ItemDetailPage)frame.Content;
            await Until(() => page.ViewModel.Item?.ContentId == "series-long" && RailItems(page) == 3,
                "forward navigation restores the selected season");
            frame.GoBack(PageTransitionHelper.ForPageChange());

            Program.Log("Series screen fixture is opening the single-season deep link.");
            frame.Navigate(typeof(ItemDetailPage), "season-single", PageTransitionHelper.ForPageChange());
            page = (ItemDetailPage)frame.Content;
            await Until(() => Field<Button>(page, "_seriesRetry")?.Visibility == Visibility.Visible && page.ViewModel.SeasonsLoadFailed,
                "failed season list exposes retry");
            Check(fixture.Transport.SingleSeasonReads == 1, "A failed season list automatically retried.");
            Invoke(Field<Button>(page, "_seriesRetry"));
            await Until(() => fixture.Transport.SingleEpisodesEntered.Task.IsCompleted, "retry adopts seasons before reading episodes");
            Check(page.ViewModel.Seasons.Count == 1 && !page.ViewModel.SeasonsLoadFailed, "Retry did not adopt the successful seasons.");
            await Until(() => Field<ContentControl>(page, "_seriesEpisodeOrderSummary").Visibility == Visibility.Visible,
                "episode-order summary is restored after retry");
            var earlyTarget = (Task<string?>)typeof(ItemDetailPage).GetMethod("ResolvePlayableContentIdForPlaybackAsync", Private)!.Invoke(page, null)!;
            Check(!earlyTarget.IsCompleted, "Playback must await the in-flight legacy episode list.");
            // Play is waiting for the same list when the viewer chooses an episode instead.
            var started = await PlaybackStartsAsync();
            typeof(ItemDetailPage).GetMethod("PlayButton_Click", Private)!.Invoke(page, [page, new RoutedEventArgs()]);
            var chosen = (Task)switchDetail.Invoke(page, ["single-held", null, null])!;
            await Until(() => fixture.Transport.HeldEpisodeEntered.Task.IsCompleted, "an episode is chosen while Play waits");
            fixture.Transport.SingleEpisodesRelease.TrySetResult();
            Check(await earlyTarget == "single-e1", "Playback lost the legacy target while the episode list was loading.");
            await Task.Delay(200);
            Check(await PlaybackStartsAsync() == started, "Play started its older target after the viewer chose an episode.");
            fixture.Transport.HeldEpisodeRelease.TrySetResult();
            await chosen;
            await Until(() => page.ViewModel.Item?.ContentId == "series-single" && RailItems(page) == 1,
                "season link opens the single-season series screen");
            Check(Field<ScrollViewer>(page, "_seriesPillsScroll").Visibility == Visibility.Collapsed, "Single season shows redundant pills.");
            await Until(() => ((TextBlock)page.FindName("TitleText")).Text == "A Single Season"
                && Find<EpisodeCardCaption>(page, "EpisodeCardCaption") != null, "single-season hero and episode card");
            Program.Log("Series screen fixture is capturing the mounted single-season screen.");
            await MediaParityNativeFixture.CaptureAsync(frame, "series-single-season-narrow.png");
            await VerifyLegacyPlaybackAsync(page, fixture);
            fixture.Transport.SingleSeasonChanged = true;
            typeof(ItemDetailPage).GetMethod("OnSeriesEvent", Private)!.Invoke(page,
                ["catalog", "catalog.item.changed", JsonSerializer.SerializeToElement(new { content_id = "series-single" })]);
            await Until(() => page.ViewModel.Seasons.Count == 2 && Pills(page).Children.Count == 2, "realtime season change updates the rail and view model");
            await Until(() => ((TextBlock)page.FindName("PlayButtonText")).Text.Contains("S02E01"), "realtime season change updates the playback label");
            Check(((MenuFlyout)page.FindName("MoreFlyout")).Items.OfType<MenuFlyoutItem>().Any(item => item.Text == "Shuffle")
                && Field<ContentControl>(page, "_seriesEpisodeOrderSummary").Visibility == Visibility.Visible,
                "A realtime season change did not update Shuffle or preserve Episode Order.");
            await VerifyStartPartyTargetAsync(page, "single-e2");
            Program.Log("PASS: season retry and realtime changes update playback, Start Party, Shuffle, and Episode Order.");
            async Task<ItemDetailPage> OpenDatedRouteAsync(string id)
            {
                var wire = fixture.Transport;
                var seasons = Volatile.Read(ref wire.DatedSeasonReads);
                var episodes = Volatile.Read(ref wire.DatedEpisodeReads);
                frame.Navigate(typeof(ItemDetailPage), id, PageTransitionHelper.ForPageChange());
                var opened = (ItemDetailPage)frame.Content;
                await Until(() => opened.ViewModel.Item?.ContentId == id && RailItems(opened) == 2,
                    $"{id} playable episode and folded missing run");
                Check(opened.ViewModel.Item?.UserState != null, $"{id} must include profile state.");
                await Task.Delay(1300); // Let the one-second rail refresh timer fire if incorrectly queued.
                Check(Volatile.Read(ref wire.DatedSeasonReads) == seasons + 1 && Volatile.Read(ref wire.DatedEpisodeReads) == episodes + 1,
                    $"Opening {id} should read seasons and episodes exactly once.");
                return opened;
            }
            await OpenDatedRouteAsync("dated-e1");
            page = await OpenDatedRouteAsync("series-dates");
            StackPanel? datedStack = null;
            await Until(() => (datedStack = Find<StackPanel>(page, "SeriesMissingStack")) != null, "air-date series folded run");
            var dates = new[] { DateTime.Today.AddDays(-8), DateTime.Today.AddDays(-2) };
            var expected = dates.Select(date => DateTimeDisplay.EpisodeAirDate("air_date",
                date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture))!).ToArray();
            Check(Descendants<TextBlock>(datedStack!).Any(text => text.Text.Contains('\u2013')
                && expected.All(day => text.Text.Contains(day, StringComparison.Ordinal))),
                "The air-date stack caption should span its earliest and latest dates.");
            await (Task)switchDetail.Invoke(page, ["dated-e1", null, null])!;
            await Until(() => page.ViewModel.Item?.ContentId == "dated-e1" && ((TextBlock)page.FindName("TitleText")).Text == "A dated episode",
                "air-date episode title omits the redundant date prefix");
            await MediaParityNativeFixture.CaptureAsync(frame, "series-episode-air-date-narrow.png");
            Program.Log("PASS: a postponed date-labelled episode uses the chronological stack endpoints.");
            await VerifyReconnectAndSeasonPanelAsync(frame, fixture);
            await VerifyNewestChoiceWinsAsync(frame, fixture);
            await VerifyOwnedHistoryAsync(host, frame, fixture);
            await VerifyTextSizeAsync(frame, fixture);
            await VerifyPartyFollowsNewestChoiceAsync(frame, fixture);
            await VerifyWatchedRailRefreshAsync(frame, fixture);
            await VerifyPlaybackInventoryAsync(frame, fixture);
            await VerifyRailRefreshAsync(frame, fixture);
            await VerifyRemoteWatchedChangeAsync(frame, fixture);
            await VerifyOutOfLibraryPartyAsync(frame, fixture);
            Program.Log("PASS: shared series screen, season deep link, virtualized 50-card ranges, in-place episode, single season, missing stack, upcoming card and narrow season details.");
        }
        finally
        {
            frame.Navigate(typeof(Page), null, PageTransitionHelper.ForPageChange());
            frame.BackStack.Clear();
            frame.ForwardStack.Clear();
            host.Children.Remove(frame);
            await Task.Delay(100);
            servicesField.SetValue(null, original);
        }
    }

    private static async Task VerifyProtectedStillAsync(ItemDetailPage page, MediaItemDetail parent, Services fixture)
    {
        var preferences = (EpisodeSpoilerPreferences)fixture.GetService(typeof(EpisodeSpoilerPreferences))!;
        await preferences.EnsureLoadedAsync();
        var hide = typeof(EpisodeSpoilerPreferences).GetField("_hideImages", Private)!;
        var previous = preferences.HideImages;
        var url = parent.BackdropUrl;
        var episode = page.ViewModel.Item!;
        var art = (BackdropImage)page.FindName("BackdropImage");
        var load = typeof(ItemDetailPage).GetMethod("LoadSeriesHeroBackdrop", Private)!;
        void Paint() => load.Invoke(page, [episode, Field<CancellationTokenSource>(page, "_imageCts").Token]);
        try
        {
            hide.SetValue(preferences, true);
            foreach (var fallback in new[] { null, "https://series-native-fixture.invalid/art/broken.png" })
            {
                parent.BackdropUrl = fallback;
                episode.UserData!.Played = true;
                Paint();
                await Until(() => art.Source != null && typeof(ItemDetailPage).GetField("_renderedSeriesBackdrop", Private)!
                    .GetValue(page) is ValueTuple<string, string> key && key.Item1 == episode.ContentId, "watched still visible");
                var still = art.Source;
                episode.UserData.Played = false;
                Paint();
                Check(!ReferenceEquals(art.Source, still), "A prohibited still remained while parent artwork was missing or failing.");
            }
        }
        finally
        {
            parent.BackdropUrl = url;
            episode.UserData!.Played = true;
            hide.SetValue(preferences, previous);
        }
    }

    private static async Task VerifyWatchedRailRefreshAsync(Frame frame, Services fixture)
    {
        var wire = fixture.Transport;
        var api = (CatalogApi)fixture.GetService(typeof(CatalogApi))!;
        var snapshot = wire.RailSnapshot = new Wire.Held();
        frame.Width = 1200;
        frame.Navigate(typeof(ItemDetailPage), new ItemDetailNavigationArgs("e1", 73), PageTransitionHelper.ForPageChange());
        var page = (ItemDetailPage)frame.Content;
        await Until(() => snapshot.Entered.Task.IsCompleted, "pre-mark episode response held");
        var reads = Volatile.Read(ref wire.FirstSeasonEpisodeReads);
        wire.WatchedCount = 55;
        WeakReferenceMessenger.Default.Send(new MediaSurfaceChanged(MediaSurfaceChangeKind.WatchedMarked, "season-1", context: api.CaptureContext()));
        snapshot.Release.TrySetResult();
        wire.RailSnapshot = null;
        var repeater = Field<ItemsRepeater>(page, "_seriesRepeater");
        var rail = Field<ScrollViewer>(page, "_seriesRail");
        var progress = Field<TextBlock>(page, "_seriesWatchedProgress");
        await Until(() => Volatile.Read(ref wire.FirstSeasonEpisodeReads) > reads && RailItems(page) == 50
            && ((SeriesEpisodeCard[])repeater.ItemsSource).All(card => card.Episode.UserData?.Played == true)
            && Field<CancellationTokenSource>(page, "_seriesPlaybackRead") == null && Field<string>(page, "_seriesRevealKey") == null
            && rail.ScrollableWidth > 0 && repeater.TryGetElement(0) is FrameworkElement { ActualWidth: > 0 },
            "season mark during the first load refreshes the stale episode response");
        var marked = progress.Text;

        // Realize a later card without any wheel or arrow input, then give it keyboard focus as Tab does.
        var stride = ((FrameworkElement)repeater.TryGetElement(0)).ActualWidth + ((StackLayout)repeater.Layout).Spacing;
        rail.ChangeView(6 * stride, null, null, disableAnimation: true);
        Button? Eighth() => Descendants<Button>(repeater).FirstOrDefault(button => Equals(button.Tag, "e8"));
        await Until(() => rail.HorizontalOffset > 0 && Eighth() is { IsLoaded: true }, "later episode realized");
        Check(Eighth()!.Focus(FocusState.Keyboard), "Could not focus the later episode with the keyboard.");
        var offset = rail.HorizontalOffset;
        wire.WatchedCount = 54;
        WeakReferenceMessenger.Default.Send(new MediaSurfaceChanged(MediaSurfaceChangeKind.WatchedCleared, "e3", context: api.CaptureContext()));
        await Until(() => progress.Text != marked
            && ((SeriesEpisodeCard[])repeater.ItemsSource)[2].Episode.UserData?.Played == false
            && Field<CancellationTokenSource>(page, "_seriesPlaybackRead") == null
            && Eighth()?.FocusState == FocusState.Keyboard && Math.Abs(rail.HorizontalOffset - offset) < 1,
            "watched and playback refreshes preserve the browsed offset and keyboard focus");
        wire.WatchedCount = 1;
    }

    /// <summary>
    /// The rail reads which episodes another library can play apart from its own rows. That answer must outlive a
    /// refresh of the rail, a failed refresh of the answer itself, and a first failure must say what can be retried.
    /// </summary>
    private static async Task VerifyPlaybackInventoryAsync(Frame frame, Services fixture)
    {
        var failures = new List<string>();
        var wire = fixture.Transport;
        wire.FailPlaybackInventory = true;
        frame.Width = 1200;
        frame.Navigate(typeof(ItemDetailPage), new ItemDetailNavigationArgs("series-long", 73), PageTransitionHelper.ForPageChange());
        var page = (ItemDetailPage)frame.Content;
        await Until(() => RailItems(page) == 50 && wire.PlaybackInventoryReads > 0, "rail beside a failing playback read");
        var repeater = Field<ItemsRepeater>(page, "_seriesRepeater");
        var retry = Field<Button>(page, "_seriesRetry");
        var status = Field<TextBlock>(page, "_seriesRailStatus");
        FrameworkElement? FirstCard() => repeater.TryGetElement(0) is FrameworkElement cell
            && Descendants<Button>(cell).Any(button => Equals(button.Tag, "e1")) ? cell : null;
        bool Playable() => FirstCard() is { } card && Descendants<Button>(card).Any(button => button.Content is FontIcon { Glyph: "\uE768" });
        bool ReadSettled() => typeof(ItemDetailPage).GetField("_seriesPlaybackRead", Private)!.GetValue(page) == null;
        await Until(() => ReadSettled() && FirstCard() != null, "failed playback read settles");
        Check(!Playable(), "The fixture's first card must have no file in its own library.");
        // The web page keeps this to the open season panel, with the reason beside the button.
        if (retry.Visibility == Visibility.Visible) failures.Add("A failed optional playback read put a button without a reason above a loaded rail.");
        Invoke(Field<Button>(page, "_seriesMore"));
        await Until(() => Field<Border>(page, "_seriesSeasonPanel").Visibility == Visibility.Visible, "season panel opens");
        if (retry.Visibility != Visibility.Visible || status.Visibility != Visibility.Visible || status.Text.Length == 0)
            failures.Add("The open season panel did not offer the failed playback read with its reason.");
        await MediaParityNativeFixture.CaptureAsync(Field<StackPanel>(page, "_seriesNavigationPanel"), "series-playback-retry-wide.png");

        // The first episode, which is watched, plays only from another library; the season's next target is the second.
        await Until(() => Field<ItemDetailPage>(page, "_embeddedSeasonPage")?.ViewModel.Item?.ContentId == "season-1", "season panel content");
        var season = Field<ItemDetailPage>(page, "_embeddedSeasonPage");
        await Until(() => season.ViewModel.EpisodesSeasonContentId == "season-1", "season panel episodes");
        bool PlayOffered() => ((FrameworkElement)season.FindName("SplitPlayButton")).Visibility == Visibility.Visible;
        if (PlayOffered()) failures.Add("The season panel offered Play First Episode while a failed read left that episode unknown.");
        if (await PanelPartyTargetAsync(season) is { } guessed) failures.Add("After the failed read the season panel's party proposed " + guessed + ".");
        await MediaParityNativeFixture.CaptureAsync(Field<Border>(page, "_seriesSeasonPanel"), "series-season-panel-failed-wide.png");
        wire.FailPlaybackInventory = false;
        var pending = wire.PlaybackInventory = new Wire.Held();
        Invoke(retry);
        await pending.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (PlayOffered()) failures.Add("The season panel offered Play First Episode before it knew which episode that is.");
        await MediaParityNativeFixture.CaptureAsync(Field<Border>(page, "_seriesSeasonPanel"), "series-season-panel-pending-wide.png");
        var proposed = await PanelPartyTargetAsync(season, async (_, choice) =>
        {
            var initial = SelectedPartyEpisode(choice);
            if (initial != null) failures.Add("While the read was pending the season panel's party proposed " + initial + ".");
            wire.PlaybackInventory = null;
            pending.Release.TrySetResult();
            await Until(() => ReadSettled() && Playable(), "playback inventory arrives behind the party sheet");
            await Task.Delay(100);
        });
        if (proposed != "e2") failures.Add("The arrived inventory left the party's episode at " + (proposed ?? "none") + " instead of the first unwatched one.");
        var first = await (Task<string?>)typeof(ItemDetailPage).GetMethod("ResolvePlayableContentIdForPlaybackAsync", Private)!.Invoke(season, null)!;
        if (!PlayOffered() || first != "e1") failures.Add("Play First Episode would start " + (first ?? "nothing") + ".");
        await MediaParityNativeFixture.CaptureAsync(Field<Border>(page, "_seriesSeasonPanel"), "series-season-panel-loaded-wide.png");
        await Until(() => Playable() && retry.Visibility == Visibility.Collapsed && status.Visibility == Visibility.Collapsed,
            "retry restores Quick Play and withdraws the notice");
        var picked = await PanelPartyTargetAsync(season, async (_, choice) =>
        {
            Check(SelectedPartyEpisode(choice) == "e2", "The loaded season did not propose its first unwatched episode.");
            wire.AllUnreadable = true;
            await RefreshRailAsync("season-1");
            await Until(() => ReadSettled() && !PlayOffered(), "no playable episode remains");
            Check(SelectedPartyEpisode(choice) == null, "The party retained an unavailable automatic target.");
            choice.SelectedIndex = 3;
            wire.AllUnreadable = false;
            await RefreshRailAsync("season-1");
            await Until(() => ReadSettled() && PlayOffered(), "the automatic target returns");
        });
        Check(picked == "e4", "The returning default replaced the host's explicit episode choice.");
        Invoke(Field<Button>(page, "_seriesMore"));

        async Task RefreshRailAsync(string content)
        {
            var slice = repeater.ItemsSource;
            typeof(ItemDetailPage).GetMethod("OnSeriesEvent", Private)!.Invoke(page,
                ["catalog", "catalog.item.changed", JsonSerializer.SerializeToElement(new { content_id = content })]);
            await Until(() => !ReferenceEquals(repeater.ItemsSource, slice) && FirstCard() is { ActualWidth: > 0 }, "rail refreshed with new cards");
        }
        var held = wire.PlaybackInventory = new Wire.Held();
        await RefreshRailAsync("season-1");
        await held.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (!Playable()) failures.Add("A rail refresh removed Quick Play until the playback read answered again.");
        wire.FailPlaybackInventory = true;
        held.Release.TrySetResult();
        wire.PlaybackInventory = null;
        await Until(() => ReadSettled() && FirstCard() != null, "failed playback refresh settles");
        if (!Playable()) failures.Add("A failed playback refresh removed Quick Play that already worked.");

        // The library's own rows stay the newest word on their files while the inventory cannot be read again.
        FrameworkElement? SecondCard() => repeater.TryGetElement(1) is FrameworkElement cell
            && Descendants<Button>(cell).Any(button => Equals(button.Tag, "e2")) ? cell : null;
        async Task<(bool Plays, bool Damaged)> SecondAfterRefreshAsync(int unreadable, bool failInventory)
        {
            wire.UnreadableEpisode = unreadable;
            wire.FailPlaybackInventory = failInventory;
            await RefreshRailAsync("season-1");
            await Until(() => ReadSettled() && FirstCard() != null && SecondCard() != null, "second card after a refresh");
            return (Descendants<Button>(SecondCard()!).Any(button => button.Content is FontIcon { Glyph: "\uE768" }),
                Find<EpisodeCardCaption>(SecondCard()!, "EpisodeCardCaption")!.Presentation.ShowUnreadable);
        }
        if (await SecondAfterRefreshAsync(unreadable: 2, failInventory: true) != (false, true) || !Playable())
            failures.Add("A file that became unreadable kept Quick Play and no warning after a failed playback refresh.");
        await SecondAfterRefreshAsync(unreadable: 2, failInventory: false);
        if (await SecondAfterRefreshAsync(unreadable: 0, failInventory: true) != (true, false))
            failures.Add("A file that became readable again stayed unplayable after a failed playback refresh.");
        wire.FailPlaybackInventory = false;

        // Keyboard focus on a part of a multi-episode video stays there while the rows behind it refresh.
        await (Task)typeof(ItemDetailPage).GetMethod("SwitchSeriesDetailAsync", Private)!.Invoke(page, ["e1", null, null])!;
        var tabs = (Panel)page.FindName("EpisodePartsTabs");
        await Until(() => page.ViewModel.Item?.ContentId == "e1" && tabs.Children.Count == 2 && ((Control)tabs.Children[1]).IsLoaded, "episode part tabs");
        typeof(ItemDetailPage).GetMethod("SelectEpisodePart", Private)!.Invoke(page, [1]);
        var tab = (Control)tabs.Children[1];
        Check(tab.Focus(FocusState.Keyboard), "Could not focus an episode part with the keyboard.");
        var scroll = (ScrollViewer)page.FindName("ContentScroll");
        scroll.ChangeView(null, 60, null, disableAnimation: true);
        await Until(() => Math.Abs(scroll.VerticalOffset - 60) < 1, "page scrolled below the episode parts");
        await RefreshRailAsync("season-1");
        await Task.Delay(300);
        if (!ReferenceEquals(FocusManager.GetFocusedElement(page.XamlRoot), tabs.Children[1]))
            failures.Add("A rail refresh took keyboard focus away from the selected episode part.");
        if (Math.Abs(scroll.VerticalOffset - 60) >= 1) failures.Add("A rail refresh scrolled the page back to the episode parts.");

        // The notice does not wait for the unavailable episodes, which are read beside it.
        wire.FailPlaybackInventory = true;
        var unavailable = wire.UnavailableRead = new Wire.Held();
        frame.Navigate(typeof(ItemDetailPage), new ItemDetailNavigationArgs("series-long", 73), PageTransitionHelper.ForPageChange());
        page = (ItemDetailPage)frame.Content;
        await Until(() => unavailable.Entered.Task.IsCompleted && RailItems(page) == 50 && ReadSettled(), "failed playback read beside a held one");
        Invoke(Field<Button>(page, "_seriesMore"));
        await Until(() => Field<Button>(page, "_seriesRetry").Visibility == Visibility.Visible, "playback retry in the opened panel");
        if (Field<TextBlock>(page, "_seriesRailStatus").Visibility != Visibility.Visible)
            failures.Add("The playback retry had no reason beside it while another read was outstanding.");
        await MediaParityNativeFixture.CaptureAsync(Field<StackPanel>(page, "_seriesNavigationPanel"), "series-playback-retry-held-wide.png");
        wire.UnavailableRead = null;
        unavailable.Release.TrySetResult();
        wire.FailPlaybackInventory = false;

        Check(failures.Count == 0, string.Join(" | ", failures));
        Program.Log("PASS: Quick Play and the season panel follow the playback inventory while it is pending, failed, loaded and out of date.");
    }

    private static string? SelectedPartyEpisode(ComboBox choice)
        => (choice.SelectedItem as ComboBoxItem)?.Tag is Episode episode ? episode.ContentId : null;

    /// <summary>The episode the season panel's party sheet proposes, after <paramref name="open"/> ran beside the open sheet.</summary>
    private static async Task<string?> PanelPartyTargetAsync(ItemDetailPage season, Func<ContentDialog, ComboBox, Task>? open = null)
    {
        var opening = (Task)typeof(ItemDetailPage).GetMethod("ShowStartPartyAsync", Private)!.Invoke(season, null)!;
        ContentDialog? dialog = null;
        await Until(() => NativeDialogs.IsRealized(dialog = VisualTreeHelper.GetOpenPopupsForXamlRoot(season.XamlRoot).Select(popup => popup.Child)
            .OfType<DependencyObject>().SelectMany(Descendants<ContentDialog>).FirstOrDefault()), "season panel party sheet");
        try
        {
            var choice = Descendants<ComboBox>(dialog!).First();
            if (open != null) await open(dialog!, choice);
            return SelectedPartyEpisode(choice);
        }
        finally { dialog!.Hide(); await opening; }
    }

    private static async Task VerifyOutOfLibraryPartyAsync(Frame frame, Services fixture)
    {
        var wire = fixture.Transport;
        fixture.SelectProfile();
        wire.WatchedCount = 1;
        wire.NoScopedFiles = true;
        var pending = wire.PlaybackInventory = new Wire.Held();
        frame.Navigate(typeof(ItemDetailPage), new ItemDetailNavigationArgs("series-long", 73), PageTransitionHelper.ForPageChange());
        var page = (ItemDetailPage)frame.Content;
        await Until(() => RailItems(page) == 50 && pending.Entered.Task.IsCompleted && Field<Button>(page, "_seriesMore").IsEnabled,
            "season held entirely by another library");
        Invoke(Field<Button>(page, "_seriesMore"));
        await Until(() => Field<ItemDetailPage>(page, "_embeddedSeasonPage") is { IsLoaded: true } panel
            && panel.ViewModel.EpisodesSeasonContentId == "season-1" && ((MenuFlyout)panel.FindName("MoreFlyout")).Items.Count > 0,
            "empty scoped season panel");
        var season = Field<ItemDetailPage>(page, "_embeddedSeasonPage");
        var retry = Field<Button>(page, "_seriesRetry");
        bool PlayOffered() => ((FrameworkElement)season.FindName("SplitPlayButton")).Visibility == Visibility.Visible;
        Task<string?> PlayTarget() => (Task<string?>)typeof(ItemDetailPage).GetMethod("ResolvePlayableContentIdForPlaybackAsync", Private)!.Invoke(season, null)!;
        async Task CheckUnresolvedAsync(string state)
        {
            Check(!PlayOffered() && await PlayTarget() == null, $"Play guessed an episode with {state} inventory.");
            Check(((MenuFlyout)season.FindName("MoreFlyout")).Items.OfType<MenuFlyoutItem>().Any(item => item.Text == "Shuffle"),
                $"Shuffle ignored the season's episode count with {state} inventory.");
            Check(await PanelPartyTargetAsync(season) == null, $"Start Party guessed an episode with {state} inventory.");
        }
        Check(season.ViewModel.Episodes.Count == 55 && season.ViewModel.Episodes.All(row => row.Files.Count == 0), "Expected only empty scoped rows.");
        await CheckUnresolvedAsync("pending");
        wire.FailPlaybackInventory = true;
        pending.Release.TrySetResult();
        await Until(() => retry.Visibility == Visibility.Visible, "unscoped inventory failure");
        await CheckUnresolvedAsync("failed");

        wire.FailPlaybackInventory = false;
        var inventory = wire.PlaybackInventory = new Wire.Held();
        Invoke(retry);
        await inventory.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var policy = wire.PartyPolicy = new Wire.Held();
        var sheet = PanelPartyTargetAsync(season, async (dialog, choice) =>
        {
            Check(SelectedPartyEpisode(choice) == "e2", "The party missed the inventory delivered during the guest policy read.");
            using var realtime = new RealtimeMediaStateRefresh(fixture.Client, action => frame.DispatcherQueue.TryEnqueue(() => action()));
            wire.WatchedCount = 2;
            realtime.ReceiveRealtime("user_state", "user_state.changed", JsonSerializer.SerializeToElement(new
            {
                profile_id = Services.ProfileId, content_id = "e2", series_id = "series-long", change = "watched",
            }));
            await Until(() => SelectedPartyEpisode(choice) == "e3", "the open party follows the new first unwatched episode");
            wire.HoldRoomCreation().Release.TrySetResult();
            var staging = wire.Staging = new Wire.Held();
            Invoke(Descendants<Button>(dialog).Single(button => button.Name == "PrimaryButton"));
            await staging.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            // Retire the fixture before the reply so no room is remembered or opened on this PC.
            fixture.RetireAccess();
            staging.Release.TrySetResult();
            await Until(() => dialog.IsPrimaryButtonEnabled, "room staging settled");
            Check(wire.StagedContentId == "e3", "The room did not stage the updated automatic selection.");
        });
        await policy.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        wire.PlaybackInventory = null;
        inventory.Release.TrySetResult();
        await Until(PlayOffered, "Play restored before the policy read finishes");
        Check(await PlayTarget() == "e1", "The loaded season did not play its first episode.");
        policy.Release.TrySetResult();
        await sheet;
        wire.PartyPolicy = wire.Staging = null;
        wire.NoScopedFiles = false;
        wire.WatchedCount = 1;
        Program.Log("PASS: an out-of-library season waits for inventory and stages the current first unwatched episode.");
    }

    /// <summary>Another device marks a sibling of the open episode; only the socket says so.</summary>
    private static async Task VerifyRemoteWatchedChangeAsync(Frame frame, Services fixture)
    {
        var wire = fixture.Transport;
        wire.LateMissing = null;
        wire.WatchedCount = 54;
        fixture.SelectProfile();
        using var realtime = new RealtimeMediaStateRefresh(fixture.Client, action => frame.DispatcherQueue.TryEnqueue(() => action()));
        frame.Width = 1200;
        frame.Navigate(typeof(ItemDetailPage), new ItemDetailNavigationArgs("e1", 73), PageTransitionHelper.ForPageChange());
        var page = (ItemDetailPage)frame.Content;
        bool Watched(int index) => ((SeriesEpisodeCard[])Field<ItemsRepeater>(page, "_seriesRepeater").ItemsSource)[index].Episode.UserData?.Played == true;
        await Until(() => page.ViewModel.Item?.ContentId == "e1" && RailItems(page) == 50 && !Watched(2), "episode beside an unwatched sibling");
        var repeater = Field<ItemsRepeater>(page, "_seriesRepeater");
        await Task.Delay(1300); // Nothing of the opening itself may still be queued.
        void Event(string id, string series, string change) => realtime.ReceiveRealtime("user_state", "user_state.changed",
            JsonSerializer.SerializeToElement(new { profile_id = Services.ProfileId, content_id = id, series_id = series, change }));

        var reads = Volatile.Read(ref wire.FirstSeasonEpisodeReads);
        // Sent apart: one batch names its items and series, not which belongs to which.
        foreach (var (id, series, change) in new[] { ("elsewhere", "another-series", "watched"), ("e3", "series-long", "favorite") })
        {
            Event(id, series, change);
            await Task.Delay(2500);
        }
        Check(Volatile.Read(ref wire.FirstSeasonEpisodeReads) == reads, "Changes that cannot alter the rail made it read again.");

        var progress = Field<TextBlock>(page, "_seriesWatchedProgress").Text;
        wire.WatchedCount = 55;
        Event("e3", "series-long", "watched");
        await Until(() => Watched(2) && Field<TextBlock>(page, "_seriesWatchedProgress").Text != progress
            && repeater.TryGetElement(2) is FrameworkElement cell && Find<CardWatchStatusIndicator>(cell, "SeriesEpisodeWatchedCheck") is { Visibility: Visibility.Visible },
            "a sibling watched on another device is marked on the rail");
        await Task.Delay(1300);
        Check(Volatile.Read(ref wire.FirstSeasonEpisodeReads) == reads + 1, "One remote change should read the rail exactly once.");
        wire.WatchedCount = 1;
        Program.Log("PASS: a sibling watched on another device refreshes the open episode's rail once; unrelated changes do not.");
    }

    private static async Task VerifyRailRefreshAsync(Frame frame, Services fixture)
    {
        var wire = fixture.Transport;
        var status = wire.RailStatus = new Wire.Held();
        var poll = wire.RailPoll = new Wire.Held();
        wire.RailTranslationPending = true;
        frame.Navigate(typeof(ItemDetailPage), new ItemDetailNavigationArgs("series-long", 73), PageTransitionHelper.ForPageChange());
        var page = (ItemDetailPage)frame.Content;
        Task Switch(string id) => (Task)typeof(ItemDetailPage).GetMethod("SwitchSeriesDetailAsync", Private)!.Invoke(page, [id, null, null])!;
        await Until(() => status.Entered.Task.IsCompleted && RailItems(page) == 50, "rail translation capability pending");
        var parent = page.ViewModel.Item!;
        await Switch("e1");
        status.Release.TrySetResult();
        var translate = Field<Button>(page, "_seriesTranslateEpisodes");
        await Until(() => translate.IsEnabled && translate.Visibility == Visibility.Visible, "translation button after a same-season switch");
        Invoke(translate);
        await Until(() => poll.Entered.Task.IsCompleted, "accepted translation polling");
        await VerifyProtectedStillAsync(page, parent, fixture);
        await Switch("e1-part");
        wire.RailTranslationPending = false;
        poll.Release.TrySetResult();
        await Until(() => translate.IsEnabled && translate.Visibility == Visibility.Collapsed, "translation finishes after another switch");
        Check(wire.RailPosts == 1, "Switching episodes repeated an accepted translation.");

        Invoke(Field<Button>(page, "_seriesMore"));
        await Until(() => Field<ItemDetailPage>(page, "_embeddedSeasonPage")?.ViewModel.Item?.ContentId == "season-1", "embedded first season");
        var panel = Field<ItemDetailPage>(page, "_embeddedSeasonPage");
        var repeater = Field<ItemsRepeater>(page, "_seriesRepeater");
        var progress = Field<TextBlock>(page, "_seriesWatchedProgress");
        var tabs = (Panel)page.FindName("EpisodePartsTabs");
        wire.WatchedCount = 55;
        wire.SplitParts = true;
        await panel.ViewModel.ToggleWatchedCommand.ExecuteAsync(null);
        await Until(() => page.ViewModel.IsWatched && page.ViewModel.Item?.UserData?.Played == true
            && tabs.Children.Count == 0 && ((HyperlinkButton)page.FindName("EpisodePartOfLink")).Tag == null
            && ((SeriesEpisodeCard[])repeater.ItemsSource).All(card => card.Episode.UserData?.Played == true),
            "season mark updates the linked episode and reloads split rows");
        var marked = progress.Text;
        wire.WatchedCount = 54;
        wire.SplitParts = false;
        var api = (CatalogApi)fixture.GetService(typeof(CatalogApi))!;
        WeakReferenceMessenger.Default.Send(new MediaSurfaceChanged(MediaSurfaceChangeKind.WatchedCleared, "e3", context: api.CaptureContext()));
        await Until(() => tabs.Children.Count == 2 && progress.Text != marked && page.ViewModel.IsWatched
            && ((SeriesEpisodeCard[])repeater.ItemsSource)[2].Episode.UserData?.Played == false,
            "sibling clear updates the count and rejoined row without clearing the open episode");
        Invoke(Field<Button>(page, "_seriesMore"));

        Invoke(Field<Button>(page, "_seriesSearch"));
        await Until(() => NativeDialogs.IsRealized(Field<ContentDialog>(page, "_seriesPicker")), "picker before rail reload");
        var picker = Field<ContentDialog>(page, "_seriesPicker");
        var late = wire.LateMissing = new Wire.Held();
        typeof(ItemDetailPage).GetMethod("OnSeriesEvent", Private)!.Invoke(page,
            ["catalog", "catalog.item.changed", JsonSerializer.SerializeToElement(new { content_id = "season-1" })]);
        await Until(() => late.Entered.Task.IsCompleted && ((SeriesEpisodeCard[])repeater.ItemsSource)[0].Key == "e2",
            "same season replaced under the open picker");
        Find<TextBox>(picker, "SeriesEpisodeSearch")!.Text = "S01E51";
        Button? result = null;
        await Until(() => (result = Descendants<Button>(picker).FirstOrDefault(button => button.Content is string text
            && text.Contains("S01E51") && !text.Contains("Episode"))) != null, "search after reload");
        Invoke(result!);
        await Until(() => page.ViewModel.Item?.ContentId == "e51" && RailItems(page) == 50
            && Find<Border>(repeater, "SelectedSeriesEpisodeOutline") != null, "E51 selected at index 49");
        late.Release.TrySetResult();
        await Until(() => RailItems(page) == 5 && ((SeriesEpisodeCard[])repeater.ItemsSource)[0].Key == "e51"
            && Find<Border>(repeater, "SelectedSeriesEpisodeOutline") != null, "late E1 moves the selection to page two");
    }

    /// <summary>How often the player was asked to start, from its own trace: this fixture has no open media.</summary>
    private static async Task<int> PlaybackStartsAsync()
    {
        await Task.Run(() => typeof(PlayerService).GetMethod("FlushLogs", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, null));
        var trace = Path.Combine(Program.ResultDirectory, "state_trace.txt");
        return File.Exists(trace) ? File.ReadLines(trace).Count(line => line.Contains("PlayAsync called:", StringComparison.Ordinal)) : 0;
    }

    private static async Task VerifyReconnectAndSeasonPanelAsync(Frame frame, Services fixture)
    {
        frame.Width = 1200;
        frame.Navigate(typeof(ItemDetailPage), new ItemDetailNavigationArgs("series-long", 73), PageTransitionHelper.ForPageChange());
        var page = (ItemDetailPage)frame.Content;
        await Until(() => RailItems(page) == 50, "series rail before a reconnect");
        await (Task)typeof(ItemDetailPage).GetMethod("SwitchSeriesDetailAsync", Private)!.Invoke(page, ["e1", null, null])!;
        await Until(() => page.ViewModel.Item?.ContentId == "e1" && RailItems(page) == 50, "episode before a reconnect");
        fixture.Reconnect();
        Invoke(Pills(page).Children.OfType<Button>().Single(button => Equals(button.Content, "Season 2")));
        // Season 2 has one playable card, then the missing run and the upcoming one. Season 1 would show 50.
        await Until(() => page.ViewModel.Item?.ContentId == "series-long" && RailItems(page) == 3, "the season chosen after a reconnect");
        Check(Field<TextBlock>(page, "_seriesTransitionStatus").Visibility == Visibility.Collapsed,
            "A reconnect left the loading label on the series page.");
        Program.Log("PASS: a season chosen after a reconnect opens, and its loading label goes away.");

        fixture.Transport.SeasonTranslationPending = true;
        Invoke(Field<Button>(page, "_seriesMore"));
        await Until(() => Field<Border>(page, "_seriesSeasonPanel").Child is ItemDetailPage opened
            && opened.ViewModel.Item?.ContentId == "season-2", "season panel before a metadata change");
        var season = (ItemDetailPage)Field<Border>(page, "_seriesSeasonPanel").Child;
        string Shown(string name) => ((TextBlock)season.FindName(name)).Text;
        string Overview() => ((ExpandableDescription)season.FindName("OverviewText")).Text;
        await Until(() => Overview() == "A separate season overview.", "season overview before a metadata change");
        fixture.Transport.SeasonOverview = "A corrected season overview.";
        fixture.Metadata.NotifyItemChanged("season-2");
        await Until(() => Overview() == "A corrected season overview.", "open season panel shows the changed overview");
        Check(Shown("TitleText") == "Season 2" && Shown("HeroPosterFallback") == "Season 2"
            && ((FrameworkElement)season.FindName("HeroPosterContainer")).Visibility == Visibility.Visible
            && ((FrameworkElement)season.FindName("TaglineText")).Visibility == Visibility.Collapsed,
            "Refreshing the season panel lost its compact title or poster.");
        await MediaParityNativeFixture.CaptureAsync(Field<Border>(page, "_seriesSeasonPanel"), "series-season-panel-refreshed-wide.png");
        Program.Log("PASS: an open season panel follows a metadata change and keeps its presentation.");
        await Until(() => Volatile.Read(ref fixture.Transport.TranslationStatusReads) > 0, "season description translation options");
        var translationReads = Volatile.Read(ref fixture.Transport.TranslationStatusReads);
        fixture.Reconnect();
        await Until(() => Volatile.Read(ref fixture.Transport.TranslationStatusReads) > translationReads,
            "season description translation options after a reconnect");
        Program.Log("PASS: an open season panel asks for its translation options again after a reconnect.");
    }

    /// <summary>Play and Send to room wait for an old server's episode list; what the viewer chooses meanwhile replaces them.</summary>
    private static async Task VerifyNewestChoiceWinsAsync(Frame frame, Services fixture)
    {
        var wire = fixture.Transport;
        var switchDetail = typeof(ItemDetailPage).GetMethod("SwitchSeriesDetailAsync", Private)!;
        using var room = new WatchTogetherRoomViewModel((PlaybackApi)fixture.GetService(typeof(PlaybackApi))!,
            (SiloApiClient)fixture.GetService(typeof(SiloApiClient))!) { RoomId = "fixture-room", RoomToken = "fixture-proof" };
        foreach (var choice in new[] { "an episode that fails first", "an episode still loading", "a season" })
        {
            var episodes = wire.HoldLegacyEpisodes();
            var chosen = wire.HoldChosenEpisode();
            frame.Navigate(typeof(ItemDetailPage), "series-legacy", PageTransitionHelper.ForPageChange());
            var page = (ItemDetailPage)frame.Content;
            void Pick(string season) => Invoke(Pills(page).Children.OfType<Button>().Single(button => Equals(button.Content, season)));
            await Until(() => episodes.Entered.Task.IsCompleted && page.ViewModel.Seasons.Count == 3, "legacy episode list is held");
            // The server counts Specials as a season; the badge does not.
            var seasons = (TextBlock)page.FindName("SeasonCountText");
            await Until(() => seasons.Text == "2 SEASONS" && ((FrameworkElement)page.FindName("SeasonCountBadge")) is { Visibility: Visibility.Visible, Opacity: 1 },
                "season count without Specials");
            if (choice == "a season")
            {
                // The season choices appear with the first list. Play then waits when its season is chosen again.
                episodes.Release.TrySetResult();
                await Until(() => RailItems(page) == 1, "legacy series with its season choices");
                Check(Pills(page).Children.OfType<Button>().Select(button => button.Content).SequenceEqual(new object[] { "Season 1", "Season 2", "Specials" }),
                    "A season the server marks as specials is named by its number.");
                Pick("Season 2");
                await Until(() => RailItems(page) == 1 && page.ViewModel.Seasons.Count == 3, "another legacy season");
                episodes = wire.HoldLegacyEpisodes();
                Pick("Season 1");
                await Until(() => episodes.Entered.Task.IsCompleted, "the play season's list is held again");
            }
            var starts = await PlaybackStartsAsync();
            var writes = Volatile.Read(ref wire.RoomWrites);
            foreach (var action in new[] { "PlayButton_Click", "PlayFromStart_Click" })
                typeof(ItemDetailPage).GetMethod(action, Private)!.Invoke(page, [page, new RoutedEventArgs()]);
            var sending = (Task)typeof(ItemDetailPage).GetMethod("SendDetailToRoomAsync", Private)!.Invoke(page, [room, null])!;
            Check(!sending.IsCompleted, "Send to room did not wait for the legacy episode list.");
            if (choice == "a season")
            {
                Pick("Season 2");
                episodes.Release.TrySetResult();
                await Until(() => RailItems(page) == 1 && sending.IsCompleted, "season chosen while Play waits");
            }
            else
            {
                var switching = (Task)switchDetail.Invoke(page, ["legacy-chosen", null, null])!;
                await Until(() => chosen.Entered.Task.IsCompleted, "episode chosen while Play waits");
                if (choice == "an episode that fails first")
                {
                    chosen.Release.TrySetResult();
                    await switching;
                    Check(!sending.IsCompleted, "The failed episode ended the wait for the legacy episode list.");
                    episodes.Release.TrySetResult();
                    await Until(() => sending.IsCompleted, "legacy episode list after the failed episode");
                }
                else
                {
                    episodes.Release.TrySetResult();
                    await Until(() => sending.IsCompleted, "legacy episode list before the chosen episode");
                    chosen.Release.TrySetResult();
                    await switching;
                }
                Check(page.ViewModel.Item?.ContentId == "series-legacy", "A failed episode replaced the series.");
            }
            await Task.Delay(200);
            Check(await PlaybackStartsAsync() == starts && Volatile.Read(ref wire.RoomWrites) == writes,
                $"Play or Send to room acted on its older target after the viewer chose {choice}.");
            var target = (Task<string?>)typeof(ItemDetailPage).GetMethod("ResolvePlayableContentIdForPlaybackAsync", Private)!.Invoke(page, null)!;
            Check(await target == "legacy-e1", "The series lost its play target after a replaced Play.");
        }
        Program.Log("PASS: an episode or season chosen while Play or Send to room waits replaces it, also when it fails first.");
    }

    /// <summary>A series visit is one history entry of one person, with episodes, seasons and the return pill switching inside it.</summary>
    private static async Task VerifyOwnedHistoryAsync(StackPanel host, Frame previous, Services fixture)
    {
        string? person = "one";
        var frame = new Frame { Width = 1200, Height = 850 };
        var navigation = new NavigationService { CurrentPerson = () => (true, person), Frame = frame };
        previous.Navigate(typeof(Page), null, PageTransitionHelper.ForPageChange());
        previous.Visibility = Visibility.Collapsed;
        host.Children.Add(frame);
        try
        {
            navigation.Navigate(typeof(Page), "start");
            navigation.Navigate<ItemDetailPage>(new ItemDetailNavigationArgs("series-long", 73));
            var page = (ItemDetailPage)frame.Content;
            await Until(() => RailItems(page) == 50, "series rail under an owned history");
            await (Task)typeof(ItemDetailPage).GetMethod("SwitchSeriesDetailAsync", Private)!.Invoke(page, ["e1", null, null])!;
            await Until(() => page.ViewModel.Item?.ContentId == "e1" && page.ViewModel.LibraryId == null, "unscoped episode under an owned history");
            Check(ReferenceEquals(frame.Content, page) && frame.BackStackDepth == 1 && navigation.CanGoBack
                && !navigation.Navigate<ItemDetailPage>(new ItemDetailNavigationArgs("e1")),
                "An in-place episode added a history entry, closed Back, or was opened twice.");
            await Task.Delay(50);
            navigation.Navigate(typeof(Page), "elsewhere");
            navigation.GoBack();
            page = (ItemDetailPage)frame.Content;
            await Until(() => page.ViewModel.Item?.ContentId == "e1" && page.ViewModel.LibraryId == null && RailItems(page) == 50,
                "Back restores the unscoped episode with its rail");
            Invoke(Field<Button>(page, "_seriesBackToSeries"));
            await Until(() => page.ViewModel.Item?.ContentId == "series-long" && page.ViewModel.LibraryId == 73, "return pill after Back");
            Check(frame.BackStackDepth == 1, "The return pill added a history entry.");
            await Task.Delay(50);
            navigation.GoBack();
            Check(frame.Content is not ItemDetailPage, "Back stopped inside the series instead of leaving it.");
            navigation.GoForwardImmediately();
            page = (ItemDetailPage)frame.Content;
            await Until(() => page.ViewModel.Item?.ContentId == "series-long" && RailItems(page) == 50, "Forward returns to the series");

            // No profile is chosen: Back is closed, but the page on screen still works.
            person = null;
            Check(!navigation.CanGoBack, "Back stayed open without a profile.");
            navigation.GoBack();
            frame.GoBack();
            Check(ReferenceEquals(frame.Content, page), "A closed Back left the series.");
            Invoke(Pills(page).Children.OfType<Button>().Single(button => Equals(button.Content, "Season 2")));
            await Until(() => RailItems(page) == 3, "season choice while Back is closed");
            person = "two";
            navigation.Navigate(typeof(Page), "another person");
            Check(frame.BackStackDepth == 0 && frame.ForwardStack.Count == 0 && !navigation.CanGoBack,
                "Another person can go back to the first person's series.");
            Program.Log("PASS: in-place episodes, the return pill and Back keep one owned history entry, and another person cannot reach it.");
        }
        finally
        {
            navigation.Frame = null;
            host.Children.Remove(frame);
            previous.Visibility = Visibility.Visible;
        }
    }

    private static async Task VerifyTextSizeAsync(Frame frame, Services fixture)
    {
        var style = fixture.Settings.Load();
        var saved = style.UiTextScale;
        try
        {
            style.UiTextScale = "x-large";
            fixture.Settings.Save(style);
            frame.Width = 1200;
            frame.Navigate(typeof(ItemDetailPage), new ItemDetailNavigationArgs("series-long", 73), PageTransitionHelper.ForPageChange());
            var page = (ItemDetailPage)frame.Content;
            await Until(() => RailItems(page) == 50, "series rail at Extra Large text");
            await (Task)typeof(ItemDetailPage).GetMethod("SwitchSeriesDetailAsync", Private)!.Invoke(page, ["e1", null, null])!;
            var title = (TextBlock)page.FindName("TitleText");
            await Until(() => Math.Abs(title.FontSize - 45) < .1, "Extra Large episode title");
            frame.Width = 390;
            await Until(() => page.ActualWidth < 640 && Math.Abs(title.FontSize - 30) < .1, "Extra Large episode title after the window narrows");
            frame.Width = 1200;
            await Until(() => page.ActualWidth > 1024 && Math.Abs(title.FontSize - 45) < .1, "Extra Large episode title after the window widens");
            Check(Math.Abs(Find<TextBlock>(page, "SeriesEpisodesHeading")!.FontSize - 25) < .1, "The episodes heading ignores the text size.");
            await MediaParityNativeFixture.CaptureAsync(frame, "series-episode-extra-large-text-wide.png");
            Program.Log("PASS: the series hero title keeps the profile's text size when the window changes.");
        }
        finally
        {
            style.UiTextScale = saved;
            fixture.Settings.Save(style);
        }
    }

    private static async Task VerifyPartyFollowsNewestChoiceAsync(Frame frame, Services fixture)
    {
        var wire = fixture.Transport;
        var switchDetail = typeof(ItemDetailPage).GetMethod("SwitchSeriesDetailAsync", Private)!;
        frame.Navigate(typeof(ItemDetailPage), new ItemDetailNavigationArgs("series-long", 73), PageTransitionHelper.ForPageChange());
        var page = (ItemDetailPage)frame.Content;
        await Until(() => RailItems(page) == 50, "series rail for the party");
        await (Task)switchDetail.Invoke(page, ["e1", null, null])!;
        await Until(() => page.ViewModel.Item?.ContentId == "e1", "episode for the party");
        ContentDialog? Dialog() => VisualTreeHelper.GetOpenPopupsForXamlRoot(page.XamlRoot).Select(popup => popup.Child)
            .OfType<DependencyObject>().SelectMany(Descendants<ContentDialog>).FirstOrDefault();
        Task StartParty() => (Task)typeof(ItemDetailPage).GetMethod("ShowStartPartyAsync", Private)!.Invoke(page, null)!;
        foreach (var failsFirst in new[] { true, false })
        {
            var party = wire.HoldPartyCapabilities();
            var chosen = wire.HoldChosenEpisode();
            var opening = StartParty();
            await Until(() => party.Entered.Task.IsCompleted, "party capabilities are held");
            var switching = (Task)switchDetail.Invoke(page, ["legacy-chosen", null, null])!;
            await Until(() => chosen.Entered.Task.IsCompleted, "episode chosen while the party opens");
            if (failsFirst) { chosen.Release.TrySetResult(); await switching; }
            party.Release.TrySetResult();
            await Until(() => opening.IsCompleted || Dialog() != null, "party action settles");
            var opened = Dialog();
            opened?.Hide();
            await opening;
            chosen.Release.TrySetResult();
            await switching;
            Check(opened == null, "Start Party opened for the older episode after the viewer chose another.");
        }

        // The chosen episode opens while the room for the confirmed one is being created.
        var creating = wire.HoldRoomCreation();
        var starting = StartParty();
        ContentDialog? dialog = null;
        await Until(() => NativeDialogs.IsRealized(dialog = Dialog()), "Start Party opens for the current episode");
        Invoke(Descendants<Button>(dialog!).Single(button => button.Name == "PrimaryButton"));
        await Until(() => creating.Entered.Task.IsCompleted, "party room is being created");
        await (Task)switchDetail.Invoke(page, ["e1-part", null, null])!;
        await Until(() => page.ViewModel.Item?.ContentId == "e1-part", "another episode opens during room creation");
        var writes = Volatile.Read(ref wire.RoomWrites);
        // Retire the fake account at the notice that follows, so the room is neither remembered on this PC nor opened.
        var noticed = false;
        fixture.ToastRequested = () => { noticed = true; fixture.RetireAccess(); };
        creating.Release.TrySetResult();
        await Until(() => noticed, "the party reports that its title was not queued");
        await Task.Delay(100);
        fixture.ToastRequested = null;
        Check(Volatile.Read(ref wire.RoomWrites) == writes, "Start Party staged a title after the page moved to another episode.");
        dialog!.Hide();
        await starting;
        Program.Log("PASS: Start Party follows the newest episode choice before it opens and before it stages.");
    }

    private static async Task VerifyLegacyPlaybackAsync(ItemDetailPage page, Services fixture)
    {
        await Until(() => ((Button)page.FindName("PrimaryPlayButton")).IsEnabled
            && ((TextBlock)page.FindName("PlayButtonText")).Text.Contains("S01E01"), "legacy series play action");
        Check(!page.ViewModel.Item!.HasAuthoritativePlayTarget && page.ViewModel.EpisodesSeasonContentId == null,
            "Legacy playback fixture must resolve through the routed rail.");
        var target = (Task<string?>)typeof(ItemDetailPage).GetMethod("ResolvePlayableContentIdForPlaybackAsync", Private)!.Invoke(page, null)!;
        Check(await target == "single-e1", "A routed legacy series did not resolve its first playable episode.");
        EpisodeQuickPlayNativeFixture.EnsureNativeResolver();
        using var mpv = new MpvPlayer();
        mpv.Initialize(16, 16);
        mpv.SetProperty("ao", "null");
        var nativePlayer = typeof(PlayerService).GetField("_mpv", Private)!;
        nativePlayer.SetValue(fixture.Player, mpv);
        var flushPlaybackLogs = typeof(PlayerService).GetMethod("FlushLogs", BindingFlags.Static | BindingFlags.NonPublic)!;
        var wire = fixture.Transport;
        try
        {
            foreach (var (action, restart) in new[] { ("PlayButton_Click", false), ("PlayFromStart_Click", true) })
            {
                var reads = wire.LegacyWatchReads;
                typeof(ItemDetailPage).GetMethod(action, Private)!.Invoke(page, [page, new RoutedEventArgs()]);
                await Until(() => Volatile.Read(ref wire.LegacyWatchReads) > reads, action + " reaches the selected episode's watch endpoint");
                await Until(() => !fixture.Player.IsLoading, action + " completes the fixture's rejected watch");
                await Task.Run(() => flushPlaybackLogs.Invoke(null, null));
                var trace = File.ReadAllText(Path.Combine(Program.ResultDirectory, "state_trace.txt"));
                Check(trace.Contains($"PlayAsync called: contentId=single-e1 fromStart={restart}", StringComparison.Ordinal),
                    action + " did not preserve whether to restart the selected episode.");
            }
        }
        finally { nativePlayer.SetValue(fixture.Player, null); }
        await VerifyStartPartyTargetAsync(page, "single-e1");
        Program.Log("PASS: routed old-server Play, Play from start, and Start Party use the legacy rail target.");
    }

    private static async Task VerifyStartPartyTargetAsync(ItemDetailPage page, string target)
    {
        var opening = (Task)typeof(ItemDetailPage).GetMethod("ShowStartPartyAsync", Private)!.Invoke(page, null)!;
        ContentDialog? dialog = null;
        await Until(() => NativeDialogs.IsRealized(dialog = VisualTreeHelper.GetOpenPopupsForXamlRoot(page.XamlRoot).Select(popup => popup.Child)
            .OfType<DependencyObject>().SelectMany(Descendants<ContentDialog>).FirstOrDefault()), "legacy Start Party dialog");
        var choice = Descendants<ComboBox>(dialog!).First().SelectedItem as ComboBoxItem;
        Check(choice?.Tag is Episode episode && episode.ContentId == target, "Legacy Start Party did not select the current playback episode.");
        dialog!.Hide();
        await opening;
    }

    private static T Field<T>(ItemDetailPage page, string field) where T : class
        => (T)typeof(ItemDetailPage).GetField(field, Private)!.GetValue(page)!;
    private static StackPanel Pills(ItemDetailPage page) => Field<StackPanel>(page, "_seriesPills");
    private static int RailItems(ItemDetailPage page) => Field<ItemsRepeater>(page, "_seriesRepeater")?.ItemsSource is Array items ? items.Length : 0;
    private static T? Find<T>(DependencyObject root, string name) where T : FrameworkElement
        => Descendants<T>(root).FirstOrDefault(element => element.Name == name);
    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T element) yield return element;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var child in Descendants<T>(VisualTreeHelper.GetChild(root, i))) yield return child;
    }
    private static void Invoke(FrameworkElement button)
        => ((IInvokeProvider)FrameworkElementAutomationPeer.CreatePeerForElement(button)).Invoke();
    private static async Task Until(Func<bool> condition, string name)
    {
        for (var i = 0; i < 250; i++)
        {
            if (condition()) return;
            await Task.Delay(20);
        }
        throw new InvalidOperationException("Timed out waiting for " + name);
    }
    private static void Check(bool condition, string failure)
    {
        if (!condition) throw new InvalidOperationException(failure);
    }

    private sealed class Services : IServiceProvider, IDisposable
    {
        private readonly IServiceProvider _base;
        private readonly HttpClient _http;
        private readonly SiloApiClient _api;
        private readonly CatalogApi _catalog;
        private readonly SettingsApi _settings;
        private readonly AccessibilityService _accessibility;
        private readonly RequestsApi _requests;
        private readonly PlaybackApi _playback;
        private readonly AuthService _auth;
        private readonly PlayerService _player;
        private readonly EpisodeSpoilerPreferences _spoilers;
        private readonly ItemDetailPrefetchCache _cache;
        private readonly DetailMetadataChangeHub _metadata;
        private readonly EpisodeOrderApi _order;
        private readonly Type _orderActivityType = typeof(SiloPlayer.App).Assembly.GetType("SiloPlayer.Services.EpisodeOrderActivity")!;
        private readonly object _orderActivity;
        internal Wire Transport { get; } = new();
        internal PlayerService Player => _player;
        internal SettingsService Settings { get; } = new(Path.Combine(Program.ResultDirectory, "series-screen-settings"));
        internal ItemDetailPrefetchCache Cache => _cache;
        internal DetailMetadataChangeHub Metadata => _metadata;
        internal Action? ToastRequested { get; set; }
        internal const string ProfileId = "series-fixture-profile";
        internal SiloApiClient Client => _api;
        /// <summary>Realtime changes belong to a profile.</summary>
        internal void SelectProfile() => _api.SetProfile(ProfileId);
        internal void RetireAccess() => _api.InvalidateAccessContext();
        /// <summary>The realtime connection came back: reads retire, the account and its access do not.</summary>
        internal void Reconnect() => Check(_api.TryInvalidateAccessContext(_api.CaptureContext(), out _, transportCatchUp: true),
            "The fixture could not simulate a reconnect.");

        public Services(IServiceProvider original)
        {
            _base = original;
            _http = new(Transport);
            _api = new(_http);
            _api.SetBaseUrl("https://series-native-fixture.invalid");
            _catalog = new(_api);
            _settings = new(_api);
            _requests = new(_api);
            _playback = new(_api);
            _auth = new(_api, new AuthApi(_api));
            _auth.SetCurrentUser(new() { Id = "series-fixture-admin", Role = "admin" });
            _order = new(_api, new MediaMaintenanceApi(_api));
            _orderActivity = Activator.CreateInstance(_orderActivityType, nonPublic: true)!;
            _player = new(_playback, _catalog, _auth, _api,
                Settings, _settings);
            _accessibility = new(Settings, new ThemeService(Settings, _settings));
            _spoilers = new(_settings);
            _cache = new((id, _) => _catalog.GetItemDetailAsync(id));
            _metadata = new(_cache, coalesceWindow: TimeSpan.FromMilliseconds(40));
        }

        public object? GetService(Type type)
        {
            if (type == typeof(ItemDetailViewModel)) return new ItemDetailViewModel(_catalog, _cache);
            if (type == typeof(SiloApiClient)) return _api;
            if (type == typeof(HttpClient)) return _http;
            if (type == typeof(CatalogApi)) return _catalog;
            if (type == typeof(SettingsApi)) return _settings;
            if (type == typeof(AccessibilityService)) return _accessibility;
            if (type == typeof(AuthService)) return _auth;
            if (type == typeof(RequestsApi)) return _requests;
            if (type == typeof(EpisodeOrderApi)) return _order;
            if (type == _orderActivityType) return _orderActivity;
            if (type == typeof(PlaybackApi)) return _playback;
            if (type == typeof(PlayerService)) return _player;
            if (type == typeof(EpisodeSpoilerPreferences)) return _spoilers;
            if (type == typeof(ItemDetailPrefetchCache)) return _cache;
            if (type == typeof(DetailMetadataChangeHub)) return _metadata;
            if (type == typeof(ToastService)) ToastRequested?.Invoke();
            return _base.GetService(type);
        }

        public void Dispose()
        {
            _spoilers.Dispose();
            _player.Dispose();
            _auth.Dispose();
            _http.Dispose();
        }
    }

    private sealed class Wire : HttpMessageHandler
    {
        private const string Catalog = "/api/v2/catalog/items/";
        internal readonly TaskCompletionSource EpisodeArtRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource UnavailableRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource SecondEpisodeEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource SecondEpisodeRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource SecondSeasonEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource SecondSeasonRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource SingleEpisodesEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource SingleEpisodesRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource RequestRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource HeldEpisodeEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource HeldEpisodeRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal volatile string SeasonOverview = "A separate season overview.";
        internal volatile bool SeasonTranslationPending;
        internal volatile Held? RailStatus, RailPoll, LateMissing, RailSnapshot;
        internal volatile bool RailTranslationPending, SplitParts;
        internal int RailPosts;
        internal volatile int WatchedCount = 1;
        internal volatile Held? PartSnapshot;
        internal volatile Held? PlaybackInventory;
        internal volatile bool FailPlaybackInventory, NoScopedFiles, AllUnreadable;
        internal volatile Held? PartyPolicy, Staging;
        internal volatile string? StagedContentId;
        internal volatile int PlaybackInventoryReads;
        internal volatile int UnreadableEpisode;
        internal volatile Held? UnavailableRead;
        internal volatile int PartPosition;
        internal int TranslationStatusReads, RoomWrites;
        /// <summary>A reply that waits until the fixture releases it.</summary>
        internal sealed class Held
        {
            internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal Task PassAsync(CancellationToken ct) { Entered.TrySetResult(); return Release.Task.WaitAsync(ct); }
        }
        private volatile Held? _legacyEpisodes, _chosenEpisode, _partyCapabilities, _roomCreation;
        internal Held HoldLegacyEpisodes() => _legacyEpisodes = new();
        internal Held HoldChosenEpisode() => _chosenEpisode = new();
        internal Held HoldPartyCapabilities() => _partyCapabilities = new();
        internal Held HoldRoomCreation() => _roomCreation = new();
        internal int RequestPosts;
        internal int FirstSeasonEpisodeReads, FirstSeasonUnavailableReads, LegacyWatchReads;
        internal int DatedSeasonReads, DatedEpisodeReads;
        internal int SingleSeasonReads, CapabilityReads, FirstEpisodeDetailReads;
        private int _collectionReads, _similarReads, _titleArtReads;
        internal volatile bool HoldSecondSeason, SingleSeasonChanged;
        internal bool RequestFinished;
        internal (int Collections, int Similar, int TitleArt) SeriesCompanionReads()
            => (Volatile.Read(ref _collectionReads), Volatile.Read(ref _similarReads), Volatile.Read(ref _titleArtReads));
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == Catalog + "series-long/collections")
            {
                Check(request.RequestUri.Query == "?library_id=73", "Series collections used the episode's unscoped library.");
                Interlocked.Increment(ref _collectionReads);
            }
            if (path.EndsWith("/similar/series-long", StringComparison.Ordinal)) Interlocked.Increment(ref _similarReads);
            if (path == "/api/v2/settings/values/effective" && Uri.UnescapeDataString(request.RequestUri.Query).Contains("ui.title_art"))
                Interlocked.Increment(ref _titleArtReads);
            if (path == "/api/v2/settings/values/effective" && request.RequestUri.Query.Contains("watch_party.guest_control_policy")
                && PartyPolicy is { } policy) await policy.PassAsync(ct);
            if (path == Catalog + "e1") Interlocked.Increment(ref FirstEpisodeDetailReads);
            if (path == "/api/v2/catalog/series/series-dates/seasons")
            {
                Interlocked.Increment(ref DatedSeasonReads);
                await Task.Yield(); // Dispatch the initial Item update while the season read is pending.
            }
            if (path == Catalog + "season-dates/episodes") Interlocked.Increment(ref DatedEpisodeReads);
            var partPosition = PartPosition;
            if (path == Catalog + "e1-part" && PartSnapshot is { } snapshot) await snapshot.PassAsync(ct);
            if (path == "/api/v2/capabilities/unavailable-episodes") Interlocked.Increment(ref CapabilityReads);
            if (path == "/api/v2/catalog/series/series-single/seasons" && Interlocked.Increment(ref SingleSeasonReads) == 1)
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{}") };
            if (path.StartsWith("/api/v2/admin/items/", StringComparison.Ordinal) && path.EndsWith("/episode-order", StringComparison.Ordinal)
                && path != "/api/v2/admin/items/series-single/episode-order")
                return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") };
            if (path == Catalog + "season-single/episodes")
            {
                SingleEpisodesEntered.TrySetResult();
                await SingleEpisodesRelease.Task.WaitAsync(ct);
            }
            if (path == "/api/v2/watch/single-e1")
            {
                Interlocked.Increment(ref LegacyWatchReads);
                return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") };
            }
            if (path == "/api/v2/watched/season-1" && request.Method == HttpMethod.Post)
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            if (path == Catalog + "season-1/translate-description" && request.Method == HttpMethod.Post)
            {
                Interlocked.Increment(ref RailPosts);
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            if (path == Catalog + "season-1/episodes")
            {
                Interlocked.Increment(ref FirstSeasonEpisodeReads);
                if (RailPosts > 0 && RailPoll is { } poll) await poll.PassAsync(ct);
            }
            if (path == Catalog + "season-1/unavailable-episodes")
            {
                Interlocked.Increment(ref FirstSeasonUnavailableReads);
                await UnavailableRelease.Task.WaitAsync(ct);
                if (LateMissing is { } late) await late.PassAsync(ct);
                if (UnavailableRead is { } unavailable) await unavailable.PassAsync(ct);
            }
            if (path == Catalog + "e2")
            {
                SecondEpisodeEntered.TrySetResult();
                await SecondEpisodeRelease.Task.WaitAsync(ct);
            }
            if (path == "/api/v2/capabilities/metadata-ai")
            {
                Interlocked.Increment(ref TranslationStatusReads);
                if (RailStatus is { } status) await status.PassAsync(ct);
            }
            if (path == "/api/v2/watch-together/capabilities" && _partyCapabilities is { } party) await party.PassAsync(ct);
            if (path == "/api/v2/watch-together/rooms" && request.Method == HttpMethod.Post && _roomCreation is { } creation)
            {
                await creation.PassAsync(ct);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new
                {
                    room = new { room_id = "fixture-room", code = "ROOM", phase = "lobby" }, room_access_token = "fixture-proof",
                }), Encoding.UTF8, "application/json") };
            }
            if (path.StartsWith("/api/v2/watch-together/rooms/", StringComparison.Ordinal)) Interlocked.Increment(ref RoomWrites);
            if (path == "/api/v2/watch-together/rooms/fixture-room/staged-selection" && request.Method == HttpMethod.Put && Staging is { } staging)
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                StagedContentId = body.RootElement.GetProperty("content_id").GetString();
                await staging.PassAsync(ct);
            }
            if (path is Catalog + "season-legacy/episodes" or "/api/v2/catalog/series/series-legacy/seasons/1/episodes"
                && _legacyEpisodes is { } legacy) await legacy.PassAsync(ct);
            if (path == Catalog + "legacy-chosen")
            {
                if (_chosenEpisode is { } chosen) await chosen.PassAsync(ct);
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{}") };
            }
            if (path == Catalog + "single-held")
            {
                HeldEpisodeEntered.TrySetResult();
                await HeldEpisodeRelease.Task.WaitAsync(ct);
            }
            if (path == Catalog + "season-2/episodes" && HoldSecondSeason)
            {
                SecondSeasonEntered.TrySetResult();
                await SecondSeasonRelease.Task.WaitAsync(ct);
            }
            if (path == "/api/v2/catalog/series/series-long/seasons/1/episodes" && request.RequestUri.Query.Length == 0)
            {
                Interlocked.Increment(ref PlaybackInventoryReads);
                if (PlaybackInventory is { } inventory) await inventory.PassAsync(ct);
                if (FailPlaybackInventory) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{}") };
            }
            if (path == "/art/broken.png") return new HttpResponseMessage(HttpStatusCode.NotFound);
            if (path is "/art/series.png" or "/art/episode.png")
            {
                if (path == "/art/episode.png") await EpisodeArtRelease.Task.WaitAsync(ct);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Convert.FromBase64String(
                    "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==")) };
            }
            if (path == "/api/v2/requests" && request.Method == HttpMethod.Post)
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                Check(body.RootElement.GetProperty("catalog_season_id").GetString() == "season-2",
                    "A season chip submitted a request without its season identity.");
                Interlocked.Increment(ref RequestPosts);
                await RequestRelease.Task.WaitAsync(ct);
                RequestFinished = true;
                return new HttpResponseMessage(HttpStatusCode.Conflict) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
            }
            var today = DateOnly.FromDateTime(DateTime.Today);
            var past = today.AddDays(-4).ToString("yyyy-MM-dd");
            var future = today.AddDays(2).ToString("yyyy-MM-dd");
            var userState = new { played = false, is_favorite = false, in_watchlist = false, not_interested = false };
            object answer = path switch
            {
                Catalog + "series-long" => Series("series-long", "The Long Series", "e1", 2, 56),
                Catalog + "series-single" => new { content_id = "series-single", type = "series", title = "A Single Season",
                    season_count = 1, episode_count = 1, overview = "A series about the discoveries that change an expedition.",
                    first_air_date = "2024-05-01", backdrop_url = "https://series-native-fixture.invalid/art/series.png", user_rating = 3 },
                Catalog + "series-legacy" => new { content_id = "series-legacy", type = "series", title = "An Older Server",
                    season_count = 3, episode_count = 2, user_rating = 3 },
                Catalog + "series-dates" => new { content_id = "series-dates", type = "series", title = "By Air Date",
                    season_count = 1, episode_count = 1, episode_labels = "air_date", user_rating = 3, user_state = userState },
                Catalog + "dated-e1" => new { content_id = "dated-e1", type = "episode", title = "A dated episode", series_id = "series-dates",
                    series_title = "By Air Date", season_number = 1, episode_number = 1, episode_labels = "air_date", air_date = past, user_rating = 3, user_state = userState },
                Catalog + "single-e2" => new { content_id = "single-e2", type = "episode", title = "The next season", series_id = "series-single",
                    season_number = 2, episode_number = 1, user_rating = 3 },
                "/api/v2/capabilities/metadata-ai" when RailStatus != null => new { state = "available", allowed = true, on_view = "button" },
                Catalog + "season-1" => new { content_id = "season-1", type = "season", series_id = "series-long", title = "Provider season title",
                    season_number = 1, overview = SeasonOverview, episode_count = 55, air_date = "2024-05-01", user_rating = 3, play_content_id = "e2" },
                Catalog + "e51" => new { content_id = "e51", type = "episode", title = "Episode 51", series_id = "series-long",
                    series_title = "The Long Series", season_number = 1, episode_number = 51, user_rating = 3 },
                Catalog + "season-2" => SeasonDetail("season-2", "series-long", 2, SeasonOverview, SeasonTranslationPending ? "fr" : null),
                Catalog + "season-single" => SeasonDetail("season-single", "series-single", 1, SeasonOverview),
                Catalog + "e1" => new { content_id = "e1", type = "episode", title = "The first episode", series_id = "series-long",
                    series_title = "The Long Series", season_number = 1, episode_number = 1, overview = "An opening chapter.", air_date = past, user_rating = 3,
                    backdrop_url = "https://series-native-fixture.invalid/art/episode.png", backdrop_is_episode_still = true, user_data = new { played = true } },
                Catalog + "e1-part" => new { content_id = "e1-part", type = "episode", title = "The next part", series_id = "series-long",
                    series_title = "The Long Series", season_number = 1, episode_number = 2, overview = "A different chapter.", user_rating = 3,
                    user_data = new { position_seconds = partPosition } },
                Catalog + "e2x1" => new { content_id = "e2x1", type = "episode", title = "Second season", series_id = "series-long",
                    series_title = "The Long Series", season_number = 2, episode_number = 1, user_rating = 3 },
                "/api/v2/catalog/series/series-long/seasons" => new { items = new[] { Season("season-1", 1, 55), Season("season-2", 2, 1) } },
                "/api/v2/catalog/series/series-single/seasons" => new { items = SingleSeasonChanged
                    ? new[] { Season("season-single", 1, 1), Season("season-single-2", 2, 1) } : new[] { Season("season-single", 1, 1) } },
                "/api/v2/catalog/series/series-legacy/seasons" => new { items = new[] { UnwatchedSeason("season-legacy", 1), UnwatchedSeason("season-legacy-2", 2), UnwatchedSeason("season-legacy-extras", 3, specials: true) } },
                Catalog + "season-legacy/episodes" or "/api/v2/catalog/series/series-legacy/seasons/1/episodes"
                    => new { items = new[] { Episode("legacy-e1", 1, 1, past, false) } },
                Catalog + "season-legacy-2/episodes" or "/api/v2/catalog/series/series-legacy/seasons/2/episodes"
                    => new { items = new[] { Episode("legacy-2e1", 2, 1, past, false) } },
                "/api/v2/catalog/series/series-dates/seasons" => new { items = new[] { Season("season-dates", 1, 1) } },
                "/api/v2/catalog/series/series-long/seasons/1/episodes" when request.RequestUri.Query.Length == 0
                    => new { items = Enumerable.Range(1, 55).Select(number => Episode($"e{number}", 1, number, past, FirstSeasonPlayed(number))) },
                Catalog + "season-1/unavailable-episodes" when LateMissing != null => new { items = new[] { Episode("e1", 1, 1, past, false, false) } },
                Catalog + "season-1/episodes" => new { items = Enumerable.Range(1, 55).Skip(LateMissing == null ? 0 : 1)
                    .Select(number => Episode(SplitParts && number == 2 ? "e1-part" : $"e{number}", 1, number, past,
                        FirstSeasonPlayed(number), playable: !NoScopedFiles && number != 1)) },
                Catalog + "season-2/episodes" => new { items = new[] { Episode("e2x1", 2, 1, past, false) } },
                Catalog + "season-single/episodes" => new { items = new[] { Episode("single-e1", 1, 1, past, false) } },
                Catalog + "season-single-2/episodes" or "/api/v2/catalog/series/series-single/seasons/2/episodes"
                    => new { items = new[] { Episode("single-e2", 2, 1, past, false) } },
                Catalog + "season-dates/episodes" => new { items = new[] { Episode("dated-e1", 1, 1, past, false) } },
                "/api/v2/catalog/series/series-single/seasons/1/episodes" => new { items = new[] { Episode("single-e1", 1, 1, past, false) } },
                "/api/v2/watch-together/capabilities" => new { state = "available", allowed = true, staged_selection = true },
                "/api/v2/libraries/capabilities" => new { episode_ordering = true },
                "/api/v2/admin/items/series-single/episode-order" => new
                {
                    choice = new { provider = "", order_id = "", file_order = "", layout = "seasons" },
                    inherited = true, library_provider = "tvdb", order_name = "", providers = Array.Empty<object>(),
                },
                Catalog + "series-long/collections" => new { items = new[] { new { id = "fixture-collection", source = "library", title = "Fixture Collection" } } },
                "/api/v2/recommendations/similar/series-long" => new { items = new[] { new { content_id = "similar", type = "series", title = "Similar Series" } } },
                "/api/v2/settings/values/effective" => new { settings = new[] { new { key = "ui.title_art", value = false } } },
                Catalog + "season-2/unavailable-episodes" => new { items = Enumerable.Range(2, 5)
                    .Select(number => Episode($"unavailable{number}", 2, number, number == 6 ? future : past, false, playable: false)) },
                Catalog + "season-dates/unavailable-episodes" => new { items = new[] { 4, 8, 2, 5 }
                    .Select((days, index) => Episode($"date-missing-{index}", 1, index + 2, today.AddDays(-days).ToString("yyyy-MM-dd"), false, playable: false)) },
                Catalog + "season-2/request-state" when RequestPosts > 0 => new { state = "requested", season_number = 2, requested_by_viewer = true },
                Catalog + "season-2/request-state" => new { state = "requestable", season_number = 2,
                    request = new { catalog_season_id = "season-2", media_type = "series", tmdb_id = 42, title = "The Long Series", seasons = new[] { 2 } } },
                "/api/v2/capabilities/unavailable-episodes" => new { state = "available" },
                _ when path.Contains("/settings/") => new { settings = Array.Empty<object>() },
                _ => new { items = Array.Empty<object>() },
            };
            var json = JsonSerializer.Serialize(answer);
            if (path == Catalog + "season-1/episodes" && RailSnapshot is { } railSnapshot) await railSnapshot.PassAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
        }

        private static object Series(string id, string title, string target, int seasons, int count)
            => new { content_id = id, type = "series", title, play_content_id = target, play_season_number = 1,
                season_count = seasons, episode_count = count, overview = "A series about the discoveries that change an expedition.",
                user_rating = 3, networks = new[] { "Silo" }, first_air_date = "2024-05-01", last_air_date = "2026-09-01",
                backdrop_url = "https://series-native-fixture.invalid/art/series.png", logo_url = "https://series-native-fixture.invalid/art/series.png" };
        private bool FirstSeasonPlayed(int number) => WatchedCount == 54 ? number != 3 : number <= WatchedCount;
        private object Season(string id, int number, int count) => new { content_id = id, season_number = number,
            episode_count = count, title = "Provider season title", user_data = new { watched_count = id == "season-1" ? WatchedCount : 0 } };
        private static object UnwatchedSeason(string id, int number, bool specials = false) => new { content_id = id, season_number = number, is_specials = specials,
            episode_count = 1, title = "Provider season title", user_data = new { watched_count = 0, unplayed_count = 1 } };
        private static object SeasonDetail(string id, string seriesId, int number, string overview, string? pending = null) => new { content_id = id, type = "season", pending_translation_language = pending,
            series_id = seriesId, title = "Provider season title", season_number = number, overview,
            episode_count = 1, air_date = "2024-05-01", user_rating = 3 };
        private object Episode(string id, int season, int number, string date, bool played, bool playable = true)
            => new { content_id = id, season_number = season, episode_number = number, episode_number_end = id == "e1" && !SplitParts ? 2 : (int?)null,
                pending_translation_language = RailTranslationPending ? "fr" : null,
                air_date = date, title = $"Episode {number}",
                runtime = 43, overview = "The crew follows a signal across an empty part of the sea.",
                spanned_episodes = id == "e1" && !SplitParts ? new object[] { new { content_id = "e1-part", episode_number = 2,
                    title = "The next part", overview = "List description for the next part." } } : [],
                user_data = new { played }, files = playable ? new object[] { new { file_id = number, resolution = "1080p", unreadable = AllUnreadable || UnreadableEpisode == number } } : [] };
    }
}
