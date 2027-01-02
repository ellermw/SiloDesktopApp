using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SiloPlayer;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.ViewModels;
using SiloPlayer.Views;

// A row the server refuses keeps its form open and says why (official #6150).
internal static partial class AccountAdvancedNativeFixture
{
    private const string RefusedText = "Could not save your rows: title is blank";

    private static object RowProblem(string type, int status, string code, string detail) => new
    {
        type = "https://fixture.invalid/docs/api/v2/problems/" + type, title = "Fixture problem", status,
        detail = "The request did not pass validation.", errors = new[] { new { location = "body.overrides", code, detail } },
    };

    private static async Task HomeRowRefusalAsync(Frame frame, SettingsPage page, SettingsViewModel vm, State wire)
    {
        var settings = App.Services.GetRequiredService<SettingsApi>();
        wire.HomeProblem = null; wire.HomeGate = null; wire.HomeStatus = HttpStatusCode.OK; wire.SavedHomeOverrides = [];
        wire.HomeTitle = "Saved Home fixture"; wire.HomeHidden = false; wire.HomeFeatured = false;
        wire.HomeRecipes = new { categories = new[] { new { category = "Browse", recipes = new[] { new { type = "custom_filter", admin_only = false } } } } };
        settings.InvalidateRecipeCatalog();
        try
        {
            frame.Width = 1440; await Layout(frame);
            await vm.LoadHomeSectionsCommand.ExecuteAsync(null);
            Show(page, "HomeScreen"); await Until(() => vm.CanEditHomeSections && vm.HomeSections.Count == 1);
            await Layout(frame);
            var loaded = vm.HomeSections.Single();
            var writes = wire.HomeWrites;

            // Add row, through the gallery and its form.
            var adding = (Task)Invoke(page, "AddHomeSectionAsync")!;
            await Until(() => Popups(frame).Any(node => All<Button>(node).Any(IsSmartRowCard)));
            var card = Popups(frame).SelectMany(All<Button>).First(IsSmartRowCard);
            Click(card);
            await Until(() => Popups(frame).Any(IsRowForm));
            var form = (FrameworkElement)Popups(frame).Single(IsRowForm);
            await Until(() => All<TextBox>(form).Any(box => Equals(box.Header, "Row name")));
            await Task.Delay(400); form.UpdateLayout();
            var sheet = All<Grid>(form).Single(grid => grid.Name == "HomeRowForm");
            var name = All<TextBox>(form).Single(box => Equals(box.Header, "Row name"));
            var error = All<TextBlock>(form).Single(text => text.Name == "HomeRowFormError");
            var save = Buttons(form).Single(button => Equals(button.Content, "Add row"));
            var cancel = Buttons(form).Single(button => Equals(button.Content, "Cancel"));
            var back = Buttons(form).Single(button => button.Content?.ToString()?.EndsWith("All rows") == true);
            var scroller = sheet.Children.OfType<ScrollViewer>().Single();
            name.Text = "Star films";
            form.UpdateLayout();
            Windows.Foundation.Rect Bounds(FrameworkElement element) => element.TransformToVisual(form).TransformBounds(new(0, 0, element.ActualWidth, element.ActualHeight));
            var before = (Sheet: Bounds(sheet), Save: Bounds(save), Cancel: Bounds(cancel), Name: Bounds(name), Scroller: Bounds(scroller));
            void Unmoved(string state)
            {
                form.UpdateLayout();
                Program.Log($"TRACE refused row {state}: sheet={Bounds(sheet)}, save={Bounds(save)}, name={Bounds(name)}, scroller={Bounds(scroller)}");
                Check(Bounds(sheet) == before.Sheet && Bounds(save) == before.Save && Bounds(cancel) == before.Cancel && Bounds(name) == before.Name && Bounds(scroller) == before.Scroller,
                    "The row form moved or changed size " + state);
            }

            wire.HomeGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Click(save);
            await Until(() => wire.HomeWrites == writes + 1);
            await Task.Delay(250);
            Check(!save.IsEnabled && !back.IsEnabled && cancel.IsEnabled && Popups(frame).Any(IsRowForm) && !adding.IsCompleted,
                "The form closed, or left Add row or All rows available, while the save was running");
            Check(!name.IsEnabled && !name.Focus(FocusState.Programmatic), "A pending submission still allowed editing the row name");
            Check(wire.HomeWrites == writes + 1, "One press of Add row wrote more than once");
            Unmoved("while saving");

            var gate = wire.HomeGate; wire.HomeGate = null;
            gate.SetResult(Reply(RowProblem("validation_failed", 422, "invalid", "title is blank"), HttpStatusCode.UnprocessableEntity));
            await Until(() => save.IsEnabled && error.Text.Length > 0);
            await Task.Delay(250);
            Check(error.Text == RefusedText, "The refusal reads '" + error.Text + "'");
            Check(Popups(frame).Any(IsRowForm) && !adding.IsCompleted && name.IsEnabled && name.Text == "Star films" && back.IsEnabled,
                "A refused row closed its form or lost the draft");
            Check(vm.CanEditHomeSections && vm.HomeSections.Count == 1 && ReferenceEquals(vm.HomeSections.Single(), loaded) && string.IsNullOrEmpty(vm.ErrorMessage),
                $"The refused row stayed in the page's rows or the page reloaded behind the form: rows={vm.HomeSections.Count}, error='{vm.ErrorMessage}'");
            Unmoved("with the refusal");
            await Capture(form, "account-home-row-refused-1440.png");
            frame.Width = 480; await Layout(frame); await Task.Delay(300); form.UpdateLayout();
            Check(Math.Abs(sheet.ActualWidth - 480) < 1 && Bounds(save).Bottom <= sheet.ActualHeight && Bounds(error).Right <= 480,
                "The refused form does not fit the narrow window");
            await Capture(form, "account-home-row-refused-480.png");
            var narrow = (Save: Bounds(save), Cancel: Bounds(cancel), Scroller: Bounds(scroller));
            var longReason = string.Join("\n", Enumerable.Repeat("The rule needs a value before this row can be saved.", 50));
            wire.HomeProblem = RowProblem("validation_failed", 422, "invalid", longReason);
            Click(save);
            await Until(() => save.IsEnabled && error.Text.Contains("The rule needs a value"));
            form.UpdateLayout();
            var reasons = All<ScrollViewer>(form).Single(view => ReferenceEquals(view.Content, error));
            Check(reasons.ScrollableHeight > 0 && scroller.ViewportHeight > 0 && Bounds(scroller) == narrow.Scroller
                && Bounds(save) == narrow.Save && Bounds(cancel) == narrow.Cancel && cancel.IsEnabled && Bounds(cancel).Bottom <= sheet.ActualHeight,
                "A long rejection displaced the narrow editor or its actions instead of scrolling independently");
            Check(wire.HomeWrites == writes + 2, "The second refusal did not correspond to exactly one submission");
            wire.HomeProblem = null;
            frame.Width = 1440; await Layout(frame); await Task.Delay(300);

            // The same draft again, once the rule is fixed: one row, not two.
            Click(save); await adding;
            var sent = wire.HomePayload!.Value.GetProperty("overrides").EnumerateArray()
                .Count(row => row.TryGetProperty("user_title", out var title) && title.GetString() == "Star films");
            Check(wire.HomeWrites == writes + 3 && sent == 1 && !Popups(frame).Any(IsRowForm),
                $"The retry did not save the row once and close: writes={wire.HomeWrites - writes}, rows sent={sent}");
            Program.Log("PASS actual Add row keeps a refused row's form and draft with the server's reason, then saves it once");

            // Edit row: refused, then cancelled. Nothing of it stays.
            async Task<(Task Editing, FrameworkElement Form)> EditAsync(string title)
            {
                var editing = (Task)Invoke(page, "EditHomeSectionAsync", vm.HomeSections.Single())!;
                await Until(() => Popups(frame).Any(IsRowForm));
                var opened = (FrameworkElement)Popups(frame).Single(IsRowForm);
                await Until(() => All<TextBox>(opened).Any(box => Equals(box.Header, "Row name")));
                All<TextBox>(opened).Single(box => Equals(box.Header, "Row name")).Text = title;
                return (editing, opened);
            }
            await Until(() => vm.CanEditHomeSections && vm.HomeSections.Count == 1);
            writes = wire.HomeWrites;
            wire.HomeProblem = RowProblem("validation_failed", 422, "invalid", "title is blank");
            var (editingRow, editForm) = await EditAsync("Refused Home edit");
            var editError = All<TextBlock>(editForm).Single(text => text.Name == "HomeRowFormError");
            var editSave = Buttons(editForm).Single(button => Equals(button.Content, "Save"));
            Click(editSave);
            await Until(() => editSave.IsEnabled && editError.Text == RefusedText);
            Check(!editingRow.IsCompleted && vm.HomeSections.Single().Title == "Saved Home fixture", "A refused edit closed its form or stayed on the row");
            Click(Buttons(editForm).Single(button => Equals(button.Content, "Cancel"))); await editingRow;
            Check(wire.HomeWrites == writes + 1 && vm.HomeSections.Single().Title == "Saved Home fixture" && !Popups(frame).Any(IsRowForm),
                "Cancel after a refusal wrote again or kept the refused title");

            // Closed while the save runs: the rows still go back when it is refused.
            wire.HomeProblem = null;
            wire.HomeGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            (editingRow, editForm) = await EditAsync("Abandoned Home edit");
            Click(Buttons(editForm).Single(button => Equals(button.Content, "Save")));
            await Until(() => wire.HomeWrites == writes + 2);
            Click(Buttons(editForm).Single(button => Equals(button.Content, "Cancel"))); await editingRow;
            var blocked = (Task)Invoke(page, "EditHomeSectionAsync", vm.HomeSections.Single())!;
            Check(!vm.CanEditHomeSections && blocked.IsCompletedSuccessfully && !Popups(frame).Any(IsRowForm),
                "Dismissing a pending save let a second editor share its result");
            gate = wire.HomeGate; wire.HomeGate = null;
            gate.SetResult(Reply(RowProblem("validation_failed", 422, "invalid", "title is blank"), HttpStatusCode.UnprocessableEntity));
            await Until(() => !vm.IsSavingHomeSections && vm.CanEditHomeSections && vm.HomeSections.Single().Title == "Saved Home fixture");

            // A server failure may still have saved: the form closes and the page says it, as before.
            wire.HomeGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            (editingRow, editForm) = await EditAsync("Unanswered Home edit");
            Click(Buttons(editForm).Single(button => Equals(button.Content, "Save")));
            await Until(() => wire.HomeWrites == writes + 3);
            gate = wire.HomeGate; wire.HomeGate = null;
            gate.SetResult(Reply(RowProblem("dependency_unavailable", 503, "unavailable", "Fixture outage"), HttpStatusCode.ServiceUnavailable));
            await editingRow;
            await Until(() => !vm.IsSavingHomeSections && vm.CanEditHomeSections);
            Check(!Popups(frame).Any(IsRowForm) && vm.ErrorMessage?.StartsWith("Could not save your rows: ") == true,
                "A server failure did not close the form with the page's save-failed text: " + vm.ErrorMessage);
            Program.Log("PASS actual Edit row refusal/cancel/closed-while-saving roll back; a server failure closes the form as before");

            await QueuedHomeRowRefusalsAsync(vm, wire);

            // A refused hero gives the banner back to the row that had it.
            wire.HeroRows = true; wire.SavedHomeOverrides = [];
            await vm.LoadHomeSectionsCommand.ExecuteAsync(null);
            await Until(() => vm.CanEditHomeSections && vm.HomeSections.Count == 2);
            Check(vm.HomeSections[0].Featured && !vm.HomeSections[1].Featured, "The two-row page did not start with the first row as its hero");
            wire.HomeProblem = RowProblem("validation_failed", 422, "invalid", "title is blank");
            vm.AddHomeSection(new SettingsSectionEntry { Id = "home-refused", Title = "Refused hero", SectionType = "recently_added", Featured = true, ItemLimit = 20, IsCustom = true, Customized = true });
            var refusal = await vm.SaveHomeRowAsync(null);
            Check(refusal == RefusedText && vm.HomeSections.Select(row => row.Id).SequenceEqual(["home-fixture", "home-second"])
                && vm.HomeSections[0].Featured && !vm.HomeSections[1].Featured, "A refused hero row kept the banner or its place: " + refusal
                    + " rows=" + string.Join(",", vm.HomeSections.Select(row => $"{row.Id}:{row.Featured}")));
            Program.Log("PASS a refused hero row leaves the page's hero as it was");
        }
        finally
        {
            wire.HomeProblem = null; wire.HomeGate = null; wire.HomeRecipes = null; wire.HeroRows = false; wire.HomeServerRow = false; wire.SavedHomeOverrides = [];
            settings.InvalidateRecipeCatalog();
        }

        static bool IsRowForm(DependencyObject node) => All<Grid>(node).Any(grid => grid.Name == "HomeRowForm");
        static bool IsSmartRowCard(Button button) => All<TextBlock>(button).Any(text => text.Text.Contains("Smart", StringComparison.OrdinalIgnoreCase));
    }

    private static async Task QueuedHomeRowRefusalsAsync(SettingsViewModel vm, State wire)
    {
        var problem = RowProblem("validation_failed", 422, "invalid", "title is blank");
        async Task RefuseAfterAsync(Action<SettingsSectionEntry> change, HttpResponseMessage firstReply)
        {
            var row = vm.HomeSections.Single();
            var writes = wire.HomeWrites;
            var gate = wire.HomeGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            change(row);
            var first = vm.SaveHomeSectionsCommand.ExecuteAsync(row.Id);
            await Until(() => wire.HomeWrites == writes + 1);
            vm.AddHomeSection(new SettingsSectionEntry { Id = "queued", Title = "Queued", SectionType = "recently_added", IsCustom = true, ItemLimit = 20 });
            var dialog = vm.SaveHomeRowAsync(null);
            Check(!vm.CanEditHomeSections && !dialog.IsCompleted, "The queued dialog did not hold the edit lock");
            wire.HomeGate = null; wire.HomeProblem = problem;
            gate.SetResult(firstReply);
            await first;
            var refusal = await dialog;
            wire.HomeProblem = null;
            Check(wire.HomeWrites == writes + 2 && refusal == RefusedText && vm.CanEditHomeSections && vm.HomeSections.Single().Id == row.Id,
                "A queued dialog did not receive its own refusal or left the rejected draft on the page");
        }

        // The first write landed but the answer was lost. The later 422 says nothing about that write.
        wire.HomeHidden = false; wire.SavedHomeOverrides = [];
        await vm.LoadHomeSectionsCommand.ExecuteAsync(null);
        var revision = vm.HomeRowsRevision;
        wire.HomeHidden = true;
        await RefuseAfterAsync(vm.ToggleSectionVisibility, Reply(RowProblem("dependency_unavailable", 503, "unavailable", "Fixture outage"), HttpStatusCode.ServiceUnavailable));
        Check(vm.HomeRowsRevision > revision && vm.HomeSections.Single().Hidden, "A final refusal suppressed reconciliation of an uncertain toggle");

        // Both writes were refused. The next whole-page save must keep only the already confirmed removal.
        wire.HomeServerRow = true; wire.HomeHidden = false;
        wire.SavedHomeOverrides = [JsonSerializer.SerializeToElement(new { id = "ov-gone", section_id = "gone", removed = true })];
        await vm.LoadHomeSectionsCommand.ExecuteAsync(null);
        await RefuseAfterAsync(vm.RemoveSection, Reply(problem, HttpStatusCode.UnprocessableEntity));
        var restored = vm.HomeSections.Single();
        vm.ToggleSectionVisibility(restored);
        await vm.SaveHomeSectionsCommand.ExecuteAsync(restored.Id);
        var sent = wire.HomePayload!.Value.GetProperty("overrides").EnumerateArray().ToList();
        Check(sent.Count == 2 && sent.Any(row => row.GetProperty("section_id").GetString() == restored.Id && row.GetProperty("hidden").GetBoolean()
                && (!row.TryGetProperty("removed", out var removed) || !removed.GetBoolean()))
            && sent.Any(row => row.GetProperty("section_id").GetString() == "gone" && row.GetProperty("removed").GetBoolean()),
            "Rollback lost a saved removal or left the restored row marked for deletion: " + wire.HomePayload);
    }
}
