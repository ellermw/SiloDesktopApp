using System.Reflection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using SiloPlayer.Controls;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Services;
using Windows.System;

internal static partial class EpisodeOrderDialogNativeFixture
{
    private const string MultilineProviderOverview = "Provider season overview.\nMore details.";

    private static async Task RunSeasonDetailsAsync(Grid root, Window window, SettingsService settings, Wire wire,
        ToastContainer toasts, Func<bool, Task<ContentDialog>> open)
    {
        static string A(string key) => AppStrings.Get("web.item.arrangeSeasons." + key);
        const string uploadId = "arranger-details-poster-upload";
        const string posterResetId = "arranger-details-poster-reset";
        const string overviewResetId = "arranger-details-overview-reset";
        const string titleId = "arranger-details-title";
        const string overviewId = "arranger-details-overview";
        const string inherited = "From TVDB season 1";
        const string providerOverview = "Provider season overview.";
        const string customOverview = "The first custom description.";
        const string customTitle = "A new season title";
        const string useProvider = "Use TVDB's";
        var failure = A("posterFailed");
        var style = settings.Load();
        wire.SeedSeasonDetails();
        style.UiTextScale = "default";
        settings.Save(style);
        window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(1240, 830));
        await Until(() => root.XamlRoot.Size.Width >= 1100, "wide season details viewport");
        var dialog = await open(false);
        ArtworkUploadFile? selected = null;
        var picks = 0;
        var fileReads = 0;
        dialog.GetType().GetProperty("SeasonPosterPicker", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(dialog, (Func<Task<ArtworkUploadFile?>>)(() =>
            {
                picks++;
                return Task.FromResult(selected);
            }));

        await Wait(() => Field(titleId) is { Text: "", PlaceholderText: "Arrival" } && Field(overviewId)?.Text == providerOverview
            && VisiblePart<Image>(dialog, "arranger-details-poster-image")?.Source != null
            && Caption("poster") == inherited, "inherited poster, blank title and inherited description");
        var fixedRows = CheckWideChrome(dialog, "inherited season details", expectArrangement: true);
        Check(Caption("title") == inherited && Caption("overview") == inherited && !Primary(dialog).IsEnabled
            && Note()?.Contains("details come from TVDB by season number") == true,
            "Opening the inherited fields changed the arrangement or showed the wrong origin.");
        await CaptureDialogAsync(dialog, "arranger-details-inherited");

        var overview = Field(overviewId)!;
        await ArrangerTextAsync(overview, customOverview);
        await Wait(() => Caption("overview") == A("custom") && Primary(dialog).IsEnabled
            && ReferenceEquals(FocusManager.GetFocusedElement(dialog.XamlRoot), overview), "description enables Save without moving focus");
        await ArrangerKeyAsync(overview, VirtualKey.Escape, handled: () => dialog.PrimaryButtonText == A("discard"));
        await Wait(() => dialog.PrimaryButtonText == A("discard") && VisibleText(dialog, A("discardBody")),
            "Escape from the edited description asks before discarding");
        await ArrangerKeyAsync(Command(dialog, "CloseButton"), VirtualKey.Space);
        await Wait(() => Field(overviewId)?.Text == customOverview && Primary(dialog).IsEnabled,
            "Keep editing preserves the draft description");
        overview = Field(overviewId)!;
        await ArrangerKeyAsync(overview, VirtualKey.Tab, handled: () => !ReferenceEquals(FocusManager.GetFocusedElement(dialog.XamlRoot), overview));
        await Wait(() => Primary(dialog).IsEnabled && Caption("overview") == A("custom"), "description stays committed after keyboard blur");
        await CaptureDialogAsync(dialog, "arranger-details-description-custom");
        Check(Name(overviewResetId) == useProvider, "An inherited description is missing its Use provider action.");
        await Press(overviewResetId);
        await Wait(() => Field(overviewId)?.Text == providerOverview && Caption("overview") == inherited && Name(overviewResetId) == null,
            "description returns to provider text");
        await CaptureDialogAsync(dialog, "arranger-details-description-inherited");

        var title = Field(titleId)!;
        await ArrangerTextAsync(title, customTitle);
        await ArrangerKeyAsync(title, VirtualKey.Enter, handled: () => !ReferenceEquals(FocusManager.GetFocusedElement(dialog.XamlRoot), title));
        await Wait(() => Caption("title") == A("custom") && VisibleText(dialog, "Season 1 · " + customTitle),
            "Enter advances focus after the title updates the mounted navigation and heading");
        await CaptureDialogAsync(dialog, "arranger-details-title-custom");
        await ArrangerTextAsync(Field(overviewId)!, customOverview);
        await ArrangerFocusAsync(Find<Button>(dialog, uploadId)!);

        var writes = wire.CustomWrites;
        await Press(uploadId);
        await Wait(() => picks == 1 && Name(uploadId) == A("posterUpload") && VisiblePart<Button>(dialog, uploadId)?.IsEnabled == true
            && Primary(dialog).IsEnabled, "canceling the poster file picker restores Upload and Save");
        Check(wire.PosterRequests == 0 && wire.CustomWrites == writes, "Canceling the picker submitted a poster or arrangement.");
        await RefusedAsync(File("wrong.gif", "image/gif", 100), "type", 0, 0);
        await RefusedAsync(File("too-large.png", "image/png", ItemArtworkUpload.MaxBytes + 1), "size", 0, 0);
        wire.PosterRefuses = true;
        await RefusedAsync(File("refused.png", "image/png", Wire.ArtworkBytes.Length), "server", 1, 1);
        wire.PosterRefuses = false;

        selected = File("chosen.png", "image/png", Wire.ArtworkBytes.Length);
        wire.PosterGate = Gate();
        await Press(uploadId);
        await Wait(() => wire.PosterRequests == 2 && VisiblePart<ProgressRing>(dialog, "arranger-details-poster-progress") is { IsActive: true }
            && VisiblePart<Button>(dialog, uploadId)?.IsEnabled == false && !Primary(dialog).IsEnabled,
            "poster upload waits with spinner and disabled Upload and Save");
        Check(wire.CustomWrites == writes && Field(titleId)?.Text == customTitle && Field(overviewId)?.Text == customOverview,
            "Starting a poster upload changed the fields or published the arrangement.");
        await CaptureDialogAsync(dialog, "arranger-details-poster-uploading");
        wire.PosterGate.SetResult();
        await Wait(() => Caption("poster") == A("custom") && Name(uploadId) == A("posterReplace")
            && Name(posterResetId) == useProvider && PosterReady() && Primary(dialog).IsEnabled,
            "stored upload appears in the draft with Replace and Use provider and re-enables Save");
        await CaptureDialogAsync(dialog, "arranger-details-poster-custom");
        await Press(posterResetId);
        await Wait(() => Caption("poster") == inherited && Name(uploadId) == A("posterUpload") && Name(posterResetId) == null,
            "Use provider restores the inherited poster");
        await CaptureDialogAsync(dialog, "arranger-details-poster-inherited");

        await SelectSeasonAsync("Season 3");
        await Wait(() => Caption("poster") == A("posterNone") && Caption("title") == A("titleDefault") &&
            Caption("overview") == A("none") && Note()?.Contains("TVDB has no details for season 3") == true,
            "season without provider details shows the second note and empty captions");
        await CaptureDialogAsync(dialog, "arranger-details-no-provider");
        await ArrangerTextAsync(Field(overviewId)!, "A note for this season.");
        await Wait(() => Name(overviewResetId) == A("clear"), "authored description without a provider offers Clear");
        await CaptureDialogAsync(dialog, "arranger-details-clear-description");
        await Press(overviewResetId);
        await Wait(() => Field(overviewId)?.Text == "" && Caption("overview") == A("none"), "Clear returns to an empty description");
        await Press(uploadId);
        await Wait(() => wire.PosterRequests == 3 && Name(posterResetId) == A("posterRemove") && PosterReady(),
            "custom poster without provider offers Remove");
        Check(Field(titleId)?.Text == "" && Field(overviewId)?.Text == "",
            "Activating Upload inserted text into an empty title or description.");
        await CaptureDialogAsync(dialog, "arranger-details-poster-remove");
        await Press(posterResetId);
        await Wait(() => Caption("poster") == A("posterNone") && Name(posterResetId) == null, "Remove returns to the blank poster");
        await SelectSeasonAsync("Specials");
        await Wait(() => VisiblePart<Border>(dialog, "arranger-details") == null && VisibleText(dialog, "Behind the Gate"),
            "Specials has episodes and no details panel");
        await CaptureDialogAsync(dialog, "arranger-details-specials");

        await SelectSeasonAsync("Season 2");
        await Wait(() => Caption("overview") == A("custom") && Name(overviewResetId) == useProvider,
            "stored description offers Use provider for the multiline provider overview");
        await Press(overviewResetId);
        await Wait(() => Field(overviewId)?.Text.ReplaceLineEndings("\n") == MultilineProviderOverview
            && Caption("overview") == "From TVDB season 2" && Name(overviewResetId) == null,
            "Use provider restores the multiline description as inherited");

        await SelectSeasonAsync("Season 1 · " + customTitle);
        await Wait(() => Field(titleId)?.Text == customTitle && Field(overviewId)?.Text == customOverview,
            "custom title and description survive switching seasons");
        await Press(uploadId);
        await Wait(() => wire.PosterRequests == 4 && Name(uploadId) == A("posterReplace"), "custom poster is available for replacement");
        selected = File("replacement.webp", "image/webp", Wire.ArtworkBytes.Length);
        await Press(uploadId);
        await Wait(() => wire.PosterRequests == 5 && VisiblePart<Button>(dialog, uploadId)?.IsEnabled == true
            && Caption("poster") == A("custom") && PosterReady(), "Replace stores a new poster for the same season");
        Check(wire.CustomWrites == writes && wire.LastPosterType == "image/webp" && wire.LastPosterName == "replacement.webp",
            "Replacement did not preserve the multipart file type/name or published the draft early.");
        await CaptureDialogAsync(dialog, "arranger-details-poster-replaced");
        CheckUnmoved(fixedRows, CheckWideChrome(dialog, "edited season details", expectArrangement: true), "editing season details");
        await ArrangerKeyAsync(Primary(dialog), VirtualKey.Space);
        await Wait(() => wire.CustomWrites == writes + 1 && PopupDialog(root) == null && Toast(toasts, "Renumbered The Gate") != null,
            "Save seasons publishes the authored details and renumbers");
        Check(wire.LastArrangement?.Seasons[0] is { Title: customTitle, Overview: customOverview, Poster.Source: "poster-5" }
            && wire.LastArrangement.Seasons[2] is { Title: "", Overview: "", Poster: null },
            "Save did not send the replacement reference and authored fields without inherited or removed details.");
        Check(wire.LastArrangement?.Seasons[1].Overview == "", "Use provider saved a custom copy of the multiline description.");
        Program.Log("PASS: live details, Escape discard, inherited values, poster limits and failure, upload Save guard, replace, reset, Remove and Save payload.");

        foreach (var (width, height, size, suffix) in new[]
        {
            (1240, 830, "x-large", "wide-extra-large"),
            (460, 740, "default", "narrow"),
            (460, 740, "x-large", "narrow-extra-large"),
        })
        {
            style.UiTextScale = size;
            settings.Save(style);
            window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(width, height));
            await Until(() => Math.Abs(root.XamlRoot.Size.Width - width) < 2, "season details width " + width);
            dialog = await open(false);
            await Wait(() => Field(titleId)?.Text == customTitle && Caption("poster") == A("custom"), "saved details loaded at " + suffix);
            if (width < 680)
            {
                await RevealAsync(VisiblePart<Border>(dialog, "arranger-details")!, VisiblePart<TextBlock>(dialog, "arranger-details-poster-caption")!);
                await CaptureDialogAsync(dialog, "arranger-details-poster-" + suffix);
                await RevealAsync(VisiblePart<Border>(dialog, "arranger-details")!, Field(overviewId)!);
            }
            Check(Math.Abs(Field(overviewId)!.FontSize - (size == "x-large" ? 17.5 : 14)) < .1
                && Math.Abs(Primary(dialog).FontSize - 14) < .1, "Details or template commands scaled more than once.");
            await CaptureDialogAsync(dialog, "arranger-details-fields-" + suffix);
            await ArrangerKeyAsync(Command(dialog, "CloseButton"), VirtualKey.Space);
            await Wait(() => PopupDialog(root) == null, "closed clean details at " + suffix);
        }
        Program.Log("PASS: details fit wide and narrow at default and Extra Large text with pinned commands.");

        window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(1240, 830));
        await Until(() => root.XamlRoot.Size.Width >= 1100, "wide title-only save viewport");
        dialog = await open(false);
        await Wait(() => Field(titleId)?.Text == customTitle && !Primary(dialog).IsEnabled, "stored title starts with Save disabled");
        const string revisedTitle = "A revised season title";
        title = Field(titleId)!;
        await ArrangerTextAsync(title, revisedTitle);
        await Wait(() => Primary(dialog).IsEnabled && ReferenceEquals(FocusManager.GetFocusedElement(dialog.XamlRoot), title),
            "title-only edit enables Save while title still has focus");
        Click(Primary(dialog));
        await Wait(() => wire.CustomWrites == writes + 2 && PopupDialog(root) == null, "first Save click publishes the title-only edit");
        Check(wire.LastArrangement?.Seasons[0] is { Title: revisedTitle, Overview: customOverview, Poster.Source: "poster-5" },
            "The title-only save omitted the new title or changed the description or poster.");

        TextBox? Field(string id) => VisiblePart<TextBox>(dialog, id);
        bool PosterReady() => VisiblePart<Image>(dialog, "arranger-details-poster-image")?.Source != null;
        string? Caption(string part) => VisiblePart<TextBlock>(dialog, "arranger-details-" + part + "-caption")?.Text;
        string? Note() => VisiblePart<TextBlock>(dialog, "arranger-details-note")?.Text;
        string? Name(string id) => VisiblePart<Button>(dialog, id) is { } button ? AutomationProperties.GetName(button) : null;
        ArtworkUploadFile File(string name, string type, long length) => new(name, type, length, _ =>
        {
            fileReads++;
            return Task.FromResult<Stream>(new MemoryStream(Wire.ArtworkBytes, writable: false));
        });

        Task Wait(Func<bool> ready, string subject) => Until(ready, subject, () =>
            $"title={Field(titleId)?.Text}, overview={Field(overviewId)?.Text}, captions={Caption("title")}/{Caption("overview")}/{Caption("poster")}, " +
            $"poster action={Name(uploadId)}, reset={Name(posterResetId)}, requests={wire.PosterRequests}, writes={wire.CustomWrites}, picks={picks}");

        async Task Press(string id)
        {
            await Wait(() => VisiblePart<Button>(dialog, id) is { IsEnabled: true }, "enabled details command " + id);
            await ArrangerKeyAsync(VisiblePart<Button>(dialog, id)!, VirtualKey.Space);
        }

        async Task RefusedAsync(ArtworkUploadFile file, string suffix, int requests, int reads)
        {
            selected = file;
            var previous = Toast(toasts, failure);
            await Press(uploadId);
            await Wait(() => Toast(toasts, failure) is { IsLoaded: true, ActualHeight: > 0 } fresh && !ReferenceEquals(fresh, previous)
                && Caption("poster") == inherited && Primary(dialog).IsEnabled, "poster " + suffix + " refusal restores Save");
            await MediaParityNativeFixture.CaptureAsync(Toast(toasts, failure)!, "arranger-details-poster-refused-" + suffix + ".png");
            Check(wire.PosterRequests == requests && fileReads == reads && wire.CustomWrites == writes,
                "A refused upload read or sent unexpected data.");
        }

        async Task SelectSeasonAsync(string label)
        {
            var choice = Desc<RadioButton>(dialog).First(button => button.IsLoaded
                && AutomationProperties.GetAutomationId(button).StartsWith("arranger-season-", StringComparison.Ordinal)
                && AutomationProperties.GetName(button).StartsWith(label + " · ", StringComparison.Ordinal));
            await ArrangerKeyAsync(choice, VirtualKey.Space, handled: () => choice.IsChecked == true);
        }

        async Task RevealAsync(Border panel, FrameworkElement target)
        {
            var scroll = VisiblePart<ScrollViewer>(dialog, "episode-order-body-scroll")!;
            await Wait(() =>
            {
                var position = Bounds(target, scroll);
                if (position.Top >= 0 && position.Bottom <= scroll.ActualHeight)
                {
                    Check(Bounds(panel, scroll).Right <= scroll.ActualWidth - scroll.Padding.Right + 1,
                        "The details panel overlaps the body scrollbar gutter.");
                    return true;
                }
                target.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false, VerticalAlignmentRatio = .5 });
                return false;
            }, "details field visible inside the narrow viewport");
        }
    }

    private sealed partial class Wire
    {
        internal int PosterRequests;
        internal bool PosterRefuses;
        internal TaskCompletionSource? PosterGate;
        internal string? LastPosterType, LastPosterName;

        internal void SeedSeasonDetails()
        {
            _choice = new("tvdb", "dvd", "tmdb", "custom");
            _stored = new("tvdb", "dvd", "tmdb",
                [new(1, "", "", ["pilot", "second"]), new(2, "", "Stored description.", []),
                 new(3, "", "", ["other"]), new(0, "", "", ["behind"])]);
        }

        private async Task<HttpResponseMessage> SeasonPosterRouteAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Check(request.Method == HttpMethod.Post && request.Content is MultipartFormDataContent, "Poster upload changed its wire method or body.");
            var image = ((MultipartFormDataContent)request.Content!).Single();
            Check(image.Headers.ContentDisposition?.Name?.Trim('"') == "image"
                && (await image.ReadAsByteArrayAsync(ct)).SequenceEqual(ArtworkBytes), "Poster upload changed the form name or image bytes.");
            LastPosterType = image.Headers.ContentType?.MediaType;
            LastPosterName = image.Headers.ContentDisposition?.FileName?.Trim('"');
            var number = ++PosterRequests;
            if (PosterGate != null) await PosterGate.Task.WaitAsync(ct);
            return PosterRefuses ? Problem(422)
                : Json(new CustomSeasonPosterUploaded(new("poster-" + number), "/preview-art/upload-" + number));
        }
    }
}
