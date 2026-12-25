using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Requests;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using SiloPlayer.Views;
using SiloPlayer.ViewModels;

internal static class RequestDetailParityNativeFixture
{
    internal static async Task RunAsync(StackPanel parent)
    {
        var field = typeof(SiloPlayer.App).GetField("_services", BindingFlags.NonPublic | BindingFlags.Static)!;
        var previous = field.GetValue(null);
        var handler = new Handler(); using var http = new HttpClient(handler);
        var client = new SiloApiClient(http); client.SetBaseUrl("https://request-detail-fixture.invalid"); client.SetProfile("fixture-profile");
        var api = new RequestsApi(client);
        using var services = new ServiceCollection().AddSingleton(api).AddSingleton(client).AddSingleton(new SettingsApi(client)).AddSingleton(new CatalogApi(client))
            .AddSingleton(new ToastService()).AddSingleton(new NavigationService { Frame = new Frame() }).AddSingleton(new UICustomizationService(new SettingsApi(client))).AddSingleton<WatchlistViewModel>().BuildServiceProvider();
        field.SetValue(null, services); var pages = new List<RequestDetailPage>();
        var toast = new ToastContainer(); parent.Children.Add(toast);
        services.GetRequiredService<ToastService>().Register(toast, parent.DispatcherQueue);
        try
        {
            await LoadedBackdropAsync(parent);
            foreach (var width in new[] { 1280d, 900d, 500d })
            {
                var page = new RequestDetailPage { Width = width, Height = 800 }; pages.Add(page); parent.Children.Add(page);
                var item = new RequestMediaDetail { MediaType = "movie", TmdbId = 41, Title = "An External Title With A Long Name", Overview = string.Join(" ", Enumerable.Repeat("A fixture overview to verify description overflow and accessible actions.", 8)), Request = new() { Requestable = true }, Recommendations = [new() { MediaType = "series", TmdbId = 42, Title = "Shared recommendation", Request = new() { Requestable = true } }] };
                Set(page, "_item", item); Set(page, "_features", Features()); Set(page, "_contentOwner", SiloPlayer.App.Services.GetRequiredService<RequestsApi>().CaptureDiscoveryOwner()); Invoke(page, "Render", item);
                ((FrameworkElement)page.FindName("LoadingLayer")).Visibility = Visibility.Collapsed;
                await LayoutAsync(page, width, 800);
                var poster = (FrameworkElement)page.FindName("PosterBorder");
                if (poster.Width != (width < 640 ? 170 : 220) || ((FrameworkElement)page.FindName("AutoRequestExplanation")).Visibility != Visibility.Visible)
                    throw new InvalidOperationException("External title hero sizes or visible automatic-request explanation differ.");
                var watchlist = ((WrapPanel)page.FindName("ActionsPanel")).Children.OfType<Button>().Single(button => AutomationProperties.GetAutomationId(button) == "watchlist");
                if (watchlist.Content is not StackPanel || watchlist.Height != 44 || !Descendants(watchlist).OfType<TextBlock>().Any(text => text.Text.Contains("watchlist", StringComparison.OrdinalIgnoreCase)) || ((StackPanel)page.FindName("RecommendationsPanel")).Children.Single() is not Grid)
                    throw new InvalidOperationException("External title secondary actions or recommendations don't use shared controls.");
                await MediaParityNativeFixture.CaptureAsync(page, $"requests-external-detail-{width:0}.png");
                item.Request = new() { Status = "processing", State = "processing", Download = new() { Phase = "downloading", Percent = 42 } };
                Invoke(page, "BuildActions", item);
                var progress = Descendants((FrameworkElement)page.FindName("DownloadProgressHost")).OfType<ProgressBar>().Single();
                if (progress.IsIndeterminate || progress.Value != 42) throw new InvalidOperationException("External title flattens actual download progress into text.");
                await LayoutAsync(page, width, 800);
                var status = ((WrapPanel)page.FindName("ActionsPanel")).Children.OfType<Button>().Single(button => AutomationProperties.GetAutomationId(button) == "request-state");
                var accent = (SolidColorBrush)Application.Current.Resources["AccentBrush"];
                if (status.IsEnabled || status.Background is not SolidColorBrush background || background.Color != accent.Color)
                    throw new InvalidOperationException("Processing state isn't the disabled primary accent action.");
                if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_REQUEST_DETAIL_ACTION_CASE") == "svg-padding")
                {
                    watchlist = ((WrapPanel)page.FindName("ActionsPanel")).Children.OfType<Button>().Single(button => AutomationProperties.GetAutomationId(button) == "watchlist");
                    if (status.Padding.Left != 12 || status.Padding.Right != 12 || watchlist.Padding.Left != 12 || watchlist.Padding.Right != 12)
                        throw new InvalidOperationException($"Actual icon actions differ from computed official has-svg padding12: Processing={status.Padding.Left}/{status.Padding.Right}, Watchlist={watchlist.Padding.Left}/{watchlist.Padding.Right}.");
                }
                var overview = (TextBlock)page.FindName("OverviewText");
                var download = (StackPanel)page.FindName("DownloadProgressHost");
                var hero = (FrameworkElement)page.FindName("HeroInfo");
                if (Math.Abs(overview.TransformToVisual(hero).TransformPoint(new Windows.Foundation.Point()).X) > 1 || Math.Abs(download.TransformToVisual(hero).TransformPoint(new Windows.Foundation.Point()).X) > 1)
                    throw new InvalidOperationException("Bounded overview or download progress is centered inside the wider hero information column.");
                await MediaParityNativeFixture.CaptureAsync(page, $"requests-external-progress-{width:0}.png");
                parent.Children.Remove(page);
            }
            // The More Like This rail never needs a gutter with its bar hidden. Also exercise its gutter with the bar enabled
            // explicitly for the test: no card title or control meets the bar, at default and Extra Large text.
            {
                var railPage = new RequestDetailPage { Width = 900, Height = 800 }; pages.Add(railPage); parent.Children.Add(railPage);
                RequestMediaDetail Rail(int count) => new()
                {
                    MediaType = "movie", TmdbId = 41, Title = "An External Title With A Long Name", Request = new() { Requestable = true },
                    Recommendations = Enumerable.Range(0, count).Select(i => new RequestMediaResult { MediaType = "movie", TmdbId = 100 + i, Title = $"Recommended title number {i + 1}", Request = new() { Requestable = true } }).ToList(),
                };
                var panel = (StackPanel)railPage.FindName("RecommendationsPanel");
                ScrollViewer rail = null!;
                ScrollViewer FindRail() { DependencyObject node = panel; while (node is not null and not ScrollViewer) node = VisualTreeHelper.GetParent(node); return (ScrollViewer?)node ?? throw new InvalidOperationException("the More Like This rail has no scroller in the visual tree"); }
                var section = (FrameworkElement)railPage.FindName("RecommendationsSection");
                // The section draws no background of its own; give the capture the page's.
                if (section is Panel sectionPanel) sectionPanel.Background = (Brush)Application.Current.Resources["AppBackgroundBrush"];
                var one = Rail(1);
                Set(railPage, "_item", one); Set(railPage, "_features", Features()); Set(railPage, "_contentOwner", SiloPlayer.App.Services.GetRequiredService<RequestsApi>().CaptureDiscoveryOwner()); Invoke(railPage, "Render", one);
                ((FrameworkElement)railPage.FindName("LoadingLayer")).Visibility = Visibility.Collapsed;
                await LayoutAsync(railPage, 900, 800);
                rail = FindRail();
                ScrollbarGutterProbe.Require(rail.HorizontalScrollBarVisibility == ScrollBarVisibility.Hidden, "More Like This normally hides its horizontal scrollbar.");
                ScrollbarGutterProbe.Fits(rail, false, 0, "More Like This rail, one card at 900px");
                await MediaParityNativeFixture.CaptureAsync(section, "gutter-request-rail-fits.png");
                var twelve = Rail(12);
                Set(railPage, "_item", twelve); Invoke(railPage, "Render", twelve);
                await LayoutAsync(railPage, 900, 800);
                foreach (var size in new[] { "default", "x-large" })
                {
                    ScrollbarGutterProbe.TextSize(section, size); rail.ChangeView(0, null, null, true); await Task.Delay(200);
                    ScrollbarGutterProbe.Require(rail.ScrollableWidth > .5 && Math.Abs(rail.Padding.Bottom) < .5,
                        $"More Like This rail, {size}: the hidden bar leaves no gutter even when the cards overflow.");
                    rail.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
                    await ScrollbarGutterProbe.OverflowAsync(rail, false, $"More Like This rail, twelve cards at 900px, {size}");
                    ScrollbarGutterProbe.Require(rail.ComputedHorizontalScrollBarVisibility == Visibility.Visible,
                        $"More Like This rail, {size}: the enabled horizontal bar is visible while the cards overflow.");
                    rail.ChangeView(rail.ScrollableWidth / 2, null, null, true); await Task.Delay(200);
                    ScrollbarGutterProbe.ShowBars(rail);
                    await MediaParityNativeFixture.CaptureAsync(section, $"gutter-request-rail-{size}.png");
                    rail.HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden;
                    ScrollbarGutterProbe.Require(Math.Abs(rail.Padding.Bottom) < .5,
                        $"More Like This rail, {size}: hiding the bar restores the original padding.");
                }
                ScrollbarGutterProbe.TextSize(section, "default");
                parent.Children.Remove(railPage);
            }
            // Scrollbar gutter: one recommendation fits the More Like This card rail with no bottom gutter; twelve scroll, and no card
            // title or control meets the horizontal bar, at default and Extra Large text.
            {
                var railPage = new RequestDetailPage { Width = 900, Height = 800 }; pages.Add(railPage); parent.Children.Add(railPage);
                RequestMediaDetail Rail(int count) => new()
                {
                    MediaType = "movie", TmdbId = 41, Title = "An External Title With A Long Name", Request = new() { Requestable = true },
                    Recommendations = Enumerable.Range(0, count).Select(i => new RequestMediaResult { MediaType = "movie", TmdbId = 100 + i, Title = $"Recommended title number {i + 1}", Request = new() { Requestable = true } }).ToList(),
                };
                var panel = (StackPanel)railPage.FindName("RecommendationsPanel");
                ScrollViewer rail = null!;
                ScrollViewer FindRail() { DependencyObject node = panel; while (node is not null and not ScrollViewer) node = VisualTreeHelper.GetParent(node); return (ScrollViewer?)node ?? throw new InvalidOperationException("the More Like This rail has no scroller in the visual tree"); }
                var section = (FrameworkElement)railPage.FindName("RecommendationsSection");
                // The section draws no background of its own; give the capture the page's.
                if (section is Panel sectionPanel) sectionPanel.Background = (Brush)Application.Current.Resources["AppBackgroundBrush"];
                var one = Rail(1);
                Set(railPage, "_item", one); Set(railPage, "_features", Features()); Set(railPage, "_contentOwner", SiloPlayer.App.Services.GetRequiredService<RequestsApi>().CaptureDiscoveryOwner()); Invoke(railPage, "Render", one);
                ((FrameworkElement)railPage.FindName("LoadingLayer")).Visibility = Visibility.Collapsed;
                await LayoutAsync(railPage, 900, 800);
                rail = FindRail();
                ScrollbarGutterProbe.Fits(rail, false, 0, "More Like This rail, one card at 900px");
                await MediaParityNativeFixture.CaptureAsync(section, "gutter-request-rail-fits.png");
                var twelve = Rail(12);
                Set(railPage, "_item", twelve); Invoke(railPage, "Render", twelve);
                await LayoutAsync(railPage, 900, 800);
                foreach (var size in new[] { "default", "x-large" })
                {
                    ScrollbarGutterProbe.TextSize(section, size); rail.ChangeView(0, null, null, true); await Task.Delay(200);
                    await ScrollbarGutterProbe.OverflowAsync(rail, false, $"More Like This rail, twelve cards at 900px, {size}");
                    rail.ChangeView(rail.ScrollableWidth / 2, null, null, true); await Task.Delay(200);
                    ScrollbarGutterProbe.ShowBars(rail);
                    await MediaParityNativeFixture.CaptureAsync(section, $"gutter-request-rail-{size}.png");
                }
                ScrollbarGutterProbe.TextSize(section, "default");
                parent.Children.Remove(railPage);
            }
            var series = new RequestMediaDetail { MediaType = "series", TmdbId = 42, Title = "Upcoming external series", Availability = "missing", Request = new() { Requestable = true }, Seasons = [new() { SeasonNumber = 1, AirDate = DateTime.UtcNow.AddYears(1).ToString("yyyy-MM-dd"), EpisodeCount = 8 }] };
            handler.Item = series;
            var detail = new RequestDetailPage { Width = 500, Height = 800 }; pages.Add(detail); parent.Children.Add(detail);
            Set(detail, "_item", series); Set(detail, "_features", Features()); Set(detail, "_contentOwner", SiloPlayer.App.Services.GetRequiredService<RequestsApi>().CaptureDiscoveryOwner()); Invoke(detail, "Render", series);
            await LayoutAsync(detail, 500, 800);
            var request = ((WrapPanel)detail.FindName("ActionsPanel")).Children.OfType<Button>().Single(button => AutomationProperties.GetName(button) == "Request series");
            handler.FailCreate = true;
            Invoke(detail, "Request_Click", request, new RoutedEventArgs());
            ContentDialog? dialog = null;
            try { await UntilAsync(() => NativeDialogs.IsRealized(dialog = OpenDialog(parent))); }
            catch { Program.Log("Request entry diagnostic: enabled=" + request.IsEnabled + "; creates=" + handler.Creates + "; toast=" + string.Join(" | ", Descendants(toast).OfType<TextBlock>().Select(text => text.Text))); throw; }
            if (!dialog!.IsPrimaryButtonEnabled || dialog.PrimaryButtonText != "Request series") throw new InvalidOperationException("Upcoming-only external series cannot request whole series without choosing a season.");
            await MediaParityNativeFixture.CaptureAsync(dialog, "requests-seasons-upcoming-whole-series.png");
            ClickPrimary(dialog);
            await UntilAsync(() => handler.Creates == 1 && dialog.IsPrimaryButtonEnabled && Descendants(dialog).OfType<TextBlock>().Any(text => text.Text.StartsWith("Request failed:")));
            if (!ReferenceEquals(OpenDialog(parent), dialog)) throw new InvalidOperationException("Rejected season request closes the picker and loses selection.");
            await MediaParityNativeFixture.CaptureAsync(dialog, "requests-seasons-rejected.png");
            handler.FailCreate = false; handler.DelayCreate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            ClickPrimary(dialog); await UntilAsync(() => handler.Creates == 2);
            if (dialog.IsPrimaryButtonEnabled || !Descendants(dialog).OfType<ProgressRing>().Any(ring => ring.IsActive)) throw new InvalidOperationException("Pending season request doesn't disable submission and show progress.");
            handler.DelayCreate.SetResult();
            await UntilAsync(() => OpenDialog(parent) == null && request.IsEnabled);
            using var submitted = JsonDocument.Parse(handler.Bodies.Last());
            if (submitted.RootElement.TryGetProperty("seasons", out var seasons) && seasons.ValueKind != JsonValueKind.Null) throw new InvalidOperationException("Untouched upcoming external series names seasons instead of leaving the whole-series choice to the server.");
            Program.Log("PASS: actual external-title responsive hero, icon actions, visible auto-request explanation, shared recommendations and real download progress.");
            Program.Log("PASS: actual upcoming whole-series request entry/payload, rejected picker remains open, pending spinner/deduplication and successful retry.");
            await EditablePendingSeasonsAsync(parent);
            await SeasonsGutterAsync(parent);
        }
        finally
        {
            services.GetRequiredService<ToastService>().Unregister(); parent.Children.Remove(toast);
            foreach (var page in pages)
                await RequestFixtureLifecycle.DetachAsync(page, () => parent.Children.Remove(page));
            field.SetValue(null, previous);
        }
    }
    private static RequestFeatureStatus Features() => new() { RequestsEnabled = true, Allowed = true, State = "available", SeasonRequestsSupported = true, WatchlistTitlesSupported = true, WatchlistRequests = true, FollowSupported = true, DownloadProgressSupported = true };
    private static async Task LoadedBackdropAsync(StackPanel parent)
    {
        foreach (var (width, height) in new[] { (500d, 800d), (1920d, 1048d), (2566d, 984d), (3440d, 1408d), (3840d, 2128d), (5120d, 1440d) })
        {
            var page = new RequestDetailPage { Width = width, Height = height };
            parent.Children.Add(page);
            try
            {
                var item = new RequestMediaDetail { MediaType = "series", TmdbId = 17486,
                    Title = "Scrubs: Interns", Year = 2009, NumberOfSeasons = 1, NumberOfEpisodes = 11,
                    Status = "Ended", VoteAverage = 5.1, VoteCount = 21,
                    Creators = ["Bill Lawrence"], Networks = ["ABC"], Genres = ["Comedy"],
                    Overview = "Sunny, a whiz in both Pre-Med and Film, makes a video diary for her mother of her first year at Sacred Heart.",
                    Request = new() { Requestable = true } };
                Set(page, "_item", item); Set(page, "_features", Features()); Set(page, "_contentOwner", SiloPlayer.App.Services.GetRequiredService<RequestsApi>().CaptureDiscoveryOwner()); Invoke(page, "Render", item);
                ((FrameworkElement)page.FindName("LoadingLayer")).Visibility = Visibility.Collapsed;
                await LayoutAsync(page, width, height);
                if (width >= 1024 && ((Grid)page.FindName("HeroContent")).RowSpacing != 0)
                    throw new InvalidOperationException("Empty desktop hero row reserves a24px gap below its poster/copy.");
                var request = ((WrapPanel)page.FindName("ActionsPanel")).Children.OfType<Button>().Single(button => AutomationProperties.GetAutomationId(button) == "request");
                var expectedInk = ((SolidColorBrush)Application.Current.Resources["AccentForegroundBrush"]).Color;
                var glyph = Descendants(request).OfType<Microsoft.UI.Xaml.Shapes.Path>().FirstOrDefault();
                if (glyph?.Stroke is not SolidColorBrush ink || ink.Color != expectedInk)
                    throw new InvalidOperationException("Primary Request glyph is invisible against its accent background.");
                var facts = Descendants((FrameworkElement)page.FindName("MetadataPanel")).OfType<TextBlock>().Select(text => text.Text).ToArray();
                if (!facts.Contains("11 EPISODES") || facts.Contains("Comedy") || ((TextBlock)page.FindName("CrewText")).Text != "Created by Bill Lawrence  ·  Comedy")
                    throw new InvalidOperationException("External-title episode count or overview/crew/genre data placement differs from the current WebUI.");
                var info = (FrameworkElement)page.FindName("HeroInfo");
                double Top(string name) => ((FrameworkElement)page.FindName(name)).TransformToVisual(info).TransformPoint(new Windows.Foundation.Point()).Y;
                if (!(Top("MetadataPanel") < Top("ScorePanel") && Top("ScorePanel") < Top("OverviewText") && Top("OverviewText") < Top("CrewText") && Top("CrewText") < Top("ActionsPanel")))
                    throw new InvalidOperationException("External-title facts/score/overview/crew/action order differs.");
                if (!Descendants((FrameworkElement)page.FindName("ScorePanel")).OfType<Image>().Any())
                    throw new InvalidOperationException("External-title rating lacks the shared TMDB provider mark.");
                var hero = (FrameworkElement)page.FindName("HeroGrid");
                var before = hero.ActualHeight;
                var backdrop = page.FindName("BackdropImage");
                var decoded = new Microsoft.UI.Xaml.Media.Imaging.WriteableBitmap(4096, 2304);
                if (backdrop is Image image) image.Source = decoded;
                else if (backdrop is BackdropImage artwork) artwork.Source = decoded;
                else throw new InvalidOperationException("Unknown request backdrop presentation.");
                await LayoutAsync(page, width, height);
                Program.Log($"TRACE: loaded request backdrop viewport={width}x{height}, hero before={before}, after={hero.ActualHeight}.");
                if (Math.Abs(hero.ActualHeight - before) > 1)
                    throw new InvalidOperationException("Decoded backdrop changes external-title hero layout and displaces visible actions.");
                if (width >= 1024)
                {
                    var actions = (FrameworkElement)page.FindName("ActionsPanel");
                    var bottom = actions.TransformToVisual(page).TransformPoint(new Windows.Foundation.Point(0, actions.ActualHeight)).Y;
                    if (bottom > height || Math.Abs(hero.ActualHeight - height * .72) > 1)
                        throw new InvalidOperationException($"Loaded external-title actions exceed the viewport: bottom={bottom}, hero={hero.ActualHeight}.");
                }
                await MediaParityNativeFixture.CaptureAsync(page, $"requests-loaded-backdrop-{width:0}.png");
            }
            finally { await RequestFixtureLifecycle.DetachAsync(page, () => parent.Children.Remove(page)); }
        }
        Program.Log("PASS: actual decoded4096x2304 backdrop preserves external-title hero and visible actions at500x800/1920x1048/2566x984/3440x1408/3840x2128/5120x1440.");
    }
    private static async Task EditablePendingSeasonsAsync(StackPanel parent)
    {
        var item = new RequestMediaDetail { Title = "Editable season draft", MediaType = "series", Availability = "partial", Request = new() { Requestable = true },
            Seasons = [new() { SeasonNumber = 1, Availability = "available", AirDate = "2020-01-01", EpisodeCount = 8 },
                new() { SeasonNumber = 2, Availability = "missing", AirDate = "2021-01-01", EpisodeCount = 8 },
                new() { SeasonNumber = 3, Availability = "missing", AirDate = DateTime.UtcNow.AddYears(1).ToString("yyyy-MM-dd"), EpisodeCount = 8 }] };
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var submissions = new List<List<int>?>();
        var choosing = SiloPlayer.Views.Dialogs.RequestSeasonsDialog.PickAsync(parent.XamlRoot, item, seasons =>
        { submissions.Add(seasons?.ToList()); return gate.Task; });
        ContentDialog? dialog = null;
        try
        {
            await UntilAsync(() => NativeDialogs.IsRealized(dialog = OpenDialog(parent)));
            var checks = Descendants(dialog!).OfType<ToggleSwitch>().Where(toggle => toggle.Tag is int).ToArray();
            var second = checks.Single(toggle => (int)toggle.Tag == 2);
            ((IToggleProvider)new ToggleSwitchAutomationPeer(second).GetPattern(PatternInterface.Toggle)).Toggle();
            ((IToggleProvider)new ToggleSwitchAutomationPeer(second).GetPattern(PatternInterface.Toggle)).Toggle();
            ClickPrimary(dialog!); await UntilAsync(() => submissions.Count == 1);
            if (!second.IsEnabled || !submissions[0]!.SequenceEqual(new[] { 2 })) throw new InvalidOperationException("Pending season request disabled an editable choice or lost the submitted draft.");
            var upcoming = Descendants(dialog!).OfType<Button>().Single(button => Equals(button.Content, "Upcoming seasons"));
            ((IInvokeProvider)new ButtonAutomationPeer(upcoming).GetPattern(PatternInterface.Invoke)).Invoke();
            if (!checks.Single(toggle => (int)toggle.Tag == 3).IsOn || second.IsOn || dialog!.IsPrimaryButtonEnabled)
                throw new InvalidOperationException("Pending quick season edit failed, or re-enabled duplicate submission.");
            gate.SetException(new InvalidOperationException("Fixture rejection"));
            await UntilAsync(() => dialog!.IsPrimaryButtonEnabled && Descendants(dialog).OfType<TextBlock>().Any(text => text.Text.StartsWith("Request failed:")));
            if (!checks.Single(toggle => (int)toggle.Tag == 3).IsOn) throw new InvalidOperationException("Rejected season request discarded the edited draft.");
            gate = new(TaskCreationOptions.RunContinuationsAsynchronously); ClickPrimary(dialog!); await UntilAsync(() => submissions.Count == 2);
            if (!submissions[1]!.SequenceEqual(new[] { 3 })) throw new InvalidOperationException("Season retry did not submit the edited draft.");
            var latest = Descendants(dialog!).OfType<Button>().Single(button => Equals(button.Content, "Latest season"));
            ((IInvokeProvider)new ButtonAutomationPeer(latest).GetPattern(PatternInterface.Invoke)).Invoke();
            if (!second.IsOn || dialog!.IsPrimaryButtonEnabled) throw new InvalidOperationException("Latest season edits do not remain enabled under duplicate-submit protection.");
            gate.SetResult(); var result = await choosing;
            if (result?.Seasons == null || !result.Seasons.SequenceEqual(new[] { 3 })) throw new InvalidOperationException("Successful season result describes an unsubmitted newer draft.");
            Program.Log("PASS: actual pending season controls remain editable; quick edits cannot re-enable Submit, rejection retains the newer draft, retry/acknowledgment use the submitted snapshot.");
        }
        finally { gate.TrySetResult(); dialog?.Hide(); await choosing; }
    }
    private static void Set(object target, string name, object value) => target.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(target, value);
    private static object? Invoke(object target, string name, params object[] args) => target.GetType().GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(target, args);
    private static async Task LayoutAsync(FrameworkElement element, double width, double height) { element.Measure(new Windows.Foundation.Size(width, height)); element.Arrange(new Windows.Foundation.Rect(0, 0, width, height)); element.UpdateLayout(); await Task.Delay(100); }
    private static IEnumerable<DependencyObject> Descendants(DependencyObject root) { for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++) { var child = VisualTreeHelper.GetChild(root, index); yield return child; foreach (var next in Descendants(child)) yield return next; } }
    // Scrollbar gutter: the season list fits three seasons with no gutter, and with twenty-four it scrolls with its toggles clear of
    // the bar and Request/Cancel outside the scroll area, at default and Extra Large text.
    private static async Task SeasonsGutterAsync(StackPanel parent)
    {
        foreach (var count in new[] { 3, 24 })
        {
            var item = new RequestMediaDetail { Title = "Season gutter", MediaType = "series", Availability = "partial", Request = new() { Requestable = true },
                Seasons = Enumerable.Range(1, count).Select(number => new RequestMediaSeason { SeasonNumber = number, Availability = "missing", AirDate = $"{2000 + number}-01-01", EpisodeCount = 10 }).ToList() };
            var choosing = SiloPlayer.Views.Dialogs.RequestSeasonsDialog.PickAsync(parent.XamlRoot, item, _ => Task.CompletedTask);
            ContentDialog? dialog = null;
            try
            {
                await UntilAsync(() => NativeDialogs.IsRealized(dialog = OpenDialog(parent))); await Task.Delay(300); dialog!.UpdateLayout();
                var open = dialog!;
                ScrollViewer Seasons() => Descendants(open).OfType<ScrollViewer>().First(viewer => viewer.MaxHeight > 0 && viewer.MaxHeight <= 448 && Descendants(viewer).OfType<ToggleSwitch>().Any());
                if (count == 3) ScrollbarGutterSurfaces.Fits(Seasons(), 0, "Request seasons, three seasons");
                else await ScrollbarGutterSurfaces.OverflowAsync(Seasons, (DependencyObject)Seasons().Content, "Request seasons, twenty-four seasons", open, "gutter-request-seasons",
                    (viewer, at) => ScrollbarGutterSurfaces.Reachable(ScrollbarGutterSurfaces.Commands(open), viewer, at));
            }
            finally { dialog?.Hide(); await choosing; }
        }
    }
    private static ContentDialog? OpenDialog(StackPanel parent) => VisualTreeHelper.GetOpenPopupsForXamlRoot(parent.XamlRoot).SelectMany(popup => new[] { popup.Child }.Concat(Descendants(popup.Child))).OfType<ContentDialog>().FirstOrDefault();
    private static void ClickPrimary(ContentDialog dialog) { var button = Descendants(dialog).OfType<Button>().Single(button => (string?)button.Content == dialog.PrimaryButtonText); ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke(); }
    private static async Task UntilAsync(Func<bool> ready) { for (var attempt = 0; attempt < 200 && !ready(); attempt++) await Task.Delay(25); if (!ready()) throw new TimeoutException("Native request-detail fixture did not settle."); }
    private sealed class Handler : HttpMessageHandler
    {
        internal RequestMediaDetail Item = new(); internal bool FailCreate; internal int Creates; internal TaskCompletionSource? DelayCreate;
        internal List<string> Bodies { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/v2/requests" && request.Method == HttpMethod.Post)
            {
                Creates++; Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
                if (DelayCreate != null) await DelayCreate.Task.WaitAsync(cancellationToken);
                if (FailCreate) return new(HttpStatusCode.Conflict) { Content = new StringContent("{\"title\":\"Fixture rejection\"}", Encoding.UTF8, "application/problem+json") };
                Item.Request = new() { Status = "pending", State = "pending" };
                return Json(new MediaRequest { Id = "fixture-created", Status = "pending" });
            }
            if (path.StartsWith("/api/v2/requests/detail/", StringComparison.Ordinal)) return Json(Item);
            throw new InvalidOperationException("Unexpected request-detail fixture route: " + path);
        }
        private static HttpResponseMessage Json(object data) => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(data, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower }), Encoding.UTF8, "application/json") };
    }
}
