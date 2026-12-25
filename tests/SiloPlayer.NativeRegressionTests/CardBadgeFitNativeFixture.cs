using System.Reflection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Services;
using SiloPlayer.Services;
using SiloPlayer.Views;

/// <summary>
/// Official #6456: top-left badges share their edge with the watch-status mark and give way to its real width; a
/// watched still carries the check; bottom badges clear a progress bar. Every combination on poster, square and
/// wide cards at the smallest, default and largest size, at default and Extra Large text, and on real library
/// cards at the narrowest grid widths. Also a late badge picture, a live text-size change, an older overlay
/// manifest and the fits a recycled library card costs.
/// </summary>
internal static class CardBadgeFitNativeFixture
{
    private static readonly (string Name, UserState? State)[] States =
    [
        ("watched", new() { Played = true }),
        ("count", new() { WatchedCount = 3, UnplayedCount = 7 }),
        ("long-count", new() { WatchedCount = 1, UnplayedCount = 1288 }),
        ("no-status", null),
    ];

    internal static async Task RunAsync(StackPanel parent)
    {
        var field = typeof(SiloPlayer.App).GetField("_services", BindingFlags.Static | BindingFlags.NonPublic)!;
        var previous = (IServiceProvider)field.GetValue(null)!;
        var overlays = new CardOverlayService(new SettingsApi(new SiloApiClient(new HttpClient())));
        Set(overlays, "_initialized", true);
        typeof(CardOverlayService).GetProperty("ManifestRevision")!.SetValue(overlays, 26);
        var local = new SettingsService(Path.Combine(Program.ResultDirectory, "badge-fit-settings"));
        var client = new SiloApiClient(new HttpClient());
        var accessibility = new AccessibilityService(local, new ThemeService(local, new SettingsApi(client)));
        field.SetValue(null, new Services(previous, overlays, accessibility));
        var failures = new List<string>();
        var stacked = new List<string>();
        var page = new StackPanel { Spacing = 24, Padding = new Thickness(16), HorizontalAlignment = HorizontalAlignment.Left };
        parent.Children.Insert(0, page);
        try
        {
            foreach (var text in new[] { "default", "x-large" })
            {
                var settings = local.Load(); settings.UiTextScale = text; local.Save(settings);
                foreach (var (scene, top) in new[]
                {
                    ("format", new[] { "resolution_hdr_audio" }),
                    ("rating", new[] { "rating_imdb", "resolution" }),
                    ("three", new[] { "resolution", "hdr", "audio" }),
                })
                {
                    var prefs = OverlayRegistry.DefaultPrefs;
                    foreach (var key in prefs.Keys.ToArray()) prefs[key] = prefs[key] with { Enabled = false };
                    foreach (var id in top) prefs[id] = new(true, OverlayPosition.TopLeft);
                    prefs["year"] = new(true, OverlayPosition.BottomLeft);
                    prefs["content_rating"] = new(true, OverlayPosition.BottomRight);
                    Set(overlays, "_document", new CardOverlayPrefs(2, "classic", [], prefs));
                    page.Children.Clear();
                    var cards = new List<(string Label, FrameworkElement Card, double Width)>();
                    StackPanel Row(string label)
                    {
                        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14 };
                        page.Children.Add(row);
                        return row;
                    }
                    foreach (var (state, userState) in States)
                    {
                        var posters = Row(state);
                        foreach (var width in new[] { 100d, 185, 220 })
                        {
                            var card = new PosterCard { SuppressImageLoading = true, MediaItem = Item(state, userState) };
                            card.SetCatalogGridLayout(width);
                            posters.Children.Add(card);
                            cards.Add(($"poster {width} {state}", card, width));
                        }
                        foreach (var width in new[] { 120d, 140, 160 })
                        {
                            var card = new PosterCard { SuppressImageLoading = true, SquareArtwork = true, MediaItem = Item(state, userState) };
                            card.SetCatalogGridLayout(width);
                            posters.Children.Add(card);
                            cards.Add(($"square {width} {state}", card, width));
                        }
                        foreach (var width in new[] { 260d, 315 })
                        {
                            var card = new LandscapeCard { MediaItem = Item(state, userState, progress: userState?.Played != true) };
                            card.SetCardWidth(width);
                            posters.Children.Add(card);
                            cards.Add(($"wide {width} {state}", card, width));
                        }
                        // The window-width grid goes down to about 85 px at ordinary sizes and 48 px at its floor.
                        foreach (var width in new[] { 48d, 85 })
                        {
                            var card = Library(Item(state, userState), width);
                            posters.Children.Add(card);
                            cards.Add(($"library {width} {state}", card, width));
                        }
                    }
                    await Task.Delay(200); page.UpdateLayout();
                    accessibility.ApplySaved(page);
                    await Task.Delay(250); page.UpdateLayout();
                    foreach (var (label, card, width) in cards) Check(card, $"{text} {scene} {label}", width, top, failures, stacked);
                    await MediaParityNativeFixture.CaptureAsync(page, $"card-badges-{scene}-{text}.png");
                    Program.Log($"INFO: badge fit {text} {scene}: {cards.Count} cards checked.");
                }
            }
            if (stacked.Count == 0) failures.Add("no card showed a rating's source over its score.");
            else Program.Log($"INFO: badge fit stacked ratings: {stacked.Count}, first {stacked[0]}.");
            await LiveTextSizeAsync(page, accessibility, overlays, local, failures);
            await WideAlternativesAsync(page, accessibility, overlays, failures);
            await DetailCardsAsync(page, accessibility, overlays, failures);
            await ProfilePreviewAsync(page, overlays, failures);
            await OlderManifestAsync(page, accessibility, overlays, local, failures);
            await FitsPerBindAsync(page, overlays);
            TextSize(local, "x-large"); // an 85 px card splits its combined format beside a four-digit count at this size
            try { await LatePictureAsync(page, field, previous, accessibility, failures); }
            finally { TextSize(local, "default"); }
            if (failures.Count > 0) throw new InvalidOperationException("Card badge fit: " + string.Join(Environment.NewLine, failures.Take(40)));
            Program.Log("PASS: top badges give way to the watch mark, stills carry the check and bottom badges clear progress at every size.");
        }
        finally
        {
            parent.Children.Remove(page);
            await Task.Delay(100); // the cards unload against the services they were built with
            field.SetValue(null, previous);
        }
    }

    private static MediaItem Item(string state, UserState? userState, bool progress = false) => new()
    {
        ContentId = "badge-" + state, Type = state is "count" or "long-count" ? "series" : "movie", Title = state, Year = 2026,
        RatingImdb = 8.7, ContentRating = "TV-MA", OverlaySummary = new() { Resolution = "2160p", Hdr = "DV HDR10", Audio = "Atmos" },
        UserState = userState, PositionSeconds = progress ? 600 : null, DurationSeconds = progress ? 1800 : 0,
    };

    private static LibraryGridCard Library(MediaItem item, double width)
    {
        var card = new LibraryGridCard();
        card.SetLayout(width, width * 1.5, width * 1.5 + 64);
        card.Bind(item, null);
        return card;
    }

    private static readonly BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;

    private static Panel? Corner(FrameworkElement card, string name) => card is LibraryGridCard
        ? typeof(LibraryGridCard).GetField("_overlay" + name, Hidden)!.GetValue(card) as Panel
        : card.FindName("Overlay" + name) as Panel;

    private static CardWatchStatusIndicator? Mark(FrameworkElement card) => card is LibraryGridCard
        ? typeof(LibraryGridCard).GetField("_watchStatus", Hidden)!.GetValue(card) as CardWatchStatusIndicator
        : card.FindName("WatchStatus") as CardWatchStatusIndicator;

    private static Windows.Foundation.Rect Within(FrameworkElement card, FrameworkElement element)
        => element.TransformToVisual(card).TransformBounds(new(0, 0, element.ActualWidth, element.ActualHeight));

    private static void Check(FrameworkElement card, string label, double width, string[] ids, List<string> failures, List<string> stacked)
    {
        var wide = card is LandscapeCard;
        var narrow = card is LibraryGridCard;
        var status = Mark(card);
        var shown = status is { Visibility: Visibility.Visible, ActualWidth: > 0 };
        var item = card is PosterCard poster ? poster.MediaItem! : card is LibraryGridCard library ? library.MediaItem! : ((LandscapeCard)card).MediaItem!;
        var expected = item.UserState?.Played == true || !wide && item.UserState is { UnplayedCount: > 0, WatchedCount: > 0 };
        if (shown != expected) failures.Add($"{label}: watch mark shown={shown}, expected {expected}.");
        if (shown)
        {
            // Against the right whatever its width: a count too wide for a 48 px card loses its left side, not its digits.
            var mark = Within(card, status!);
            if (mark.Right > width + .5 || mark.Right < width - 14) failures.Add($"{label}: the watch mark ends at {mark.Right:0.#} of {width}.");
        }
        var top = Corner(card, "TopLeft");
        if (top is null || top.Children.Count == 0) { failures.Add($"{label}: no top-left badges."); return; }
        var leaves = Leaves(top).ToArray();
        // At 48 px a mark can leave no room at all; everywhere else every configured badge stays on the card.
        if (width >= 85)
            foreach (var id in ids)
                if (!leaves.Any(badge => badge.Tag as string == id && badge.ActualWidth > 0))
                    failures.Add($"{label}: the {id} badge is gone.");
        foreach (var badge in leaves)
        {
            var bounds = Within(card, badge);
            if (badge is Border { Child: StackPanel { Orientation: Orientation.Vertical } } rating)
            {
                stacked.Add(label);
                // IsTextTrimmed misses clipping by the pill's parent. Include both lines and the chrome.
                rating.Measure(new(double.PositiveInfinity, double.PositiveInfinity));
                if (rating.DesiredSize.Width > Math.Min(rating.ActualWidth, top.MaxWidth) + .5)
                    failures.Add($"{label}: stacked rating needs {rating.DesiredSize.Width} in {rating.ActualWidth}.");
            }
            if (badge.ActualWidth <= 0) continue;
            if (bounds.Left < -.5 || bounds.Right > width + .5) failures.Add($"{label}: a badge leaves the card ({bounds.Left:0.#}..{bounds.Right:0.#}).");
            if (shown)
            {
                var mark = Within(card, status!);
                if (bounds.Right > mark.Left - 2.5 && bounds.Top < mark.Bottom && bounds.Bottom > mark.Top)
                    failures.Add($"{label}: a badge reaches {bounds.Right:0.#} beside a mark starting at {mark.Left:0.#}.");
            }
            // From the ordinary card sizes up every value has a form that fits whole; a library card this narrow may shorten one.
            if (!narrow)
                foreach (var line in Descendants<TextBlock>(badge).Where(line => line.IsTextTrimmed))
                    failures.Add($"{label}: badge text \"{line.Text}\" is cut.");
        }
        if (wide && item.PositionSeconds > 0 && card.FindName("ProgressContainer") is FrameworkElement { Visibility: Visibility.Visible } bar)
        {
            var bottom = (Panel)card.FindName("OverlayBottomLeft");
            var rows = ((Panel)bottom.Parent).Children.OfType<Panel>().SelectMany(panel => panel.Children.OfType<Border>())
                .Where(badge => badge.ActualHeight > 0 && badge.Tag is "year" or "content_rating").ToArray();
            if (rows.Length == 0) failures.Add($"{label}: no bottom badges to clear the progress bar.");
            foreach (var badge in rows)
                if (Within(card, badge).Bottom > Within(card, bar).Top + .5) failures.Add($"{label}: a bottom badge covers the progress bar.");
        }
    }

    private static CardOverlayPrefs Prefs(params (string Id, OverlayPosition Position)[] enabled)
    {
        var prefs = OverlayRegistry.DefaultPrefs;
        foreach (var key in prefs.Keys.ToArray()) prefs[key] = prefs[key] with { Enabled = false };
        foreach (var (id, position) in enabled) prefs[id] = new(true, position);
        return new CardOverlayPrefs(2, "classic", [], prefs);
    }

    private static void TextSize(SettingsService local, string size)
    {
        var settings = local.Load(); settings.UiTextScale = size; local.Save(settings);
    }

    // The same realized cards, through a text-size change: the mark grows and the badges give way again.
    private static async Task LiveTextSizeAsync(StackPanel page, AccessibilityService accessibility, CardOverlayService overlays, SettingsService local, List<string> failures)
    {
        TextSize(local, "default");
        Set(overlays, "_document", Prefs(("resolution_hdr_audio", OverlayPosition.TopLeft)));
        page.Children.Clear();
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14 };
        page.Children.Add(row);
        var poster = new PosterCard { SuppressImageLoading = true, MediaItem = Item("long-count", States[2].State) };
        poster.SetCatalogGridLayout(185);
        var library = Library(Item("long-count", States[2].State), 120);
        row.Children.Add(poster); row.Children.Add(library);
        await Task.Delay(300); page.UpdateLayout();
        var before = new[] { Mark(poster)!.ActualHeight, Mark(library)!.ActualHeight };
        accessibility.Apply("x-large", "default", false, page);
        await Task.Delay(400); page.UpdateLayout();
        foreach (var (card, height) in new FrameworkElement[] { poster, library }.Zip(before))
        {
            var label = "live text size " + card.GetType().Name;
            if (Mark(card)!.ActualHeight <= height + 1) failures.Add($"{label}: the mark stayed {Mark(card)!.ActualHeight:0.#} high.");
            Check(card, label, card.Width, ["resolution_hdr_audio"], failures, []);
        }
        accessibility.Apply("default", "default", false, page);
        await Task.Delay(300);
        Program.Log("INFO: badge fit live text size checked on the same cards.");
    }

    private static async Task WideAlternativesAsync(StackPanel page, AccessibilityService accessibility, CardOverlayService overlays, List<string> failures)
    {
        page.Children.Clear();
        var prefs = Prefs(("resolution_hdr_audio", OverlayPosition.TopLeft));
        Set(overlays, "_document", prefs with { Preset = "band" });
        var band = new LandscapeCard { MediaItem = Item("watched", States[0].State) };
        page.Children.Add(band);
        await Task.Delay(150); page.UpdateLayout();
        var mark = Mark(band)!;
        var art = (Panel)mark.Parent;
        var scrim = art.Children.IndexOf(Corner(band, "TopLeft")!) - 1;
        if (scrim < 0 || art.Children[scrim] is not Border { Background: LinearGradientBrush, ActualHeight: > 0 }
            || mark.ActualWidth <= 0 || art.Children.IndexOf(mark) <= scrim)
            failures.Add("band: the watched still's check must paint above its top scrim.");

        page.Children.Clear();
        Set(overlays, "_document", prefs);
        var card = new LandscapeCard { MediaItem = Item("watched", States[0].State) };
        card.SetCardWidth(315);
        page.Children.Add(card);
        await Task.Delay(150); page.UpdateLayout();
        var top = Corner(card, "TopLeft")!;
        // At small wide sizes the corner, check, gap and compact chrome take 42px. Leave
        // room for 90% of the default text: condensable at default, split at Extra Large.
        var threshold = 42 + Math.Ceiling(Descendants<TextBlock>(top).Single().ActualWidth * .9);
        async Task CheckForm(bool split)
        {
            await Task.Delay(150); page.UpdateLayout();
            var texts = Descendants<TextBlock>(top).ToArray();
            var size = OverlayAppearance.Resolve("classic", null, null).FontSize * accessibility.TextScaleFactor;
            if ((top.Children.Single() is StackPanel) != split || texts.Length != (split ? 2 : 1)
                || texts.Any(t => Math.Abs(t.FontSize - size) > .01))
                failures.Add($"wide: expected {(split ? "two pills" : "one pill")} at {size}px.");
        }
        card.SetCardWidth(70, 70);
        await CheckForm(true);
        card.SetCardWidth(threshold, 70);
        await CheckForm(false);
        accessibility.Apply("x-large", "default", false, page);
        await CheckForm(true);
        accessibility.Apply("default", "default", false, page);
        await CheckForm(false);
        card.SetCardWidth(70, 70);
        await CheckForm(true);

        static object Field(object owner, string name) => owner.GetType().GetField(name, Hidden)!.GetValue(owner)!;
        int Registrations()
        {
            var hosts = Field(card, "_badges");
            var fitter = ((System.Collections.IList)Field(hosts, "_fitters"))[0]!;
            int Count(object lifetime) => ((System.Collections.ICollection)Field(lifetime, "_badges")).Count;
            return Count(Field(hosts, "_lifetime")) + Count(Field(fitter, "_splitLifetime"));
        }
        var initial = Registrations();
        for (var visit = 0; visit < 3; visit++)
        {
            page.Children.Remove(card);
            await Task.Delay(120);
            if (card.IsLoaded) failures.Add("wide: card did not unload between visits.");
            page.Children.Add(card);
            await CheckForm(true);
            if (Registrations() != initial) failures.Add("wide: split pill registrations grew on reload.");
        }

        // While the stack is shown, a refresh rebuilds the original label outside the visual tree.
        page.Children.Clear();
        Set(overlays, "_document", Prefs(("rating_imdb", OverlayPosition.TopLeft)));
        var rating = new LandscapeCard { MediaItem = Item("watched", States[0].State) };
        rating.SetCardWidth(62, 62); // leave 20px inside the pill so the stacked lines shrink together
        page.Children.Add(rating);
        var font = (FontFamily)Application.Current.Resources["ThemeFontFamily"];
        async Task<(double Size, double Width)[]> RatingLines(string phase)
        {
            await Task.Delay(150); page.UpdateLayout();
            var host = Corner(rating, "TopLeft")!;
            var lines = Descendants<TextBlock>(host).ToArray();
            if (host.Children.SingleOrDefault() is not Border { Child: StackPanel { Orientation: Orientation.Vertical } }
                || lines.Length != 2 || lines.Any(line => line.FontFamily.Source != font.Source || line.ActualWidth <= 0))
                failures.Add($"wide rating {phase}: expected two visible stacked lines in the app font.");
            return lines.Select(line => (line.FontSize, line.ActualWidth)).ToArray();
        }
        var first = await RatingLines("initial");
        var pill = Corner(rating, "TopLeft")!.Children.Single();
        ((Action)Field(overlays, nameof(CardOverlayService.Changed)))();
        var refreshed = await RatingLines("refresh");
        if (!first.SequenceEqual(refreshed) || ReferenceEquals(pill, Corner(rating, "TopLeft")!.Children.Single()))
            failures.Add("wide rating: overlay refresh did not rebuild the stack with the same fitted sizes and widths.");
        page.Children.Remove(rating);
        await Task.Delay(120);
        if (rating.IsLoaded) failures.Add("wide rating: card did not unload between visits.");
        page.Children.Add(rating);
        var reloaded = await RatingLines("reload");
        if (!first.SequenceEqual(reloaded))
            failures.Add("wide rating: fitted sizes or widths changed after reloading the card.");
    }

    private static async Task DetailCardsAsync(StackPanel page, AccessibilityService accessibility, CardOverlayService overlays, List<string> failures)
    {
        page.Children.Clear();
        var detail = new ItemDetailPage();
        var create = typeof(ItemDetailPage).GetMethod("CreateDetailEpisodeCard", Hidden)!;
        Set(overlays, "_document", Prefs(("edition", OverlayPosition.TopLeft)));
        foreach (var rail in new[] { true, false })
        {
            var episode = new Episode { ContentId = "fit-episode", Title = "Episode", UserData = new(),
                OverlaySummary = new() { Edition = "Extended collector's edition with director's commentary" } };
            var card = (FrameworkElement)create.Invoke(detail, [episode, false, rail])!;
            card.Width = 160;
            page.Children.Add(card);
            await Task.Delay(150); page.UpdateLayout();
            var mark = Descendants<CardWatchStatusIndicator>(card).Single();
            var art = (Grid)mark.Parent;
            var top = art.Children.OfType<StackPanel>().Single(p => p.VerticalAlignment == VerticalAlignment.Top && p.HorizontalAlignment == HorizontalAlignment.Left);
            var full = top.MaxWidth;
            var refresh = (Action)card.Tag.GetType().GetProperty("Refresh")!.GetValue(card.Tag)!;
            foreach (var (played, width) in new[] { (true, 160), (true, 210), (false, 160) })
            {
                card.Width = width;
                episode.UserData = new() { Played = played };
                refresh();
                await Task.Delay(120); page.UpdateLayout();
                var badge = top.Children.OfType<Border>().Single();
                if ((mark.Visibility == Visibility.Visible) != played || badge.ActualWidth <= 0
                    || (played && (mark.ActualWidth <= 0 || Within(art, badge).Right > Within(art, mark).Left - 2.5
                        || Math.Abs(top.MaxWidth - (art.ActualWidth - 16 - mark.ReservedWidth - 3)) > .01))
                    || (!played && Math.Abs(top.MaxWidth - full) > .01))
                    failures.Add($"detail episode: incorrect reservation (rail={rail}, watched={played}, width={width}).");
            }
            page.Children.Remove(card);
        }

        // Failed manifest discovery retains stored top-right availability. A season has only
        // one availability badge, so exercise both corners on separate retained cards.
        Set(detail, "_seasonCardWidth", 185d);
        Set(overlays, "_manifestUnavailable", true);
        try
        {
            var season = new Season { ContentId = "fit-season", SeasonNumber = 1, EpisodeCount = 12345,
                Availability = new() { Have = 12344, Total = 12345 }, UserData = new() { WatchedCount = 1, UnplayedCount = 12344 } };
            Grid SeasonArt(OverlayPosition position)
            {
                Set(overlays, "_document", Prefs(("availability", position)) with { Style = new() { Size = 2 } });
                var card = (Button)typeof(ItemDetailPage).GetMethod("CreateSeasonCard", Hidden)!.Invoke(detail, [season])!;
                page.Children.Add(card);
                return (Grid)((StackPanel)card.Content).Children[0];
            }
            var left = SeasonArt(OverlayPosition.TopLeft);
            var right = SeasonArt(OverlayPosition.TopRight);
            await Task.Delay(150); page.UpdateLayout();
            static StackPanel Host(Grid art) => art.Children.OfType<StackPanel>().Single(p => p.Children.Count > 0);
            var before = Host(left).MaxWidth;
            accessibility.Apply("x-large", "default", false, page);
            await Task.Delay(200); page.UpdateLayout();
            if (Host(left).MaxWidth >= before || Within(left, Host(left)).Right > Within(left, left.Children.OfType<CardWatchStatusIndicator>().Single()).Left - 2.5
                || Within(right, Host(right)).Top < Within(right, right.Children.OfType<CardWatchStatusIndicator>().Single()).Bottom + 3.5)
                failures.Add("season: retained availability did not clear the enlarged count.");
        }
        finally
        {
            Set(overlays, "_manifestUnavailable", false);
            accessibility.Apply("default", "default", false, page);
        }
    }

    private static async Task ProfilePreviewAsync(StackPanel page, CardOverlayService overlays, List<string> failures)
    {
        page.Children.Clear();
        var settings = new SettingsPage();
        var preview = (Border)settings.FindName("NavigationPreviewPoster");
        var top = (Panel)settings.FindName("OverlayPreviewTopLeft");
        var mark = (CardWatchStatusIndicator)settings.FindName("OverlayPreviewWatch");
        var update = typeof(SettingsPage).GetMethod("UpdateCardOverlayPreview", Hidden)!;
        // An unloaded page reports no Parent for its named elements: find the preview's panel from the page's content.
        if (!Detach((DependencyObject)settings.Content, preview)) throw new InvalidOperationException("The profile overlay preview is not in the Settings page.");
        page.Children.Add(preview);
        var layer = (Grid)preview.Child;
        foreach (var variant in new[] { "movie", "show" })
        foreach (var preset in new[] { "classic", "band" })
        {
            var prefs = Prefs(("resolution", OverlayPosition.TopLeft)) with { Preset = preset };
            Set(overlays, "_document", prefs);
            Set(settings, "_cardOverlayDraft", prefs);
            Set(settings, "_cardOverlayPreviewVariant", variant);
            update.Invoke(settings, null);
            preview.Width = variant == "movie" ? 178 : 164;
            await Task.Delay(120); page.UpdateLayout();
            var item = variant == "movie" ? Item("watched", States[0].State) : Item("count", new() { WatchedCount = 5, UnplayedCount = 3 });
            var poster = new PosterCard { SuppressImageLoading = true, MediaItem = item };
            poster.SetCatalogGridLayout(layer.ActualWidth + 2);
            page.Children.Add(poster);
            await Task.Delay(150); page.UpdateLayout();
            if (mark.ActualWidth <= 0 || top.ActualWidth <= 0 || Math.Abs(top.MaxWidth - Corner(poster, "TopLeft")!.MaxWidth) > .01
                || Math.Abs(Within(layer, mark).Left + 1 - Within(poster, Mark(poster)!).Left) > 1)
                failures.Add($"profile preview: {variant} {preset} differs from the poster at {layer.ActualWidth}px.");
            page.Children.Remove(poster);
        }
    }

    // Manifest 24 keeps a top-right badge under the mark; it must start below the text-sized mark.
    private static async Task OlderManifestAsync(StackPanel page, AccessibilityService accessibility, CardOverlayService overlays, SettingsService local, List<string> failures)
    {
        TextSize(local, "x-large");
        var revision = typeof(CardOverlayService).GetProperty("ManifestRevision")!;
        revision.SetValue(overlays, 24);
        try
        {
            Set(overlays, "_document", Prefs(("resolution", OverlayPosition.TopLeft), ("content_rating", OverlayPosition.TopRight)));
            page.Children.Clear();
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14 };
            page.Children.Add(row);
            var cards = new List<FrameworkElement>();
            foreach (var (state, userState) in new[] { States[2], States[0] })
            {
                var poster = new PosterCard { SuppressImageLoading = true, MediaItem = Item(state, userState) };
                poster.SetCatalogGridLayout(185);
                cards.Add(poster); cards.Add(Library(Item(state, userState), 185));
            }
            var still = new LandscapeCard { MediaItem = Item("watched", States[0].State) };
            still.SetCardWidth(315); cards.Add(still);
            foreach (var card in cards) row.Children.Add(card);
            await Task.Delay(300); accessibility.ApplySaved(page); await Task.Delay(300); page.UpdateLayout();
            foreach (var card in cards)
            {
                var badge = Corner(card, "TopRight")?.Children.OfType<FrameworkElement>().FirstOrDefault(child => child.ActualHeight > 0);
                var mark = Mark(card)!;
                if (badge is null) failures.Add($"older manifest {card.GetType().Name}: no top-right badge.");
                else if (Within(card, badge).Top < Within(card, mark).Bottom - .5)
                    failures.Add($"older manifest {card.GetType().Name}: the badge starts at {Within(card, badge).Top:0.#}, the mark ends at {Within(card, mark).Bottom:0.#}.");
            }
            await MediaParityNativeFixture.CaptureAsync(page, "card-badges-older-manifest-x-large.png");
            Program.Log("INFO: badge fit older manifest checked.");
        }
        finally { revision.SetValue(overlays, 26); TextSize(local, "default"); }
    }

    // What the virtual grid does while it scrolls: the same cards laid out and bound to other titles.
    private static async Task FitsPerBindAsync(StackPanel page, CardOverlayService overlays)
    {
        var counter = typeof(PosterCard).Assembly.GetType("SiloPlayer.Controls.TopBadgeFitter")!.GetField("Fits", BindingFlags.Static | BindingFlags.NonPublic)!;
        Set(overlays, "_document", Prefs(("resolution", OverlayPosition.TopLeft), ("rating_imdb", OverlayPosition.TopLeft)));
        page.Children.Clear();
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        page.Children.Add(row);
        var cards = Enumerable.Range(0, 8).Select(i => Library(Item(States[i % 4].Name, States[i % 4].State), 140)).ToArray();
        foreach (var card in cards) row.Children.Add(card);
        await Task.Delay(400); page.UpdateLayout();
        var start = (int)counter.GetValue(null)!;
        const int Rounds = 5;
        for (var round = 1; round <= Rounds; round++)
        {
            for (var index = 0; index < cards.Length; index++)
            {
                var state = States[(index + round) % 4];
                cards[index].SetLayout(140, 210, 274);
                var item = Item(state.Name, state.State);
                item.ContentId += "-" + round + "-" + index;
                item.RatingImdb = 6 + (round + index) % 3;
                cards[index].Bind(item, null);
            }
            await Task.Delay(150); page.UpdateLayout();
        }
        var fits = (int)counter.GetValue(null)! - start;
        Program.Log($"INFO: badge fit work: {fits} fits for {Rounds * cards.Length} recycled binds of two badges ({fits / (double)(Rounds * cards.Length):0.##} a card).");
    }

    // A combined format that split while its uploaded picture was still on the way shows the picture when it arrives.
    private static async Task LatePictureAsync(StackPanel page, FieldInfo servicesField, IServiceProvider previous, AccessibilityService accessibility, List<string> failures)
    {
        using var wire = new PictureWire();
        using var http = new HttpClient(wire);
        var client = new SiloApiClient(http); client.SetBaseUrl("https://fixture.invalid"); client.SetProfile("picture-fixture", "synthetic-profile-token");
        var overlays = new CardOverlayService(new SettingsApi(client));
        await overlays.EnsureLoadedAsync();
        var current = (IServiceProvider)servicesField.GetValue(null)!;
        servicesField.SetValue(null, new Services(previous, overlays, accessibility));
        try
        {
            var document = Prefs(("resolution_hdr_audio", OverlayPosition.TopLeft));
            document.Items["resolution_hdr_audio"] = document.Items["resolution_hdr_audio"] with { ValueImages = new Dictionary<string, string> { ["2160p DV HDR10 Atmos"] = wire.Ref } };
            Set(overlays, "_document", document);
            page.Children.Clear();
            var card = Library(Item("long-count", States[2].State), 85);
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(card);
            page.Children.Add(row);
            Panel Top() => Corner(card, "TopLeft")!;
            bool Split() => Top()?.Children.OfType<StackPanel>().Any(column => column.Orientation == Orientation.Vertical && column.Visibility == Visibility.Visible) == true;
            bool Picture() => Top() is { } top && Descendants<Image>(top).Any(image => image.ActualWidth > 0);
            for (var attempt = 0; attempt < 100 && !(Split() && wire.Reads > 0); attempt++) await Task.Delay(50);
            if (!Split() || wire.Reads == 0) failures.Add($"late picture: the badge was not split with the picture pending (split={Split()}, reads={wire.Reads}).");
            wire.Release.TrySetResult();
            for (var attempt = 0; attempt < 100 && !(Picture() && !Split()); attempt++) await Task.Delay(50);
            if (!Picture() || Split()) failures.Add($"late picture: after it arrived, picture={Picture()}, split still shown={Split()}.");
            else Program.Log("INFO: badge fit late picture replaced the two pills.");
        }
        finally
        {
            wire.Release.TrySetResult();
            page.Children.Clear();
            await Task.Delay(100);
            servicesField.SetValue(null, current);
        }
    }

    private sealed class PictureWire : HttpMessageHandler
    {
        private static readonly byte[] Bytes = Convert.FromBase64String("UklGRiIAAABXRUJQVlA4IBYAAAAwAQCdASoBAAEADsD+JaQAA3AAAAAA");
        internal readonly string Ref = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Bytes)).ToLowerInvariant() + ".webp";
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Reads;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.StartsWith("/api/v2/overlay-images/", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref Reads);
                await Release.Task;
                var picture = new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(Bytes) };
                picture.Content.Headers.ContentType = new("image/webp");
                return picture;
            }
            object body = path.EndsWith("/contract/capabilities") ? new { api_version = 1, manifest_revision = 26, supports_overlay_images = true, supports_batched_effective = true }
                : path.EndsWith("/overlay-config") ? new { enabled = true, images = new[] { new { @ref = Ref, name = "Synthetic image", width = 1, height = 1, url = "https://outside.invalid/not-used" } } }
                : path.EndsWith("/values/ui.card_overlays") ? new { key = "ui.card_overlays", value = new { version = 2, preset = "classic", items = new { } }, scope = "profile" }
                : path.EndsWith("/effective") ? new { items = Array.Empty<object>() } : new { };
            return new(System.Net.HttpStatusCode.OK) { Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(body), System.Text.Encoding.UTF8, "application/json") };
        }
    }

    // The badges themselves: a split badge is a column of them, a stacked rating one pill.
    private static IEnumerable<FrameworkElement> Leaves(Panel host)
    {
        foreach (var child in host.Children.OfType<FrameworkElement>().Where(child => child.Visibility == Visibility.Visible))
            if (child is StackPanel column)
                foreach (var part in column.Children.OfType<FrameworkElement>().Where(part => part.Visibility == Visibility.Visible)) yield return part;
            else yield return child;
    }

    private static bool Detach(DependencyObject root, FrameworkElement target)
    {
        if (root is Panel panel)
        {
            if (panel.Children.Contains(target)) { panel.Children.Remove(target); return true; }
            return panel.Children.OfType<DependencyObject>().Any(child => Detach(child, target));
        }
        var content = root switch { Border border => border.Child, ScrollViewer scroll => scroll.Content, ContentControl control => control.Content, _ => null };
        return content is DependencyObject childRoot && Detach(childRoot, target);
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T typed) yield return typed;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    private static void Set(object target, string name, object value) => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);

    private sealed class Services(IServiceProvider fallback, CardOverlayService overlays, AccessibilityService accessibility) : IServiceProvider
    {
        private readonly SiloPlayer.Helpers.NavigationService navigation = new();
        public object? GetService(Type type) => type == typeof(CardOverlayService) ? overlays :
            type == typeof(SiloPlayer.Helpers.NavigationService) ? navigation :
            type == typeof(AccessibilityService) ? accessibility : fallback.GetService(type);
    }
}
