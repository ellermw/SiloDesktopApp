using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Services;
using SiloPlayer.Views;
using Windows.System;

internal static partial class EpisodeOrderDialogNativeFixture
{
    private static async Task RunArrangerAsync(Grid root, Window window, SettingsService settings, Wire wire,
        ItemDetailPage page, ToastContainer toasts, Func<bool, Task<ContentDialog>> open)
    {
        const string conflict = "Someone else changed this series' seasons since you opened them.";
        const string startOverBody = "Your changes are lost, and the seasons start again from the order.";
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

        var first = ArrangeSeason("Stored Arrival");
        var firstId = SeasonKey(first);
        var next = ArrangeSeason("The Chasm");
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
        await RenameAsync("  Prologue  ", VirtualKey.Enter, "Prologue");
        Check(!HasText(dialog, "Should not persist"), "Canceled rename was committed.");

        await ClickReadyAsync("arranger-add");
        await Until(() => HasText(dialog, "Season 3 is empty") && HasText(dialog, "or drag them onto this season."),
            "new empty season and catalog help");
        await CaptureDialogAsync(dialog, "arranger-empty");
        await RenameAsync("Orbit", VirtualKey.Enter, "Orbit");
        await ClickReadyAsync("arranger-delete-" + SeasonKey(ArrangeSeason("Orbit")));
        await Until(() => !HasText(dialog, "Season 3 is empty") && dialog.PrimaryButtonText == "Save seasons", "empty season removed directly");

        await ActivateAsync(firstId);
        await Until(() => Find<Button>(dialog, "arranger-split-second") is { ActualWidth: > 0 }, "second episode's split action");
        Check(Find<Button>(dialog, "arranger-split-pilot") == null, "Arranger can split before the first episode.");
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
        var sourceButton = Find<Button>(dialog, "episode-order-picker")!;
        await ArrangerKeyAsync(sourceButton, VirtualKey.Space);
        var sourceMenu = (ScrollViewer)((Flyout)sourceButton.Flyout).Content;
        await Until(() => sourceMenu.IsLoaded && Find<RadioButton>(sourceMenu, "episode-order-source-library") is { ActualWidth: > 0 },
            "keyboard opened the source picker");
        await ArrangerKeyAsync(Radio(sourceMenu, "episode-order-source-library"), VirtualKey.Space);
        await Until(() => dialog.PrimaryButtonText == "Discard" && VisibleText(dialog, startOverBody), "base change guard");
        await CaptureDialogAsync(dialog, "arranger-base-change-discard");
        await ArrangerKeyAsync(Command(dialog, "CloseButton"), VirtualKey.Space);
        await Until(() => dialog.PrimaryButtonText == "Save seasons" && VisibleText(dialog, prologueLabel), "base change canceled");
        await ChooseLayoutAsync("episode-order-layout-absolute");
        await Until(() => dialog.PrimaryButtonText == "Apply order" && Primary(dialog).IsEnabled, "read-only apply available");
        await ArrangerKeyAsync(Primary(dialog), VirtualKey.Space);
        await Until(() => dialog.PrimaryButtonText == "Discard" && VisibleText(dialog, startOverBody), "read-only apply guard");
        await CaptureDialogAsync(dialog, "arranger-apply-discard");
        await ArrangerKeyAsync(Command(dialog, "CloseButton"), VirtualKey.Space);
        await Until(() => dialog.PrimaryButtonText == "Apply order", "read-only apply canceled");
        await ChooseLayoutAsync("episode-order-layout-custom");
        await Until(() => dialog.PrimaryButtonText == "Save seasons" && VisibleText(dialog, prologueLabel), "canceled apply retained the arrangement");
        await ArrangerKeyAsync(Command(dialog, "CloseButton"), VirtualKey.Space);
        await Until(() => HasText(dialog, "The seasons stay as they were when you opened this."), "arranger discard confirmation");
        await CaptureDialogAsync(dialog, "arranger-discard");
        await ArrangerKeyAsync(Command(dialog, "CloseButton"), VirtualKey.Space);
        await Until(() => dialog.PrimaryButtonText == "Save seasons", "keep arranger edits");
        Check(wire.CustomWrites == 0 && wire.Writes == 0, "Canceling a draft decision submitted an order.");
        Program.Log("PASS: stored base, keyboard rename and escape, add, split, moves, clear, Specials, delete, discard and layout retention.");

        foreach (var refusal in new[] { "refused409", "refused422", "required428", "failed500", "other-arrangement" })
        {
            wire.NextCustomWrite = refusal;
            var before = wire.CustomWrites;
            var previousToast = Toast(toasts, Refused);
            await ArrangerKeyAsync(Primary(dialog), VirtualKey.Space);
            await Until(() => wire.CustomWrites == before + 1 && Primary(dialog).IsEnabled && Toast(toasts, Refused) is { } latest
                && !ReferenceEquals(previousToast, latest), refusal);
            await MediaParityNativeFixture.CaptureAsync(Toast(toasts, Refused)!, "arranger-" + refusal + ".png");
        }
        wire.NextCustomWrite = "conflict";
        await ArrangerKeyAsync(Primary(dialog), VirtualKey.Space);
        await Until(() => HasText(dialog, conflict) && Primary(dialog).IsEnabled, "arranger conflict");
        var validator = wire.CurrentArrangementValidator;
        await CaptureDialogAsync(dialog, "arranger-conflict");
        wire.NextCustomWrite = "stored";
        await ArrangerKeyAsync(Primary(dialog), VirtualKey.Space);
        await Until(() => HasText(dialog, Saved) && Find<Button>(dialog, "episode-order-refresh") is { ActualWidth: > 0 }, "arrangement stored without renumbering");
        Check(wire.LastIfMatch == validator, "Conflict retry used a stale validator.");
        var sent = wire.LastArrangement!;
        Check(sent.Provider == "tvdb" && sent.OrderId == "dvd" && sent.FileOrder == "tmdb" &&
            sent.Seasons.Select(s => s.Number).SequenceEqual([1L, 2L, 3L, 0L]) &&
            sent.Seasons[0] is { Title: "Prologue", Overview: "Stored notes", Poster.Source: "stored.jpg" } &&
            sent.Seasons[0].Episodes.SequenceEqual(["pilot"]) && sent.Seasons[1].Title == "Bridge" &&
            sent.Seasons[2].Episodes.SequenceEqual(["other", "second"]) && sent.Seasons[^1].Episodes.SequenceEqual(["behind"]),
            "Arranger write lost its base, authored media, ordered episode keys or season numbering.");
        await CaptureDialogAsync(dialog, "arranger-saved-not-applied");
        await ClickReadyAsync("episode-order-refresh");
        await Until(() => wire.Refreshes == 1 && PopupDialog(root) == null, "saved arrangement refresh");
        Program.Log("PASS: refusal and wrong readback, conflict retry, exact custom seasons payload, and refresh after a verified stored arrangement.");

        dialog = await open(false);
        await Until(() => HasText(dialog, "Prologue") && dialog.PrimaryButtonText == "Save seasons", "reopened stored arrangement");
        Check(!Primary(dialog).IsEnabled, "Unedited stored arrangement is saveable.");
        await ClickReadyAsync("arranger-rename-" + SeasonKey(ArrangeSeason("Prologue")));
        await RenameAsync("Revised prologue", VirtualKey.Enter, "Revised prologue");
        await ClickReadyAsync("arranger-start-over");
        await Until(() => VisibleText(dialog, startOverBody), "start over confirmation");
        await CaptureDialogAsync(dialog, "arranger-start-over-confirm");
        await ArrangerKeyAsync(Command(dialog, "CloseButton"), VirtualKey.Space);
        await Until(() => HasText(dialog, "Revised prologue") && dialog.PrimaryButtonText == "Save seasons", "start over canceled");
        await ClickReadyAsync("arranger-start-over");
        await Until(() => dialog.PrimaryButtonText == "Discard", "start over again");
        wire.FreshGate = Gate();
        await ArrangerKeyAsync(Primary(dialog), VirtualKey.Space);
        await Until(() => dialog.PrimaryButtonText == "Save seasons" && VisibleText(dialog, "Season 1 · Revised prologue")
            && !Primary(dialog).IsEnabled && Find<Button>(dialog, "arranger-start-over")?.IsEnabled == false,
            "previous arrangement remains disabled while the fresh starting point loads");
        await CaptureDialogAsync(dialog, "arranger-start-over-loading");
        wire.FreshGate.SetResult();
        await Until(() => HasText(dialog, "Season 1 · Arrival") && !HasText(dialog, "Prologue") && Primary(dialog).IsEnabled,
            "fresh arrangement ready to save without edits");
        await CaptureDialogAsync(dialog, "arranger-fresh");
        var detailReads = wire.DetailReads;
        wire.JobGate = Gate();
        await ArrangerKeyAsync(Primary(dialog), VirtualKey.Space);
        await Until(() => Toast(toasts, "Renumbering The Gate…") is { } && PopupDialog(root) == null &&
            HasText(Summary(page), "Renumbering…"), "arrangement renumbering");
        var progress = Toast(toasts, "Renumbering The Gate…")!;
        await MediaParityNativeFixture.CaptureAsync(progress, "arranger-renumbering.png");
        wire.JobGate.SetResult();
        await Until(() => Toast(toasts, "Renumbered The Gate") != null && wire.DetailReads > detailReads &&
            HasText(Summary(page), "arranged by hand"), "arrangement renumbered and detail reloaded");
        Check(ReferenceEquals(progress, Toast(toasts, "Renumbered The Gate")), "Arranger opened a second toast for completion.");
        await MediaParityNativeFixture.CaptureAsync(progress, "arranger-renumbered.png");
        await CaptureSummaryAsync(page, "arranger-series-summary");
        Program.Log("PASS: save enablement, start over, renumbering in place and series reload.");

        wire.StoredReadFails = true;
        dialog = await open(false);
        await Until(() => HasText(dialog, "Couldn't load the seasons."), "arranger read error");
        await CaptureDialogAsync(dialog, "arranger-read-failed");
        await ArrangerKeyAsync(Command(dialog, "CloseButton"), VirtualKey.Space);
        await Until(() => PopupDialog(root) == null, "arranger error closed");
        wire.StoredReadFails = false;

        dialog = await open(false);
        await Until(() => Find<Button>(dialog, "arranger-start-over") is { ActualWidth: > 0 }, "stored arrangement after read failure");
        await ClickReadyAsync("arranger-start-over");
        await Until(() => Primary(dialog).IsEnabled, "fresh arrangement after direct start over");
        wire.JobFails = true;
        await ArrangerKeyAsync(Primary(dialog), VirtualKey.Space);
        await Until(() => Toast(toasts, Failed) is { } && PopupDialog(root) == null, "arrangement renumbering failure");
        await MediaParityNativeFixture.CaptureAsync(Toast(toasts, Failed)!, "arranger-renumber-failed.png");
        wire.JobFails = false;

        dialog = await open(false);
        await Until(() => Find<Button>(dialog, "arranger-add") is { ActualWidth: > 0 }, "stored arrangement before discarding work");
        await ClickReadyAsync("arranger-add");
        await RenameAsync("Discard this season", VirtualKey.Enter, "Discard this season");
        var sentCount = wire.CustomWrites;
        await ArrangerKeyAsync(Command(dialog, "CloseButton"), VirtualKey.Space);
        await Until(() => dialog.PrimaryButtonText == "Discard" &&
            VisibleText(dialog, "The seasons stay as they were when you opened this."), "confirm abandoning an edited arrangement");
        await ArrangerKeyAsync(Primary(dialog), VirtualKey.Space);
        await Until(() => PopupDialog(root) == null, "arrangement discarded");
        Check(wire.CustomWrites == sentCount, "Discarding an arrangement sent it to the server.");

        wire.StoreSingleSeason();
        dialog = await open(false);
        await Until(() => Find<CheckBox>(dialog, "arranger-select-other") is { IsLoaded: true, ActualWidth: > 0 },
            "single-season keyboard fixture ready");
        Check(!Desc<Button>(dialog).Any(button => AutomationProperties.GetAutomationId(button).StartsWith("arranger-delete-", StringComparison.Ordinal)),
            "The last regular season can be deleted.");
        await CaptureDialogAsync(dialog, "arranger-last-season");
        await ToggleAsync("pilot");
        await ToggleAsync("other", VirtualKey.Shift);
        await Until(() => HasText(dialog, "3 selected") && Find<CheckBox>(dialog, "arranger-select-second")?.IsChecked == true,
            "Shift+Space selects the intervening episode");
        await CaptureDialogAsync(dialog, "arranger-shift-range");
        await ClickReadyAsync("arranger-clear");
        await ArrangerKeyAsync(Command(dialog, "CloseButton"), VirtualKey.Space);
        await Until(() => PopupDialog(root) == null, "keyboard closed the last-season fixture");

        window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(460, 740));
        await Until(() => root.XamlRoot.Size.Width < 500, "narrow arranger viewport");
        var style = settings.Load();
        foreach (var (size, expected, label) in new[] { ("default", 14d, "narrow"), ("large", 15.75, "large"), ("x-large", 17.5, "extra-large") })
        {
            style.UiTextScale = size;
            settings.Save(style);
            dialog = await open(false);
            await Until(() => Find<Button>(dialog, "arranger-add") is { ActualWidth: > 0 }, "narrow arranger rows");
            var scroll = PreviewScroll(dialog);
            scroll.ChangeView(null, Math.Min(250, scroll.ScrollableHeight), null, true);
            await CaptureDialogAsync(dialog, "arranger-seasons-" + label);
            scroll.ChangeView(null, scroll.ScrollableHeight, null, true);
            await Until(() => Find<CheckBox>(dialog, "arranger-select-pilot") is { ActualWidth: > 0 }, "realized narrow episode actions");
            var pilot = Desc<TextBlock>(dialog).First(text => VisibleIn(text, dialog) && text.Text == "Pilot");
            Check(Math.Abs(pilot.FontSize - expected) < .1 && Math.Abs(Primary(dialog).FontSize - 14) < .1, "Arranger scaled the template or applied the scale twice.");
            await ToggleAsync("pilot");
            await CaptureDialogAsync(dialog, "arranger-episodes-" + label);
            await ArrangerKeyAsync(Command(dialog, "CloseButton"), VirtualKey.Space);
            await Until(() => PopupDialog(root) == null, "narrow arranger closed");
        }
        Program.Log("PASS: narrow, Large, and Extra Large arranger layout, move toolbar and pinned commands.");

        RadioButton? FindSeason(string title) => Desc<RadioButton>(dialog).SingleOrDefault(radio =>
            AutomationProperties.GetAutomationId(radio).StartsWith("arranger-season-", StringComparison.Ordinal) &&
            AutomationProperties.GetName(radio).Contains(title, StringComparison.Ordinal));
        RadioButton ArrangeSeason(string title) => FindSeason(title) ?? throw new InvalidOperationException("Missing season " + title);
        static string SeasonKey(RadioButton radio) => AutomationProperties.GetAutomationId(radio)["arranger-season-".Length..];
        async Task ChooseLayoutAsync(string id)
        {
            await Until(() => Find<RadioButton>(dialog, id) is { IsLoaded: true, IsEnabled: true, ActualWidth: > 0 }, "layout " + id);
            await ArrangerKeyAsync(Radio(dialog, id), VirtualKey.Space);
        }
        async Task ClickReadyAsync(string id)
        {
            await Until(() => Find<Button>(dialog, id) is { IsLoaded: true, ActualWidth: > 0, IsEnabled: true },
                "command " + id);
            await ArrangerKeyAsync(Find<Button>(dialog, id)!, VirtualKey.Space);
        }
        async Task ToggleAsync(string key, VirtualKey modifier = VirtualKey.None)
        {
            var id = "arranger-select-" + key;
            await Until(() => Find<CheckBox>(dialog, id) is { IsLoaded: true, ActualWidth: > 0 }, "episode control " + key);
            var check = Find<CheckBox>(dialog, id)!;
            await ArrangerKeyAsync(check, VirtualKey.Space, modifier);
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
            await Until(() => choice.IsChecked == true && ReferenceEquals(Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(dialog.XamlRoot), choice),
                "selected season retains its mounted keyboard focus");
        }
        async Task MoveAsync(string target)
        {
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
                await Until(() => !combo.IsDropDownOpen && ArrangerContains(dialog, FocusManager.GetFocusedElement(dialog.XamlRoot)),
                    "keyboard move closes the picker and keeps focus in the dialog");
                Check(chosen == target, $"Keyboard committed destination {chosen ?? "(none)"} instead of {target}.");
            }
            finally { combo.SelectionChanged -= Selected; }
        }
        async Task RenameAsync(string value, VirtualKey key, string visibleAfter)
        {
            await Until(() => Find<TextBox>(dialog, "arranger-rename-field") is { ActualWidth: > 0 }, "rename field focus and bounds");
            var input = Find<TextBox>(dialog, "arranger-rename-field")!;
            await ArrangerTextAsync(input, value);
            await ArrangerKeyAsync(input, key);
            await Until(() => Find<TextBox>(dialog, "arranger-rename-field") == null
                && FindSeason(visibleAfter) is { IsLoaded: true, ActualWidth: > 0 }, "rename settled");
        }
    }

    private sealed partial class Wire
    {
        internal bool ArrangerFixture, StoredReadFails;
        internal int StoredReads, CustomWrites;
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

        internal void StoreSingleSeason() =>
            _stored = new("tvdb", "dvd", "tmdb", [new(1, "Only season", "", ["pilot", "second", "other"]), new(0, "", "", ["behind"])]);

        private static AdminCustomSeasons ArrangerData(EpisodeOrderChoice choice, CustomSeasonsSave? stored = null)
        {
            CustomSeasonEpisode[] episodes =
            [
                new("pilot", "Pilot", 1, 1, null, "The Gate - Pilot.mkv", false, "/preview-art/still"),
                new("second", "The Wanderer", 1, 2, null, null, false, null),
                new("other", "The Chasm", 2, 1, null, "Chasm.mkv", false, null),
                new("behind", "Behind the Gate", 0, 1, null, null, false, null),
            ];
            var source = new CustomSeasonsSave(choice.Provider, choice.OrderId, choice.FileOrder,
                [new(1, "", "", ["pilot", "second"]), new(2, "", "", ["other"]), new(0, "", "", ["behind"])]);
            return new(stored != null, choice, "tvdb", (stored ?? source).Seasons.Select(season => new CustomSeason(season.Number,
                season.Title, season.Overview, season.Number switch { 1 => "Arrival", 2 => "The Chasm", _ => "" },
                "", season.Poster, season.Poster == null ? null : "/preview-art/stored", season.Number == 1 ? "/preview-art/poster" : null,
                season.Episodes.Select(key => episodes.Single(episode => episode.Key == key)).ToArray())).ToArray(),
                2, 2, [], [new("", 2, 2, 2), new("tmdb", 2, 2, 2), new("order", 2, 2, 2)]);
        }
    }
}
