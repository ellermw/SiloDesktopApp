using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Services;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

/// <summary>
/// The home hero's title logo (official #5818): a slide shows its logo in place of its text title when the profile's
/// title art is on, the slide has a logo, is not an episode and the logo loads; the box is held empty while the choice
/// loads; a late logo answer never lands on another slide; the logo sits at the start side. Synthetic logos and a
/// fixture server, at 1440 and 480 wide. Selector: home-hero-title-logo.
/// </summary>
internal static class HeroTitleLogoNativeFixture
{
    private const string Host = "https://logo-fixture.invalid";
    private const string EffectiveSettingsPath = "/api/v2/settings/values/effective";

    internal static async Task RunAsync(Window window, StackPanel parent)
    {
        var failures = new List<string>();
        var previous = window.Content;
        if (window.AppWindow.Presenter is OverlappedPresenter presenter) presenter.SetBorderAndTitleBar(false, false);
        var wire = new Wire
        {
            ["wide.png"] = await LogoPngAsync(parent, "THE LONG ROAD", 120, Windows.UI.Color.FromArgb(255, 245, 197, 66)),
            ["stacked.png"] = await LogoPngAsync(parent, "NORTHERN\nLIGHTS", 110, Windows.UI.Color.FromArgb(255, 120, 200, 255)),
            ["slow.png"] = await LogoPngAsync(parent, "SLOW BURN", 120, Windows.UI.Color.FromArgb(255, 255, 120, 120)),
            ["episode-series.png"] = await LogoPngAsync(parent, "SERIES LOGO", 120, Windows.UI.Color.FromArgb(255, 255, 255, 255)),
        };
        // The ownership run uses logos no earlier run fetched or cached.
        wire["own-wide.png"] = wire.Logo("wide.png"); wire["own-stacked.png"] = wire.Logo("stacked.png");
        using var images = new ImageService(Path.Combine(Program.ResultDirectory, "hero-logo-cache"));
        using var http = new HttpClient(wire);
        var api = new SiloApiClient(http);
        api.SetBaseUrl(Host);
        var settings = new SettingsApi(api);
        var field = typeof(SiloPlayer.App).GetField("_services", BindingFlags.NonPublic | BindingFlags.Static)!;
        var original = (IServiceProvider)field.GetValue(null)!;
        var services = new Services(original, images, http, api, settings);
        field.SetValue(null, services);
        var hero = new HeroCarousel();
        var stack = new StackPanel();
        stack.Children.Add(hero);
        var root = new Grid();
        root.Children.Add(new ScrollViewer { Content = stack, VerticalScrollBarVisibility = ScrollBarVisibility.Hidden, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        window.Content = root;
        try
        {
            foreach (var (width, height) in new[] { (1440, 900), (480, 900) })
            {
                var label = $"{width}";
                try { await RunWidthAsync(window, root, stack, wire, width, height, failures); }
                catch (Exception ex) { failures.Add($"{label}: {ex.Message}"); Program.Log("FAIL: " + label + ": " + ex); }
            }
            try { await OwnershipAsync(window, root, stack, wire); Program.Log("PASS: a late logo answer never lands on another slide."); }
            catch (Exception ex) { failures.Add("ownership: " + ex.Message); Program.Log("FAIL: ownership: " + ex); }
            try { await CancelledReadsAsync(root, stack, wire, api); Program.Log("PASS: hero reads settle across cancellation, profile changes and reconnect catch-up."); }
            catch (Exception ex) { failures.Add("cancelled reads: " + ex.Message); Program.Log("FAIL: cancelled reads: " + ex); }
            using var spoilers = new EpisodeSpoilerPreferences(settings);
            services.Spoilers = spoilers;
            try { await BackdropDecodeAsync(window, root, stack, wire, services); Program.Log("PASS: HERO_BACKDROP_DECODE decoded at the drawn size, again only on growth, and never blank between."); }
            catch (Exception ex) { failures.Add("backdrop decode: " + ex.Message); Program.Log("FAIL: backdrop decode: " + ex); }
            Require(!wire.Requests.Any(path => path.Contains("episode-series", StringComparison.Ordinal)), "An episode slide fetched its series' logo.");
            if (failures.Count > 0) throw new InvalidOperationException(string.Join(Environment.NewLine, failures));
            Program.Log("PASS: HERO_TITLE_LOGO logo or text, held box, failed logos, live preference, start alignment and slide ownership.");
        }
        finally
        {
            window.Content = previous;
            field.SetValue(null, original);
        }
    }

    private static List<MediaItem> Slides() =>
    [
        new() { ContentId = "hero-logo-movie", Type = "movie", Title = "The Long Road", LogoUrl = $"{Host}/logo/wide.png", Year = 2026, Runtime = 123,
            Genres = ["Adventure", "Drama"], Overview = "A long walk home across a country that has forgotten the way, told in four seasons and one very long road." },
        new() { ContentId = "hero-logo-episode", Type = "episode", Title = "Pilot", LogoUrl = $"{Host}/logo/episode-series.png", SeasonNumber = 1, EpisodeNumber = 1, Runtime = 44,
            Genres = ["Drama"], Overview = "The first episode keeps its own title as text, because its logo is its series' logo." },
        new() { ContentId = "hero-logo-missing", Type = "movie", Title = "A Film With A Missing Logo", LogoUrl = $"{Host}/logo/missing.png", Year = 2025, Runtime = 98,
            Genres = ["Comedy"], Overview = "The server answers 404 for this logo, so the slide falls back to its text title." },
        new() { ContentId = "hero-logo-series", Type = "series", Title = "Northern Lights", LogoUrl = $"{Host}/logo/stacked.png", Year = 2024, Genres = ["Documentary"],
            Overview = "A stacked logo narrower than its box: it must sit at the start side, not centred." },
        new() { ContentId = "hero-logo-bad", Type = "movie", Title = "A Film With A Broken Logo", LogoUrl = $"{Host}/logo/bad.png", Year = 2023, Runtime = 101,
            Genres = ["Thriller"], Overview = "The logo bytes are not an image, so the slide falls back to its text title." },
    ];

    private static async Task RunWidthAsync(Window window, Grid root, StackPanel stack, Wire wire, int width, int height, List<string> failures)
    {
        var label = $"hero-logo-{width}";
        wire.TitleArt = true;
        wire.SettingsGate = new TaskCompletionSource();
        var requestsBefore = wire.Requests.Count(path => path == EffectiveSettingsPath);
        var hero = new HeroCarousel();
        stack.Children.Clear();
        stack.Children.Add(hero);
        window.AppWindow.Resize(new(width, height));
        await Settle(root);
        hero.ItemsSource = Slides();
        await Settle(root);
        PauseSlideshow(hero);
        var slides = Slides();
        var box = (FrameworkElement)hero.FindName("HeroLogoBox");
        var image = (Image)hero.FindName("HeroLogoImage");
        var titleHost = (FrameworkElement)hero.FindName("HeroTitleHost");
        var title = (TextBlock)hero.FindName("HeroTitle");
        var boxHeight = HomeHeroTitle.LogoBoxHeight(root.ActualWidth);
        var boxMaxWidth = HomeHeroTitle.LogoBoxMaxWidth(root.ActualWidth);

        // The profile's choice is still loading: the box is held with neither text nor image.
        await Until(() => wire.Requests.Count(path => path == EffectiveSettingsPath) > requestsBefore, "preference requested");
        Require(box.Visibility == Visibility.Visible && image.Visibility == Visibility.Collapsed && titleHost.Opacity == 0 && titleHost.ActualHeight == 0,
            "While title art loads the box must be held with neither text nor image.");
        Require(Math.Abs(box.ActualHeight - boxHeight) < .5, $"Held box is {box.ActualHeight}, expected {boxHeight}.");
        await MediaParityNativeFixture.CaptureAsync(hero, $"{label}-held.png");
        wire.SettingsGate.SetResult();
        await Until(() => image.Visibility == Visibility.Visible && image.Source is BitmapImage, "movie logo shown");

        // A movie slide with a logo.
        await Settle(root);
        CheckLogoLayout(hero, box, image, boxHeight, boxMaxWidth, slides[0], width);
        Require(titleHost.Opacity == 0 && title.Text == slides[0].Title && AccessibleName(title) == slides[0].Title,
            "The text title must remain the slide's accessible name while the logo is drawn.");
        await MediaParityNativeFixture.CaptureAsync(hero, $"{label}-logo-movie.png");

        // An episode slide keeps its title in text.
        Next(hero); await Settle(root);
        Require(box.Visibility == Visibility.Collapsed && titleHost.Opacity == 1 && titleHost.ActualHeight > 0 && title.Text == slides[1].Title, "An episode slide must show its own title in text.");
        await MediaParityNativeFixture.CaptureAsync(hero, $"{label}-episode-text.png");

        // A logo the server cannot find falls back to text.
        Next(hero);
        await Until(() => box.Visibility == Visibility.Collapsed && titleHost.Opacity == 1 && title.Text == slides[2].Title, "missing logo falls back to text");
        await MediaParityNativeFixture.CaptureAsync(hero, $"{label}-logo-missing-text.png");

        // A stacked logo narrower than its box sits at the start side.
        Next(hero);
        await Until(() => image.Visibility == Visibility.Visible && image.Source is BitmapImage, "series logo shown");
        await Settle(root);
        CheckLogoLayout(hero, box, image, boxHeight, boxMaxWidth, slides[3], width);
        var imageInBox = Bounds(image, box);
        Require(imageInBox.Left <= 1 && imageInBox.Width < box.ActualWidth - 20, $"A narrow logo must sit at the start (left) side of its box: {imageInBox}, box width {box.ActualWidth}.");
        await MediaParityNativeFixture.CaptureAsync(hero, $"{label}-logo-series.png");

        // A logo that does not decode falls back to text.
        Next(hero);
        await Until(() => box.Visibility == Visibility.Collapsed && titleHost.Opacity == 1 && title.Text == slides[4].Title, "undecodable logo falls back to text");
        await MediaParityNativeFixture.CaptureAsync(hero, $"{label}-logo-broken-text.png");

        // Title art off: the logo slide shows its text; on again: its logo.
        Next(hero);
        await Until(() => image.Visibility == Visibility.Visible, "wrapped to the movie logo");
        wire.TitleArt = false; RaiseTitleArtChanged();
        await Until(() => box.Visibility == Visibility.Collapsed && titleHost.Opacity == 1 && title.Text == slides[0].Title, "title art off shows text");
        await MediaParityNativeFixture.CaptureAsync(hero, $"{label}-title-art-off.png");
        wire.TitleArt = true; RaiseTitleArtChanged();
        await Until(() => image.Visibility == Visibility.Visible && titleHost.Opacity == 0, "title art on shows the logo again");

        if (width == 1440)
        {
            // Right-to-left: the logo sits at the start (right) side and is not mirrored.
            Next(hero); Next(hero); Next(hero);
            await Until(() => image.Visibility == Visibility.Visible && Equals(title.Text, slides[3].Title), "series logo again");
            hero.FlowDirection = FlowDirection.RightToLeft;
            await Settle(root);
            var rtl = Bounds(image, box);
            Require(rtl.Right >= box.ActualWidth - 1 && rtl.Left > 20, $"In right-to-left a narrow logo must sit at the start (right) side: {rtl}, box width {box.ActualWidth}.");
            await MediaParityNativeFixture.CaptureAsync(hero, $"{label}-logo-rtl.png");
            hero.FlowDirection = FlowDirection.LeftToRight;
            await Settle(root);
        }

        // Settings can change while the cached Home hero is unloaded and not listening.
        var visibleTitle = title.Text;
        stack.Children.Remove(hero);
        await Settle(root);
        Require(!hero.IsLoaded, "Cached hero must be unloaded before the Settings change.");
        wire.TitleArt = false;
        RaiseTitleArtChanged(requireListener: false);
        var reloadGate = wire.SettingsGate = new TaskCompletionSource();
        requestsBefore = wire.Requests.Count(path => path == EffectiveSettingsPath);
        stack.Children.Add(hero);
        await Until(() => wire.Requests.Count(path => path == EffectiveSettingsPath) > requestsBefore && image.Visibility == Visibility.Visible,
            "cached hero keeps its logo while refreshing the preference");
        reloadGate.SetResult();
        await Until(() => hero.IsLoaded && box.Visibility == Visibility.Collapsed && titleHost.Opacity == 1 && title.Text == visibleTitle,
            "cached hero shows the text title after title art was turned off while unloaded");

        // A failed refresh is not a new preference and must not overwrite the known 'off'.
        requestsBefore = wire.Requests.Count(path => path == EffectiveSettingsPath);
        wire.SettingsUnavailable = true;
        try
        {
            RaiseTitleArtChanged();
            await Until(() => wire.Requests.Count(path => path == EffectiveSettingsPath) > requestsBefore, "failed preference refresh requested");
            await Settle(root);
            Require(box.Visibility == Visibility.Collapsed && titleHost.Opacity == 1, "A failed refresh replaced the known title-art choice.");
        }
        finally { wire.SettingsUnavailable = false; }
        Program.Log($"PASS: {label}");
    }

    private static void CheckLogoLayout(HeroCarousel hero, FrameworkElement box, Image image, double boxHeight, double boxMaxWidth, MediaItem slide, int width)
    {
        var meta = (FrameworkElement)hero.FindName("HeroMetaPillsRow");
        var play = (FrameworkElement)hero.FindName("PlayButton");
        var more = (FrameworkElement)hero.FindName("MoreInfoButton");
        var controls = (FrameworkElement)hero.FindName("SlideControlsPanel");
        var content = (FrameworkElement)hero.FindName("HeroContent");
        var boxBounds = Bounds(box, hero);
        var imageBounds = Bounds(image, hero);
        Require(box.Visibility == Visibility.Visible && image.Visibility == Visibility.Visible, $"{slide.Title}: the logo is not drawn.");
        Require(Math.Abs(box.ActualHeight - boxHeight) < .5, $"{slide.Title}: box height {box.ActualHeight}, expected {boxHeight}.");
        Require(box.ActualWidth <= boxMaxWidth + .5 && box.ActualWidth <= content.ActualWidth + .5, $"{slide.Title}: box width {box.ActualWidth} exceeds {boxMaxWidth} / content {content.ActualWidth}.");
        Require(imageBounds.Left >= boxBounds.Left - 1 && imageBounds.Right <= boxBounds.Right + 1 && imageBounds.Top >= boxBounds.Top - 1 && imageBounds.Bottom <= boxBounds.Bottom + 1,
            $"{slide.Title}: the logo escapes its box: image {imageBounds}, box {boxBounds}.");
        var bitmap = (BitmapImage)image.Source;
        Require(bitmap.PixelWidth > 0 && bitmap.PixelHeight > 0, $"{slide.Title}: the logo did not decode.");
        var sourceAspect = (double)bitmap.PixelWidth / bitmap.PixelHeight;
        Require(Math.Abs(imageBounds.Width / imageBounds.Height - sourceAspect) / sourceAspect < .08 || imageBounds.Width >= boxBounds.Width - 1,
            $"{slide.Title}: the logo is stretched: drawn {imageBounds.Width:F1}x{imageBounds.Height:F1}, source aspect {sourceAspect:F2}.");
        Require(boxBounds.Left >= -1 && boxBounds.Right <= hero.ActualWidth + 1 && boxBounds.Top >= -1, $"{slide.Title}: the box is clipped by the hero: {boxBounds}.");
        if (meta.Visibility == Visibility.Visible)
            Require(boxBounds.Bottom <= Bounds(meta, hero).Top + 1, $"{slide.Title}: the logo box overlaps the metadata line.");
        Require(!Intersects(boxBounds, Bounds(play, hero)) && !Intersects(boxBounds, Bounds(more, hero)), $"{slide.Title}: the logo box sits on the buttons.");
        Require(width >= 640 || !Intersects(boxBounds, Bounds(controls, hero)), $"{slide.Title}: the logo box sits under the slide counter.");
        Program.Log($"MEASURE {width} {slide.Title}: box={boxBounds} image={imageBounds} source={bitmap.PixelWidth}x{bitmap.PixelHeight}");
    }

    private static async Task OwnershipAsync(Window window, Grid root, StackPanel stack, Wire wire)
    {
        wire.TitleArt = true;
        wire.SettingsGate = null;
        wire.SlowGate = new TaskCompletionSource();
        var hero = new HeroCarousel();
        stack.Children.Clear();
        stack.Children.Add(hero);
        window.AppWindow.Resize(new(1440, 900));
        await Settle(root);
        MediaItem Slide(string id, string name, string file) => new() { ContentId = id, Type = "movie", Title = name, LogoUrl = $"{Host}/logo/{file}", Year = 2026 };
        hero.ItemsSource = new List<MediaItem> { Slide("own-a", "Slide A", "slow.png"), Slide("own-b", "Slide B", "own-wide.png"), Slide("own-c", "Slide C", "own-stacked.png"), Slide("own-d", "Slide D", "own-wide.png") };
        await Settle(root);
        PauseSlideshow(hero);
        var image = (Image)hero.FindName("HeroLogoImage");
        var box = (FrameworkElement)hero.FindName("HeroLogoBox");
        await Until(() => wire.Requests.Contains("/logo/slow.png"), "slide A's logo requested");
        Require(box.Visibility == Visibility.Visible && image.Visibility == Visibility.Collapsed, "Slide A's slow logo must hold the box empty.");
        Next(hero);
        await Until(() => image.Visibility == Visibility.Visible && image.Source is BitmapImage, "slide B logo shown");
        var logoB = image.Source;
        await Until(() => wire.Requests.Contains("/logo/own-stacked.png"), "slide C's logo prefetched while B is shown");
        Next(hero);
        await Until(() => image.Visibility == Visibility.Visible && !ReferenceEquals(image.Source, logoB), "slide C logo shown");
        var logoC = image.Source;
        wire.SlowGate.SetResult();
        await Task.Delay(500); await Settle(root);
        Require(ReferenceEquals(image.Source, logoC) && image.Visibility == Visibility.Visible,
            "Slide A's late logo replaced the logo of the slide now shown.");
        Require(((TextBlock)hero.FindName("HeroTitle")).Text == "Slide C", "The title does not belong to the shown slide.");
    }

    private static async Task CancelledReadsAsync(Grid root, StackPanel stack, Wire wire, SiloApiClient api)
    {
        const string logoPath = "/logo/slow.png";
        var runId = Guid.NewGuid().ToString("N");
        List<MediaItem> Slide(string id) => [new() { ContentId = $"{id}-{runId}", Type = "movie", Title = id, LogoUrl = Host + logoPath }];
        int RequestsFor(string path) => wire.Requests.Count(entry => entry == path);
        var hero = new HeroCarousel();
        stack.Children.Clear();
        stack.Children.Add(hero);
        await Settle(root);
        var box = (FrameworkElement)hero.FindName("HeroLogoBox");
        var image = (Image)hero.FindName("HeroLogoImage");
        var titleHost = (FrameworkElement)hero.FindName("HeroTitleHost");
        bool ShowsText() => box.Visibility == Visibility.Collapsed && titleHost.Opacity == 1;

        wire.TitleArt = false;
        var settingsGate = wire.SettingsGate = new TaskCompletionSource();
        var logoGate = wire.SlowGate = new TaskCompletionSource();
        var settingsBefore = RequestsFor(EffectiveSettingsPath);
        var logoBefore = RequestsFor(logoPath);
        hero.ItemsSource = Slide("cancelled-logo");
        await Until(() => RequestsFor(EffectiveSettingsPath) > settingsBefore, "initial preference read pending");
        settingsGate.SetCanceled();
        await Until(() => RequestsFor(logoPath) > logoBefore, "cancelled first read uses the title-art default");
        logoGate.SetCanceled();
        await Until(ShowsText, "cancelled logo restores the single slide's text title");

        api.SetProfile("hero-profile-b");
        settingsGate = wire.SettingsGate = new TaskCompletionSource();
        settingsBefore = RequestsFor(EffectiveSettingsPath);
        hero.ItemsSource = Slide("cancelled-logo");
        await Until(() => RequestsFor(EffectiveSettingsPath) > settingsBefore, "new profile preference read pending");
        api.SetProfile("hero-profile-c");
        wire.TitleArt = true;
        wire.SettingsGate = wire.SlowGate = null;
        settingsGate.SetResult();
        await Until(() => RequestsFor(EffectiveSettingsPath) > settingsBefore + 1 && image.Visibility == Visibility.Visible,
            "retired preference read restarts for the current profile and retries the previously failed logo");

        logoGate = wire.SlowGate = new TaskCompletionSource();
        logoBefore = RequestsFor(logoPath);
        hero.ItemsSource = Slide("retired-logo");
        await Until(() => RequestsFor(logoPath) > logoBefore, "logo pending before profile switch");
        settingsBefore = RequestsFor(EffectiveSettingsPath);
        api.SetProfile("hero-profile-d");
        wire.TitleArt = false;
        logoGate.SetResult();
        await Until(() => RequestsFor(EffectiveSettingsPath) > settingsBefore && ShowsText(),
            "retired logo restores the text title using the new profile's preference");

        // Check after the failed refresh has been applied, not just after the response is released.
        var activeRead = typeof(HeroCarousel).GetField("_titleArtRead", BindingFlags.NonPublic | BindingFlags.Instance)!;
        async Task CheckCatchUpAsync(Func<bool> titleUnchanged, string expected)
        {
            var before = RequestsFor(EffectiveSettingsPath);
            var gate = wire.SettingsGate = new TaskCompletionSource();
            wire.SettingsUnavailable = true;
            try
            {
                Require(api.TryInvalidateAccessContext(api.CaptureContext(), out _, transportCatchUp: true), "Reconnect catch-up did not invalidate the read context.");
                await Until(() => RequestsFor(EffectiveSettingsPath) > before, "reconnect preference refresh pending");
                Require(titleUnchanged(), $"Reconnect hid the {expected} while refreshing title art.");
                gate.SetResult();
                await Until(() => activeRead.GetValue(hero) is null, "failed reconnect preference refresh settled");
                Require(titleUnchanged(), $"Failed reconnect refresh replaced the {expected}.");
            }
            finally
            {
                gate.TrySetResult();
                wire.SettingsGate = null;
                wire.SettingsUnavailable = false;
            }
        }

        await CheckCatchUpAsync(ShowsText, "text title");
        wire.TitleArt = true;
        RaiseTitleArtChanged();
        await Until(() => image.Visibility == Visibility.Visible && image.Source is BitmapImage, "logo shown after title art is enabled");
        var shownLogo = image.Source;
        await CheckCatchUpAsync(() => image.Visibility == Visibility.Visible && ReferenceEquals(image.Source, shownLogo), "decoded logo");
    }

    // A wide backdrop is decoded for the hero that draws it; a larger window decodes it again over the shown picture,
    // and a smaller one keeps what it has.
    private static async Task BackdropDecodeAsync(Window window, Grid root, StackPanel stack, Wire wire, Services services)
    {
        const string path = "/backdrop/decode.png";
        var scale = root.XamlRoot.RasterizationScale;
        var sourceWidth = scale > 3.5 ? 5120 : 3840;
        var initialWidth = Math.Max(700, (int)Math.Ceiling(400 * scale));
        wire["decode.png"] = await BackdropPngAsync(sourceWidth, sourceWidth * 9 / 16);
        var run = Guid.NewGuid().ToString("N");
        List<MediaItem> Slide(string name) => [new() { ContentId = $"hero-backdrop-{run}-{name}", Type = "movie", Title = "Wide Country",
            BackdropUrl = name == "empty" ? null : $"{Host}/backdrop/{name}.png", Year = 2026 }];
        var hero = new HeroCarousel();
        stack.Children.Clear();
        stack.Children.Add(hero);
        window.AppWindow.ResizeClient(new(initialWidth, 900));
        await Settle(root);
        var layers = new[] { (BackdropImage)hero.FindName("BackdropImageA"), (BackdropImage)hero.FindName("BackdropImageB") };
        hero.ItemsSource = Slide("decode");
        BackdropImage? shown = null;
        await Until(() => (shown = layers.FirstOrDefault(layer => layer.Source is BitmapImage { PixelWidth: > 0 } && layer.Opacity > .99)) is not null, "the backdrop shown");
        // The width the decode was asked for, in physical pixels; PixelWidth reports the source's own size.
        int Decoded() => ((BitmapImage)shown!.Source).DecodePixelWidth;
        double Drawn() => Math.Max(hero.ActualWidth, hero.ActualHeight * 16 / 9) * hero.XamlRoot.RasterizationScale;
        var small = Decoded();
        Program.Log($"Hero backdrop: {hero.ActualWidth:F0}x{hero.ActualHeight:F0} at {hero.XamlRoot.RasterizationScale}, decode asked {small} wide, bitmap reports {((BitmapImage)shown!.Source).PixelWidth}.");
        Require(small >= Drawn() - 1 && small < sourceWidth, $"A {Drawn():F0} pixel hero decoded its backdrop {small} wide.");

        var assigned = new List<int>();
        int large;
        var watching = shown!.RegisterPropertyChangedCallback(BackdropImage.SourceProperty, (_, _) => assigned.Add((shown.Source as BitmapImage)?.PixelWidth ?? 0));
        try
        {
            Require(services.Spoilers?.HideImages == true, "The hero did not load the fixture's spoiler policy.");
            var retained = shown.Source;
            stack.Children.Remove(hero);
            await Until(() => !hero.IsLoaded, "the cached hero to unload");
            stack.Children.Add(hero);
            await Until(() => hero.IsLoaded, "the cached hero to reload");
            await Settle(root);
            Require(ReferenceEquals(retained, shown.Source) && shown.Opacity > .99 && assigned.Count == 0, "Preference synchronization replaced or cleared a cached movie.");

            // At high DPI the minimum height alone can cover both 700 and 1600 physical pixels.
            window.AppWindow.ResizeClient(new(small - 32, 900));
            await Settle(root);
            Require(Drawn() <= small + .5 && Decoded() == small && assigned.Count == 0, "A resize within the same step replaced the backdrop.");
            window.AppWindow.ResizeClient(new(small + 128, 900));
            await Settle(root);
            Require(Drawn() > small + .5, "The larger client did not cross the measured decode step.");
            await Until(() => Decoded() > small && Decoded() >= Drawn() - 1, "a larger decode for the larger window");
            large = Decoded();
            Program.Log($"Hero backdrop: {hero.ActualWidth:F0}x{hero.ActualHeight:F0}, decoded again {large} wide.");
            Require(large < sourceWidth, $"The larger hero decoded the whole {large} wide source.");
            Require(assigned.Count > 0 && assigned.All(width => width > 0), "The hero blanked while it decoded again: " + string.Join(",", assigned));
            await MediaParityNativeFixture.CaptureAsync(hero, "hero-backdrop-grown.png");

            var changes = assigned.Count;
            window.AppWindow.ResizeClient(new(initialWidth, 900));
            await Settle(root);
            await Task.Delay(400);
            Require(Decoded() == large && assigned.Count == changes, "A smaller window decoded the backdrop again.");
        }
        finally { shown.UnregisterPropertyChangedCallback(BackdropImage.SourceProperty, watching); }
        Require(wire.Requests.Count(entry => entry == path) == 1, "Decoding again read the backdrop from the server again.");

        // Give growth a cold cache so its reads can be held independently of the initial pictures.
        var original = services.Images;
        using var cold = new ImageService(Path.Combine(Program.ResultDirectory, "hero-growth-" + run));
        using var retry = new ImageService(Path.Combine(Program.ResultDirectory, "hero-refresh-" + run));
        const string nextPath = "/backdrop/next.png";
        wire["next.png"] = wire.Logo("decode.png");
        var next = layers.Single(layer => layer != shown);
        var outgoing = shown.Source;
        var growth = typeof(HeroCarousel).GetField("_backdropGrowth", BindingFlags.NonPublic | BindingFlags.Instance)!;
        void Resize(int pixels) { hero.Width = pixels / scale; root.UpdateLayout(); }
        var incomingRead = wire.BackdropGates[nextPath] = new TaskCompletionSource();
        var lateRead = wire.BackdropGates[path] = new TaskCompletionSource();
        try
        {
            hero.ItemsSource = Slide("next");
            await Until(() => wire.Requests.Contains(nextPath), "the incoming slide's read");
            services.Images = cold;
            Resize(large + 128);
            await Until(() => wire.Requests.Count(p => p == path) == 2, "outgoing growth during the incoming read");
            Resize(initialWidth);
            incomingRead.SetResult();
            await Until(() => next.Source is BitmapImage && next.Opacity > .99, "the incoming slide before late growth");
            var first = next.Source;
            var reversed = wire.BackdropGates[nextPath] = new TaskCompletionSource();
            Resize(small + 128);
            await Until(() => wire.Requests.Count(p => p == nextPath) == 2, "new slide growth independent of outgoing growth");
            lateRead.SetResult();
            Resize(initialWidth);
            reversed.SetResult();
            await Until(() => growth.GetValue(hero) == null, "the reversed growth to settle");
            Require(ReferenceEquals(first, next.Source) && ReferenceEquals(outgoing, shown.Source), "A shrink or late growth replaced a retained picture.");

            services.Images = retry;
            var refresh = wire.BackdropGates[nextPath] = new TaskCompletionSource();
            Resize(small + 128);
            await Until(() => wire.Requests.Count(p => p == nextPath) == 3, "growth before same-slide refresh");
            await Settle(root);
            hero.ItemsSource = Slide("next");
            refresh.SetResult();
            await Until(() => next.Source is BitmapImage image && image.DecodePixelWidth == large, "growth after same-slide replacement");
            Require(ReferenceEquals(outgoing, shown.Source), "Late growth reclaimed the outgoing layer.");

            // The read is now a synchronous cache hit. Reverse twice before the asynchronous decode resumes.
            Resize(large + 128);
            Resize(initialWidth);
            Resize(large + 128);
            var finalWidth = HeroBackdropDecode.Width(hero.ActualWidth, hero.ActualHeight, scale, sourceWidth, sourceWidth * 9 / 16);
            Require(HeroBackdropDecode.Outgrown(large, finalWidth), "The reversal did not cross another step.");
            await Until(() => next.Source is BitmapImage image && image.DecodePixelWidth == finalWidth, "the final grow-shrink-grow step");

            hero.ItemsSource = Slide("empty");
            await Until(() => shown.Opacity > .99 && shown.Source == null, "empty slide clears the reused layer");
            Resize(small + 128);
            hero.ItemsSource = Slide("next");
            await Until(() => next.Opacity > .99 && next.Source is BitmapImage, "picture before missing artwork");
            var beforeMissing = next.Source;
            hero.ItemsSource = Slide("missing");
            await Until(() => wire.Requests.Contains("/backdrop/missing.png") && shown.Opacity > .99 && shown.Source == null, "404 shows the empty placeholder");
            Resize(large + 128);
            await Settle(root);
            Require(growth.GetValue(hero) == null && ReferenceEquals(next.Source, beforeMissing), "A missing slide grew its predecessor.");

            // Advance again at the start of the fade, while the first image is still visible.
            const string rapidPath = "/backdrop/rapid.png";
            wire["rapid.png"] = wire.Logo("decode.png");
            var thirdRead = wire.BackdropGates[rapidPath] = new TaskCompletionSource();
            services.Images = original;
            Resize(initialWidth);
            typeof(HeroCarousel).GetField("_animationsEnabled", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(hero, true);
            hero.ItemsSource = new List<MediaItem> { Slide("next")[0], Slide("decode")[0], Slide("rapid")[0] };
            PauseSlideshow(hero);
            await Until(() => next.Opacity > .99 && next.Source is BitmapImage, "first rapid slide");
            var firstSlide = next.Source;
            Next(hero);
            await Until(() => shown.Source is BitmapImage, "second rapid slide starting its fade");
            var fade = typeof(HeroCarousel).GetField("_backdropFade", BindingFlags.NonPublic | BindingFlags.Instance)!;
            var pending = typeof(HeroCarousel).GetField("_pendingBackdrop", BindingFlags.NonPublic | BindingFlags.Instance)!;
            var firstFade = (Storyboard)fade.GetValue(hero)!;
            firstFade.Pause();
            Next(hero);
            await Until(() => wire.Requests.Contains(rapidPath), "third rapid slide's pending read");
            Require(ReferenceEquals(next.Source, firstSlide), "The third slide cleared the still-fading first image before handoff.");
            int TargetWidth() => HeroBackdropDecode.Width(hero.ActualWidth, hero.ActualHeight, scale, sourceWidth, sourceWidth * 9 / 16);
            Resize(sourceWidth);
            Require(TargetWidth() == 0, "The queued slide did not request the whole source.");
            thirdRead.SetResult();
            await Until(() => pending.GetValue(hero) != null, "third slide ready during the first fade");
            Require(ReferenceEquals(fade.GetValue(hero), firstFade) && ReferenceEquals(next.Source, firstSlide) && next.Opacity > .5,
                "The ready third slide cut the first fade short or took its still-visible layer.");
            Resize(initialWidth);
            var handoffWidth = TargetWidth();
            Require(handoffWidth > 0, "The queued slide did not shrink to a smaller decode bucket.");
            firstFade.Resume();
            await Until(() => !ReferenceEquals(next.Source, firstSlide), "the third slide's first assignment");
            Require(next.Source is BitmapImage handoff && handoff.DecodePixelWidth == handoffWidth,
                "The third slide published the obsolete full-size decode after shrinking during the fade.");
            await Until(() => next.Opacity > .99 && next.Source is BitmapImage && !ReferenceEquals(next.Source, firstSlide), "third rapid slide");

            // Keep growth necessary, but reverse to a smaller bucket before the new bytes are available.
            services.Images = cold;
            var partial = wire.BackdropGates[rapidPath] = new TaskCompletionSource();
            Resize(large + 128);
            await Until(() => wire.Requests.Count(p => p == rapidPath) == 2, "growth before a partial reversal");
            Resize(small + 128);
            partial.SetResult();
            await Until(() => growth.GetValue(hero) == null, "partial reversal to settle");
            Require(next.Source is BitmapImage settled && settled.DecodePixelWidth == large, "Growth kept the obsolete larger target after a partial reversal.");

            var hash = new byte[32];
            hash[3] = 4;
            hero.ItemsSource = new List<MediaItem> { new() { ContentId = "hidden-" + run, Type = "episode", Title = "Hidden",
                BackdropIsEpisodeStill = true, BackdropThumbhash = Convert.ToBase64String(hash), BackdropUrl = Host + "/backdrop/hidden.png" } };
            await Until(() => wire.Requests.Contains("/backdrop/hidden.png") && shown.Opacity > .99, "missing protected episode still");
            Require(shown.Source == null, "A missing protected still exposed its untreated thumbhash.");
            hero.ItemsSource = null;
            Require(layers.All(layer => layer.Source == null), "Reset left a backdrop source on a layer.");

            // A replacement DTO can change both watch state and artwork. Protect the still already on screen,
            // even though the refreshed episode now advertises a non-still and the selected movie hasn't changed.
            wire["watched.png"] = wire.Logo("decode.png");
            var waiting = wire.BackdropGates["/backdrop/waiting.png"] = new TaskCompletionSource();
            foreach (var duringFade in new[] { false, true })
            {
                List<MediaItem> Episodes(bool watched) => [new() { ContentId = "watched-" + run, Type = "episode", Title = "Episode",
                    UserState = new() { Played = watched }, BackdropIsEpisodeStill = watched,
                    BackdropUrl = Host + (watched ? "/backdrop/watched.png" : "/backdrop/revised.png") },
                    Slide(duringFade ? "empty" : "waiting")[0]];
                hero.ItemsSource = Episodes(true);
                await Until(() => fade.GetValue(hero) == null && layers.Any(layer => layer.Source is BitmapImage), "watched episode still");
                var episodeLayer = layers.Single(layer => layer.Source is BitmapImage);
                Next(hero);
                if (duringFade)
                {
                    await Until(() => fade.GetValue(hero) != null, "episode fading out");
                    ((Storyboard)fade.GetValue(hero)!).Pause();
                }
                else await Until(() => wire.Requests.Contains("/backdrop/waiting.png"), "next movie awaiting artwork");
                Require(episodeLayer.Source != null && episodeLayer.Opacity > 0, "The episode was not visible before refresh.");
                hero.ItemsSource = Episodes(false);
                Require(episodeLayer.Source == null, $"A refreshed unwatched episode remained exposed (during fade: {duringFade}).");
                hero.ItemsSource = null;
            }
            waiting.TrySetResult();

            // The same pixels must be cleared if either classification protects them. Hold the
            // replacement in a cold cache so a fast crossfade cannot mask an exposed layer.
            foreach (var (scenario, wasStill, corrected) in new (string, bool, bool?)[]
            {
                ("still", false, true), ("unknown", false, null), ("unwatched", true, false),
                ("renewed", false, true), ("added-hash", false, true), ("placeholder", false, true)
            })
            {
                var name = $"reclassified-{scenario}.png";
                var artwork = "/backdrop/" + name;
                wire[name] = wire.Logo("decode.png");
                List<MediaItem> Episode(bool? still, bool watched) => [new() { ContentId = run + name, Type = "episode", Title = "Episode",
                    UserState = new() { Played = watched }, BackdropIsEpisodeStill = still,
                    BackdropUrl = Host + artwork, BackdropThumbhash = Convert.ToBase64String(hash) }];
                var initial = Episode(wasStill, watched: wasStill);
                var refreshed = Episode(corrected, watched: false);
                if (scenario == "renewed")
                {
                    initial[0].BackdropUrl += "?v=1&Signature=old";
                    refreshed[0].BackdropUrl += "?v=1&Signature=new";
                    initial.Add(Slide("empty")[0]);
                }
                if (scenario == "added-hash") initial[0].BackdropThumbhash = null;
                if (scenario == "placeholder") initial[0].BackdropUrl = null;
                services.Images = original;
                hero.ItemsSource = initial;
                await Until(() => fade.GetValue(hero) == null && layers.Any(layer => layer.Opacity > .99 &&
                    (scenario == "placeholder" ? layer.Source is WriteableBitmap : layer.Source is BitmapImage)),
                    $"untreated episode before reclassification ({scenario})");
                if (scenario == "renewed")
                {
                    Next(hero);
                    await Until(() => fade.GetValue(hero) != null, "signed episode fading out");
                    ((Storyboard)fade.GetValue(hero)!).Pause();
                    var different = Episode(true, watched: false);
                    different[0].BackdropUrl += "?v=2&Signature=new";
                    different.Add(Slide("empty")[0]);
                    hero.ItemsSource = different;
                    Require(layers.Any(layer => layer.Source is BitmapImage && layer.Opacity > 0),
                        "A different artwork version cleared the outgoing non-still.");
                }
                services.Images = retry;
                var replacement = wire.BackdropGates[artwork] = new TaskCompletionSource();
                hero.ItemsSource = refreshed;
                Require(layers.All(layer => layer.Source == null), $"Reclassification ({scenario}) left untreated artwork visible.");
                await Until(() => wire.Requests.Count(p => p == artwork) == (scenario == "placeholder" ? 1 : 2), "held replacement after reclassification");
                Require(layers.All(layer => layer.Source == null), "Untreated artwork returned while the replacement was loading.");
                hero.ItemsSource = null;
                replacement.TrySetResult();
            }
        }
        finally
        {
            foreach (var gate in wire.BackdropGates.Values) gate.TrySetResult();
            wire.BackdropGates.Clear();
            services.Images = original;
        }
    }

    private static async Task<byte[]> BackdropPngAsync(int width, int height)
    {
        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                var at = (y * width + x) * 4;
                pixels[at] = (byte)(40 + 160 * x / width); pixels[at + 1] = (byte)(30 + 120 * y / height); pixels[at + 2] = 60; pixels[at + 3] = 255;
            }
        using var stream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)width, (uint)height, 96, 96, pixels);
        await encoder.FlushAsync();
        var bytes = new byte[stream.Size];
        using var reader = new DataReader(stream.GetInputStreamAt(0));
        await reader.LoadAsync((uint)stream.Size);
        reader.ReadBytes(bytes);
        return bytes;
    }

    internal static async Task<byte[]> LogoPngAsync(StackPanel parent, string text, double fontSize, Windows.UI.Color color)
    {
        var block = new TextBlock
        {
            Text = text, FontSize = fontSize, FontWeight = Microsoft.UI.Text.FontWeights.ExtraBold, Foreground = new SolidColorBrush(color),
            TextAlignment = TextAlignment.Center, CharacterSpacing = 40,
        };
        var host = new Border { Padding = new Thickness(12), Child = block, HorizontalAlignment = HorizontalAlignment.Left };
        parent.Children.Add(host);
        try
        {
            host.UpdateLayout(); await Task.Delay(120); host.UpdateLayout();
            var bitmap = new RenderTargetBitmap(); await bitmap.RenderAsync(host);
            var pixels = await bitmap.GetPixelsAsync();
            using var stream = new InMemoryRandomAccessStream();
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
            encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, pixels.ToArray());
            await encoder.FlushAsync();
            stream.Seek(0);
            var bytes = new byte[stream.Size];
            using var reader = new DataReader(stream.GetInputStreamAt(0));
            await reader.LoadAsync((uint)stream.Size);
            reader.ReadBytes(bytes);
            return bytes;
        }
        finally { parent.Children.Remove(host); }
    }

    private static void RaiseTitleArtChanged(bool requireListener = true)
    {
        var changed = typeof(SiloPlayer.ViewModels.SettingsViewModel).GetField("TitleArtPreferenceChanged", BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null) as MulticastDelegate;
        if (requireListener) Require(changed is not null, "No hero is listening for title-art changes.");
        changed?.DynamicInvoke(null, EventArgs.Empty);
    }

    private static string AccessibleName(UIElement element) => FrameworkElementAutomationPeer.CreatePeerForElement(element).GetName();
    private static void PauseSlideshow(HeroCarousel hero) => Invoke(hero, "PauseCarouselButton", onlyIf: "Pause slideshow");
    private static void Next(HeroCarousel hero) => Invoke(hero, "NextButton");
    private static void Invoke(HeroCarousel hero, string name, string? onlyIf = null)
    {
        var button = (Button)hero.FindName(name);
        if (onlyIf is not null && AutomationProperties.GetName(button) != onlyIf) return;
        ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
    }
    private static async Task Settle(FrameworkElement root) { root.UpdateLayout(); await Task.Delay(120); root.UpdateLayout(); }
    private static async Task Until(Func<bool> condition, string what)
    {
        for (var i = 0; i < 100; i++)
        {
            if (condition()) return;
            await Task.Delay(50);
        }
        throw new InvalidOperationException("Timed out waiting for: " + what);
    }
    private static Rect Bounds(FrameworkElement element, UIElement relative) => element.TransformToVisual(relative).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
    private static bool Intersects(Rect a, Rect b) => a.Left < b.Right && a.Right > b.Left && a.Top < b.Bottom && a.Bottom > b.Top;
    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }

    private sealed class Wire : HttpMessageHandler
    {
        private readonly Dictionary<string, byte[]> _logos = [];
        internal ConcurrentQueue<string> Requests { get; } = new();
        internal bool TitleArt { get; set; } = true;
        internal bool SettingsUnavailable { get; set; }
        internal TaskCompletionSource? SettingsGate { get; set; }
        internal TaskCompletionSource? SlowGate { get; set; }
        internal ConcurrentDictionary<string, TaskCompletionSource> BackdropGates { get; } = new();
        internal byte[] this[string name] { set => _logos[name] = value; }
        internal byte[] Logo(string name) => _logos[name];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/v2/settings/contract/capabilities")
                return Json(new { api_version = 1, manifest_revision = 17, supports_batched_effective = true });
            if (path == EffectiveSettingsPath && request.RequestUri.Query.Contains("catalog.hide_unwatched_episode_images", StringComparison.Ordinal))
                return Json(new { items = new[] { new { key = "catalog.hide_unwatched_episode_images", value = true } }, revision = 17 });
            if (path == EffectiveSettingsPath)
            {
                var titleArt = TitleArt;
                var unavailable = SettingsUnavailable;
                var gate = SettingsGate;
                Requests.Enqueue(path);
                if (gate is not null) await gate.Task.WaitAsync(ct);
                if (unavailable) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                return Json(new { items = new[] { new { key = "ui.title_art", value = titleArt, source = "profile", scope = "profile", constrained = false } }, revision = 16 });
            }
            if (path.StartsWith("/backdrop/", StringComparison.Ordinal))
            {
                BackdropGates.TryGetValue(path, out var gate);
                Requests.Enqueue(path);
                if (gate != null) await gate.Task.WaitAsync(ct);
                return _logos.TryGetValue(path["/backdrop/".Length..], out var backdrop)
                    ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(backdrop) }
                    : new HttpResponseMessage(HttpStatusCode.NotFound);
            }
            if (path.StartsWith("/logo/", StringComparison.Ordinal))
            {
                var name = path["/logo/".Length..];
                var slow = SlowGate;
                Requests.Enqueue(path);
                if (name == "slow.png" && slow is not null) await slow.Task.WaitAsync(ct);
                if (name == "bad.png") return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Encoding.ASCII.GetBytes("this is not an image")) };
                if (_logos.TryGetValue(name, out var bytes)) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
            Requests.Enqueue(path);
            throw new InvalidOperationException("Hero logo fixture got an unexpected request: " + path);
        }

        private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };
    }

    private sealed class Services(IServiceProvider original, ImageService images, HttpClient http, SiloApiClient api, SettingsApi settings) : IServiceProvider
    {
        internal ImageService Images { get; set; } = images;
        internal EpisodeSpoilerPreferences? Spoilers { get; set; }

        public object? GetService(Type type)
        {
            if (type == typeof(ImageService)) return Images;
            if (type == typeof(EpisodeSpoilerPreferences) && Spoilers != null) return Spoilers;
            if (type == typeof(HttpClient)) return http;
            if (type == typeof(SiloApiClient)) return api;
            if (type == typeof(SettingsApi)) return settings;
            return original.GetService(type);
        }
    }
}
