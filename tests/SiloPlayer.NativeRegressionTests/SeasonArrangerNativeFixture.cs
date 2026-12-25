using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Services;
using SiloPlayer.Views;
using Windows.System;

internal static partial class EpisodeOrderDialogNativeFixture
{
    private static async Task RunArrangerAsync(Grid root, Window window, SettingsService settings, Wire wire,
        ItemDetailPage page, ToastContainer toasts, Func<bool, Task<ContentDialog>> open)
    {
        static string A(string key) => AppStrings.Get("web.item.arrangeSeasons." + key);
        var conflict = A("conflictInline");
        var startOverBody = A("startOverBody");
        var discardBody = A("discardBody");
        var saveLabel = A("save");
        var applyLabel = AppStrings.Get("web.item.episodeOrder.apply");
        var discardLabel = A("discard");
        var keepEditingLabel = A("keepEditing");
        var readFailure = A("failed");
        const string revisedLabel = "Season 1 · Revised prologue";
        const string freshLabel = "Season 1 · Arrival";
        const string progressTitle = "Renumbering The Gate…";
        const string completionTitle = "Renumbered The Gate";
        const string prologueLabel = "Season 1 · Prologue";
        var capturedMovePicker = false;
        wire.StoredGate = Gate();
        var dialog = await open(true);
        await Until(() => HasText(dialog, "Pilot"), "initial provider layout before showing stored arrangement");
        await ChooseLayoutAsync("episode-order-layout-custom");
        await Until(() => wire.StoredReads > 0 && !Primary(dialog).IsEnabled
            && Find<RadioButton>(dialog, "episode-order-preview-season-1")?.IsEnabled == false, "stored arrangement loading with inactive preview");
        await CaptureDialogAsync(dialog, "arranger-loading");
        wire.StoredGate.SetResult();
        await Until(() => HasText(dialog, "Episodes from TVDB “DVD Order”") && HasText(dialog, "Save seasons")
            && HasText(dialog, "Stored Arrival") && Primary(dialog).IsEnabled, "stored arrangement on its own DVD order");
        await CaptureDialogAsync(dialog, "arranger-stored-wide");
        var storedChrome = CheckWideChrome(dialog, "stored wide", expectArrangement: true);

        var first = ArrangeSeason("Stored Arrival");
        var firstId = SeasonKey(first);
        var next = ArrangeSeason("The Chasm");
        CheckPlainChoice(first);
        CheckPlainChoice(next);
        CheckPlainChoice(Radio(dialog, "arranger-season-" + ArrangeSeasons.Specials));
        var activeCard = Find<Grid>(dialog, "arranger-season-row-" + firstId)!;
        Check(activeCard.Background is SolidColorBrush fill && Math.Abs(fill.Opacity - .10) < .005
            && activeCard.BorderBrush is SolidColorBrush border && Math.Abs(border.Opacity - .30) < .005,
            "The active season is not identified by its card treatment.");
        await ArrangerKeyAsync(first, VirtualKey.Down);
        await Until(() => next.IsChecked == true && ReferenceEquals(FocusManager.GetFocusedElement(dialog.XamlRoot), next),
            "arrow selection keeps the same mounted season radio focused");
        await ArrangerKeyAsync(next, VirtualKey.Up);
        await Until(() => first.IsChecked == true && ReferenceEquals(FocusManager.GetFocusedElement(dialog.XamlRoot), first),
            "reverse arrow navigation keeps the original season radio focused");
        await CheckArrangerTabCycleAsync(dialog, first, "episode-order-picker", "episode-order-files", "arranger-start-over",
            "arranger-rename-" + firstId, "arranger-delete-" + firstId, "arranger-add", "arranger-select-pilot",
            "arranger-select-second", "arranger-split-second", "PrimaryButton", "CloseButton");
        await CaptureDialogAsync(dialog, "arranger-keyboard-focus");
        await ClickReadyAsync("arranger-rename-" + firstId);
        await RenameAsync("Should not persist", VirtualKey.Escape, "Stored Arrival");
        Check(PopupDialog(root) == dialog && dialog.PrimaryButtonText == "Save seasons", "Rename Escape closed the dialog.");
        await ClickReadyAsync("arranger-rename-" + firstId);
        await Until(() => Find<TextBox>(dialog, "arranger-rename-field") is { ActualWidth: > 0 }, "inline rename field");
        await CaptureDialogAsync(dialog, "arranger-rename");
        CheckUnmoved(storedChrome, CheckWideChrome(dialog, "inline rename", expectArrangement: true), "inline rename");
        await RenameAsync("  Prologue  ", VirtualKey.Enter, "Prologue");
        Check(!HasText(dialog, "Should not persist"), "Canceled rename was committed.");

        await ClickReadyAsync("arranger-add");
        await Until(() => HasText(dialog, "Season 3 is empty") && HasText(dialog, "or drag them onto this season."),
            "new empty season and catalog help");
        await CaptureDialogAsync(dialog, "arranger-empty");
        CheckUnmoved(storedChrome, CheckWideChrome(dialog, "empty-season warning", expectArrangement: true), "empty-season warning");
        await RenameAsync("Orbit", VirtualKey.Enter, "Orbit");
        await ClickReadyAsync("arranger-delete-" + SeasonKey(ArrangeSeason("Orbit")));
        await Until(() => !HasText(dialog, "Season 3 is empty") && dialog.PrimaryButtonText == "Save seasons", "empty season removed directly");

        await ActivateAsync(firstId);
        await Until(() => Find<Button>(dialog, "arranger-split-second") is { ActualWidth: > 0 }, "second episode's split action");
        Check(Find<Button>(dialog, "arranger-split-pilot") == null, "Arranger can split before the first episode.");
        await CheckEpisodeActionAsync("wide");
        await ClickReadyAsync("arranger-split-second");
        await RenameAsync("Bridge", VirtualKey.Enter, "Bridge");
        var bridge = ArrangeSeason("Bridge");
        var bridgeId = SeasonKey(bridge);
        await Until(() => HasText(bridge, "1 episode") && HasText(dialog, "The Wanderer"), "split moved the suffix to the new season");
        await CaptureDialogAsync(dialog, "arranger-split");

        await ToggleAsync("second");
        await Until(() => HasText(dialog, "1 selected") && Find<ComboBox>(dialog, "arranger-move-to") is { ActualWidth: > 0 }, "selection toolbar");
        await CheckArrangerTabCycleAsync(dialog, Find<CheckBox>(dialog, "arranger-select-second")!, "arranger-move-to", "arranger-clear");
        Check(AutomationProperties.GetName(Find<CheckBox>(dialog, "arranger-select-second")!) == "Select The Wanderer",
            "Episode checkbox lacks its accessible name.");
        await CaptureDialogAsync(dialog, "arranger-selection");
        CheckUnmoved(storedChrome, CheckWideChrome(dialog, "selection toolbar", expectArrangement: true), "selection toolbar");
        await ClickReadyAsync("arranger-clear");
        await Until(() => Find<CheckBox>(dialog, "arranger-select-second")?.IsChecked == false, "selection cleared");
        await ToggleAsync("second");
        await MoveAsync(firstId);
        await Until(() => HasText(dialog, "Moved 1 episode to Season 1 · Prologue"), "moved to an existing regular season");
        await ActivateAsync(firstId);
        await Until(() => Find<CheckBox>(dialog, "arranger-select-second") is { ActualWidth: > 0 }, "moved episode is selectable in its destination");
        await ToggleAsync("second");
        await MoveAsync(bridgeId);
        await ActivateAsync(bridgeId);
        await Until(() => Find<CheckBox>(dialog, "arranger-select-second") is { ActualWidth: > 0 }, "moved back to the split season");
        await ToggleAsync("second");
        await MoveAsync(ArrangeSeasons.Specials);
        await Until(() => HasText(dialog, "Moved 1 episode to Specials") && HasText(dialog, "Season 2 is empty"), "moved to specials with live announcement");
        Check(AutomationProperties.GetLiveSetting(Find<TextBlock>(dialog, "arranger-announcement")!) == AutomationLiveSetting.Polite,
            "Move status is not a polite live region.");
        await ActivateAsync(ArrangeSeasons.Specials);
        await Until(() => HasText(dialog, "The Wanderer") && HasText(dialog, "2 episodes · season 0"), "specials contain moved episode");
        Check(Find<Button>(dialog, "arranger-split-second") == null, "Specials can be split.");
        await CaptureDialogAsync(dialog, "arranger-specials");
        await ToggleAsync("second");
        await MoveAsync(SeasonArrangementEditor.NewSeason);
        await RenameAsync("Offshoot", VirtualKey.Enter, "Offshoot");
        await ClickReadyAsync("arranger-delete-" + SeasonKey(ArrangeSeason("Offshoot")));
        await Until(() => dialog.PrimaryButtonText == "Delete season" &&
            HasText(dialog, "Its episode moves to") && HasText(dialog, "Nothing is deleted from disk."), "delete heir confirmation");
        await CaptureDialogAsync(dialog, "arranger-delete");
        await ArrangerKeyAsync(Command(dialog, "CloseButton"), VirtualKey.Space);
        await Until(() => HasText(dialog, "Offshoot") && dialog.PrimaryButtonText == "Save seasons", "delete canceled");
        await ClickReadyAsync("arranger-delete-" + SeasonKey(ArrangeSeason("Offshoot")));
        await Until(() => dialog.PrimaryButtonText == "Delete season", "reopened delete");
        await ArrangerKeyAsync(Primary(dialog), VirtualKey.Space);
        await Until(() => !HasText(dialog, "Offshoot") && dialog.PrimaryButtonText == "Save seasons", "deleted nonempty season");
        await ActivateAsync(bridgeId);
        await Until(() => Find<RadioButton>(dialog, "arranger-season-" + bridgeId) is { IsLoaded: true, IsChecked: true } &&
            HasText(dialog, "No episodes yet."), "empty bridge remains after deleting the offshoot");

        await ChooseLayoutAsync("episode-order-layout-absolute");
        await Until(() => dialog.PrimaryButtonText == "Apply order" && HasText(dialog, "One season"), "temporarily view absolute");
        await ChooseLayoutAsync("episode-order-layout-custom");
        await Until(() => dialog.PrimaryButtonText == "Save seasons" && HasText(dialog, "Prologue") && HasText(dialog, "Bridge"),
            "arranger edits kept across layouts");
        await CaptureDialogAsync(dialog, "arranger-restored-draft");
        await Wait(() => Find<Button>(dialog, "episode-order-picker") is { IsLoaded: true, IsEnabled: true, ActualWidth: > 0 },
            "base-order picker is ready after returning to Arrange myself");
        var sourceButton = Find<Button>(dialog, "episode-order-picker")!;
        var sourceMenu = (ScrollViewer)((Flyout)sourceButton.Flyout).Content;
        await ArrangerKeyAsync(sourceButton, VirtualKey.Space, handled: () => sourceMenu.IsLoaded);
        const string libraryId = "episode-order-source-library";
        await Wait(() => Find<RadioButton>(sourceMenu, libraryId) is { IsLoaded: true, IsChecked: false, IsEnabled: true, ActualWidth: > 0 },
            "keyboard opens the source picker with Library default available and unselected",
            () => DescribeControls(sourceMenu));
        await ArrangerKeyAsync(Radio(sourceMenu, libraryId), VirtualKey.Space, handled: () => DecisionVisible(startOverBody));
        await ExpectDecisionAsync(startOverBody, "base change guard");
        await CaptureDialogAsync(dialog, "arranger-base-change-discard");
        await PressFooterAsync("CloseButton");
        await Wait(() => EditorVisible(saveLabel, "custom", enabled: true) && VisibleText(dialog, prologueLabel),
            "Keep editing restores the Prologue draft after the base-order guard");
        await ChooseLayoutAsync("episode-order-layout-absolute");
        await Wait(() => EditorVisible(applyLabel, "absolute", enabled: true), "One season is selected and Apply order is enabled");
        await PressFooterAsync();
        await ExpectDecisionAsync(startOverBody, "read-only apply guard");
        await CaptureDialogAsync(dialog, "arranger-apply-discard");
        await PressFooterAsync("CloseButton");
        await Wait(() => EditorVisible(applyLabel, "absolute", enabled: true), "Keep editing restores the read-only choice");
        await ChooseLayoutAsync("episode-order-layout-custom");
        await Wait(() => EditorVisible(saveLabel, "custom", enabled: true) && VisibleText(dialog, prologueLabel),
            "Arrange myself retains Prologue after canceling the read-only apply");
        await PressFooterAsync("CloseButton");
        await ExpectDecisionAsync(discardBody, "arranger close guard");
        await CaptureDialogAsync(dialog, "arranger-discard");
        await PressFooterAsync("CloseButton");
        await Wait(() => EditorVisible(saveLabel, "custom", enabled: true) && VisibleText(dialog, prologueLabel),
            "Keep editing returns to the editable arranger after canceling close");
        Check(wire.CustomWrites == 0 && wire.Writes == 0, "Canceling a draft decision submitted an order.");
        Program.Log("PASS: stored base, keyboard rename and escape, add, split, moves, clear, Specials, delete, discard and layout retention.");

        foreach (var refusal in new[] { "refused409", "refused422", "required428", "failed500", "other-arrangement" })
        {
            wire.NextCustomWrite = refusal;
            var before = wire.CustomWrites;
            var previousToast = Toast(toasts, Refused);
            await PressFooterAsync();
            await Wait(() => wire.CustomWrites == before + 1 && EditorVisible(saveLabel, "custom", enabled: true)
                && ToastReady(Refused) is { } latest && !ReferenceEquals(previousToast, latest),
                $"{refusal} displays a new '{Refused}' toast and leaves Save seasons available");
            await MediaParityNativeFixture.CaptureAsync(ToastReady(Refused)!, "arranger-" + refusal + ".png");
        }
        var conflictWrites = wire.CustomWrites;
        wire.NextCustomWrite = "conflict";
        await PressFooterAsync();
        await Wait(() => wire.CustomWrites == conflictWrites + 1 && VisibleText(dialog, conflict)
            && EditorVisible(saveLabel, "custom", enabled: true) && VisibleText(dialog, prologueLabel),
            "a 412 after another editor saved displays the conflict and keeps this draft");
        var validator = wire.CurrentArrangementValidator;
        await CaptureDialogAsync(dialog, "arranger-conflict");
        await CheckWideSelectionAsync("conflict");
        wire.NextCustomWrite = "stored";
        await PressFooterAsync();
        await Wait(() => wire.CustomWrites == conflictWrites + 2 && VisibleText(dialog, Saved)
            && Find<Button>(dialog, "episode-order-refresh") is { IsLoaded: true, IsEnabled: true, ActualWidth: > 0 }
            && EditorVisible(saveLabel, "custom", enabled: true),
            "conflict retry detects the stored arrangement and offers Refresh series");
        Check(wire.LastIfMatch == validator, $"Conflict retry used {wire.LastIfMatch}; expected current validator {validator}.");
        var sent = wire.LastArrangement!;
        Check(sent.Provider == "tvdb" && sent.OrderId == "dvd" && sent.FileOrder == "tmdb" &&
            sent.Seasons.Select(s => s.Number).SequenceEqual([1L, 2L, 3L, 0L]) &&
            sent.Seasons[0] is { Title: "Prologue", Overview: "Stored notes", Poster.Source: "stored.jpg" } &&
            sent.Seasons[0].Episodes.SequenceEqual(["pilot"]) && sent.Seasons[1].Title == "Bridge" &&
            sent.Seasons[2].Episodes.SequenceEqual(["other", "second"]) && sent.Seasons[^1].Episodes.SequenceEqual(["behind"]),
            "Arranger write lost its base, authored media, ordered episode keys or season numbering. Observed: " +
                $"{sent.Provider}/{sent.OrderId}/{sent.FileOrder}, " + string.Join("; ", sent.Seasons
                    .Select(season => $"{season.Number} {season.Title} [{string.Join(", ", season.Episodes)}]")));
        await CaptureDialogAsync(dialog, "arranger-saved-not-applied");
        await CheckWideSelectionAsync("saved-not-applied");
        var refreshes = wire.Refreshes;
        var recoveryDetailReads = wire.DetailReads;
        var refreshed = AppStrings.Get("web.item.toast.refreshed");
        await ClickReadyAsync("episode-order-refresh");
        await Wait(() => wire.Refreshes == refreshes + 1 && PopupDialog(root) == null
            && wire.DetailReads > recoveryDetailReads && ToastReady(refreshed) != null,
            "Refresh series posts one quick refresh, closes the dialog, reloads the detail and confirms completion");
        await MediaParityNativeFixture.CaptureAsync(ToastReady(refreshed)!, "arranger-refresh-completed.png");
        Program.Log("PASS: refusal and wrong readback, conflict retry, exact custom seasons payload, and refresh after a verified stored arrangement.");

        dialog = await open(false);
        await Wait(() => EditorVisible(saveLabel, "custom", enabled: false) && LiveSeason(prologueLabel) != null,
            "the reopened stored Prologue has Save seasons disabled before any edits");
        await ClickReadyAsync("arranger-rename-" + SeasonKey(LiveSeason(prologueLabel)!));
        await RenameAsync("Revised prologue", VirtualKey.Enter, "Revised prologue");
        await ClickReadyAsync("arranger-start-over");
        await ExpectDecisionAsync(startOverBody, "Start over guard");
        await CaptureDialogAsync(dialog, "arranger-start-over-confirm");
        await PressFooterAsync("CloseButton");
        await Wait(() => EditorVisible(saveLabel, "custom", enabled: true) && LiveSeason(revisedLabel) != null,
            "canceling Start over keeps Revised prologue");
        await ClickReadyAsync("arranger-start-over");
        await ExpectDecisionAsync(startOverBody, "reopened Start over guard");
        var freshReads = wire.FreshReads;
        wire.FreshGate = Gate();
        await PressFooterAsync();
        await Wait(() => wire.FreshReads > freshReads && EditorVisible(saveLabel, "custom", enabled: false)
            && LiveSeason(revisedLabel) is { IsEnabled: false } && Find<Button>(dialog, "arranger-start-over")?.IsEnabled == false,
            "previous arrangement remains disabled while the fresh starting point loads");
        await CaptureDialogAsync(dialog, "arranger-start-over-loading");
        wire.FreshGate.SetResult();
        await Wait(() => EditorVisible(saveLabel, "custom", enabled: true) && LiveSeason(freshLabel) is { IsEnabled: true }
            && LiveSeason(revisedLabel) == null,
            "fresh arrangement ready to save without edits");
        await CaptureDialogAsync(dialog, "arranger-fresh");
        var detailReads = wire.DetailReads;
        var saveWrites = wire.CustomWrites;
        wire.JobGate = Gate();
        await PressFooterAsync();
        await Wait(() => wire.CustomWrites == saveWrites + 1 && ToastReady(progressTitle) != null && PopupDialog(root) == null
            && SummaryVisible(page) && HasText(Summary(page), "Renumbering…"),
            "Save seasons posts one write, closes the dialog and shows renumbering in the toast and series summary");
        var progress = ToastReady(progressTitle)!;
        await MediaParityNativeFixture.CaptureAsync(progress, "arranger-renumbering.png");
        wire.JobGate.SetResult();
        await Wait(() => ToastReady(completionTitle) != null && wire.DetailReads > detailReads
            && SummaryVisible(page) && HasText(Summary(page), "arranged by hand") && !HasText(Summary(page), "Renumbering…"),
            "renumbering finishes and the reloaded detail shows its saved arrangement");
        Check(ReferenceEquals(progress, ToastReady(completionTitle)), "Arranger opened a second toast for completion. " + Observe());
        await MediaParityNativeFixture.CaptureAsync(progress, "arranger-renumbered.png");
        await CaptureSummaryAsync(page, "arranger-series-summary");
        Program.Log("PASS: save enablement, start over, renumbering in place and series reload.");

        wire.StoredReadFails = true;
        var readsBeforeFailure = wire.StoredReads;
        dialog = await open(false);
        await Wait(() => wire.StoredReads > readsBeforeFailure && VisibleText(dialog, readFailure)
            && EditorVisible(saveLabel, "custom", enabled: false),
            "the failed stored-arrangement read shows the catalog error and disables Save seasons");
        await CaptureDialogAsync(dialog, "arranger-read-failed");
        await PressFooterAsync("CloseButton");
        await Wait(() => PopupDialog(root) == null, "Cancel closes the read-error dialog");
        wire.StoredReadFails = false;

        dialog = await open(false);
        await Wait(() => EditorVisible(saveLabel, "custom", enabled: false)
            && Find<Button>(dialog, "arranger-start-over") is { IsLoaded: true, IsEnabled: true, ActualWidth: > 0 },
            "reopening after the read error shows the stored arrangement");
        freshReads = wire.FreshReads;
        await ClickReadyAsync("arranger-start-over");
        await Wait(() => wire.FreshReads > freshReads && EditorVisible(saveLabel, "custom", enabled: true)
            && LiveSeason(freshLabel) is { IsEnabled: true }, "clean Start over loads a fresh draft and enables Save seasons");
        wire.JobFails = true;
        saveWrites = wire.CustomWrites;
        await PressFooterAsync();
        await Wait(() => wire.CustomWrites == saveWrites + 1 && ToastReady(Failed) != null && PopupDialog(root) == null,
            "the accepted save closes the editor and a failed renumber displays the catalog error");
        await MediaParityNativeFixture.CaptureAsync(ToastReady(Failed)!, "arranger-renumber-failed.png");
        wire.JobFails = false;

        dialog = await open(false);
        await Wait(() => EditorVisible(saveLabel, "custom", enabled: false) && LiveSeason(freshLabel) != null,
            "stored arrival arrangement loads before testing Discard");
        await ClickReadyAsync("arranger-add");
        await RenameAsync("Discard this season", VirtualKey.Enter, "Discard this season");
        var sentCount = wire.CustomWrites;
        await PressFooterAsync("CloseButton");
        await ExpectDecisionAsync(discardBody, "abandoning the edited arrangement");
        await PressFooterAsync();
        await Wait(() => PopupDialog(root) == null, "Discard closes the edited arrangement");
        Check(wire.CustomWrites == sentCount, "Discarding an arrangement sent it to the server. " + Observe());

        foreach (var (provider, order) in new[] { ("tvdb", "dvd"), ("", "") })
        {
            wire.StoreSingleSeason(provider, order, "tvdb");
            dialog = await open(false);
            var source = provider.Length == 0 ? "Library default" : "TVDB DVD order";
            await Wait(() => EditorVisible(saveLabel, "custom", enabled: false) && LiveSeason("Season 1 · Only season") != null,
                $"{source}: an explicit structure file order preserves the stored season and disables Save until edited");
            await PressFooterAsync("CloseButton");
            await Wait(() => PopupDialog(root) == null, $"{source}: the untouched stored arrangement closes");
        }

        wire.StoreSingleSeason();
        dialog = await open(false);
        await Wait(() => EditorVisible(saveLabel, "custom", enabled: false) && LiveSeason("Season 1 · Only season") != null
            && Find<CheckBox>(dialog, "arranger-select-other") is { IsLoaded: true, ActualWidth: > 0 },
            "the one remaining regular season and its three episodes are ready");
        Check(!Desc<Button>(dialog).Any(button => AutomationProperties.GetAutomationId(button).StartsWith("arranger-delete-", StringComparison.Ordinal)),
            "The last regular season can be deleted. " + Observe());
        await CaptureDialogAsync(dialog, "arranger-last-season");
        await ToggleAsync("pilot");
        await ToggleAsync("other", VirtualKey.Shift);
        await Wait(() => VisibleText(dialog, "3 selected") && new[] { "pilot", "second", "other" }.All(key =>
            Find<CheckBox>(dialog, "arranger-select-" + key)?.IsChecked == true),
            "Shift+Space selects the intervening episode");
        await CaptureDialogAsync(dialog, "arranger-shift-range");
        await ClickReadyAsync("arranger-clear");
        await PressFooterAsync("CloseButton");
        await Wait(() => PopupDialog(root) == null, "keyboard closed the last-season fixture");

        var style = settings.Load();
        style.UiTextScale = "x-large";
        settings.Save(style);
        dialog = await open(false);
        await Wait(() => EditorVisible(saveLabel, "custom", enabled: false) && LiveSeason("Season 1 · Only season") != null
            && Find<CheckBox>(dialog, "arranger-select-pilot") is { IsLoaded: true, ActualWidth: > 0 },
            "Extra Large wide arranger and first episode are ready");
        CheckTextScale(dialog, 1.25);
        await CaptureDialogAsync(dialog, "arranger-extra-large-wide");
        await CheckEpisodeActionAsync("extra-large-wide");
        await CheckWideSelectionAsync("extra-large-wide");
        var closingGroups = RadioGroups();
        await PressFooterAsync("CloseButton");
        await Wait(() => PopupDialog(root) == null, "Extra Large wide arranger closes without edits");

        window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(460, 740));
        await Wait(() => root.XamlRoot.Size.Width < 500, "fixture window has narrowed", () => $"root width={root.XamlRoot.Size.Width}");
        foreach (var (size, expected, label) in new[] { ("default", 14d, "narrow"), ("large", 15.75, "large"), ("x-large", 17.5, "extra-large") })
        {
            style.UiTextScale = size;
            settings.Save(style);
            dialog = await open(false);
            const string onlySeason = "Season 1 · Only season";
            await Wait(() => EditorVisible(saveLabel, "custom", enabled: false) && LiveSeason(onlySeason) != null
                && ArrangerScroll() is { ViewportHeight: > 0, ScrollableHeight: > 0 }, $"{label} arranger rows and scroll range are ready");
            Check(closingGroups.Count > 0 && !closingGroups.Overlaps(RadioGroups()),
                "A new Episode Order dialog shares radio groups with the closing one, which can clear its selection.");
            var scroll = ArrangerScroll()!;
            await ScrollForCaptureAsync(scroll, () => LiveSeason(onlySeason), "season navigation");
            await CaptureDialogAsync(dialog, "arranger-seasons-" + label);
            await ScrollForCaptureAsync(scroll, () => Find<CheckBox>(dialog, "arranger-select-pilot"), "Pilot episode action");
            await CheckEpisodeActionAsync(label);
            var pilot = Desc<TextBlock>(dialog).FirstOrDefault(text => text.Text == "Pilot" && InViewport(text, scroll));
            Check(pilot != null && Math.Abs(pilot.FontSize - expected) < .1 && Math.Abs(Footer("PrimaryButton")!.FontSize - 14) < .1,
                $"{label}: expected Pilot font {expected} and unscaled footer 14; saw {pilot?.FontSize}/{Footer("PrimaryButton")?.FontSize}. " + Observe());
            await ToggleAsync("pilot");
            await Wait(() => VisibleText(dialog, "1 selected") && Find<CheckBox>(dialog, "arranger-select-pilot")?.IsChecked == true,
               $"{label} selection toolbar is laid out and Pilot is checked");
            await CheckNarrowScrollAsync(scroll, label);
            await CaptureDialogAsync(dialog, "arranger-episodes-" + label);
            await PressFooterAsync("CloseButton");
            await Wait(() => PopupDialog(root) == null, $"{label} arranger closes without edits");
        }
        Program.Log("PASS: fixed wide chrome, selection shrinks only the panes, and narrow scrollbar gutter and pinned commands at all text sizes.");

        async Task CheckEpisodeActionAsync(string label)
        {
            await Wait(() => Find<Grid>(dialog, "arranger-episode-row-pilot") is { IsLoaded: true, ActualHeight: > 0 }
                && Find<Grid>(dialog, "arranger-episode-row-second") is { IsLoaded: true, ActualHeight: > 0 }, label + " adjacent episode rows are loaded");
            var firstRow = Find<Grid>(dialog, "arranger-episode-row-pilot")!;
            var splitRow = Find<Grid>(dialog, "arranger-episode-row-second")!;
            var chip = Find<Button>(splitRow, "arranger-split-second")!;
            await ArrangerFocusAsync(Footer("PrimaryButton")?.IsEnabled == true ? Footer("PrimaryButton")! : Footer("CloseButton")!);
            await Wait(() => chip.Opacity == 0 && !chip.IsHitTestVisible && firstRow.ActualHeight > 0 && splitRow.ActualHeight > 0,
                label + " split chip stays hidden until hover or keyboard focus");
            var idle = splitRow.ActualHeight;
            var divider = Bounds(Find<Microsoft.UI.Xaml.Shapes.Rectangle>(splitRow, "arranger-episode-divider")!, splitRow);
            Check(Math.Abs(firstRow.ActualHeight - idle) <= 2 && Math.Abs(divider.Left) <= 1
                && Math.Abs(divider.Width - splitRow.ActualWidth) <= 1 && Math.Abs(divider.Bottom - idle) <= 1,
                $"{label}: rows with and without a split differ in height ({firstRow.ActualHeight}/{idle}) or lack the full divider ({divider}).");
            foreach (var row in new[] { firstRow, splitRow })
            {
                var position = Find<TextBlock>(row, "episode-order-position")!;
                var width = ((Grid)position.Parent).ColumnDefinitions[Grid.GetColumn(position)].ActualWidth;
                Check(Math.Abs(width - 32) < 1 && position.TextAlignment == TextAlignment.Center &&
                    Microsoft.UI.Xaml.Documents.Typography.GetNumeralAlignment(position) == FontNumeralAlignment.Tabular,
                    $"{label}: the laid-out number column is {width}, expected 32 with centered tabular figures.");
            }
            await ArrangerFocusAsync(chip);
            await Wait(() => chip.Opacity == 1 && chip.IsHitTestVisible, label + " keyboard focus reveals the split chip");
            var bounds = Bounds(chip, splitRow);
            Check(Math.Abs(splitRow.ActualHeight - idle) <= 1 && Math.Abs(bounds.Right - (splitRow.ActualWidth - 12)) <= 1
                && Math.Abs(bounds.Top + bounds.Height / 2 - idle / 2) <= 2,
                $"{label}: split is not an overlay centered in its own row; chip={bounds}, row height={idle}/{splitRow.ActualHeight}.");
            await CaptureDialogAsync(dialog, "arranger-row-keyboard-" + label);
        }

        async Task CheckWideSelectionAsync(string state)
        {
            await ActivateAsync(SeasonKey(ArrangeSeason(state == "extra-large-wide" ? "Only season" : "Prologue")));
            var before = CheckWideChrome(dialog, state, expectArrangement: true);
            var seasons = VisiblePart<ScrollViewer>(dialog, "episode-order-season-scroll")!;
            var episodes = VisiblePart<ScrollViewer>(dialog, "episode-order-episode-scroll")!;
            var seasonHeight = seasons.ActualHeight;
            var episodeHeight = episodes.ActualHeight;
            await ToggleAsync("pilot");
            await Wait(() => VisiblePart<Border>(dialog, "arranger-selection-toolbar") != null
                && seasons.ActualHeight < seasonHeight - 1 && episodes.ActualHeight < episodeHeight - 1,
                $"{state}: selection toolbar takes height from both list viewports",
                () => $"seasons={seasonHeight} to {seasons.ActualHeight}, episodes={episodeHeight} to {episodes.ActualHeight}");
            await CaptureDialogAsync(dialog, "arranger-" + state + "-selected");
            CheckUnmoved(before, CheckWideChrome(dialog, state + " with selection", expectArrangement: true), state + " selection");
            await ClickReadyAsync("arranger-clear");
            await Wait(() => VisiblePart<Border>(dialog, "arranger-selection-toolbar") == null
                && Math.Abs(seasons.ActualHeight - seasonHeight) <= 1 && Math.Abs(episodes.ActualHeight - episodeHeight) <= 1,
                $"{state}: clearing selection returns height to the lists");
            CheckUnmoved(before, CheckWideChrome(dialog, state + " after clearing", expectArrangement: true), state + " clearing");
        }

        async Task CheckNarrowScrollAsync(ScrollViewer scroll, string label)
        {
            await Wait(() => VisiblePart<Border>(dialog, "arranger-selection-toolbar") != null
                && scroll.ScrollableHeight > 32, label + " selection and scroll range are ready");
            var toolbar = VisiblePart<Border>(dialog, "arranger-selection-toolbar")!;
            var before = new Dictionary<string, Windows.Foundation.Rect>
            {
                ["Move toolbar"] = Bounds(toolbar, dialog),
                ["Save seasons"] = Bounds(Primary(dialog), dialog),
                ["Cancel"] = Bounds(Command(dialog, "CloseButton"), dialog),
            };
            var initial = scroll.VerticalOffset;
            var target = Math.Abs(initial - scroll.ScrollableHeight) > 32 ? scroll.ScrollableHeight : 0;
            scroll.ChangeView(null, target, null, disableAnimation: true);
            await Wait(() => Math.Abs(scroll.VerticalOffset - target) <= 1, label + " body scrolls independently",
                () => $"offset={scroll.VerticalOffset}, initial={initial}, target={target}");
            var body = VisiblePart<FrameworkElement>(dialog, "episode-order-body")!;
            var scrollbar = Desc<Microsoft.UI.Xaml.Controls.Primitives.ScrollBar>(scroll)
                .First(bar => bar.Orientation == Orientation.Vertical && bar.ActualWidth > 0);
            var clearance = Bounds(scrollbar, scroll).Left - Bounds(body, scroll).Right;
            Check(clearance >= 15.5, $"{label}: scroll body has {clearance:0.0}px clearance to the vertical scrollbar, expected 16px.");
            Check(Bounds(scroll, dialog).Bottom <= Bounds(toolbar, dialog).Top,
                $"{label}: selection toolbar intersects the scrolling viewport.");
            CheckUnmoved(before, new Dictionary<string, Windows.Foundation.Rect>
            {
                ["Move toolbar"] = Bounds(toolbar, dialog),
                ["Save seasons"] = Bounds(Primary(dialog), dialog),
                ["Cancel"] = Bounds(Command(dialog, "CloseButton"), dialog),
            }, label + " body scroll");
            await ScrollForCaptureAsync(scroll, () => Find<CheckBox>(dialog, "arranger-select-pilot"), label + " returns to Pilot");
        }

        Task Wait(Func<bool> ready, string expected, Func<string>? extra = null) =>
            Until(ready, expected, () => Observe() + (extra == null ? "" : " " + extra()));

        string Observe()
        {
            var focus = FocusManager.GetFocusedElement(root.XamlRoot) as FrameworkElement;
            var overlay = PopupDialog(root);
            var primary = Footer("PrimaryButton");
            var visible = Desc<TextBlock>(dialog).Where(text => text.IsLoaded && text.ActualHeight > 0
                && VisibleIn(text, dialog) && text.Text.Length > 0).Select(text => text.Text).Distinct().Take(24);
            var messages = Desc<TextBlock>(toasts).Where(text => text.IsLoaded && text.Text.Length > 0).Select(text => text.Text).Distinct();
            return $"dialog={ReferenceEquals(overlay, dialog)}, primary='{dialog.PrimaryButtonText}' " +
                $"(ready={primary is { IsEnabled: true }}), cancel='{dialog.CloseButtonText}', " +
                $"focus='{(focus == null ? "(none)" : AutomationProperties.GetAutomationId(focus) + "/" + focus.Name)}', " +
                $"customWrites={wire.CustomWrites}, orderWrites={wire.Writes}, storedReads={wire.StoredReads}, " +
                $"freshReads={wire.FreshReads}, refreshes={wire.Refreshes}, detailReads={wire.DetailReads}; " +
                $"controls=[{DescribeControls(dialog)}]; text=[{string.Join(" | ", visible)}]; " +
                $"toasts=[{string.Join(" | ", messages)}]; summary=[{string.Join(" | ", Desc<TextBlock>(Summary(page)).Select(text => text.Text))}]";
        }

        static string DescribeControls(DependencyObject owner)
        {
            var inputs = Desc<Control>(owner)
                .Where(control => control is RadioButton or CheckBox or ComboBox && control.IsLoaded)
                .Take(24)
                .Select(control => $"{AutomationProperties.GetAutomationId(control)}=" + (control switch
                {
                    Microsoft.UI.Xaml.Controls.Primitives.ToggleButton toggle => toggle.IsChecked?.ToString() ?? "indeterminate",
                    ComboBox combo => $"open:{combo.IsDropDownOpen}",
                    _ => ""
                }) + (control.IsEnabled ? "" : "(disabled)"));
            return string.Join(", ", inputs);
        }

        Button? Footer(string name) => Desc<Button>(dialog).FirstOrDefault(button => button.Name == name
            && button is { IsLoaded: true, ActualWidth: > 0, ActualHeight: > 0 } && VisibleIn(button, dialog));

        async Task PressFooterAsync(string name = "PrimaryButton")
        {
            await Wait(() => ReferenceEquals(PopupDialog(root), dialog) && Footer(name) is { IsEnabled: true },
                $"the visible {name} is enabled for keyboard activation");
            await ArrangerKeyAsync(Footer(name)!, VirtualKey.Space);
        }

        bool EditorVisible(string verb, string layout, bool enabled) => ReferenceEquals(PopupDialog(root), dialog)
            && dialog.PrimaryButtonText == verb && Footer("PrimaryButton")?.IsEnabled == enabled
            && Find<RadioButton>(dialog, "episode-order-layout-" + layout) is { IsLoaded: true, IsChecked: true, ActualWidth: > 0 } radio
            && VisibleIn(radio, dialog);

        bool DecisionVisible(string body) => ReferenceEquals(PopupDialog(root), dialog) && dialog.PrimaryButtonText == discardLabel
            && dialog.CloseButtonText == keepEditingLabel && VisibleText(dialog, body);

        Task ExpectDecisionAsync(string body, string phase) => Wait(() => DecisionVisible(body)
            && Footer("PrimaryButton") is { IsEnabled: true } && Footer("CloseButton") is { IsEnabled: true },
            $"{phase} shows the full explanation '{body}' and both commands");

        RadioButton? LiveSeason(string label) => Desc<RadioButton>(dialog).FirstOrDefault(radio =>
            AutomationProperties.GetAutomationId(radio).StartsWith("arranger-season-", StringComparison.Ordinal)
            && radio is { IsLoaded: true, ActualWidth: > 0 } && VisibleIn(radio, dialog)
            && Desc<TextBlock>(radio).Any(text => text.Text == label));

        Border? ToastReady(string title) => ((Panel)toasts.FindName("ToastStack")).Children.OfType<Border>()
            .FirstOrDefault(border => border is { IsLoaded: true, ActualWidth: > 0, ActualHeight: > 0 }
                && Desc<TextBlock>(border).Any(text => text.IsLoaded && text.Text == title));

        HashSet<string> RadioGroups() => Desc<RadioButton>(dialog).Select(radio => radio.GroupName).ToHashSet(StringComparer.Ordinal);

        ScrollViewer? ArrangerScroll() => VisiblePart<ScrollViewer>(dialog, "episode-order-body-scroll");

        bool InViewport(FrameworkElement item, ScrollViewer scroll)
        {
            if (!item.IsLoaded || item.ActualHeight <= 0 || !VisibleIn(item, dialog) || !ArrangerContains(scroll, item)) return false;
            var top = item.TransformToVisual(scroll).TransformPoint(default).Y;
            return top >= 0 && top + item.ActualHeight <= scroll.ViewportHeight + 1;
        }

        Task ScrollForCaptureAsync(ScrollViewer scroll, Func<FrameworkElement?> findTarget, string subject) => Wait(() =>
        {
            if (findTarget() is { IsLoaded: true, ActualHeight: > 0 } item)
            {
                if (InViewport(item, scroll)) return true;
                item.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false, VerticalAlignmentRatio = .35 });
            }
            else scroll.ChangeView(null, scroll.ScrollableHeight, null, disableAnimation: true);
            return false;
        }, $"{subject} is fully visible in the current scroll viewport", () =>
            $"scroll offset={scroll.VerticalOffset}, viewport={scroll.ViewportHeight}, extent={scroll.ExtentHeight}");

        RadioButton? FindSeason(string title) => Desc<RadioButton>(dialog).SingleOrDefault(radio =>
            AutomationProperties.GetAutomationId(radio).StartsWith("arranger-season-", StringComparison.Ordinal) &&
            AutomationProperties.GetName(radio).Contains(title, StringComparison.Ordinal));
        RadioButton ArrangeSeason(string title) => FindSeason(title) ?? throw new InvalidOperationException("Missing season " + title);
        static string SeasonKey(RadioButton radio) => AutomationProperties.GetAutomationId(radio)["arranger-season-".Length..];
        async Task ChooseLayoutAsync(string id)
        {
            await Wait(() => Find<RadioButton>(dialog, id) is { IsLoaded: true, IsEnabled: true, ActualWidth: > 0 }, "layout " + id);
            await ArrangerKeyAsync(Radio(dialog, id), VirtualKey.Space);
        }
        async Task ClickReadyAsync(string id)
        {
            await Wait(() => Find<Button>(dialog, id) is { IsLoaded: true, ActualWidth: > 0, IsEnabled: true } action && VisibleIn(action, dialog),
                "command " + id);
            await ArrangerKeyAsync(Find<Button>(dialog, id)!, VirtualKey.Space);
        }
        async Task ToggleAsync(string key, VirtualKey modifier = VirtualKey.None)
        {
            var id = "arranger-select-" + key;
            await Wait(() => Find<CheckBox>(dialog, id) is { IsLoaded: true, ActualWidth: > 0 } check && VisibleIn(check, dialog), "episode control " + key);
            var check = Find<CheckBox>(dialog, id)!;
            var previous = check.IsChecked;
            await ArrangerKeyAsync(check, VirtualKey.Space, modifier, () => check.IsChecked != previous);
            await Wait(() => check.IsChecked != previous, "Space changes episode selection for " + key);
            Check(ArrangerContains(dialog, FocusManager.GetFocusedElement(dialog.XamlRoot)), "Episode selection moved focus outside the dialog.");
        }
        async Task ActivateAsync(string id)
        {
            var key = "arranger-season-" + id;
            await Until(() => Find<RadioButton>(dialog, key) is { IsLoaded: true, IsEnabled: true, ActualWidth: > 0 },
                "season navigation " + id);
            var choice = Radio(dialog, key);
            if (choice.IsChecked != true) await ArrangerKeyAsync(choice, VirtualKey.Space);
            else await ArrangerFocusAsync(choice);
            await Wait(() => choice.IsChecked == true && ReferenceEquals(FocusManager.GetFocusedElement(dialog.XamlRoot), choice),
                "selected season retains its mounted keyboard focus " + id);
        }
        async Task MoveAsync(string target)
        {
            var active = Desc<RadioButton>(dialog).Single(radio => radio.IsLoaded && radio.IsChecked == true
                && AutomationProperties.GetAutomationId(radio).StartsWith("arranger-season-", StringComparison.Ordinal));
            var returnFocus = target == SeasonArrangementEditor.NewSeason
                ? "arranger-rename-field" : AutomationProperties.GetAutomationId(active);
            await Until(() => Find<ComboBox>(dialog, "arranger-move-to") is { IsLoaded: true, ActualWidth: > 0 } move &&
                move.Items.OfType<ComboBoxItem>().Any(item => Equals(item.Tag, target)), "realized move destination " + target);
            var combo = Find<ComboBox>(dialog, "arranger-move-to")!;
            var focused = FocusManager.GetFocusedElement(dialog.XamlRoot) as Control ?? combo;
            await ArrangerKeyAsync(focused, VirtualKey.M, VirtualKey.Menu, () => combo.IsDropDownOpen);
            await Until(() => combo.IsDropDownOpen, "Alt+M opens the destination picker");
            var option = combo.Items.OfType<ComboBoxItem>().Single(item => Equals(item.Tag, target));
            await Until(() => option.IsLoaded, "move destination is realized");
            if (!capturedMovePicker)
            {
                var popup = VisualTreeHelper.GetOpenPopupsForXamlRoot(dialog.XamlRoot)
                    .Select(openPopup => openPopup.Child).OfType<FrameworkElement>()
                    .FirstOrDefault(child => ArrangerContains(child, option));
                Check(popup != null, "Alt+M did not open a visible destination list.");
                await MediaParityNativeFixture.CaptureAsync(popup!, "arranger-keyboard-destination.png");
                capturedMovePicker = true;
            }
            var wanted = combo.Items.IndexOf(option);
            for (var step = 0; step < combo.Items.Count + 1; step++)
            {
                var current = FocusManager.GetFocusedElement(dialog.XamlRoot) as Control;
                if (ReferenceEquals(current, option)) break;
                var index = current is ComboBoxItem ? combo.Items.IndexOf(current) : -1;
                await ArrangerKeyAsync(current ?? combo, index > wanted ? VirtualKey.Up : VirtualKey.Down,
                    handled: () => !ReferenceEquals(current, FocusManager.GetFocusedElement(dialog.XamlRoot)));
            }
            Check(ReferenceEquals(FocusManager.GetFocusedElement(dialog.XamlRoot), option), "Keyboard navigation did not reach destination " + target);
            string? chosen = null;
            void Selected(object sender, SelectionChangedEventArgs args) =>
                chosen = args.AddedItems.OfType<ComboBoxItem>().FirstOrDefault()?.Tag as string ?? chosen;
            combo.SelectionChanged += Selected;
            try
            {
                await ArrangerKeyAsync(option, VirtualKey.Enter);
                await Wait(() => !combo.IsDropDownOpen
                    && FocusManager.GetFocusedElement(dialog.XamlRoot) is FrameworkElement next
                    && AutomationProperties.GetAutomationId(next) == returnFocus && ArrangerContains(dialog, next),
                    "keyboard move closes the picker and restores focus to " + returnFocus);
                Check(chosen == target, $"Keyboard committed destination {chosen ?? "(none)"} instead of {target}.");
            }
            finally { combo.SelectionChanged -= Selected; }
        }
        async Task RenameAsync(string value, VirtualKey key, string visibleAfter)
        {
            await Wait(() => Find<TextBox>(dialog, "arranger-rename-field") is { IsLoaded: true, ActualWidth: > 0 }, "rename field focus and bounds");
            var input = Find<TextBox>(dialog, "arranger-rename-field")!;
            await ArrangerTextAsync(input, value);
            await ArrangerKeyAsync(input, key);
            await Wait(() => Find<TextBox>(dialog, "arranger-rename-field") == null
                && FindSeason(visibleAfter) is { IsLoaded: true, ActualWidth: > 0 }, "rename settled");
        }
    }

    private sealed partial class Wire
    {
        internal bool ArrangerFixture, StoredReadFails;
        internal int StoredReads, FreshReads, CustomWrites;
        internal string NextCustomWrite = "";
        internal TaskCompletionSource? StoredGate, FreshGate;
        internal CustomSeasonsSave? LastArrangement;
        private CustomSeasonsSave? _stored;
        internal string CurrentArrangementValidator => $"\"rev-{_revision}\"";

        private async Task<HttpResponseMessage> ArrangerRouteAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var query = request.RequestUri!.Query;
            if (request.Method != HttpMethod.Put)
            {
                if (query.Contains("start_over=true"))
                {
                    FreshReads++;
                    if (FreshGate != null) await FreshGate.Task.WaitAsync(ct);
                    var provider = query.Contains("provider=tvdb") ? "tvdb" : "";
                    var order = query.Contains("order_id=dvd") ? "dvd" : "";
                    var file = query.Contains("file_order=tmdb") ? "tmdb" : "";
                    return Tagged(Json(ArrangerData(new(provider, order, file, "custom"))));
                }
                StoredReads++;
                if (StoredGate != null) await StoredGate.Task.WaitAsync(ct);
                if (StoredReadFails) return Problem(500);
                var stored = _stored ?? new("tvdb", "dvd", "tmdb",
                    [new(1, "Stored Arrival", "Stored notes", ["pilot", "second"], new("stored.jpg")),
                     new(2, "", "", ["other"]), new(0, "", "", ["behind"])]);
                var saved = new EpisodeOrderChoice(stored.Provider, stored.OrderId, stored.FileOrder, "custom");
                return Tagged(Json(ArrangerData(saved, stored)));
            }

            CustomWrites++;
            LastIfMatch = request.Headers.IfMatch.Single().ToString();
            var body = LastArrangement = JsonSerializer.Deserialize<CustomSeasonsSave>(
                await request.Content!.ReadAsStringAsync(ct), JsonOptions)!;
            var next = NextCustomWrite;
            NextCustomWrite = "";
            if (next == "conflict")
            {
                _stored = new(body.Provider, body.OrderId, body.FileOrder,
                    [new(1, "Another editor's season", "", ["pilot", "other", "second"]), new(0, "", "", ["behind"])]);
                _revision++;
                return Tagged(Problem(412));
            }
            if (next is "refused409" or "refused422" or "required428" or "failed500") return Problem(int.Parse(next[^3..]));
            _choice = new(body.Provider, body.OrderId, body.FileOrder, "custom");
            _revision++;
            if (next == "other-arrangement") return Problem(409);
            _stored = body;
            if (next == "stored") return Problem(409);
            var reply = Json(new { id = "renumber", kind = "item_refresh", state = "queued", terminal = false }, 202);
            reply.Headers.Location = new Uri("/api/v2/admin/jobs/renumber", UriKind.Relative);
            reply.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.Zero);
            return reply;
        }

        internal void StoreSingleSeason(string provider = "tvdb", string order = "dvd", string fileOrder = "tmdb")
        {
            _choice = new(provider, order, fileOrder, "custom");
            _stored = new(provider, order, fileOrder, [new(1, "Only season", "", ["pilot", "second", "other"]), new(0, "", "", ["behind"])]);
        }

        private AdminCustomSeasons ArrangerData(EpisodeOrderChoice choice, CustomSeasonsSave? stored = null)
        {
            CustomSeasonEpisode[] episodes =
            [
                new("pilot", "Pilot", 1, 1, null, "The Gate - Pilot.mkv", false, "/preview-art/still"),
                new("second", "The Wanderer", 1, 2, null, null, false, null),
                new("other", "The Chasm", 2, 1, null, "Chasm.mkv", false, null),
                new("behind", "Behind the Gate", 0, 1, null, null, false, null),
            ];
            var byKey = episodes.Concat(_dragEpisodes).ToDictionary(episode => episode.Key, StringComparer.Ordinal);
            var source = new CustomSeasonsSave(choice.Provider, choice.OrderId, choice.FileOrder,
                [new(1, "", "", ["pilot", "second"]), new(2, "", "", ["other"]), new(0, "", "", ["behind"])]);
            return new(stored != null, choice, "tvdb", (stored ?? source).Seasons.Select(season => new CustomSeason(season.Number,
                season.Title, season.Overview, season.Number switch { 1 => "Arrival", 2 => "The Chasm", _ => "" },
                season.Number switch { 1 => "Provider season overview.", 2 => MultilineProviderOverview, _ => "" }, season.Poster,
                season.Poster == null ? null : "/preview-art/stored", season.Number == 1 ? "/preview-art/poster" : null,
                season.Episodes.Select(key => byKey[key]).ToArray())).ToArray(),
                2, 2, [], [new("", 2, 2, 2), new("tmdb", 2, 2, 2), new("order", 2, 2, 2)]);
        }
    }
}
