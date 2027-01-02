using System.Net;
using System.Reflection;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using SiloPlayer.ViewModels;
using SiloPlayer.Views;

/// <summary>
/// Home while it loads (official #6555) and the Featured heading (#6545), with synthetic data at 1440 and 480 wide:
/// a loading row is as high as the row that replaces it, the banner placeholder appears only for a profile whose Home
/// had one, rows stay where they are when they load, and an episode slide is headed by its series with its own title
/// beneath. A Home or library row the server may title after its items shows a heading placeholder until they arrive,
/// and its header keeps its bounds (official #6547). Selector: home-loading-layout.
/// </summary>
internal static class HomeLoadingLayoutNativeFixture
{
    private const string Host = "https://home-loading.invalid";

    internal static async Task RunAsync(StackPanel parent)
    {
        var failures = new List<string>();
        foreach (var width in new[] { 1440d, 480d })
            await RowHeightsAsync(parent, width, failures);
        if (failures.Count > 0) throw new InvalidOperationException(string.Join(Environment.NewLine, failures));
        Program.Log("PASS: HOME_LOADING_ROWS every loading row is as high as the row that replaces it.");
        foreach (var width in new[] { 1440d, 480d })
            await HeadingsAsync(parent, width, failures);
        if (failures.Count > 0) throw new InvalidOperationException(string.Join(Environment.NewLine, failures));
        Program.Log("PASS: HOME_ROW_HEADINGS a retitled row's heading waits for its items and no header changes bounds.");
    }

    internal static async Task RunPageAsync(Window window, StackPanel parent)
    {
        await RunAsync(parent);
        var previous = window.Content;
        var previousSize = window.AppWindow.Size;
        var previousLocale = LocaleService.Shared.Current.Resolution;
        if (window.AppWindow.Presenter is OverlappedPresenter presenter) presenter.SetBorderAndTitleBar(false, false);
        var logo = await HeroTitleLogoNativeFixture.LogoPngAsync(parent, "THE LONG ROAD", 120, Windows.UI.Color.FromArgb(255, 245, 197, 66));
        var failures = new List<string>();
        try
        {
            LocaleService.Shared.Apply(LocaleService.Shared.Create(AppLocaleResolution.Resolve(null, ["en"], "de-DE")));
            foreach (var (width, height) in new[] { (1440, 900), (480, 900) })
            {
                try { await PageAsync(window, width, height, logo, failures); }
                catch (Exception ex) { failures.Add($"{width}: {ex.Message}"); Program.Log($"FAIL: {width}: {ex}"); }
            }
            try { await HeroTextSizeAsync(window, logo, failures); }
            catch (Exception ex) { failures.Add("hero text size: " + ex.Message); Program.Log($"FAIL: hero text size: {ex}"); }
        }
        finally
        {
            LocaleService.Shared.Apply(LocaleService.Shared.Create(previousLocale));
            window.Content = previous;
            window.AppWindow.Resize(previousSize);
        }
        if (failures.Count > 0) throw new InvalidOperationException(string.Join(Environment.NewLine, failures));
        Program.Log("PASS: HOME_LOADING_PAGE banner record, top padding, rows in place and the series heading.");
    }

    // ----- Headings -------------------------------------------------------------------------------------------------------

    private static async Task HeadingsAsync(StackPanel parent, double width, List<string> failures)
    {
        var column = new StackPanel { Width = width, Background = Brush("AppBackgroundBrush") };
        var cases = new (string Type, string Loading, string Loaded, bool Library)[]
        {
            ("because_you_watched", "Because You Watched", "Because You Watched Dune", false),
            ("recently_added", "Recently Added Movies", "Recently Added Movies", false),
            ("recommended_for_you", "Recommended for You", "Popular on This Server", true),
            ("recently_added", "Recently Added TV", "Recently Added TV", true),
        };
        var rows = new List<SectionRow>();
        var bars = new Dictionary<int, Windows.Foundation.Rect>();
        HomeSectionWithItems Section(int index, bool loaded) => new()
        {
            Id = "heading-" + index, SectionType = cases[index].Type, Title = loaded ? cases[index].Loaded : cases[index].Loading,
            LoadCompleted = loaded, Items = loaded ? new([Item("movie", "A film for heading " + index)]) : new(),
        };
        for (var index = 0; index < cases.Length; index++)
        {
            // As the pages make them: the library or Home mark first, then the row's content, then where its heading leads.
            var row = cases[index].Library ? new SectionRow { Width = width, LibraryId = 7 } : new SectionRow { Width = width };
            if (!cases[index].Library) typeof(SectionRow).GetProperty("IsHomeRow", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(row, true);
            row.Section = Section(index, loaded: false);
            row.UseSectionBrowseLinks = true;
            row.OnViewAll = () => { };
            rows.Add(row); column.Children.Add(row);
        }
        var scroller = new ScrollViewer { Content = column, Height = 900, Width = width };
        parent.Children.Add(scroller);
        try
        {
            await Settle(column);
            var loadingBounds = rows.Select(HeaderBounds).ToArray();
            for (var index = 0; index < cases.Length; index++)
            {
                var (type, title, loaded, library) = cases[index];
                var row = rows[index];
                var name = $"{width}: the loading {(library ? "library" : "Home")} row '{title}'";
                var placeholder = (FrameworkElement)row.FindName("HeadingPlaceholder");
                if (title != loaded)
                {
                    var bar = bars[index] = Bounds((FrameworkElement)row.FindName("HeadingPlaceholderBar"), row);
                    if (placeholder.Visibility != Visibility.Visible || Math.Abs(bar.Width - 192) > .6 || Math.Abs(bar.Height - 28) > .6)
                        failures.Add($"{name} must show a 192 by 28 heading placeholder, not {placeholder.Visibility} {bar.Width:F1} by {bar.Height:F1}.");
                    foreach (var part in new[] { "SectionTitle", "TitleLinkBtn", "ExploreAllBtn", "PinSectionBtn" })
                        if (Shows(row, part)) failures.Add($"{name} must not show {part}.");
                    if (Microsoft.UI.Xaml.Input.FocusManager.FindFirstFocusableElement((FrameworkElement)row.FindName("SectionHeader")) is { } focusable)
                        failures.Add($"{name} can focus {focusable.GetType().Name} in its header.");
                    if (Announced(row).FirstOrDefault(said => said.Contains(title, StringComparison.Ordinal)) is { } spoken)
                        failures.Add($"{name} still says '{spoken}' to a screen reader.");
                }
                else
                {
                    if (placeholder.Visibility == Visibility.Visible) failures.Add($"{name} must keep its title, not show a placeholder.");
                    CheckTitled(row, name, title, library);
                }
            }
            await MediaParityNativeFixture.CaptureAsync(column, $"home-row-headings-loading-{width:0}.png");

            // The same row control takes the read: on Home as a new section, on a library page after letting go of the old one.
            for (var index = 0; index < cases.Length; index++)
            {
                if (cases[index].Library) rows[index].Section = null;
                rows[index].Section = Section(index, loaded: true);
            }
            await Settle(column);
            for (var index = 0; index < cases.Length; index++)
            {
                var (_, _, loaded, library) = cases[index];
                var row = rows[index];
                var name = $"{width}: the loaded {(library ? "library" : "Home")} row '{loaded}'";
                if (((FrameworkElement)row.FindName("HeadingPlaceholder")).Visibility == Visibility.Visible) failures.Add($"{name} kept its heading placeholder.");
                CheckTitled(row, name, loaded, library);
                if (bars.TryGetValue(index, out var placed))
                {
                    var heading = Bounds((FrameworkElement)row.FindName("TitleLinkTitle"), row);
                    if (Math.Abs(placed.X - heading.X) > .6 || Math.Abs(placed.Y - heading.Y) > .6 || Math.Abs(placed.Height - heading.Height) > .6)
                        failures.Add($"{name} heading {heading} is not where its placeholder {placed} was.");
                }
                var before = loadingBounds[index];
                var after = HeaderBounds(row);
                if (Math.Abs(before.X - after.X) > .6 || Math.Abs(before.Y - after.Y) > .6 || Math.Abs(before.Width - after.Width) > .6 || Math.Abs(before.Height - after.Height) > .6)
                    failures.Add($"{name} header moved from {before} to {after}.");
                Program.Log($"Home row heading {width} '{loaded}': loading {before}, loaded {after}.");
            }
            await MediaParityNativeFixture.CaptureAsync(column, $"home-row-headings-loaded-{width:0}.png");
        }
        finally { parent.Children.Remove(scroller); }

        void CheckTitled(SectionRow row, string name, string title, bool library)
        {
            if (!Shows(row, "TitleLinkBtn") || ((TextBlock)row.FindName("TitleLinkTitle")).Text != title)
                failures.Add($"{name} must show its title as a link.");
            if (!Shows(row, "ExploreAllBtn")) failures.Add($"{name} must offer Explore all.");
            if (Shows(row, "PinSectionBtn") != library) failures.Add($"{name} {(library ? "must" : "must not")} have a pin.");
        }
    }

    private static bool Shows(SectionRow row, string name) => ((FrameworkElement)row.FindName(name)).Visibility == Visibility.Visible;

    private static Windows.Foundation.Rect HeaderBounds(SectionRow row) => Bounds((FrameworkElement)row.FindName("SectionHeader"), row);

    private static Windows.Foundation.Rect Bounds(FrameworkElement element, UIElement relative)
    {
        var origin = element.TransformToVisual(relative).TransformPoint(default);
        return new(origin.X, origin.Y, element.ActualWidth, element.ActualHeight);
    }

    // What a screen reader can meet under an element: names, descriptions and text of everything shown.
    private static IEnumerable<string> Announced(DependencyObject element)
    {
        if (element is UIElement { Visibility: Visibility.Collapsed }) yield break;
        if (Microsoft.UI.Xaml.Automation.AutomationProperties.GetAccessibilityView(element) != Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw)
        {
            yield return Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(element);
            yield return Microsoft.UI.Xaml.Automation.AutomationProperties.GetHelpText(element);
            if (element is TextBlock text) yield return text.Text;
        }
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(element); i++)
            foreach (var said in Announced(VisualTreeHelper.GetChild(element, i))) yield return said;
    }

    // The placeholder's line grows with the profile's text size as the heading does. The loaded title is short: one that wraps is a line higher.
    private static async Task HeadingTextSizeAsync(Grid root, double factor, List<string> failures)
    {
        var loading = HomeRow(root.ActualWidth, new() { Id = "size-loading", Title = "Seasonal Picks", SectionType = "seasonal_themed" });
        var loaded = HomeRow(root.ActualWidth, new() { Id = "size-loaded", Title = "Spooky Season", SectionType = "seasonal_themed",
            LoadCompleted = true, Items = new([Item("movie", "A film at a larger text size")]) });
        var column = new StackPanel();
        foreach (var row in new[] { loading, loaded })
        {
            row.UseSectionBrowseLinks = true;
            row.OnViewAll = () => { };
            column.Children.Add(row);
        }
        root.Children.Clear();
        root.Children.Add(column);
        await Settle(root);
        var before = HeaderBounds(loading);
        var after = HeaderBounds(loaded);
        var bar = ((FrameworkElement)loading.FindName("HeadingPlaceholderBar")).ActualHeight;
        if (Math.Abs(bar - 28 * factor) > 1 || Math.Abs(before.Height - after.Height) > .6)
            failures.Add($"Extra Large text: the placeholder is {bar:F1} high, not {28 * factor:F1}; the loading header {before.Height:F1}, the loaded one {after.Height:F1}.");
        Program.Log($"Row heading at Extra Large: loading {before.Height:F1}, loaded {after.Height:F1}.");
    }

    // ----- Text size ------------------------------------------------------------------------------------------------------

    // The window's width chooses the episode title's size on every slide and resize; the profile's text size stays on top.
    private static async Task HeroTextSizeAsync(Window window, byte[] logo, List<string> failures)
    {
        var field = typeof(SiloPlayer.App).GetField("_services", BindingFlags.NonPublic | BindingFlags.Static)!;
        var original = (IServiceProvider)field.GetValue(null)!;
        var local = new SettingsService(Path.Combine(Program.ResultDirectory, "home-loading-text-size"));
        var saved = local.Load(); saved.UiTextScale = "x-large"; local.Save(saved);
        using var wire = new Wire { Logo = logo };
        using var http = new HttpClient(wire);
        using var images = new ImageService(Path.Combine(Program.ResultDirectory, "home-loading-images-text-size"));
        var client = new SiloApiClient(http); client.SetBaseUrl(Host);
        var settings = new SettingsApi(client);
        var accessibility = new AccessibilityService(local, new ThemeService(local, settings));
        field.SetValue(null, new TextSizeServices(original, accessibility, local, client, http, images, settings));
        var hero = new HeroCarousel();
        var root = new Grid { Background = Brush("AppBackgroundBrush") };
        root.Children.Add(new ScrollViewer { Content = hero, VerticalScrollBarVisibility = ScrollBarVisibility.Hidden });
        window.Content = root;
        try
        {
            await ResizeClientAsync(window, root, 1440, 900);
            hero.ItemsSource = new List<MediaItem>
            {
                new() { ContentId = "size-one", Type = "episode", Title = "The Return", SeriesTitle = "The Long Road", SeasonNumber = 2, EpisodeNumber = 5 },
                new() { ContentId = "size-two", Type = "episode", Title = "Low Tide", SeriesTitle = "The Quiet Harbour", SeasonNumber = 1, EpisodeNumber = 3 },
            };
            await Settle(root);
            // What a page does when it is shown.
            accessibility.ApplySaved(root);
            await Settle(root);
            var factor = accessibility.TextScaleFactor;
            if (factor <= 1) failures.Add("the fixture's Extra Large text size did not apply.");
            var title = (TextBlock)hero.FindName("HeroEpisodeTitle");
            var shadow = (TextBlock)hero.FindName("HeroEpisodeTitleShadow");
            void Check(string when, double viewport)
            {
                var (size, line) = HomeHeroTitle.EpisodeTitleType(viewport);
                foreach (var (name, text) in new[] { ("title", title), ("shadow", shadow) })
                    if (Math.Abs(text.FontSize - size * factor) > .01 || Math.Abs(text.LineHeight - line * factor) > .01)
                        failures.Add($"Extra Large text, {when}: the episode {name} is {text.FontSize}/{text.LineHeight}, not {size * factor}/{line * factor}.");
                Program.Log($"Hero episode title at Extra Large, {when}: {title.FontSize}/{title.LineHeight}.");
            }
            Check("first slide", root.ActualWidth);
            ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(
                (Button)hero.FindName("NextButton")).GetPattern(Microsoft.UI.Xaml.Automation.Peers.PatternInterface.Invoke)!).Invoke();
            await Settle(root);
            if (title.Text != "Low Tide") failures.Add("the hero did not change slide for the text-size check.");
            Check("after a slide change", root.ActualWidth);
            await MediaParityNativeFixture.CaptureAsync(root, "home-hero-x-large-1440.png");
            await ResizeClientAsync(window, root, 480, 900);
            Check("after a resize", root.ActualWidth);
            await MediaParityNativeFixture.CaptureAsync(root, "home-hero-x-large-480.png");
            await HeadingTextSizeAsync(root, factor, failures);
        }
        finally
        {
            window.Content = new Grid();
            await Task.Delay(150);
            field.SetValue(null, original);
        }
    }

    private sealed class TextSizeServices(IServiceProvider fallback, AccessibilityService accessibility, SettingsService local,
        SiloApiClient client, HttpClient http, ImageService images, SettingsApi settings) : IServiceProvider
    {
        public object? GetService(Type type) => type == typeof(AccessibilityService) ? accessibility : type == typeof(SettingsService) ? local
            : type == typeof(SiloApiClient) ? client : type == typeof(HttpClient) ? http : type == typeof(ImageService) ? images
            : type == typeof(SettingsApi) ? settings : fallback.GetService(type);
    }

    // ----- Rows -----------------------------------------------------------------------------------------------------------

    private static async Task RowHeightsAsync(StackPanel parent, double width, List<string> failures)
    {
        var column = new StackPanel { Width = width, Background = Brush("AppBackgroundBrush") };
        var pairs = new List<(string Name, SectionRow Loading, SectionRow Loaded)>();
        foreach (var (name, type, titleKey, items) in new (string, string, string?, MediaItem[])[]
        {
            ("Recently added", "recently_added", null, [Item("movie", "A film with a long enough title to trim"), Item("movie", "Second film")]),
            ("Next up", "next_up", null, [Episode("Pilot"), Episode("The one after it")]),
            ("Continue watching", "continue_watching", null, [Episode("Pilot", position: 300), Episode("Another", position: 600)]),
            ("Continue reading", "continue_watching", "home.section.continueReading", [Item("ebook", "A book", position: 30)]),
            ("Continue listening", "continue_watching", "home.section.continueListening", [Item("audiobook", "An audiobook", position: 30)]),
            ("Listening now", "continue_listening", null, [Item("audiobook", "Another audiobook", position: 30)]),
            // Official #2362: movies, and movies beside books, keep the row wide.
            ("Continue films", "continue_watching", null, [Item("movie", "A film", position: 300), Item("movie", "Another film", position: 600)]),
            ("Continue films and books", "continue_watching", null, [Item("movie", "A third film", position: 300), Item("ebook", "Second book", position: 30)]),
            // A row of audiobooks alone draws square covers one poster size down.
            ("Recently added audiobooks", "recently_added", "home.section.recentlyAddedAudiobooks", [Item("audiobook", "New audiobook"), Item("audiobook", "Newer audiobook")]),
            ("Recently released audiobooks", "recently_released", "home.section.recentlyReleasedAudiobooks", [Item("audiobook", "Released audiobook")]),
            // A mixed row draws its audiobooks square among the upright posters.
            (MixedRow, "recently_added", null, [Item("movie", "A film beside a book"), Item("audiobook", "An audiobook beside a film")]),
        })
        {
            var loading = HomeRow(width, new() { Id = "loading-" + pairs.Count, Title = name, SectionType = type, TitleKey = titleKey });
            var loaded = HomeRow(width, new() { Id = "loaded-" + pairs.Count, Title = name, SectionType = type, TitleKey = titleKey, LoadCompleted = true, Items = new(items) });
            pairs.Add((name, loading, loaded));
            column.Children.Add(loading); column.Children.Add(loaded);
        }
        var collections = HomeRow(width, new() { Id = "loading-collections", Title = "Collections", SectionType = "collection_posters" });
        var collected = HomeRow(width, new() { Id = "loaded-collections", Title = "Collections", SectionType = "collection_posters", LoadCompleted = true,
            Collections = [new() { Id = "one", Title = "Space films", ItemCount = 12 }, new() { Id = "two", Title = "Heist films", ItemCount = 4 }] });
        foreach (var row in new[] { collections, collected })
        {
            row.UseSectionBrowseLinks = true;
            row.OnViewAll = () => { };
            if (!Shows(row, "SectionTitle") || Shows(row, "TitleLinkBtn") || Shows(row, "ExploreAllBtn"))
                failures.Add($"{width}: '{row.Section!.Id}' must show a plain collection heading without browse links.");
        }
        pairs.Add(("Collections", collections, collected));
        column.Children.Add(collections); column.Children.Add(collected);

        // For You builds its posters on later turns: an audiobook's placeholder already has the shape of its cover.
        var sliced = new SectionRow { Width = width };
        typeof(SectionRow).GetMethod("SlicePosterCards", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(sliced, [(Func<bool>)(() => true), width]);
        var slots = (ItemsRepeater)sliced.FindName("CardsRepeater");
        var placeholders = new Dictionary<int, double>();
        slots.ElementPrepared += (_, args) =>
        {
            if (args.Element is SlicedContent slot && typeof(SlicedContent).GetField("_placeholder", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(slot) is Border placeholder)
                placeholders[args.Index] = placeholder.Height;
        };
        sliced.Section = new() { Id = "sliced-mixed", Title = "For you", SectionType = "recently_added", LoadCompleted = true,
            Items = new([Item("movie", "A recommended film"), Item("audiobook", "A recommended audiobook")]) };
        column.Children.Insert(0, sliced);

        var scroller = new ScrollViewer { Content = column, Height = 900, Width = width };
        parent.Children.Add(scroller);
        try
        {
            column.UpdateLayout(); await Task.Delay(600); column.UpdateLayout();
            for (var index = 0; index < 2; index++)
            {
                var card = (slots.TryGetElement(index) as SlicedContent)?.Children.OfType<PosterCard>().FirstOrDefault();
                if (card is null || !placeholders.TryGetValue(index, out var reserved)) failures.Add($"{width}: For You slot {index} has no placeholder and card to compare.");
                else if (Math.Abs(reserved - ArtworkHeight(card)) > 1 || Math.Abs(ArtworkHeight(card) - card.Width * (index == 1 ? 1 : 1.5)) > 1)
                    failures.Add($"{width}: For You slot {index} reserves {reserved:F1} of artwork and its card draws {ArtworkHeight(card):F1} at {card.Width:F1} wide.");
            }
            foreach (var (name, loading, loaded) in pairs)
            {
                var header = (FrameworkElement)loading.FindName("SectionHeader");
                if (Math.Abs(header.ActualHeight - 28) > .6) failures.Add($"{width}: the loading '{name}' heading is {header.ActualHeight:F1} high, not 28.");
                var title = (TextBlock)loading.FindName("SectionTitle");
                if (title.Text != name) failures.Add($"{width}: the loading '{name}' row shows the heading '{title.Text}'.");
                // Before its cards arrive a video row is taken to hold episodes, whose caption has one more line than a
                // film's or a book's (official sectionRowShape does the same).
                var films = name.StartsWith("Continue films", StringComparison.Ordinal);
                if (films ? loading.ActualHeight - loaded.ActualHeight is < -1 or > 20 : Math.Abs(loading.ActualHeight - loaded.ActualHeight) > 1)
                    failures.Add($"{width}: '{name}' moves the rows below by {loaded.ActualHeight - loading.ActualHeight:F1} when it loads ({loading.ActualHeight:F1} loading, {loaded.ActualHeight:F1} loaded).");
                var skeleton = (StackPanel)loading.FindName("SkeletonPanel");
                var placeholder = skeleton.Children.OfType<SectionSkeletonCard>().FirstOrDefault();
                var card = ((ItemsRepeater)loaded.FindName("CardsRepeater")).TryGetElement(0) as FrameworkElement;
                if (placeholder is null || card is null) failures.Add($"{width}: '{name}' has no card to compare.");
                else
                {
                    if (Math.Abs(placeholder.ActualWidth - card.ActualWidth) > 1)
                        failures.Add($"{width}: '{name}' placeholder is {placeholder.ActualWidth:F1} wide, its card {card.ActualWidth:F1}.");
                    var artwork = card switch
                    {
                        PosterCard poster => ((RowDefinition)poster.FindName("PosterRow")).Height.Value,
                        LandscapeCard landscape => ((Grid)landscape.FindName("RootGrid")).RowDefinitions[0].Height.Value,
                        _ => placeholder.ArtworkHeight,
                    };
                    if (Math.Abs(placeholder.ArtworkHeight - artwork) > 1)
                        failures.Add($"{width}: '{name}' placeholder artwork is {placeholder.ArtworkHeight:F1} high, its card's {artwork:F1}.");
                    if (films && card is not LandscapeCard { UsePosterAspect: false })
                        failures.Add($"{width}: '{name}' must load as wide cards.");
                    if (name.EndsWith("audiobooks", StringComparison.Ordinal))
                    {
                        var down = width < 640 ? 120d : width < 1024 ? 140d : 160d;
                        if (Math.Abs(card.ActualWidth - down) > 1 || Math.Abs(artwork - down) > 1)
                            failures.Add($"{width}: '{name}' must draw square covers {down} wide, not {card.ActualWidth:F1} by {artwork:F1}.");
                    }
                }
                Program.Log($"Home row {width} '{name}': loading {loading.ActualHeight:F1}, loaded {loaded.ActualHeight:F1}.");
            }
            await MediaParityNativeFixture.CaptureAsync(column, $"home-loading-rows-compare-{width:0}.png");
            MixedCards(pairs.Single(pair => pair.Name == MixedRow).Loaded, width, failures);
        }
        finally { parent.Children.Remove(scroller); }
    }

    private const string MixedRow = "Recently added mixed";

    private static double ArtworkHeight(PosterCard card) => ((RowDefinition)card.FindName("PosterRow")).Height.Value;

    // The audiobook's cover is square with its caption under it, in a card as high as its neighbour's; a recycled card
    // goes back to the upright frame.
    private static void MixedCards(SectionRow row, double width, List<string> failures)
    {
        var cards = (ItemsRepeater)row.FindName("CardsRepeater");
        if (cards.TryGetElement(0) is not PosterCard film || cards.TryGetElement(1) is not PosterCard book)
        {
            failures.Add($"{width}: the mixed row has no film and audiobook card.");
            return;
        }
        if (Math.Abs(ArtworkHeight(film) - film.Width * 1.5) > 1 || Math.Abs(ArtworkHeight(book) - book.Width) > 1)
            failures.Add($"{width}: the mixed row draws the film {ArtworkHeight(film):F1} and the audiobook {ArtworkHeight(book):F1} high at {book.Width:F1} wide.");
        if (Math.Abs(book.ActualHeight - film.ActualHeight) > 1)
            failures.Add($"{width}: the mixed row's audiobook card is {book.ActualHeight:F1} high, the film's {film.ActualHeight:F1}.");
        var title = ((TextBlock)book.FindName("TitleText")).TransformToVisual(book).TransformPoint(default).Y;
        if (Math.Abs(title - (ArtworkHeight(book) + 12)) > 1)
            failures.Add($"{width}: the audiobook's title starts at {title:F1}, not under its {ArtworkHeight(book):F1} high cover.");
        foreach (var (next, square) in new (MediaItem?, bool)[] { (Item("movie", "Reused for a film"), false), (Item("audiobook", "Reused for a book"), true), (null, false) })
        {
            book.MediaItem = next;
            var expected = square ? book.Width : book.Width * 1.5;
            if (Math.Abs(ArtworkHeight(book) - expected) > 1)
                failures.Add($"{width}: a card reused for {next?.Type ?? "nothing"} has {ArtworkHeight(book):F1} of artwork, not {expected:F1}.");
        }
    }

    // Exercise both loading paths without requiring an ultrawide display.
    private static async Task UltrawideRowsAsync(Grid root, HomePage page, List<string> failures)
    {
        const double width = 3440;
        var posters = HomeRow(width, new() { Id = "films", Title = "Films", SectionType = "recently_added" });
        var books = HomeRow(width, new() { Id = "books", Title = "Books", SectionType = "recently_added", TitleKey = "home.section.recentlyAddedAudiobooks" });
        root.Children.Add(posters);
        root.Children.Add(books);
        page.Width = width;
        try
        {
            await Settle(root);
            CheckLast(page, "LoadingCardsOne", 17, 185);
            CheckLast(posters, "SkeletonPanel", 17, 185);
            CheckLast(books, "SkeletonPanel", 19, 160);
        }
        finally
        {
            root.Children.Remove(books);
            root.Children.Remove(posters);
            page.ClearValue(FrameworkElement.WidthProperty);
            await Settle(root);
        }

        void CheckLast(FrameworkElement row, string name, int number, double cardWidth)
        {
            var panel = (StackPanel)row.FindName(name);
            var card = panel.Children.OfType<SectionSkeletonCard>().ElementAtOrDefault(number - 1);
            if (card == null || Math.Abs(card.ActualWidth - cardWidth) > 1 || Math.Abs(row.ActualWidth - width) > 1)
                failures.Add($"{width}: {name} must have a {cardWidth} DIP placeholder at position {number}.");
            else
            {
                var x = card.TransformToVisual(row).TransformPoint(default).X;
                if (x >= width || x + card.ActualWidth + panel.Spacing < width)
                    failures.Add($"{width}: {name} placeholder {number} at {x} is not the last visible card.");
            }
        }
    }

    private static SectionRow HomeRow(double width, HomeSectionWithItems section)
    {
        var row = new SectionRow { Width = width };
        typeof(SectionRow).GetProperty("IsHomeRow", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(row, true);
        row.Section = section;
        return row;
    }

    private static MediaItem Item(string type, string title, double? position = null) => new()
    {
        ContentId = type + "-" + title, Type = type, Title = title, Year = 2026,
        PositionSeconds = position, DurationSeconds = position is null ? null : 3600,
    };

    private static MediaItem Episode(string title, double? position = null) => new()
    {
        ContentId = "episode-" + title, Type = "episode", Title = title, SeriesTitle = "The Long Road", SeasonNumber = 1, EpisodeNumber = 2,
        PositionSeconds = position, DurationSeconds = position is null ? null : 2700,
    };

    // ----- The page ---------------------------------------------------------------------------------------------------------

    private static async Task PageAsync(Window window, int width, int height, byte[] logo, List<string> failures)
    {
        var field = typeof(SiloPlayer.App).GetField("_services", BindingFlags.NonPublic | BindingFlags.Static)!;
        var original = (IServiceProvider)field.GetValue(null)!;
        var local = new SettingsService(Path.Combine(Program.ResultDirectory, $"home-loading-settings-{width}"));
        foreach (var visit in new[] { "first", "second" })
        {
            using var wire = new Wire { Logo = logo };
            using var http = new HttpClient(wire);
            using var images = new ImageService(Path.Combine(Program.ResultDirectory, $"home-loading-images-{width}-{visit}"));
            var client = new SiloApiClient(http); client.SetBaseUrl(Host);
            using var auth = new AuthService(client, new AuthApi(client)); auth.SelectProfile("alpha");
            var events = new EventChannelClient(client, auth);
            var vm = new HomeViewModel(new HomeApi(client), auth);
            field.SetValue(null, new Services(original, vm, auth, events, local, client, http, images, new SettingsApi(client)));
            var page = new HomePage();
            var root = new Grid { Background = Brush("AppBackgroundBrush") };
            window.Content = root;
            try
            {
                await ResizeClientAsync(window, root, width, height);
                root.Children.Add(page);
                await wire.LayoutRequested.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await Settle(root);
                var wide = root.ActualWidth >= 1024;
                var top = wide ? 56d : 24d;
                var banner = (FrameworkElement)page.FindName("InitialHeroSkeleton");
                var panel = (StackPanel)page.FindName("LoadingSkeletonPanel");
                var expected = visit == "second";
                if ((banner.Visibility == Visibility.Visible) != expected)
                    failures.Add($"{width}: the {visit} cold load {(expected ? "must" : "must not")} reserve a banner.");
                if (panel.Padding.Top != (expected ? 0 : top))
                    failures.Add($"{width}: the {visit} cold load starts {panel.Padding.Top} down, not {(expected ? 0 : top)}.");
                var placeholders = (StackPanel)page.FindName("LoadingCardsOne");
                if (placeholders.Children.Count < 2) failures.Add($"{width}: the loading screen shows no row placeholders.");
                await MediaParityNativeFixture.CaptureAsync(root, $"home-cold-load-{(expected ? "banner" : "no-banner")}-{width}.png");
                if (wide && !expected) await UltrawideRowsAsync(root, page, failures);

                wire.Layout.SetResult();
                var sections = (StackPanel)page.FindName("SectionsPanel");
                var heroLoading = (FrameworkElement)page.FindName("HeroLoadingSkeleton");
                await Until(() => sections.Children.Count == 2 && heroLoading.Visibility == Visibility.Visible, "the layout's loading rows");
                await Settle(root);
                var content = (StackPanel)page.FindName("ContentPanel");
                var loadingTops = sections.Children.OfType<SectionRow>().Select(row => Top(row, content)).ToArray();
                await MediaParityNativeFixture.CaptureAsync(root, $"home-rows-loading-{width}.png");

                wire.Items.SetResult();
                var carousel = (HeroCarousel)page.FindName("HeroCarouselControl");
                await Until(() => carousel.Visibility == Visibility.Visible && vm.Sections.All(section => section.LoadCompleted), "the loaded rows");
                var logoImage = (Image)carousel.FindName("HeroLogoImage");
                await Until(() => logoImage.Visibility == Visibility.Visible, "the series logo");
                await Task.Delay(1300); // the backdrop crossfade and progress rail settle
                await Settle(root);
                var loadedTops = sections.Children.OfType<SectionRow>().Select(row => Top(row, content)).ToArray();
                for (var i = 0; i < loadedTops.Length; i++)
                    if (Math.Abs(loadedTops[i] - loadingTops[i]) > 2)
                        failures.Add($"{width}: row {i} moved from {loadingTops[i]:F1} to {loadedTops[i]:F1} when Home loaded.");
                if (content.Padding.Top != 0) failures.Add($"{width}: a Home with a banner must start at the top, not {content.Padding.Top}.");
                if (placeholders.Children.Count != 0) failures.Add($"{width}: the placeholders stayed behind the loaded page.");

                var heading = (TextBlock)carousel.FindName("HeroTitle");
                var episode = (TextBlock)carousel.FindName("HeroEpisodeTitle");
                var episodeHost = (FrameworkElement)carousel.FindName("HeroEpisodeTitleHost");
                var (size, line) = HomeHeroTitle.EpisodeTitleType(root.ActualWidth);
                if (heading.Text != "The Long Road") failures.Add($"{width}: the episode slide is headed '{heading.Text}', not its series.");
                if (episodeHost.Visibility != Visibility.Visible || episode.Text != "The Return")
                    failures.Add($"{width}: the episode title is missing under the series.");
                if (episode.FontSize != size || episode.LineHeight != line || episodeHost.Margin.Bottom != 16)
                    failures.Add($"{width}: the episode title is {episode.FontSize}/{episode.LineHeight} with {episodeHost.Margin.Bottom} below, not {size}/{line} with 16.");
                var logoBox = (FrameworkElement)carousel.FindName("HeroLogoBox");
                if (logoBox.Visibility != Visibility.Visible || logoBox.Margin.Bottom != 8)
                    failures.Add($"{width}: the series logo box must show with 8 below it.");
                if (Top(episodeHost, carousel) < Top(logoBox, carousel) + logoBox.ActualHeight)
                    failures.Add($"{width}: the episode title must sit under the series logo.");
                await MediaParityNativeFixture.CaptureAsync(root, $"home-loaded-episode-logo-{width}.png");

                // The next slide has no logo: the series name stands as the heading, 8 above the episode title.
                ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(
                    (Button)carousel.FindName("NextButton")).GetPattern(Microsoft.UI.Xaml.Automation.Peers.PatternInterface.Invoke)!).Invoke();
                await Settle(root);
                var titleHost = (FrameworkElement)carousel.FindName("HeroTitleHost");
                if (Top(episodeHost, carousel) < Top(titleHost, carousel) + titleHost.ActualHeight)
                    failures.Add($"{width}: the episode title must sit under the series heading.");
                if (heading.Text != "The Quiet Harbour" || titleHost.Margin.Bottom != 8 || episode.Text != "Low Tide")
                    failures.Add($"{width}: the second episode slide shows '{heading.Text}' / '{episode.Text}' with {titleHost.Margin.Bottom} below the heading.");
                const string english = "The Quiet Harbour, Low Tide";
                if (Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(heading) != english)
                    failures.Add($"{width}: a screen reader must hear the series and the episode.");
                // Heard once: the heading announces both, so the episode title is not a second stop.
                if (Microsoft.UI.Xaml.Automation.AutomationProperties.GetAccessibilityView(episode)
                    != Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw)
                    failures.Add($"{width}: the episode title must be out of the content view.");
                await MediaParityNativeFixture.CaptureAsync(root, $"home-loaded-episode-text-{width}.png");

                // A live language change renames the current slide, without waiting for the next one.
                var locale = LocaleService.Shared.Current;
                try
                {
                    LocaleService.Shared.Apply(LocaleService.Shared.Create(AppLocaleResolution.Resolve(null, ["ja"], "de-DE")));
                    await Settle(root);
                    var spoken = Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(heading);
                    if (spoken == english || spoken != AppStrings.JoinList("The Quiet Harbour", "Low Tide"))
                        failures.Add($"{width}: after a language change the slide is still announced as '{spoken}'.");
                }
                finally { LocaleService.Shared.Apply(LocaleService.Shared.Create(locale.Resolution)); }
                await Settle(root);
                if (Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(heading) != english)
                    failures.Add($"{width}: the slide's announcement did not return with the language.");

                if (!HomeBannerHint.Get(local.Load(), Host, "alpha")) failures.Add($"{width}: the banner was not recorded for the profile.");
            }
            finally
            {
                vm.SetActive(false);
                CommunityToolkit.Mvvm.Messaging.WeakReferenceMessenger.Default.UnregisterAll(vm);
                window.Content = new Grid();
                await Task.Delay(150);
                field.SetValue(null, original);
                events.Dispose();
            }
        }
    }

    private static async Task ResizeClientAsync(Window window, FrameworkElement root, int width, int height)
    {
        await Until(() => root.XamlRoot != null, "the window's XamlRoot");
        var scale = root.XamlRoot.RasterizationScale;
        window.AppWindow.ResizeClient(new((int)Math.Round(width * scale), (int)Math.Round(height * scale)));
        await Until(() => Math.Abs(root.ActualWidth - width) <= 1 && Math.Abs(root.ActualHeight - height) <= 1,
            $"a {width} by {height} DIP client area at scale {scale}");
        await Settle(root);
        if (Math.Abs(root.ActualWidth - width) > 1 || (width >= 1024 ? root.ActualWidth < 1024 : root.ActualWidth >= 640))
            throw new InvalidOperationException($"Expected the {width} DIP breakpoint case, measured {root.ActualWidth} DIPs.");
    }

    private static double Top(FrameworkElement element, UIElement relative)
        => element.TransformToVisual(relative).TransformPoint(default).Y;

    private static Brush Brush(string key) => (Brush)Application.Current.Resources[key];

    private static async Task Settle(FrameworkElement root) { root.UpdateLayout(); await Task.Delay(250); root.UpdateLayout(); }

    private static async Task Until(Func<bool> ready, string what)
    {
        for (var attempt = 0; attempt < 200; attempt++) { if (ready()) return; await Task.Delay(25); }
        throw new InvalidOperationException("Timed out waiting for " + what);
    }

    private sealed class Services(IServiceProvider fallback, HomeViewModel vm, AuthService auth, EventChannelClient events,
        SettingsService local, SiloApiClient client, HttpClient http, ImageService images, SettingsApi settings) : IServiceProvider
    {
        public object? GetService(Type type) => type == typeof(HomeViewModel) ? vm : type == typeof(AuthService) ? auth
            : type == typeof(EventChannelClient) ? events : type == typeof(SettingsService) ? local
            : type == typeof(SiloApiClient) ? client : type == typeof(HttpClient) ? http : type == typeof(ImageService) ? images
            : type == typeof(SettingsApi) ? settings : fallback.GetService(type);
    }

    private sealed class Wire : HttpMessageHandler
    {
        internal byte[] Logo = [];
        internal TaskCompletionSource LayoutRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Layout = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Items = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.Host != "home-loading.invalid") throw new InvalidOperationException("Home loading fixture attempted external network.");
            var path = request.RequestUri.AbsolutePath;
            if (path.EndsWith("/layout", StringComparison.Ordinal))
            {
                LayoutRequested.TrySetResult();
                await Layout.Task.WaitAsync(ct);
                return Json("""
                    {"sections":[
                    {"id":"featured","title":"Featured","section_type":"recently_added","featured":true,"item_limit":2},
                    {"id":"next","title":"Next Up","section_type":"next_up","item_limit":20},
                    {"id":"recent","title":"Recently Added Movies","section_type":"recently_added","item_limit":20}]}
                    """);
            }
            if (path.Contains("/home/sections/", StringComparison.Ordinal))
            {
                await Items.Task.WaitAsync(ct);
                if (path.Contains("featured", StringComparison.Ordinal))
                    return Json($$"""
                        {"id":"featured","title":"Featured","section_type":"recently_added","items":[
                        {"content_id":"e1","type":"episode","title":"The Return","series_title":"The Long Road","season_number":2,"episode_number":5,"runtime":44,
                         "logo_url":"{{Host}}/logo/series.png","overview":"A long walk home across a country that has forgotten the way, told in four seasons and one very long road."},
                        {"content_id":"e2","type":"episode","title":"Low Tide","series_title":"The Quiet Harbour","season_number":1,"episode_number":3,"runtime":50,
                         "overview":"The harbour empties and what was left there comes back into view."}]}
                        """);
                if (path.Contains("next", StringComparison.Ordinal))
                    return Json("""
                        {"id":"next","title":"Next Up","section_type":"next_up","items":[
                        {"content_id":"n1","type":"episode","title":"Pilot","series_title":"The Long Road","season_number":1,"episode_number":1},
                        {"content_id":"n2","type":"episode","title":"Second","series_title":"The Quiet Harbour","season_number":1,"episode_number":2}]}
                        """);
                return Json("""
                    {"id":"recent","title":"Recently Added Movies","section_type":"recently_added","items":[
                    {"content_id":"m1","type":"movie","title":"A film","year":2026},{"content_id":"m2","type":"movie","title":"Another film","year":2025}]}
                    """);
            }
            if (path == "/api/v2/settings/values/effective")
                return Json("""{"items":[{"key":"ui.title_art","value":true,"source":"profile","scope":"profile","constrained":false}],"revision":16}""");
            if (path == "/logo/series.png") return new(HttpStatusCode.OK) { Content = new ByteArrayContent(Logo) };
            return new(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
