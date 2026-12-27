using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using SiloPlayer.Views.Admin;
using F = AdminAppearanceFixture;

/// <summary>
/// The Custom overlays group of Admin Appearance through the real page and shell (official CustomOverlaysManager.tsx,
/// #6447): the loading line, the rows in place, position and default-on edits under their entity tags, a refusal,
/// the delete confirmation, a failed read with Retry, the empty box, the older server and the three widths.
/// </summary>
internal static class AdminCustomOverlaysNativeFixture
{
    private const string Position = "AppearanceCustomOverlayPosition-";
    private const string Show = "AppearanceCustomOverlayShow-";
    private const string Delete = "AppearanceCustomOverlayDelete-";
    private const string Row = "AppearanceCustomOverlayRow-";

    internal static async Task RunAsync(Window window)
    {
        await using var host = new AdminAppearanceFixtureHost(window);
        var server = host.Server;
        server.ManifestRevision = 38;
        server.OffersCustomOverlays = true;
        server.Images.Add((AdminAppearanceFixtureServer.ImageRef(0), "Synthetic logo"));
        server.CustomOverlays.AddRange(
        [
            new() { Slug = "imdb-top-250", Name = "IMDb Top 250", ManagedBy = "kometa", Count = 250, Description = "The 250 highest rated films, kept in sync every night." },
            new() { Slug = "staff-picks", Name = "Staff picks", Count = 1, Position = "bottom-right" },
            new() { Slug = "family-night", Name = "Family night", Source = "collection", Count = 1200, Enabled = false, Position = "left-edge", LastErrorCode = "collection_deleted" },
            new() { Slug = "long-name", Name = "A very long overlay name that has to wrap inside its row without pushing", ManagedBy = "an-external-tool-with-a-long-name", Count = 20000,
                Description = "A long description that wraps under the name and keeps the controls where they are at every width of the window." },
        ]);
        server.CustomOverlayReadGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(1440, 1000));
        var page = await host.OpenAsync();
        var controller = page.Controller!;
        var scroller = (ScrollViewer)page.ScrollContent.Parent;
        var failures = new List<string>();
        controller.CustomOverlayFailed += failures.Add;

        // Loading: the group is there with its heading, sentence and loading line.
        await F.Until(() => F.Shown(page, "AppearanceCustomOverlaysLoading"), "loading line while the list is read");
        var group = F.Find<FrameworkElement>(page, "AppearanceCustomOverlays");
        F.Check(F.Texts(group).Contains("Custom overlays") && F.Texts(group).Contains("Loading custom overlays…"), "official heading and loading text");
        F.Check(!F.Shown(page, "AppearanceCustomOverlaysList") && !F.Shown(page, "AppearanceCustomOverlaysEmpty") && !F.Shown(page, "AppearanceCustomOverlaysError"),
            "neither rows, empty box nor error while loading");
        var sentence = string.Concat(F.Find<TextBlock>(page, "AppearanceCustomOverlaysDescription").Inlines.OfType<Microsoft.UI.Xaml.Documents.Run>().Select(run => run.Text));
        F.Check(sentence == "Manage custom poster badges defined through the v2 API with an admin:overlays API key, backed by explicit title lists or collections and often kept in sync by external tools such as Kometa.",
            "official description");
        await BringAsync(group);
        await MediaParityNativeFixture.CaptureAsync(host.Outer, "custom-overlays-loading-1440.png");
        var library = F.Find<FrameworkElement>(page, "AppearanceOverlayLibrary");
        var before = (Group: Bounds(page, group), Library: Bounds(page, library), Sentence: Bounds(page, F.Find<FrameworkElement>(page, "AppearanceCustomOverlaysDescription")));

        server.CustomOverlayReadGate.SetResult();
        server.CustomOverlayReadGate = null;
        await F.Until(() => F.Shown(page, Delete + "long-name"), "rows rendered");
        await Task.Delay(150);
        F.Check(Same(before.Group.Y, Bounds(page, group).Y) && Same(before.Group.Width, Bounds(page, group).Width) && Same(before.Library.Y, Bounds(page, library).Y)
            && Same(before.Sentence.Y, Bounds(page, F.Find<FrameworkElement>(page, "AppearanceCustomOverlaysDescription")).Y), "the list arrives without moving what was shown");
        var titles = F.Find<FrameworkElement>(page, "AppearanceTitleArt");
        F.Check(Bounds(page, library).Y < Bounds(page, group).Y && Bounds(page, group).Bottom <= Bounds(page, titles).Y + 1, "the group sits between Badge images and Title pages");
        var texts = F.Texts(group).ToHashSet();
        F.Check(new[] { "IMDb Top 250", "API · kometa", "250 titles", "API · Explicit items", "1 title", "Collection", $"{1200:N0} titles", "Backing collection was deleted." }.All(texts.Contains),
            "names, source pills, title counts and the deleted-collection line");
        F.Check(!F.Shown(page, "AppearanceCustomOverlayStatus-staff-picks") && F.Shown(page, "AppearanceCustomOverlayStatus-family-night"), "only the broken overlay shows its error");
        F.Check(Box(page, "family-night").SelectedItem is ComboBoxItem { Content: "Left Edge" } && !Switch(page, "family-night").IsOn && Switch(page, "staff-picks").IsOn, "controls show the stored defaults");
        F.Check(AutomationProperties.GetName(Box(page, "staff-picks")) == "Staff picks position" && AutomationProperties.GetName(Switch(page, "staff-picks")) == "Show Staff picks"
            && AutomationProperties.GetName(F.Find<Button>(page, Delete + "staff-picks")) == "Delete Staff picks", "official control names");
        F.Check(controller.State.DirtyKeys.Count == 0 && server.CustomOverlayWrites.Count == 0, "showing the list writes nothing and stages nothing");
        CheckRows(page, 1440);
        await BringAsync(group);
        await MediaParityNativeFixture.CaptureAsync(host.Outer, "custom-overlays-list-1440.png");

        // A position: sent at once under the row's tag, every row control waiting, the row kept in place.
        var rowBefore = F.Find<Border>(page, Row + "staff-picks");
        var offset = scroller.VerticalOffset;
        server.CustomOverlayWriteGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var box = Box(page, "staff-picks");
        box.Focus(FocusState.Keyboard);
        box.SelectedItem = box.Items.Cast<ComboBoxItem>().Single(item => item.Tag as string == "top-left");
        await F.Until(() => server.CustomOverlayWrites.Count == 1, "position change sent");
        await F.Until(() => !Box(page, "imdb-top-250").IsEnabled && !Switch(page, "family-night").IsEnabled && !F.Find<Button>(page, Delete + "staff-picks").IsEnabled,
            "every row control waits for the pending edit");
        F.Check(box.SelectedItem is ComboBoxItem { Tag: "top-left" }, "the pending choice stays shown");
        F.Check(server.CustomOverlayWrites[0] == "PATCH staff-picks \"staff-picks-1\" {\"default_position\":\"top-left\"}", "only the position is sent, under the row's tag");
        await MediaParityNativeFixture.CaptureAsync(host.Outer, "custom-overlays-saving-1440.png");
        Release(server);
        await F.Until(() => controller.State.CustomOverlays.PendingSlug == null && box.IsEnabled, "position saved");
        F.Check(ReferenceEquals(rowBefore, F.Find<Border>(page, Row + "staff-picks")) && Same(offset, scroller.VerticalOffset), "the row is updated in place and the page does not move");
        F.Check(ReferenceEquals(FocusManager.GetFocusedElement(page.XamlRoot), box), "the edited control keeps the keyboard focus");

        // Default-on, under the new tag.
        var toggle = Switch(page, "staff-picks");
        toggle.Focus(FocusState.Keyboard);
        toggle.IsOn = false;
        await F.Until(() => server.CustomOverlayWrites.Count == 2 && controller.State.CustomOverlays.PendingSlug == null && toggle.IsEnabled, "default-on change saved");
        F.Check(server.CustomOverlayWrites[1] == "PATCH staff-picks \"staff-picks-2\" {\"default_enabled\":false}" && !toggle.IsOn, "only the switch is sent, under the answered tag");
        F.Check(ReferenceEquals(FocusManager.GetFocusedElement(page.XamlRoot), toggle), "the switch keeps the keyboard focus");

        // A refusal: the server's words, the stored value again, the list re-read.
        server.RefuseCustomOverlayWrite = true;
        var reads = server.CustomOverlayReads;
        toggle.IsOn = true;
        await F.Until(() => failures.Count == 1 && server.CustomOverlayReads > reads && controller.State.CustomOverlays.PendingSlug == null, "refused change read again");
        await F.Until(() => !toggle.IsOn && toggle.IsEnabled, "the switch returns to the stored value");
        F.Check(failures[0] == "The resource changed.", "the refusal says the server's words");
        server.RefuseCustomOverlayWrite = false;

        // Delete: confirmation, Cancel, then a delete that keeps the dialog busy until the server answers.
        var writes = server.CustomOverlayWrites.Count;
        await F.Click(page, Delete + "staff-picks");
        await F.Until(() => F.Field(page, "_dialog") is ContentDialog { IsLoaded: true }, "delete confirmation");
        var dialog = (ContentDialog)F.Field(page, "_dialog")!;
        F.Check(dialog.Title?.ToString() == "Delete “Staff picks”?" && F.Texts(dialog).Contains("This removes the custom overlay and its badge assignments from all cards. Uploaded images stay in the image library."),
            "official confirmation title and body");
        await Task.Delay(250);
        await MediaParityNativeFixture.CaptureAsync(dialog, "custom-overlays-delete-1440.png");
        F.Invoke(F.Find<Button>(dialog, "AppearanceCustomOverlayDeleteCancel"));
        await F.Until(() => F.Field(page, "_dialog") == null, "Cancel closes the dialog");
        F.Check(server.CustomOverlayWrites.Count == writes && F.Shown(page, Delete + "staff-picks"), "Cancel deletes nothing");
        offset = scroller.VerticalOffset;
        await F.Click(page, Delete + "staff-picks");
        await F.Until(() => F.Field(page, "_dialog") is ContentDialog { IsLoaded: true }, "second delete confirmation");
        dialog = (ContentDialog)F.Field(page, "_dialog")!;
        server.CustomOverlayWriteGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var confirm = F.Find<Button>(dialog, "AppearanceCustomOverlayDeleteConfirm");
        F.Invoke(confirm);
        await F.Until(() => server.CustomOverlayWrites.Count == writes + 1, "delete sent");
        await F.Until(() => !confirm.IsEnabled && ReferenceEquals(F.Field(page, "_dialog"), dialog), "the dialog waits with its button busy");
        F.Check(server.CustomOverlayWrites[^1] == "DELETE staff-picks \"staff-picks-3\" ", "delete is guarded by the row's tag");
        var cancel = F.Find<Button>(dialog, "AppearanceCustomOverlayDeleteCancel");
        F.Check(!cancel.IsEnabled && !cancel.Focus(FocusState.Keyboard), "Cancel is disabled and cannot take focus after sending the delete");
        // Exercise the same Closing guard as Escape, without going through the page's forced teardown.
        var blocked = false;
        dialog.Closing += (_, args) => blocked = args.Cancel;
        dialog.Hide();
        await F.Until(() => blocked, "dismissal is refused while deletion is pending");
        await Task.Delay(250);
        F.Check(dialog.IsLoaded && ReferenceEquals(F.Field(page, "_dialog"), dialog), "the pending delete stays visible");
        await MediaParityNativeFixture.CaptureAsync(dialog, "custom-overlays-deleting-1440.png");
        Release(server);
        await F.Until(() => F.Field(page, "_dialog") == null && !F.Has(page, Delete + "staff-picks"), "deleted row gone and dialog closed");
        F.Check(F.Has(page, Delete + "family-night") && ReferenceEquals(F.Find<Border>(page, Row + "imdb-top-250").Parent, F.Find<Border>(page, Row + "long-name").Parent), "the other rows stay");

        foreach (var width in new[] { 800, 420 })
        {
            window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(width, 1000));
            await Task.Delay(300);
            await BringAsync(group);
            CheckRows(page, width);
            await MediaParityNativeFixture.CaptureAsync(host.Outer, $"custom-overlays-list-{width}.png");
        }

        // A failed read: the error box in place of the rows, with Retry.
        server.FailCustomOverlayRead = true;
        await controller.RetryCustomOverlaysAsync();
        await F.Until(() => F.Shown(page, "AppearanceCustomOverlaysError") && !F.Shown(page, "AppearanceCustomOverlaysList"), "error box in place of the rows");
        F.Check(F.Find<TextBlock>(page, "AppearanceCustomOverlaysError").Text == "Something went wrong while loading it. Try again in a moment.", "official error text");
        await BringAsync(group);
        await MediaParityNativeFixture.CaptureAsync(host.Outer, "custom-overlays-error-420.png");
        window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(1440, 1000));
        await Task.Delay(300);
        await BringAsync(group);
        await MediaParityNativeFixture.CaptureAsync(host.Outer, "custom-overlays-error-1440.png");
        server.FailCustomOverlayRead = false;
        await F.Click(page, "AppearanceCustomOverlaysRetry");
        await F.Until(() => F.Shown(page, "AppearanceCustomOverlaysList") && !F.Shown(page, "AppearanceCustomOverlaysError"), "Retry brings the rows back");

        // Empty.
        server.CustomOverlays.Clear();
        await controller.RetryCustomOverlaysAsync();
        await F.Until(() => F.Shown(page, "AppearanceCustomOverlaysEmpty") && !F.Shown(page, "AppearanceCustomOverlaysList"), "empty box");
        F.Check(F.Find<TextBlock>(page, "AppearanceCustomOverlaysEmpty").Text == "No custom overlays yet. Define them over the v2 API or connect a third-party overlay tool with an admin:overlays API key.",
            "official empty text");
        await BringAsync(group);
        await MediaParityNativeFixture.CaptureAsync(host.Outer, "custom-overlays-empty-1440.png");

        // A server without the feature: no group and no request.
        server.OffersCustomOverlays = false;
        reads = server.CustomOverlayReads;
        await controller.ReloadAsync();
        await F.Until(() => !controller.State.CustomOverlays.Supported && !F.Shown(page, "AppearanceCustomOverlays"), "an older server shows no group");
        F.Check(server.CustomOverlayReads == reads && F.Shown(page, "AppearanceTitleArt"), "and is never asked for the list");

        // The app's card overlay configuration is read again once the page is left, not while it is shown.
        server.OffersCustomOverlays = true;
        var pending = new SyntheticCustomOverlay { Slug = "pending", Name = "Pending" };
        server.CustomOverlays.Add(pending);
        await controller.ReloadAsync();
        await F.Until(() => F.Shown(page, Show + pending.Slug), "overlay ready for a final edit");
        server.CustomOverlayWriteGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        writes = server.CustomOverlayWrites.Count;
        var configReads = server.OverlayConfigReads;
        Switch(page, pending.Slug).IsOn = false;
        await F.Until(() => server.CustomOverlayWrites.Count == writes + 1, "final edit sent");
        await Task.Delay(200);
        F.Check(server.OverlayConfigReads == configReads, "no configuration read while the page stays");
        page.SuspendAdminPage();
        await Task.Delay(200);
        F.Check(server.OverlayConfigReads == configReads && pending.Enabled, "leaving waits for the sent edit before reloading");
        Release(server);
        await F.Until(() => server.OverlayConfigReads > configReads, "leaving after an edit reads the card overlay configuration again");
        F.Check(!pending.Enabled && server.CustomOverlayWrites.Count == writes + 1, "the edit finished once despite page disposal");
    }

    private static ComboBox Box(AdminAppearanceSettingsPage page, string slug) => F.Find<ComboBox>(page, Position + slug);
    private static ToggleSwitch Switch(AdminAppearanceSettingsPage page, string slug) => F.Find<ToggleSwitch>(page, Show + slug);

    private static void Release(AdminAppearanceFixtureServer server)
    {
        var gate = server.CustomOverlayWriteGate!;
        server.CustomOverlayWriteGate = null;
        gate.SetResult();
    }

    private static Windows.Foundation.Rect Bounds(AdminAppearanceSettingsPage page, FrameworkElement element) =>
        element.TransformToVisual(page.ScrollContent).TransformBounds(new(0, 0, element.ActualWidth, element.ActualHeight));

    private static bool Same(double first, double second) => Math.Abs(first - second) < 1;

    private static async Task BringAsync(FrameworkElement element)
    {
        element.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false, VerticalAlignmentRatio = 0 });
        await Task.Delay(250);
    }

    /// <summary>Each row's controls sit beside its text, or under it in a narrow window, and stay inside the list.</summary>
    private static void CheckRows(AdminAppearanceSettingsPage page, int width)
    {
        // The official sm breakpoint is the window's, in effective pixels.
        var stacked = page.XamlRoot.Size.Width < 640;
        var list = Bounds(page, F.Find<FrameworkElement>(page, "AppearanceCustomOverlaysList"));
        foreach (var slug in F.Descendants(page).OfType<Border>().Select(F.Id).Where(id => id.StartsWith(Row, StringComparison.Ordinal)).Select(id => id[Row.Length..]))
        {
            var name = Bounds(page, F.Find<FrameworkElement>(page, "AppearanceCustomOverlayName-" + slug));
            var select = Bounds(page, Box(page, slug));
            var delete = Bounds(page, F.Find<Button>(page, Delete + slug));
            F.Check(delete.Right <= list.Right + 0.5 && name.Left >= list.Left && name.Right <= list.Right + 0.5 && select.Width >= 143,
                $"{width}: {slug} stays inside the list");
            F.Check(stacked ? select.Top >= name.Bottom && Same(select.Left, name.Left) : select.Left >= name.Right && delete.Right > list.Right - 24,
                $"{width}: {slug} keeps its controls {(stacked ? "under" : "beside")} the text");
        }
    }
}
