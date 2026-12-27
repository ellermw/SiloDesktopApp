using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Services;
using SiloPlayer.Services;
using SiloPlayer.ViewModels;
using SiloPlayer.Views;

/// <summary>
/// A viewer page is walked once after navigation. What it draws later, and what its controls write again (a card bound to another item,
/// a row heading when its cards arrive, the hero heading on a resize or a slide change), keeps the app's text size. The page is watched
/// through the call the shell makes, at large and extra large, with synthetic data. Selector: viewer-text-size.
/// </summary>
internal static class ViewerTextSizeNativeFixture
{
    internal static async Task RunAsync(StackPanel parent)
    {
        using var http = new HttpClient(new EmptyHandler());
        var client = new SiloApiClient(http);
        client.SetBaseUrl("https://viewer-text-size-fixture.invalid");
        client.SetProfile("fixture-profile");
        var api = new SettingsApi(client);
        var settings = new SettingsService(Path.Combine(Program.ResultDirectory, "viewer-text-size-settings"));
        var theme = new ThemeService(settings, api);
        var accessibility = new AccessibilityService(settings, theme);
        theme.ApplySavedTheme();
        var responses = new[] { "movie", "audiobook", "ebook" }.ToDictionary(type => type,
            _ => new TaskCompletionSource<MediaItemDetail>(TaskCreationOptions.RunContinuationsAsynchronously));
        var cache = new ItemDetailPrefetchCache((id, _) => responses.TryGetValue(id, out var response)
            ? response.Task : Task.FromResult(new MediaItemDetail { ContentId = id, Type = "movie" }));
        using var images = new ImageService(Path.Combine(Program.ResultDirectory, "viewer-text-size-cache"));
        using var services = new ServiceCollection()
            .AddSingleton(images).AddSingleton(http).AddSingleton(client).AddSingleton(api).AddSingleton(settings).AddSingleton(theme).AddSingleton(accessibility)
            .AddSingleton(new CatalogApi(client)).AddSingleton(new CardOverlayService(api))
            .AddSingleton(cache).AddSingleton(new EbooksApi(client))
            .AddTransient(provider => new ItemDetailViewModel(provider.GetRequiredService<CatalogApi>(), cache))
            .AddSingleton(new UICustomizationService(api)).AddSingleton(new ToastService())
            .BuildServiceProvider();
        var field = typeof(SiloPlayer.App).GetField("_services", BindingFlags.NonPublic | BindingFlags.Static)!;
        var original = (IServiceProvider)field.GetValue(null)!;
        field.SetValue(null, new Overlay(services, original));
        var failures = new List<string>();
        try
        {
            foreach (var (scale, factor) in new[] { ("large", 1.125), ("x-large", 1.25) })
                foreach (var width in new[] { 1440d, 480d })
                {
                    accessibility.Apply(scale, "default", false, parent);
                    try
                    {
                        Require(Math.Abs(accessibility.TextScaleFactor - factor) < .001, $"{scale}: the factor is {accessibility.TextScaleFactor}.");
                        await RunPageAsync(parent, accessibility, factor, width, scale);
                        Program.Log($"PASS: {scale} at {width:0}: late cards, rebound cards, a late row and the hero keep the text size.");
                    }
                    catch (Exception ex) { failures.Add($"{scale} at {width:0}: {ex.Message}"); Program.Log($"FAIL: {scale} at {width:0}: {ex}"); }
                }
            await DeferredSlotsAsync(parent, accessibility);
            foreach (var (type, response) in responses) await DetailAsync(parent, accessibility, type, response);
            accessibility.Apply("default", "default", false, parent);
            await DefaultIsIdleAsync(parent, accessibility);
            if (failures.Count > 0) throw new InvalidOperationException(string.Join(Environment.NewLine, failures));
            Program.Log("PASS: VIEWER_TEXT_SIZE what a viewer page draws later keeps the app's text size.");
        }
        finally
        {
            accessibility.Apply("default", "default", false, parent);
            field.SetValue(null, original);
        }
    }

    private static async Task RunPageAsync(StackPanel parent, AccessibilityService accessibility, double factor, double width, string scale)
    {
        var column = new StackPanel { Width = width, Spacing = 24, Background = (Brush)Application.Current.Resources["AppBackgroundBrush"] };
        var page = new Page { Content = column, HorizontalAlignment = HorizontalAlignment.Left };
        var heading = new TextBlock { Text = "Drawn before the walk", FontSize = 20 };
        column.Children.Add(heading);
        parent.Children.Add(page);
        var watch = new PageWatch(page.DispatcherQueue);
        try
        {
            page.UpdateLayout(); await Task.Delay(80);
            // What the shell does after a navigation: walk the page, then watch what it draws from then on.
            accessibility.ApplySaved(page);
            watch.WatchViewerPage(accessibility, page);
            await UntilAsync(() => watch.Watching, "the page was not watched");
            Size(heading, 20 * factor, "text drawn before the walk");

            // An episode rail that loads after the walk.
            var rail = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16, Padding = new Thickness(24, 0, 24, 0) };
            var current = Card(width, Episode("late-one", "The Current Episode", current: true));
            var other = Card(width, Episode("late-two", "Another Episode", current: false));
            rail.Children.Add(current); rail.Children.Add(other);
            column.Children.Add(rail);
            await SizedAsync(current, "SubtitleText", 14 * factor, "a late episode card's title");
            Size(Text(current, "TitleText"), 12 * factor, "a late episode card's date line");
            Size(Text(current, "TimeLeftText"), 12 * factor, "a late episode card's runtime");

            // A recycled card is bound to another item and writes its design sizes again.
            current.MediaItem = Episode("late-three", "A Rebound Episode", current: false);
            await SizedAsync(current, "SubtitleText", 14 * factor, "a rebound episode card's title");
            Size(Text(current, "TitleText"), 12 * factor, "a rebound episode card's date line");
            current.MediaItem = new() { ContentId = "late-movie", Type = "movie", Title = "A Rebound Movie", ItemSource = "continue_watching", PositionSeconds = 600, DurationSeconds = 6000 };
            await SizedAsync(current, "TitleText", 13 * factor, "a card rebound to another kind of item");
            Size(Text(current, "TimeLeftText"), 12 * factor, "a rebound card's time left");

            // A Home row that is shown loading and gets its cards afterwards.
            var row = new SectionRow { Width = width };
            row.Section = new() { Id = "late-row", Title = "Recently added", SectionType = "recently_added" };
            column.Children.Add(row);
            await UntilAsync(() => row.FindName("SectionTitle") is TextBlock { IsLoaded: true }, "the late row did not load");
            await Task.Delay(150);
            row.Section = new() { Id = "late-row", Title = "Recently added", SectionType = "recently_added", LoadCompleted = true,
                Items = [new() { ContentId = "late-row-item", Title = "Fixture movie", Type = "movie", Year = 2026 }] };
            await SizedAsync(row, "SectionTitle", 20 * factor, "a late Home row's heading");

            // The hero heading is chosen again from the window's width on every resize and slide.
            var hero = new HeroCarousel { Width = Math.Min(width, 1000) };
            var host = new Grid { Height = 600 }; host.Children.Add(hero);
            column.Children.Add(host);
            hero.ItemsSource = new List<MediaItem>
            {
                new() { ContentId = "hero-one", Type = "movie", Title = "First Title", Overview = "A short synthetic overview.", Year = 2026, ContentRating = "PG", Genres = ["Drama"] },
                new() { ContentId = "hero-two", Type = "movie", Title = "Other Title", Overview = "Another synthetic overview.", Year = 2025, ContentRating = "PG", Genres = ["Drama"] },
            };
            host.UpdateLayout(); await Task.Delay(250);
            var window = ((FrameworkElement)hero.XamlRoot.Content).ActualWidth;
            var title = window >= 1280 ? 72d : window >= 1024 ? 60d : window >= 640 ? 48d : 36d;
            var overview = window >= 640 ? 16d : 14d;
            Size(Text(hero, "HeroTitle"), title * factor, "the hero heading");
            hero.Width -= 80; host.UpdateLayout(); await Task.Delay(200);
            Size(Text(hero, "HeroTitle"), title * factor, "the hero heading after a resize");
            Size(Text(hero, "HeroTitleShadow"), title * factor, "the hero heading's shadow after a resize");
            Size(Text(hero, "HeroOverview"), overview * factor, "the hero overview after a resize");
            typeof(HeroCarousel).GetField("_currentIndex", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(hero, 1);
            typeof(HeroCarousel).GetMethod("ShowCurrentItem", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(hero, null);
            await Task.Delay(500);
            var meta = Descendants<TextBlock>((FrameworkElement)hero.FindName("HeroMetaPillsRow")).Where(block => block.Text == "2025").ToList();
            Require(meta.Count == 1, $"the next slide's year was drawn {meta.Count} times");
            Size(meta[0], 13.12 * factor, "the next slide's metadata line");
            Size(Text(hero, "HeroTitle"), title * factor, "the hero heading of the next slide");

            await MediaParityNativeFixture.CaptureAsync(column, $"viewer-text-size-{scale}-{width:0}.png");

            // A kept page that is left and shown again is watched again, and what arrived meanwhile is sized.
            watch.Stop();
            var meanwhile = new TextBlock { Text = "Arrived while away", FontSize = 16 };
            column.Children.Add(meanwhile);
            await Task.Delay(100);
            Size(meanwhile, 16, "text added to a page that is not watched");
            watch.WatchViewerPage(accessibility, page);
            await UntilAsync(() => Math.Abs(meanwhile.FontSize - 16 * factor) < .01, "the returned page did not size what had arrived");
            var after = new TextBlock { Text = "Arrived after the return", FontSize = 16 };
            column.Children.Add(after);
            await UntilAsync(() => Math.Abs(after.FontSize - 16 * factor) < .01, "the returned page is not watched");
            Size(heading, 20 * factor, "text drawn before the first walk, after the return");
        }
        finally
        {
            watch.Stop();
            parent.Children.Remove(page);
            await Task.Delay(100); // deliver Unloaded before the services go
        }
    }

    private static async Task DeferredSlotsAsync(StackPanel parent, AccessibilityService accessibility)
    {
        var factor = accessibility.TextScaleFactor;
        var ready = false;
        var row = new SectionRow { Width = 480 };
        typeof(SectionRow).GetMethod("SlicePosterCards", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(row, [new Func<bool>(() => ready), row.Width]);
        row.Section = new() { Id = "sliced", Title = "For You", SectionType = "recently_added", LoadCompleted = true,
            Items = [.. Enumerable.Range(0, 16).Select(i => new MediaItem { ContentId = $"poster-{i}", Type = "movie", Title = $"Poster {i}", Year = 2026 })] };
        var repeater = (ItemsRepeater)row.FindName("CardsRepeater");
        var slot = new SlicedContent { Width = 240, Height = 240 };
        var page = new Page { Content = new StackPanel { Children = { row, slot } } };
        var watch = new PageWatch(page.DispatcherQueue);
        parent.Children.Add(page);
        try
        {
            await UntilAsync(() => slot.IsLoaded && repeater.TryGetElement(0) is SlicedContent { IsLoaded: true } first
                && first.Children.FirstOrDefault() is Border, "poster placeholder missing");
            accessibility.ApplySaved(page);
            watch.WatchViewerPage(accessibility, page);
            await UntilAsync(() => watch.Watching, "slots were not watched");
            ready = true;
            typeof(SlicedContent).GetMethod("ResumePendingBuilds", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, null);
            await CheckPosterAsync(0);
            var scroll = (ScrollViewer)row.FindName("CardsScrollViewer");
            scroll.ChangeView(scroll.ScrollableWidth, null, null, true);
            await UntilAsync(() => scroll.HorizontalOffset > 0, "poster row did not scroll");
            await CheckPosterAsync(15);

            Func<UIElement> build = () => new EpisodeCardCaption(new() { ContentId = "rail", Title = "Episode", EpisodeNumber = 1 },
                null, hideOverview: false, compactTv: false, current: false, seriesRail: true);
            typeof(SlicedContent).GetMethod("Prepare", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(slot, [build, new Func<bool>(() => true), null]);
            await UntilAsync(() => slot.Children.FirstOrDefault() is EpisodeCardCaption caption && Math.Abs(caption.TitleText.FontSize - 14 * factor) < .01,
                "deferred series episode title was not scaled");
            Size(((EpisodeCardCaption)slot.Children[0]).MetadataText, 12 * factor, "deferred series metadata");
        }
        finally { watch.Stop(); parent.Children.Remove(page); await Task.Delay(100); }

        async Task CheckPosterAsync(int index)
        {
            PosterCard? CardAtIndex() => (repeater.TryGetElement(index) as SlicedContent)?.Children.OfType<PosterCard>().FirstOrDefault();
            await UntilAsync(() => CardAtIndex() != null, $"poster {index} did not build");
            var poster = CardAtIndex()!;
            await SizedAsync(poster, "TitleText", 14 * factor, $"deferred poster {index}");
            Size(Text(poster, "EpisodeTitleText"), 12 * factor, $"deferred poster {index} episode title");
            Size(Text(poster, "SubtitleText"), 11 * factor, $"deferred poster {index} metadata");
        }
    }

    private static async Task DetailAsync(StackPanel parent, AccessibilityService accessibility, string type, TaskCompletionSource<MediaItemDetail> response)
    {
        var factor = accessibility.TextScaleFactor;
        var frame = new Frame { Width = 1100, Height = 720 };
        var watch = new PageWatch(frame.DispatcherQueue);
        Require(frame.Navigate(typeof(ItemDetailPage), type), $"could not open {type}");
        var page = (ItemDetailPage)frame.Content;
        parent.Children.Add(frame);
        try
        {
            await UntilAsync(() => page.IsLoaded && page.ActualWidth > 0, $"{type} page did not load");
            accessibility.ApplySaved(page);
            watch.WatchViewerPage(accessibility, page);
            await UntilAsync(() => watch.Watching, $"{type} page was not watched");
            Require(((ScrollViewer)page.FindName("ContentScroll")).Visibility == Visibility.Collapsed, "detail content was visible during the walk");
            response.SetResult(new MediaItemDetail
            {
                ContentId = type, Type = type, Title = "Delayed detail", Year = 2026, Overview = "Late overview", UserState = new(), UserRating = 3,
                Extras = type == "movie" ? [new() { ContentId = "extra", Kind = "featurette", Title = "Late featurette" }] : [],
                Crew = [new() { Job = "Author", Name = "Author" }, new() { Job = "Narrator", Name = "Narrator" }],
                Audiobook = type == "audiobook" ? new() { OtherNarrations = [new() { ContentId = "alternative" }] } : null,
            });
            if (type == "movie")
            {
                await SizedAsync(page, "YearText", 11 * factor, "late detail metadata");
                var overview = (ExpandableDescription)page.FindName("OverviewText");
                Size((TextBlock)overview.Children[0], 15 * factor, "late detail overview");
                var extras = (StackPanel)page.FindName("ExtrasGroupsPanel");
                await UntilAsync(() => Descendants<TextBlock>(extras).Any(t => t.Text == "Late featurette" && Math.Abs(t.FontSize - 13 * factor) < .01),
                    "late detail extra caption was not scaled");
                return;
            }

            await SizedAsync(page, "AudiobookTitleText", 48 * factor, $"{type} title");
            foreach (var (width, title, credit) in new[] { (480d, 24d, 14d), (800d, 36d, 16d), (1100d, 48d, 16d) })
            {
                frame.Width = width;
                frame.UpdateLayout();
                await UntilAsync(() => Math.Abs(page.ActualWidth - width) < 1, $"{type} did not resize to {width}");
                CheckSizes();
                accessibility.ApplySaved(page);
                CheckSizes();

                void CheckSizes()
                {
                    var heading = Text(page, "AudiobookTitleText");
                    Size(heading, title * factor, $"{type} title at {width}");
                    Require(Math.Abs(heading.LineHeight - title * 1.08 * factor) < .01, $"{type} line height at {width}");
                    Size(Text(page, "BookAuthorLine"), credit * factor, $"{type} author at {width}");
                    if (type != "audiobook") return;
                    Size(Text(page, "BookNarratorLine"), credit * factor, $"narrator at {width}");
                    var picker = (HyperlinkButton)page.FindName("NarrationPickerButton");
                    Require(Math.Abs(picker.FontSize - credit * factor) < .01, $"narration picker at {width}");
                    Size((TextBlock)((StackPanel)picker.Content).Children[0], credit * factor, $"picker label at {width}");
                }
            }
        }
        finally
        {
            watch.Stop();
            response.TrySetCanceled();
            frame.Navigate(typeof(Page));
            frame.BackStack.Clear();
            parent.Children.Remove(frame);
            await Task.Delay(100);
        }
    }

    private static async Task DefaultIsIdleAsync(StackPanel parent, AccessibilityService accessibility)
    {
        var column = new StackPanel { Width = 600 };
        var page = new Page { Content = column };
        parent.Children.Add(page);
        var watch = new PageWatch(page.DispatcherQueue);
        try
        {
            page.UpdateLayout(); await Task.Delay(80);
            accessibility.ApplySaved(page);
            watch.WatchViewerPage(accessibility, page);
            var card = Card(600, Episode("default-one", "A Default Episode", current: false));
            column.Children.Add(card);
            await SizedAsync(card, "SubtitleText", 14, "a card at the default text size");
            Require(!watch.Watching && watch.Walks == 0, "the page was watched at the default text size");
            Program.Log("PASS: at the default text size nothing is walked or watched.");
        }
        finally { watch.Stop(); parent.Children.Remove(page); await Task.Delay(100); }
    }

    /// <summary>The app's own watch, which the fixture project cannot name: it is made and called as the shell does.</summary>
    private sealed class PageWatch
    {
        private const BindingFlags Members = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        private static readonly Type Watch = typeof(SiloPlayer.App).Assembly.GetType("SiloPlayer.Services.TextSizeWatch", throwOnError: true)!;
        private readonly object _watch;

        internal PageWatch(Microsoft.UI.Dispatching.DispatcherQueue queue) => _watch = Activator.CreateInstance(Watch, Members, null, [queue], null)!;
        internal bool Watching => (bool)Watch.GetProperty("Watching", Members)!.GetValue(_watch)!;
        internal int Walks => (int)Watch.GetProperty("Walks", Members)!.GetValue(_watch)!;
        internal void WatchViewerPage(AccessibilityService accessibility, object page)
            => Watch.GetMethod("WatchViewerPage", Members)!.Invoke(_watch, [accessibility, page]);
        internal void Stop() => Watch.GetMethod("Stop", Members)!.Invoke(_watch, null);
    }

    private static MediaItem Episode(string id, string title, bool current) => new()
    {
        ContentId = id, Type = "episode", Title = title, SeasonNumber = 1, EpisodeNumber = 2, Runtime = 44,
        ItemSource = "episode_carousel", Badges = current ? ["now_viewing"] : [],
    };

    private static LandscapeCard Card(double width, MediaItem item) => new() { Width = width >= 700 ? 240 : 200, MediaItem = item };

    private static TextBlock Text(FrameworkElement owner, string name) => (TextBlock)owner.FindName(name);

    private static async Task SizedAsync(FrameworkElement owner, string name, double expected, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (owner.FindName(name) is not TextBlock { IsLoaded: true } text || Math.Abs(text.FontSize - expected) > .01)
        {
            if (DateTime.UtcNow > deadline)
                throw new InvalidOperationException($"{what}: expected {expected:0.##}, got {(owner.FindName(name) as TextBlock)?.FontSize:0.##}.");
            await Task.Delay(30);
        }
    }

    private static async Task UntilAsync(Func<bool> condition, string message)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new InvalidOperationException(message);
            await Task.Delay(30);
        }
    }

    private static void Size(TextBlock text, double expected, string what)
        => Require(Math.Abs(text.FontSize - expected) < .01, $"{what}: expected {expected:0.##}, got {text.FontSize:0.##}.");

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is T match) yield return match;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }

    private sealed class Overlay(IServiceProvider primary, IServiceProvider fallback) : IServiceProvider
    {
        public object? GetService(Type type) => primary.GetService(type) ?? fallback.GetService(type);
    }

    private sealed class EmptyHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("{}") });
    }
}
