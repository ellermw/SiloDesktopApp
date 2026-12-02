using System.Net;
using System.Net.Http.Headers;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Services;

internal static partial class EpisodeOrderDialogNativeFixture
{
    private static async Task RunPreviewAsync(Grid root, Window window, SettingsService settings, Wire wire,
        Func<bool, Task<ContentDialog>> open)
    {
        wire.PreviewGate = Gate();
        var dialog = await open(false);
        await Until(() => HasText(dialog, "Loading the preview…"), "initial preview loading");
        await CaptureDialogAsync(dialog, "preview-loading");
        wire.PreviewGate.SetResult();
        await Until(() => HasText(dialog, "Season 1 · Arrival") && HasText(dialog, "different episode's title")
            && HasText(dialog, "won't be placed") && HasText(dialog, "Files for 1 of 2 specials"), "provider preview and warnings");
        await Until(() => HasText(dialog, "Pilot") && Desc<Image>(dialog).Any(image => image.Source != null)
            && wire.BrokenArtworkReads > 0, "real preview rows with a loaded poster or still and a broken still response");
        var warning = Desc<TextBlock>(dialog).First(text => text.Text.Contains("different episode's title"));
        var unplaced = Desc<TextBlock>(dialog).First(text => text.Text.Contains("won't be placed") && text.FontSize == 13);
        Check(warning.TransformToVisual(dialog).TransformPoint(default).Y < unplaced.TransformToVisual(dialog).TransformPoint(default).Y,
            "File placement is listed before disagreeing titles.");
        var preview = Find<ItemsRepeater>(dialog, "episode-order-preview-episodes")!;
        await Until(() => Desc<ContentControl>(preview).Count(row => row.Content != null) == 2
            && Desc<Image>(preview).Any(image => image.Source != null), "two realized rows and the loaded episode still");
        var frames = Desc<Image>(preview).ToArray();
        Check(frames.Length == 2 && frames.Count(image => image.Source != null) == 1 &&
            HasText(preview, "Placed automatically") && HasText(preview, "No file"), "Episode metadata, artwork, or blank failure frame is wrong.");
        await CaptureDialogAsync(dialog, "preview-provider-wide");
        var pickers = PickerBounds(dialog, "provider warnings");
        Click(Find<Button>(dialog, "episode-order-preview-files")!);
        await Until(() => HasText(dialog, "Unplaced 01.mkv") && HasText(dialog, "and 4 more"), "expanded unmatched names");
        await CaptureDialogAsync(dialog, "preview-unmatched");
        CheckUnmoved(pickers, PickerBounds(dialog, "file list expanded"), "showing unmatched files");
        var inner = VisiblePart<ScrollViewer>(dialog, "episode-order-preview-files-scroll")!;
        await ScrollToEndAsync(inner, "unmatched files");
        await CaptureDialogAsync(dialog, "preview-unmatched-tail");
        CheckUnmoved(pickers, PickerBounds(dialog, "file list tail"), "scrolling unmatched files");
        Click(Find<Button>(dialog, "episode-order-preview-files")!);
        await Until(() => !HasText(dialog, "Unplaced 01.mkv"), "hidden unmatched names");
        Click(Find<Button>(dialog, "episode-order-preview-read-as-tmdb")!);
        await Until(() => wire.FitQueries.Any(query => query.Contains("file_order=tmdb"))
            && !HasText(dialog, "different episode's title") && HasText(dialog, "Every file placed"), "read file naming as TMDB");

        await SelectPreviewSeasonAsync(2);
        await Until(() => HasText(dialog, "Chasm 1"), "long season first episode");
        var longList = Find<ItemsRepeater>(dialog, "episode-order-preview-episodes")!;
        var episodeScroll = Find<ScrollViewer>(dialog, "episode-order-episode-scroll")!;
        var longSeasonChrome = CheckWideChrome(dialog, "long season head", expectSeasons: true);
        Check(Desc<ContentControl>(longList).Count(row => row.Content != null) < 80, "Long preview pre-built its whole season.");
        episodeScroll.ChangeView(null, episodeScroll.ScrollableHeight, null, true);
        await Until(() =>
        {
            episodeScroll.ChangeView(null, episodeScroll.ScrollableHeight, null, true);
            return HasText(longList, "Chasm 520");
        }, "virtualized long season tail");
        Check(Desc<ContentControl>(longList).Count(row => row.Content != null) < 80, "Long preview retained too many episode rows.");
        CheckUnmoved(longSeasonChrome, CheckWideChrome(dialog, "long season tail", expectSeasons: true), "scrolling episodes");
        Check(Radio(dialog, "episode-order-preview-season-2").IsChecked == true, "Scrolling episodes lost the selected season.");
        await CaptureDialogAsync(dialog, "preview-long-season-tail");
        await SelectPreviewSeasonAsync(0);
        await Until(() => HasText(dialog, "Behind the Gate"), "specials episode rows");
        await CaptureDialogAsync(dialog, "preview-specials");
        await SelectPreviewSeasonAsync(1);
        Select(Radio(dialog, "episode-order-layout-absolute"));
        await Until(() => HasText(dialog, "522 episodes") && HasText(dialog, "from TVDB S02E04"), "absolute numbering");
        Check(!HasText(dialog, "From TVDB season") && HasText(dialog, "S01E03"), "One season retained provider headings or numbers.");
        await CaptureDialogAsync(dialog, "preview-one-season");
        Program.Log("PASS: provider and absolute numbering, metadata, image failure, Specials, file warnings, file selection and virtualized scrolling.");

        wire.PreviewGate = Gate();
        wire.PreviewFails = true;
        var popup = await OpenPickerAsync(dialog, "episode-order-picker", "episode-order-source-library");
        Select(Radio(popup, "episode-order-source-tvdb"));
        await Until(() => HasText(dialog, "Loading the preview…") && HasText(dialog, "522 episodes")
            && Find<RadioButton>(dialog, "episode-order-preview-season-1")?.IsEnabled == false, "retained preview dimmed while switching");
        ((Flyout)Find<Button>(dialog, "episode-order-picker")!.Flyout).Hide();
        await CaptureDialogAsync(dialog, "preview-switching");
        wire.PreviewGate.SetResult();
        await Until(() => HasText(dialog, "Couldn't load the preview."), "preview failure");
        await CaptureDialogAsync(dialog, "preview-failed");
        await CloseAsync();

        wire.PreviewFails = false;
        wire.PreviewMode = "empty";
        dialog = await open(false);
        await Until(() => HasText(dialog, "Neither TVDB nor TMDB returned episodes"), "no provider episodes");
        await CaptureDialogAsync(dialog, "preview-no-provider");
        await CloseAsync();
        wire.PreviewMode = "fallback";
        dialog = await open(false);
        await Until(() => HasText(dialog, "TVDB has no episodes for this series, so it follows TMDB.") &&
            HasText(dialog, "From TMDB season 1"), "fallback provider and origin");
        await CaptureDialogAsync(dialog, "preview-fallback");
        await CloseAsync();
        Program.Log("PASS: initial load, dimmed previous preview, provider error, no provider and fallback.");

        var style = settings.Load();
        window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(460, 740));
        await Until(() => root.XamlRoot.Size.Width < 500, "narrow preview viewport");
        wire.PreviewMode = "clean";
        foreach (var (size, expected, suffix) in new[] { ("default", 14d, "narrow"), ("large", 15.75, "large"), ("x-large", 17.5, "extra-large") })
        {
            style.UiTextScale = size;
            settings.Save(style);
            dialog = await open(false);
            await Until(() => Find<RadioButton>(dialog, "episode-order-preview-season-1") is { ActualWidth: > 0 }, "narrow season navigation");
            var outer = VisiblePart<ScrollViewer>(dialog, "episode-order-body-scroll")!;
            outer.ChangeView(null, Math.Min(outer.ScrollableHeight, 250), null, true);
            await CaptureDialogAsync(dialog, "preview-seasons-" + suffix);
            var firstSeason = Radio(dialog, "episode-order-preview-season-1");
            var seasonLabel = Desc<TextBlock>(firstSeason).First(label => label.Text == "Season 1 · Arrival");
            Check(Math.Abs(seasonLabel.FontSize - expected) < .1, "The preview season label was scaled twice.");
            var row = Find<ItemsRepeater>(dialog, "episode-order-preview-episodes")!;
            outer.ChangeView(null, outer.ScrollableHeight, null, true);
            await Until(() => HasText(row, "Pilot"), "narrow season episodes");
            await CaptureDialogAsync(dialog, "preview-episodes-" + suffix);
            if (size == "x-large")
            {
                CheckTextScale(dialog, 1.25);
                Check(Math.Abs(Desc<TextBlock>(row).First(label => label.Text == "Pilot").FontSize - 17.5) < .1,
                    "A recycled preview row changed text scale.");
            }
            await CloseAsync();
        }
        Program.Log("PASS: narrow, Large, and Extra Large navigation and episode rows fit with pinned commands and a clear scroll gutter.");

        async Task SelectPreviewSeasonAsync(int number)
        {
            var id = "episode-order-preview-season-" + number;
            await Until(() => Find<RadioButton>(dialog, id) is { IsLoaded: true, IsEnabled: true, ActualWidth: > 0 }, "season navigation " + number);
            Select(Radio(dialog, id));
        }

        async Task CloseAsync()
        {
            // The fixture's navigation lifecycle also retires active issuer context.
            if (dialog.PrimaryButtonText != "Discard") dialog.Hide();
            if (PopupDialog(root) != null && dialog.PrimaryButtonText == "Discard") Click(Primary(dialog));
            await Until(() => PopupDialog(root) == null, "preview dialog closed");
        }
    }

    private static async Task CheckShortWidePreviewAsync(Grid root, Window window, SettingsService settings,
        Func<bool, Task<ContentDialog>> open)
    {
        var style = settings.Load();
        var originalScale = style.UiTextScale;
        var originalSize = window.AppWindow.ClientSize;
        style.UiTextScale = "x-large";
        settings.Save(style);
        window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(920, 660));
        await Until(() => root.XamlRoot.Size.Width is >= 680 and < 1000, "short wide Extra Large viewport");
        var dialog = await open(false);
        await Until(() => VisiblePart<Button>(dialog, "episode-order-preview-files") != null
            && VisiblePart<TextBlock>(dialog, "episode-order-seasons-heading") != null, "wide Extra Large file warnings");
        CheckTextScale(dialog, 1.25);
        await CaptureDialogAsync(dialog, "preview-warnings-wide-extra-large");
        var pickers = PickerBounds(dialog, "short wide warnings");
        var details = VisiblePart<ScrollViewer>(dialog, "episode-order-preview-details-scroll")!;
        var originalExtent = details.ExtentHeight;
        Click(VisiblePart<Button>(dialog, "episode-order-preview-files")!);
        await Until(() => VisiblePart<Button>(dialog, "episode-order-preview-files") is { } toggle
            && ReferenceEquals(Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(dialog.XamlRoot), toggle)
            && VisiblePart<ScrollViewer>(dialog, "episode-order-preview-files-scroll") != null
            && details.ExtentHeight > originalExtent + 80 && details.ScrollableHeight > 0,
            "rebuilt Hide files button is focused and the expanded notices have a scroll range",
            () => $"extent={details.ExtentHeight}, collapsed extent={originalExtent}, range={details.ScrollableHeight}");
        await ScrollToEndAsync(details, "preview notices");
        await CaptureDialogAsync(dialog, "preview-unmatched-wide-extra-large");
        CheckUnmoved(pickers, PickerBounds(dialog, "short wide expanded notices"), "scrolling notices at Extra Large");
        dialog.Hide();
        await Until(() => PopupDialog(root) == null, "short wide preview closed");
        style.UiTextScale = originalScale;
        settings.Save(style);
        window.AppWindow.ResizeClient(originalSize);
        await Until(() => root.XamlRoot.Size.Width >= 1100, "restored wide arranger viewport");
        Program.Log("PASS: Extra Large wide preview pickers stay fixed while the expanded notices scroll.");
    }

    private static Dictionary<string, Windows.Foundation.Rect> PickerBounds(ContentDialog dialog, string phase) =>
        CheckWideChrome(dialog, phase, expectSeasons: true)
            .Where(part => part.Key != "Seasons heading").ToDictionary();

    private static Task ScrollToEndAsync(ScrollViewer scroll, string subject) => Until(() =>
    {
        if (scroll.ScrollableHeight <= 0) return false;
        if (Math.Abs(scroll.VerticalOffset - scroll.ScrollableHeight) <= 1) return true;
        scroll.ChangeView(null, scroll.ScrollableHeight, null, true);
        return false;
    }, subject + " reaches its end", () => $"offset={scroll.VerticalOffset}, range={scroll.ScrollableHeight}");

    private sealed partial class Wire
    {
        internal bool PreviewFixture;
        internal string PreviewMode = "";
        internal int BrokenArtworkReads;
        internal static readonly byte[] ArtworkBytes = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jR1sAAAAASUVORK5CYII=");

        internal AdminCustomSeasons PreviewResponse(string query)
        {
            var clean = query.Contains("file_order=tmdb") || PreviewMode is "clean" or "fallback";
            var provider = PreviewMode == "fallback" ? "tmdb" : "tvdb";
            if (PreviewMode == "empty") return new(false, new(), "", [], 0, 0, [], []);
            CustomSeasonEpisode[] first =
            [
                new("pilot", "Pilot", 1, 1, new DateOnly(2025, 3, 1), "The Gate - Pilot.mkv", true, "/preview-art/still"),
                new("second", "The Wanderer", 1, 4, null, null, false, "/preview-art/broken"),
            ];
            var chasm = Enumerable.Range(1, 520).Select(n => new CustomSeasonEpisode("chasm" + n, "Chasm " + n, 2,
                n + 3, null, clean && n <= 54 ? $"The Gate S02E{n + 3:00}.mkv" : null, false, null)).ToArray();
            CustomSeasonEpisode[] specials =
            [
                new("behind", "Behind the Gate", 0, 1, null, "The Gate - Behind.mkv", false, null),
                new("cast", "Cast interview", 0, 3, null, null, false, null),
            ];
            return new(false, new(), provider,
                [new(1, "", "", "Arrival", "A team discovers a dormant gate and sets out to learn where it leads.",
                    null, null, "/preview-art/poster", first),
                 new(2, "", "", "The Chasm", "The team follows a trail into a remote valley.", null, null, null, chasm),
                 new(0, "", "", "", "", null, null, null, specials)],
                56, clean ? 56 : 2, clean ? [] : Enumerable.Range(1, 50).Select(n => $"Unplaced {n:00}.mkv").ToArray(),
                [new("", clean ? 56 : 2, 2, clean ? 2 : 1), new("tmdb", 56, 2, 2)]);
        }

        private HttpResponseMessage PreviewArtwork(string path)
        {
            if (path.EndsWith("/broken"))
            {
                Interlocked.Increment(ref BrokenArtworkReads);
                return Problem(404);
            }
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(ArtworkBytes) };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            return response;
        }
    }
}
