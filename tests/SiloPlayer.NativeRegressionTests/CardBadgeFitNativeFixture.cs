using System.Reflection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Services;
using SiloPlayer.Services;

/// <summary>
/// Official #6456: top-left badges share their edge with the watch-status mark and give way to its real width; a
/// watched still carries the check; bottom badges clear a progress bar. Every combination on poster, square and
/// wide cards at the smallest, default and largest size, at default and Extra Large text.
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
                    }
                    await Task.Delay(200); page.UpdateLayout();
                    accessibility.ApplySaved(page);
                    await Task.Delay(250); page.UpdateLayout();
                    foreach (var (label, card, width) in cards) Check(card, $"{text} {scene} {label}", width, failures);
                    await MediaParityNativeFixture.CaptureAsync(page, $"card-badges-{scene}-{text}.png");
                    Program.Log($"INFO: badge fit {text} {scene}: {cards.Count} cards checked.");
                }
            }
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

    private static void Check(FrameworkElement card, string label, double width, List<string> failures)
    {
        var wide = card is LandscapeCard;
        var status = card.FindName("WatchStatus") as CardWatchStatusIndicator;
        var shown = status is { Visibility: Visibility.Visible, ActualWidth: > 0 };
        var item = card is PosterCard poster ? poster.MediaItem! : ((LandscapeCard)card).MediaItem!;
        var expected = item.UserState?.Played == true || !wide && item.UserState is { UnplayedCount: > 0, WatchedCount: > 0 };
        if (shown != expected) failures.Add($"{label}: watch mark shown={shown}, expected {expected}.");
        var top = card.FindName("OverlayTopLeft") as Panel;
        if (top is null || top.Children.Count == 0) { failures.Add($"{label}: no top-left badges."); return; }
        Windows.Foundation.Rect Bounds(FrameworkElement element)
            => element.TransformToVisual(card).TransformBounds(new(0, 0, element.ActualWidth, element.ActualHeight));
        foreach (var badge in Leaves(top))
        {
            var bounds = Bounds(badge);
            if (bounds.Left < -.5 || bounds.Right > width + .5) failures.Add($"{label}: a badge leaves the card ({bounds.Left:0.#}..{bounds.Right:0.#}).");
            if (shown && badge.ActualWidth > 0)
            {
                var mark = Bounds(status!);
                if (bounds.Right > mark.Left - 2.5 && bounds.Top < mark.Bottom && bounds.Bottom > mark.Top)
                    failures.Add($"{label}: a badge reaches {bounds.Right:0.#} beside a mark starting at {mark.Left:0.#}.");
            }
            // Every value here has a form that fits whole at these sizes, down to the four-digit count at Extra Large text.
            foreach (var line in Descendants<TextBlock>(badge).Where(line => line.IsTextTrimmed))
            {
                var condensed = (line.RenderTransform as ScaleTransform)?.ScaleX ?? 1;
                var drawn = line.ActualWidth; var asked = line.Width; var cap = line.MaxWidth; var trailing = line.Margin.Right;
                var probe = new TextBlock { Text = line.Text, FontFamily = line.FontFamily, FontSize = line.FontSize, FontWeight = line.FontWeight, CharacterSpacing = line.CharacterSpacing };
                probe.Measure(new(double.PositiveInfinity, double.PositiveInfinity));
                failures.Add($"{label}: badge text \"{line.Text}\" is cut (drawn {drawn:0.##}, asked {asked:0.##}, cap {cap:0.##}, words {probe.DesiredSize.Width:0.##}, " +
                    $"condensed {condensed:0.###}, margin {trailing:0.##}, font {line.FontSize:0.##}, badge {badge.ActualWidth:0.##}, room {((Panel)card.FindName("OverlayTopLeft")).MaxWidth:0.##}, " +
                    $"mark reserved {status?.ReservedWidth:0.##} drawn {status?.ActualWidth:0.##}).");
            }
        }
        if (wide && item.PositionSeconds > 0 && card.FindName("ProgressContainer") is FrameworkElement { Visibility: Visibility.Visible } bar)
        {
            var bottom = (Panel)card.FindName("OverlayBottomLeft");
            var rows = ((Panel)bottom.Parent).Children.OfType<Panel>().SelectMany(panel => panel.Children.OfType<Border>())
                .Where(badge => badge.ActualHeight > 0 && badge.Tag is "year" or "content_rating").ToArray();
            if (rows.Length == 0) failures.Add($"{label}: no bottom badges to clear the progress bar.");
            foreach (var badge in rows)
                if (Bounds(badge).Bottom > Bounds(bar).Top + .5) failures.Add($"{label}: a bottom badge covers the progress bar.");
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
        public object? GetService(Type type) => type == typeof(CardOverlayService) ? overlays :
            type == typeof(AccessibilityService) ? accessibility : fallback.GetService(type);
    }
}
