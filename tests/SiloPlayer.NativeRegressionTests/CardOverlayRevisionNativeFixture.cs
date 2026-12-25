using System.Reflection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Services;
using SiloPlayer.Views;
using Windows.Foundation;

internal static class CardOverlayRevisionNativeFixture
{
    internal static async Task RunAsync(StackPanel parent)
    {
        var servicesField = typeof(SiloPlayer.App).GetField("_services", BindingFlags.NonPublic | BindingFlags.Static)!;
        var previous = (IServiceProvider)servicesField.GetValue(null)!;
        var service = new CardOverlayService(new SettingsApi(new SiloApiClient(new HttpClient())));
        Set(service, "_initialized", true);
        typeof(CardOverlayService).GetProperty("ManifestRevision")!.SetValue(service, 26);
        var prefs = OverlayRegistry.DefaultPrefs;
        foreach (var key in prefs.Keys.ToArray()) prefs[key] = prefs[key] with { Enabled = false };
        foreach (var id in new[] { "rating_imdb", "rating_tmdb", "rating_rt", "rating_rt_audience", "show_status" })
            prefs[id] = new(true, OverlayPosition.TopRight);
        foreach (var id in new[] { "resolution", "hdr", "audio", "video_codec" })
            prefs[id] = new(true, OverlayPosition.TopLeft);
        Set(service, "_document", new CardOverlayPrefs(2, "classic", [], prefs));
        servicesField.SetValue(null, new FixtureServices(previous, service));
        var surface = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 20, Padding = new Thickness(8), Width = 1000 };
        parent.Children.Insert(0, surface);
        try
        {
            var item = new MediaItem
            {
                ContentId = "overlay-fixture", Type = "series", Title = "Overlay rails and status", Year = 2026,
                RatingImdb = 8.7, RatingTmdb = 8.4, RatingRtCritic = 96, RatingRtAudience = 92, ShowStatus = "Returning",
                OverlaySummary = new() { Resolution = "2160p", Hdr = "DV HDR10", Audio = "Atmos", VideoCodec = "HEVC" },
                UserState = new() { WatchedCount = 1, UnplayedCount = 3 },
            };
            var poster = new PosterCard { SuppressImageLoading = true, MediaItem = item };
            poster.SetCatalogGridLayout(185);
            var library = new LibraryGridCard();
            library.Bind(item, null);
            var wide = new LandscapeCard { MediaItem = item };
            surface.Children.Add(poster); surface.Children.Add(library); surface.Children.Add(wide);
            await Task.Delay(150); surface.UpdateLayout();
            CheckQuickRefresh(poster, library, item, service);
            CheckExternalCards(service);
            foreach (var card in new FrameworkElement[] { poster, wide })
            {
                var right = card.FindName("OverlayRightEdge") as StackPanel;
                Check(right is not null && right.Children.Count == 4, card.GetType().Name + " maps legacy top-right to a four-badge rail");
                Check(((Panel)card.FindName("OverlayTopRight")).Children.Count == 0, "status corner has no preference badges");
                Check(((Panel)card.FindName("OverlayTopLeft")).Children.Count == 3, "corners cap at three badges");
                var areaHeight = card == poster ? 185 * 1.5 : 177;
                var top = right!.TransformToVisual(card).TransformPoint(new Windows.Foundation.Point()).Y;
                Check(Math.Abs(top + right.ActualHeight / 2 - areaHeight / 2) < 2, "right rail is vertically centred");
            }
            var libraryRight = (StackPanel)Get(library, "_overlayRightEdge")!;
            Check(libraryRight.Children.Count == 4, "LibraryGridCard uses the same rail cap");
            var status = Status(poster);
            Check(status.Visibility == Visibility.Visible && AutomationProperties.GetName(status) == "3 episodes left", "poster exposes remaining episodes");
            Check(!status.IsHitTestVisible, "status never intercepts quick actions");
            var row = (StackPanel)poster.FindName("OverlayTopLeft");
            Check(row.MaxWidth <= poster.Width - status.ActualWidth - 2 * status.Margin.Right, "top-left row reserves status corner");
            Check(AutomationProperties.GetName((FrameworkElement)Get(library, "_watchStatus")!) == "3 episodes left", "library poster exposes status");
            Check(wide.FindName("WatchStatus") is not CardWatchStatusIndicator { Visibility: Visibility.Visible }, "wide cards show no episode count");
            // Official #5080: the watched check is black on the emerald circle (white is 2.5:1 there); the remaining-episodes count stays white.
            var playedItem = new MediaItem { ContentId = "overlay-played", Type = "movie", Title = "Watched check", Year = 2026, UserState = new() { Played = true } };
            var playedPoster = new PosterCard { SuppressImageLoading = true, MediaItem = playedItem };
            playedPoster.SetCatalogGridLayout(185);
            surface.Children.Add(playedPoster);
            await Task.Delay(100); surface.UpdateLayout();
            Check(Foreground(Status(playedPoster)) == Microsoft.UI.Colors.Black, "a watched poster draws its check in black (was " + Foreground(Status(playedPoster)) + ")");
            // Official #6456: a watched still carries the same check on its artwork.
            var playedWide = new LandscapeCard { MediaItem = playedItem };
            surface.Children.Add(playedWide);
            await Task.Delay(100); surface.UpdateLayout();
            var still = playedWide.FindName("WatchStatus") as CardWatchStatusIndicator;
            Check(still is { Visibility: Visibility.Visible } && AutomationProperties.GetName(still) == "Watched", "a watched wide card shows the check");
            surface.Children.Remove(playedWide);
            Check(Foreground(status) == Microsoft.UI.Colors.White, "the remaining-episodes count stays white");
            surface.Children.Remove(playedPoster);
            await MediaParityNativeFixture.CaptureAsync(surface, "overlay-revisions-rails.png");

            prefs["resolution_hdr_audio"] = new(true, Enum.Parse<OverlayPosition>("LeftEdge"));
            poster.RefreshState(); library.RefreshState();
            Check(((Panel)poster.FindName("OverlayTopLeft")).Children.Count == 1, "combined tech badge suppresses repeated parts and retains video codec");
            var leftRail = (StackPanel)poster.FindName("OverlayLeftEdge");
            Check(leftRail.Children.Count == 1 && ((StackPanel)((Border)leftRail.Children[0]).Child).Children.OfType<TextBlock>().Single().Text == "4K DV ATMOS",
                "combined badge uses available resolution, HDR and audio");
            Set(service, "_manifestUnavailable", true);
            typeof(CardOverlayService).GetProperty("ManifestRevision")!.SetValue(service, 0);
            try
            {
                poster.RefreshState(); library.RefreshState();
                Check(((Panel)poster.FindName("OverlayTopLeft")).Children.Count == 1 &&
                    ((Panel)Get(library, "_overlayTopLeft")!).Children.Count == 1,
                    "unavailable capabilities still suppress standalone technical badges on both poster hosts");
                Check(leftRail.Children.Count == 1 && ((Panel)Get(library, "_overlayLeftEdge")!).Children.Count == 1,
                    "unavailable capabilities retain the combined technical badge");
            }
            finally
            {
                Set(service, "_manifestUnavailable", false);
                typeof(CardOverlayService).GetProperty("ManifestRevision")!.SetValue(service, 26);
            }
            foreach (var width in new[] { 96d, 300d, 185d })
            {
                poster.SetCatalogGridLayout(width);
                await Task.Delay(40); surface.UpdateLayout();
                // Official #6456: the count pill is 14% of the artwork's width, held between 20 and 24.
                Check(Math.Abs(status.ActualHeight - Math.Clamp(.14 * (width - 2), 20, 24)) < 1, "status follows the poster width within its bounds " + width);
            }
            item.UserState.UnplayedCount = 1234;
            poster.RefreshState();
            await Task.Delay(40); surface.UpdateLayout();
            Check(row.MaxWidth + status.ActualWidth + 2 * status.Margin.Right < poster.Width, "top row reserves full width of large remaining counts");
            await CheckEditorAsync(service, parent);

            Set(service, "_enabled", false);
            item.UserState.Played = true;
            poster.RefreshState(); library.RefreshState();
            Check(status.Visibility == Visibility.Visible && AutomationProperties.GetName(status) == "Watched", "watched status survives disabled badges");
            Check(((Panel)poster.FindName("OverlayTopLeft")).Children.Count == 0, "badge disable actually removes badges");
            poster.Focus(FocusState.Programmatic);
            await Task.Delay(60);
            var actions = (StackPanel)poster.FindName("QuickActions");
            var button = (Button)poster.FindName("QuickWatchedButton");
            Check(actions.Opacity == 1 && actions.IsHitTestVisible && button.Visibility == Visibility.Visible && button.IsEnabled,
                "watched quick action remains available on focus alongside status");
            await MediaParityNativeFixture.CaptureAsync(surface, "overlay-revisions-watched-disabled.png");
            item.UserState.Played = false; item.UserState.WatchedCount = 0;
            poster.RefreshState(); library.RefreshState();
            Check(status.Visibility == Visibility.Collapsed && ((FrameworkElement)Get(library, "_watchStatus")!).Visibility == Visibility.Collapsed,
                "untouched shows do not display remaining episodes");
            poster.DeferOverlayLoading = true;
            poster.MediaItem = new() { ContentId = "deferred", Type = "movie", Title = "Deferred badges", UserState = new() { Played = true } };
            Check(status.Visibility == Visibility.Visible && AutomationProperties.GetName(status) == "Watched", "status does not wait for deferred badges");
            poster.MediaItem = null;
            Check(status.Visibility == Visibility.Collapsed, "recycled placeholder clears status");
            library.Reset();
            Check(((FrameworkElement)Get(library, "_watchStatus")!).Visibility == Visibility.Collapsed, "library placeholder clears status");
            await CheckRightToLeftArtworkAsync(parent, service);
            await CheckUnstartedCountsAsync(parent, servicesField);
            Program.Log("PASS: overlay revision cards, rail limits/centering, status/disable/recycle and quick-action interaction.");
        }
        finally
        {
            parent.Children.Remove(surface);
            await Task.Delay(100);
            servicesField.SetValue(null, previous);
        }
    }

    private static async Task CheckUnstartedCountsAsync(StackPanel parent, FieldInfo services)
    {
        var saved = (IServiceProvider)services.GetValue(null)!;
        var wire = new CountsWire();
        using var http = new HttpClient(wire);
        var client = new SiloApiClient(http);
        client.SetBaseUrl("https://fixture.invalid");
        client.SetProfile("counts-profile");
        var api = new SettingsApi(client);
        var service = new CardOverlayService(api);
        await service.EnsureLoadedAsync();
        var host = new StackPanel { Width = 765, Padding = new Thickness(12), Spacing = 10 };
        services.SetValue(null, new FixtureServices(saved, service, api));
        parent.Children.Insert(0, host);
        try
        {
            var page = new SettingsPage();
            typeof(SettingsPage).GetMethod("BuildCardOverlayGeneralControls", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page, null);
            var general = (Panel)page.FindName("CardOverlaysGeneralHost");
            var panel = (Border)general.Children.Single();
            general.Children.Clear();
            host.Children.Add(panel);
            var row = ((StackPanel)panel.Child).Children.OfType<Grid>().Single(g => Texts(g).Contains("Episode counts on unstarted shows"));
            var controls = (Panel)row.Children[1];
            await Task.Delay(100);
            Check(controls.Children.Count == 0 && Texts(row).Any(s => s.Contains("Couldn't load")),
                "unknown count preference shows the failed read without a switch");
            wire.Value = false;
            await service.RefreshUnstartedCountsAsync();
            await WaitAsync(() => controls.Children.Count == 1);
            var toggle = (ToggleSwitch)controls.Children[0];
            Check(toggle.IsEnabled && !toggle.IsOn && wire.Writes == 0 && !service.Enabled,
                "disabled badges do not disable the separate count preference or cause a write");
            var item = new MediaItem { ContentId = "counted", Title = "New series", Type = "series",
                UserState = new() { WatchedCount = 0, UnplayedCount = 12 } };
            var poster = new PosterCard { SuppressImageLoading = true, MediaItem = item };
            poster.SetCatalogGridLayout(185);
            var library = new LibraryGridCard();
            library.Bind(item, null);
            var cards = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 20 };
            cards.Children.Add(poster); cards.Children.Add(library); host.Children.Add(cards);
            await Task.Delay(90);
            toggle.IsOn = true;
            await WaitAsync(() => wire.Writes == 1 && toggle.IsEnabled && Status(poster).Visibility == Visibility.Visible);
            var libraryStatus = (FrameworkElement)Get(library, "_watchStatus")!;
            Check(wire.WroteProfile && AutomationProperties.GetName(Status(poster)) == "12 episodes left" &&
                AutomationProperties.GetName(libraryStatus) == "12 episodes left", "a profile save refreshes both loaded poster hosts");
            var detail = new ItemDetailPage();
            Set(detail, "_seasonCardWidth", 185d);
            var season = new Season { ContentId = "new-season", SeasonNumber = 1, EpisodeCount = 12,
                UserData = new() { WatchedCount = 0, UnplayedCount = 12 } };
            var createCard = typeof(ItemDetailPage).GetMethod("CreateSeasonCard", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var card = (Button)createCard.Invoke(detail, [season])!;
            cards.Children.Add(card);
            await Task.Delay(90); host.UpdateLayout();
            var art = (Grid)((StackPanel)card.Content).Children[0];
            Check(AutomationProperties.GetName(art.Children.OfType<CardWatchStatusIndicator>().Single()) == "12 episodes left",
                "the same opt-in covers the season poster");
            await MediaParityNativeFixture.CaptureAsync(host, "overlay-unstarted-counts.png");
            foreach (var value in new[] { false, true })
            {
                cards.Children.Remove(library);
                await WaitAsync(() => !library.IsLoaded);
                wire.Value = value;
                await service.RefreshUnstartedCountsAsync();
                await WaitAsync(() => toggle.IsOn == value);
                cards.Children.Insert(1, library);
                await WaitAsync(() => library.IsLoaded);
                Check((libraryStatus.Visibility == Visibility.Visible) == value && ReferenceEquals(library.MediaItem, item),
                    "returning to a cached library updates the existing card when counts change to " + value);
            }
            wire.Value = null;
            await service.RefreshUnstartedCountsAsync();
            await WaitAsync(() => Texts(row).Any(s => s.Contains("Couldn't load")));
            Check(toggle.IsOn && toggle.IsEnabled && wire.Writes == 1, "failed refetch retains the previous value with a warning");
            wire.FailSave = true;
            toggle.IsOn = false;
            await WaitAsync(() => wire.Writes == 2 && toggle.IsEnabled);
            Check(toggle.IsOn && !string.IsNullOrEmpty(page.ViewModel.ErrorMessage), "a rejected count write rolls the switch back and reports the error");
            wire.FailSave = false;
            foreach (var value in new[] { false, true })
            {
                var expectedWrites = wire.Writes + 1;
                wire.FailEffective = true;
                toggle.IsOn = value;
                await WaitAsync(() => wire.Writes == expectedWrites && toggle.IsEnabled &&
                    Texts(row).Any(s => s.Contains("Couldn't load")) && (Status(poster).Visibility == Visibility.Visible) == value);
                Check(wire.Value == value && toggle.IsOn == value && service.UnstartedCounts == value && service.CountsReadFailed,
                    "an accepted profile write survives failed verification when set to " + value);
                wire.FailEffective = false;
                await service.RefreshUnstartedCountsAsync();
                await WaitAsync(() => !Texts(row).Any(s => s.Contains("Couldn't load")));
            }

            cards.Children.Remove(card);
            Set(service, "_enabled", true);
            var prefs = OverlayRegistry.DefaultPrefs;
            prefs["availability"] = new(true, OverlayPosition.TopLeft);
            Set(service, "_document", new CardOverlayPrefs(2, "plate", [], prefs) { Style = new() { Size = 2 } });
            season.Availability = new() { Have = 1234, Total = 1235 };
            season.EpisodeCount = season.UserData!.UnplayedCount = 1234;
            var largeCard = (Button)createCard.Invoke(detail, [season])!;
            cards.Children.Add(largeCard);
            await Task.Delay(90); host.UpdateLayout();
            var artwork = (Grid)((StackPanel)largeCard.Content).Children[0];
            var badge = artwork.Children.OfType<StackPanel>().Single(p =>
                p.HorizontalAlignment == HorizontalAlignment.Left && p.VerticalAlignment == VerticalAlignment.Top);
            var status = artwork.Children.OfType<CardWatchStatusIndicator>().Single();
            var left = badge.TransformToVisual(artwork).TransformBounds(new Rect(0, 0, badge.ActualWidth, badge.ActualHeight));
            var right = status.TransformToVisual(artwork).TransformBounds(new Rect(0, 0, status.ActualWidth, status.ActualHeight));
            Check(badge.Children.Count > 0 && left.Width > 0 && right.Width > 0 && left.Right < right.Left &&
                badge.MaxWidth + status.ReservedWidth + 2 * status.Margin.Right < artwork.Width,
                "maximum-size season availability stays clear of a four-digit unstarted count");

            cards.Children.Remove(largeCard);
            wire.FailCapabilities = true;
            wire.OverlayEnabled = true;
            await service.RefreshPreferencesAsync();
            Check(service.CountsReadFailed && service.UnstartedCounts == true,
                "failed discovery retains the same profile's count preference");
            season.Availability = new() { Have = 10, Total = 12 };
            season.EpisodeCount = season.UserData!.UnplayedCount = 12;
            var legacyCard = (Button)createCard.Invoke(detail, [season])!;
            cards.Children.Add(legacyCard);
            await Task.Delay(90); host.UpdateLayout();
            var legacyArt = (Grid)((StackPanel)legacyCard.Content).Children[0];
            var topRight = legacyArt.Children.OfType<StackPanel>().Single(p =>
                p.HorizontalAlignment == HorizontalAlignment.Right && p.VerticalAlignment == VerticalAlignment.Top);
            var retained = legacyArt.Children.OfType<CardWatchStatusIndicator>().Single();
            var availabilityBounds = topRight.TransformToVisual(legacyArt).TransformBounds(new Rect(0, 0, topRight.ActualWidth, topRight.ActualHeight));
            var countBounds = retained.TransformToVisual(legacyArt).TransformBounds(new Rect(0, 0, retained.ActualWidth, retained.ActualHeight));
            Check(topRight.Children.Count > 0 && availabilityBounds.Height > 0 && countBounds.Height > 0 &&
                availabilityBounds.Top > countBounds.Bottom && AutomationProperties.GetName(retained) == "12 episodes left",
                "stored top-right season availability sits below the retained count during discovery failure");
            wire.FailCapabilities = false;
            await service.RefreshUnstartedCountsAsync();
            await WaitAsync(() => row.Visibility == Visibility.Visible && toggle.IsOn && toggle.IsEnabled);
            client.SetProfile("different-profile");
            toggle.IsOn = false;
            await Task.Delay(60);
            Check(wire.Writes == 4 && service.UnstartedCounts is null, "a retired settings row cannot change a different profile");
        }
        finally
        {
            parent.Children.Remove(host);
            await Task.Delay(80);
            services.SetValue(null, saved);
        }

        static async Task WaitAsync(Func<bool> ready)
        {
            for (var i = 0; i < 60 && !ready(); i++) await Task.Delay(35);
            if (!ready()) throw new InvalidOperationException("Episode count controls did not settle.");
        }
    }

    private sealed class CountsWire : HttpMessageHandler
    {
        public bool? Value;
        public int Writes;
        public bool WroteProfile, FailSave, FailEffective, FailCapabilities, OverlayEnabled;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            const string key = "ui.card_unstarted_episode_counts";
            var uri = request.RequestUri!;
            object body = new { };
            if (uri.AbsolutePath.EndsWith("/contract/capabilities"))
            {
                if (FailCapabilities) return new(System.Net.HttpStatusCode.BadRequest) { Content = new StringContent("{}") };
                body = new { api_version = 1, manifest_revision = 34, supports_batched_effective = true };
            }
            else if (uri.AbsolutePath.EndsWith("/overlay-config")) body = new { enabled = OverlayEnabled };
            else if (uri.AbsolutePath.EndsWith("/values/ui.card_overlays"))
                body = new { key = "ui.card_overlays", value = new { version = 2, preset = "classic",
                    items = new { availability = new { enabled = true, position = "top-right" } } } };
            else if (uri.AbsolutePath.EndsWith("/values/effective"))
            {
                if (FailEffective) return new(System.Net.HttpStatusCode.BadRequest) { Content = new StringContent("{}") };
                body = new { items = new[] { new { key, value = Value } } };
            }
            else if (request.Method == HttpMethod.Put && uri.AbsolutePath.EndsWith("/values/" + key))
            {
                Writes++;
                WroteProfile = uri.Query == "?scope=profile&profile_id=counts-profile";
                if (FailSave) return new(System.Net.HttpStatusCode.BadRequest) { Content = new StringContent("{}") };
                using var doc = System.Text.Json.JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                Value = doc.RootElement.GetProperty("value").GetBoolean();
                body = new { key, value = Value };
            }
            return new(System.Net.HttpStatusCode.OK) { Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(body), System.Text.Encoding.UTF8, "application/json") };
        }
    }

    private static async Task CheckRightToLeftArtworkAsync(StackPanel parent, CardOverlayService service)
    {
        var locale = LocaleService.Shared.Current;
        var document = Get(service, "_document")!;
        var revision = service.ManifestRevision;
        var enabled = Get(service, "_enabled")!;
        var page = new StackPanel { FlowDirection = FlowDirection.RightToLeft, Orientation = Orientation.Horizontal, Width = 1000, Spacing = 20 };
        parent.Children.Insert(0, page);
        try
        {
            LocaleService.Shared.Apply(LocaleService.Shared.Create(AppLocaleResolution.Resolve("ar", [], "ar-SA")));
            Set(service, "_enabled", true);
            var prefs = OverlayRegistry.DefaultPrefs;
            foreach (var key in prefs.Keys.ToArray()) prefs[key] = prefs[key] with { Enabled = false };
            prefs["resolution"] = new(true, OverlayPosition.TopLeft);
            prefs["availability"] = new(true, OverlayPosition.TopLeft);
            Set(service, "_document", new CardOverlayPrefs(2, "classic", [], prefs));
            typeof(CardOverlayService).GetProperty("ManifestRevision")!.SetValue(service, 29);

            foreach (var type in new[] { "movie", "series" })
            {
                page.Children.Clear();
                var item = new MediaItem
                {
                    ContentId = "rtl-overlay-" + type, Type = type, Title = "RTL artwork", ItemSource = "continue_watching",
                    OverlaySummary = type == "movie" ? new() { Resolution = "2160p" } : null,
                    Availability = type == "series" ? new() { Have = 1, Total = 2 } : null,
                    UserState = new() { Played = type == "movie", WatchedCount = 1, UnplayedCount = 3 },
                };
                var poster = new PosterCard { SuppressImageLoading = true, MediaItem = item };
                poster.SetCatalogGridLayout(185);
                var library = new LibraryGridCard { FlowDirection = FlowDirection.RightToLeft };
                library.Bind(item, null);
                var wide = new LandscapeCard { MediaItem = item };
                page.Children.Add(poster); page.Children.Add(library); page.Children.Add(wide);
                await Task.Delay(150); page.UpdateLayout();
                Check(poster.FlowDirection == FlowDirection.RightToLeft &&
                    ((TextBlock)poster.FindName("TitleText")).FlowDirection == FlowDirection.RightToLeft,
                    "Arabic card and caption retain RTL outside the artwork");
                CheckCorners((Panel)poster.FindName("OverlayTopLeft"), Status(poster), type + " poster");
                CheckCorners((Panel)Get(library, "_overlayTopLeft")!, (FrameworkElement)Get(library, "_watchStatus")!, type + " library");
                Check(((FrameworkElement)poster.FindName("SelectionBadge")).FlowDirection == FlowDirection.LeftToRight,
                    "selection badge shares the artwork's physical corner direction");
                foreach (var name in new[] { "QuickActions", "QuickWatchedButton", "QuickFavoriteButton", "MoreButton" })
                    Check(((FrameworkElement)poster.FindName(name)).FlowDirection == FlowDirection.RightToLeft,
                        name + " retains Arabic direction for menus and tooltips");
                foreach (var name in new[] { "RemainingBadge", "CurrentItemBadge", "HoverPlayButton", "QuickWatchedButton", "DismissButton" })
                    Check(((FrameworkElement)wide.FindName(name)).FlowDirection == FlowDirection.RightToLeft,
                        "landscape " + name + " retains Arabic direction");
                await CheckMenuDirectionAsync(poster, (Button)poster.FindName("MoreButton"), item);
                await CheckMenuDirectionAsync(wide, (Button)wide.FindName("DismissButton"), item);
            }

            page.Children.Clear();
            var watched = new PosterCard
            {
                SuppressImageLoading = true,
                MediaItem = new() { ContentId = "plain-rtl", Type = "movie", Title = "Plain", UserState = new() { Played = true } },
                SelectionMode = true, IsSelected = true
            };
            var playing = new LandscapeCard
            {
                MediaItem = new() { ContentId = "progress-rtl", Type = "episode", Title = "Playing",
                    ItemSource = "continue_watching", PositionSeconds = 20, DurationSeconds = 60 }
            };
            page.Children.Add(watched);
            page.Children.Add(playing);
            await Task.Delay(150);
            page.UpdateLayout();
            Check(Get(watched, "_badges") == null && Get(playing, "_badges") == null,
                "plain cards have no overlay hosts loaded as a group");
            Check(Status(watched).FlowDirection == FlowDirection.LeftToRight &&
                ((FrameworkElement)watched.FindName("SelectionBadge")).FlowDirection == FlowDirection.LeftToRight,
                "watched and selection indicators keep physical corners without overlays in Arabic");
            Check(((FrameworkElement)playing.FindName("ProgressContainer")).FlowDirection == FlowDirection.LeftToRight,
                "landscape progress advances from the left without overlays in Arabic");

            var detail = new ItemDetailPage();
            Set(detail, "_seasonCardWidth", 185d);
            var createCard = typeof(ItemDetailPage).GetMethod("CreateSeasonCard", BindingFlags.Instance | BindingFlags.NonPublic)!;
            foreach (var (preset, available, played) in new[]
            {
                ("classic", true, true), ("classic", false, false), ("band", true, false), ("band", true, true),
            })
            {
                page.Children.Clear();
                Set(service, "_document", new CardOverlayPrefs(2, preset, [], prefs));
                var season = new Season { ContentId = "rtl-season", SeasonNumber = 1, EpisodeCount = 10,
                    Availability = available ? new() { Have = 10, Total = 12 } : null,
                    UserData = new() { Played = played, WatchedCount = played ? 10 : 3, UnplayedCount = played ? 0 : 7 } };
                var card = (Button)createCard.Invoke(detail, [season])!;
                page.Children.Add(card);
                await Task.Delay(150); page.UpdateLayout();
                var content = (StackPanel)card.Content;
                var artwork = (Grid)content.Children[0];
                var status = artwork.Children.OfType<SiloPlayer.Controls.CardWatchStatusIndicator>().Single();
                var label = preset + (played ? " completed season" : " started season");
                Check(((TextBlock)content.Children[1]).FlowDirection == FlowDirection.RightToLeft &&
                    ((Border)artwork.Children[0]).Child is TextBlock { FlowDirection: FlowDirection.RightToLeft },
                    label + " retains Arabic caption and placeholder direction");
                Check(Texts((Border)status.Content).Single() == (played ? "✓" : "7"), label + " shows the expected watch status");
                if (!available)
                {
                    var bounds = status.TransformToVisual(artwork).TransformBounds(new Rect(0, 0, status.ActualWidth, status.ActualHeight));
                    Check(!artwork.Children.OfType<StackPanel>().Any() && artwork.FlowDirection == FlowDirection.LeftToRight &&
                        status.Visibility == Visibility.Visible && status.ActualWidth > 0 && bounds.Left > artwork.ActualWidth / 2,
                        label + " keeps the remaining count on the physical right without availability");
                    continue;
                }
                var badgeHost = artwork.Children.OfType<StackPanel>().Single(host =>
                    host.HorizontalAlignment == HorizontalAlignment.Left && host.VerticalAlignment == VerticalAlignment.Top);
                CheckCorners(badgeHost, status, label);
                if (preset == "band")
                {
                    var scrim = artwork.Children.OfType<Border>().Single(border =>
                        border.VerticalAlignment == VerticalAlignment.Top && border.Background is LinearGradientBrush);
                    Check(scrim.Visibility == Visibility.Visible && artwork.Children.IndexOf(scrim) < artwork.Children.IndexOf(status),
                        label + " draws watch status above the availability scrim");
                }
            }
        }
        finally
        {
            parent.Children.Remove(page);
            Set(service, "_document", document);
            Set(service, "_enabled", enabled);
            typeof(CardOverlayService).GetProperty("ManifestRevision")!.SetValue(service, revision);
            LocaleService.Shared.Apply(LocaleService.Shared.Create(locale.Resolution));
        }

        static async Task CheckMenuDirectionAsync(FrameworkElement card, Button trigger, MediaItem item)
        {
            var menu = MediaItemMenu.Build(item, owner: card);
            try
            {
                menu.ShowAt(trigger);
                await Task.Delay(150);
                DependencyObject? presenter = menu.Items[0];
                while (presenter is not null && presenter is not MenuFlyoutPresenter)
                    presenter = VisualTreeHelper.GetParent(presenter);
                Check(presenter is MenuFlyoutPresenter { FlowDirection: FlowDirection.RightToLeft },
                    card.GetType().Name + " More menu presenter retains Arabic RTL");
            }
            finally { menu.Hide(); }
        }

        static void CheckCorners(Panel badges, FrameworkElement status, string label)
        {
            var artwork = (FrameworkElement)VisualTreeHelper.GetParent(badges);
            Check(artwork.FlowDirection == FlowDirection.LeftToRight, label + " artwork parent is LTR inside the RTL page");
            Check(badges.Children.Count > 0 && badges.ActualWidth > 0 && status.Visibility == Visibility.Visible && status.ActualWidth > 0,
                label + " has a badge and visible watch status");
            var left = badges.TransformToVisual(artwork).TransformBounds(new Rect(0, 0, badges.ActualWidth, badges.ActualHeight));
            var right = status.TransformToVisual(artwork).TransformBounds(new Rect(0, 0, status.ActualWidth, status.ActualHeight));
            Check(left.Left < artwork.ActualWidth / 2 && right.Right > artwork.ActualWidth / 2 && left.Right <= right.Left,
                label + " badge is physically left of the top-right watch status without overlap");
        }
    }

    private static void CheckQuickRefresh(PosterCard poster, LibraryGridCard library, MediaItem item, CardOverlayService service)
    {
        var posterRow = (StackPanel)poster.FindName("OverlayTopLeft");
        var libraryRow = (StackPanel)Get(library, "_overlayTopLeft")!;
        var posterWidth = posterRow.MaxWidth; var libraryWidth = libraryRow.MaxWidth;
        item.UserState!.UnplayedCount = 12345;
        typeof(PosterCard).GetMethod("UpdateQuickActionState", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(poster, [item, false]);
        typeof(LibraryGridCard).GetMethod("UpdateQuickActionState", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(library, [item]);
        Check(posterRow.MaxWidth < posterWidth && libraryRow.MaxWidth < libraryWidth, "quick action refresh recomputes remaining-count reservations");
        var posterRail = (StackPanel)poster.FindName("OverlayRightEdge");
        var libraryRail = (StackPanel)Get(library, "_overlayRightEdge")!;
        Check(posterRail.Children.Count > 0 && posterRail.Margin.Right == 0 && libraryRail.Children.Count > 0 && libraryRail.Margin.Right == 0,
            "quick action refresh keeps classic rail badges flush with the card edge");
        typeof(CardOverlayService).GetProperty("ManifestRevision")!.SetValue(service, 24);
        poster.RefreshState(); library.RefreshState();
        item.UserState.WatchedCount = item.UserState.UnplayedCount = 0;
        typeof(PosterCard).GetMethod("UpdateQuickActionState", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(poster, [item, false]);
        typeof(LibraryGridCard).GetMethod("UpdateQuickActionState", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(library, [item]);
        Check(((StackPanel)poster.FindName("OverlayTopRight")).Margin.Top == posterRow.Margin.Top &&
            ((StackPanel)Get(library, "_overlayTopRight")!).Margin.Top == libraryRow.Margin.Top, "legacy corner shift resets after the status disappears");
        Check(Math.Abs(posterRow.MaxWidth - (poster.Width - 2 * posterRow.Margin.Left)) < 0.01 &&
            Math.Abs(libraryRow.MaxWidth - (library.Width - 2 - 2 * libraryRow.Margin.Left)) < 0.01,
            "no-count cards use the full top-left badge width without a hidden status reservation or gap");
        item.UserState.WatchedCount = 1; item.UserState.UnplayedCount = 3;
        typeof(CardOverlayService).GetProperty("ManifestRevision")!.SetValue(service, 26);
        poster.RefreshState(); library.RefreshState();
    }

    private static void CheckExternalCards(CardOverlayService service)
    {
        var old = Get(service, "_document")!;
        try
        {
            var prefs = OverlayRegistry.DefaultPrefs;
            foreach (var key in prefs.Keys.ToArray()) prefs[key] = prefs[key] with { Enabled = false };
            prefs["year"] = new(true, OverlayPosition.LeftEdge);
            prefs["rating_tmdb"] = new(true, OverlayPosition.TopRight);
            Set(service, "_document", new CardOverlayPrefs(2, "classic", [], prefs));
            foreach (var revision in new[] { 24, 25, 26 })
            {
                typeof(CardOverlayService).GetProperty("ManifestRevision")!.SetValue(service, revision);
                var card = ExternalTitleCard.Build(new SiloPlayer.Core.Models.Requests.WatchlistTitle
                    { Title = "External rails", Year = 2026, VoteAverage = 8.2 }, 185, watchlistCard: true);
                var poster = (Grid)card.Children.OfType<Border>().First().Child;
                var stacks = poster.Children.OfType<StackPanel>().ToArray();
                Check(stacks.Any(p => p.HorizontalAlignment == HorizontalAlignment.Left && p.VerticalAlignment == (revision >= 25 ? VerticalAlignment.Center : VerticalAlignment.Top)),
                    "external watchlist left edge matches revision " + revision);
                Check(stacks.Any(p => p.HorizontalAlignment == HorizontalAlignment.Right && p.VerticalAlignment == (revision >= 25 ? VerticalAlignment.Center : VerticalAlignment.Top)),
                    "external watchlist top-right migration matches revision " + revision);
            }
        }
        finally { Set(service, "_document", old); typeof(CardOverlayService).GetProperty("ManifestRevision")!.SetValue(service, 26); }
    }

    private static Windows.UI.Color Foreground(FrameworkElement indicator) =>
        (((Border)((UserControl)indicator).Content).Child as TextBlock)?.Foreground is SolidColorBrush brush ? brush.Color : default;
    private static FrameworkElement Status(PosterCard card) => (FrameworkElement)(card.FindName("WatchStatus")
        ?? throw new InvalidOperationException("PosterCard has no watch-status corner."));
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        Program.Log("PASS: " + message);
    }
    private static object? Get(object target, string name) => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target);
    private static void Set(object target, string name, object value) => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);
    private static async Task CheckEditorAsync(CardOverlayService service, StackPanel parent)
    {
        var page = new SettingsPage();
        Set(page, "_overlayShownRatings", new HashSet<string> { "imdb", "tmdb", "rt_critic", "rt_audience" });
        Set(page, "_cardOverlayPreviewVariant", "show");
        var rowBuilder = typeof(SettingsPage).GetMethod("BuildCardOverlayRow", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var controlsBuilder = typeof(SettingsPage).GetMethod("BuildCardOverlayControls", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var preview = typeof(SettingsPage).GetMethod("UpdateCardOverlayPreview", BindingFlags.Instance | BindingFlags.NonPublic)!;
        foreach (var revision in new[] { 25, 26, 24 })
        {
            typeof(CardOverlayService).GetProperty("ManifestRevision")!.SetValue(service, revision);
            var document = service.GetDocument();
            Set(page, "_cardOverlayDraft", document);
            controlsBuilder.Invoke(page, null);
            var texts = Texts((Panel)page.FindName("CardOverlayControlsContainer")).ToArray();
            Check(texts.Contains("Resolution + HDR + Audio (combined)") == (revision >= 26), "editor offers combined badge only at revision 26");
            var row = (Grid)rowBuilder.Invoke(page, [OverlayRegistry.All.Single(d => d.Id == "rating_imdb"), document.Items["rating_imdb"]])!;
            row.Width = 440; parent.Children.Insert(0, row);
            var adjust = row.Children.OfType<StackPanel>().Last().Children.OfType<Button>().Single();
            var flyout = (Flyout)adjust.Flyout;
            try
            {
                await Task.Delay(60); flyout.ShowAt(adjust); await Task.Delay(100);
                var body = (StackPanel)((ScrollViewer)flyout.Content).Content;
                var diagram = (Canvas)body.Children.OfType<Grid>().First().Children.OfType<Border>().Single().Child;
                var markers = diagram.Children.OfType<RadioButton>().ToArray();
                Check(markers.Length == (revision >= 25 ? 5 : 4) &&
                    markers.Single(marker => marker.IsChecked == true).Tag!.Equals(document.Items["rating_imdb"].Position), "editor position choices match manifest and effective default");
                Check(body.Children.OfType<Grid>().SelectMany(grid => grid.Children).OfType<ToggleSwitch>().Count() == 0, "rating badges have no icon switch in Adjust");
            }
            finally { flyout.Hide(); parent.Children.Remove(row); await Task.Delay(60); }
            preview.Invoke(page, null);
            Check(((Panel)page.FindName(revision >= 25 ? "OverlayPreviewRightEdge" : "OverlayPreviewTopRight")).Children.Count == (revision >= 25 ? 4 : 3),
                "preview uses the same rail and corner caps");
        }
        typeof(CardOverlayService).GetProperty("ManifestRevision")!.SetValue(service, 26);
    }
    private static IEnumerable<string> Texts(UIElement element)
    {
        if (element is TextBlock text) yield return text.Text;
        var children = element is Panel panel ? panel.Children.Cast<UIElement>()
            : element is Border { Child: { } child } ? new[] { child }
            : Enumerable.Empty<UIElement>();
        foreach (var next in children)
        foreach (var value in Texts(next)) yield return value;
    }
    private sealed class FixtureServices(IServiceProvider fallback, CardOverlayService overlays, SettingsApi? api = null) : IServiceProvider
    {
        private readonly SiloPlayer.Helpers.NavigationService navigation = new();
        public object? GetService(Type type) => type == typeof(CardOverlayService) ? overlays :
            type == typeof(SettingsApi) && api is not null ? api :
            type == typeof(SiloPlayer.Helpers.NavigationService) ? navigation : fallback.GetService(type);
    }
}
