using CommunityToolkit.Mvvm.Messaging;
using SiloPlayer.Messaging;
using System.Net;
using System.Reflection;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Services;
using SiloPlayer.Controls;
using SiloPlayer.Services;
using SiloPlayer.Views.Dialogs;

internal static class MediaToolsDialogsNativeFixture
{
    internal static async Task RunAsync(StackPanel parent)
    {
        var slot = typeof(SiloPlayer.App).GetField("_services", BindingFlags.NonPublic | BindingFlags.Static)!; var original = (IServiceProvider)slot.GetValue(null)!;
        using var wire = new Wire(); using var http = new HttpClient(wire); var client = new SiloApiClient(http); client.SetBaseUrl("https://media-tools-fixture.invalid");
        using var auth = new AuthService(client, new AuthApi(client)); auth.SetCurrentUser(new() { Id = "fixture", Role = "admin" });
        var toast = new ToastService();
        slot.SetValue(null, new Services(original, client, auth, toast));
        WeakReferenceMessenger.Default.Register<Wire, MediaSurfaceChanged>(wire, static (recipient, message) => recipient.Notices.Add(message));
        var window = new Window { Content = new Grid { Background = (Brush)Application.Current.Resources["AppBackgroundBrush"] } }; var owner = (Grid)window.Content;
        var toasts = new ToastContainer();
        owner.Children.Add(toasts);
        toast.Register(toasts, owner.DispatcherQueue);
        try
        {
            window.AppWindow.Move(new Windows.Graphics.PointInt32(-20000, -20000)); window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(1100, 900)); window.AppWindow.Show(false); await Task.Delay(120);
            await MarkersAsync(owner, wire);
            await MarkerVersionPickerNativeFixture.RunAsync(owner, slot, original);
            await SeekAsync(owner, wire);
            await DetectAsync(owner, wire);
            await SplitAsync(owner, wire);
            await LargeSplitAsync(owner, wire);
            await GuttersAsync(owner, window, wire, client, auth, slot, original);
            await ReorderedMetadataAsync(owner, wire, "season", "wide");
            await ResetRefusalAsync(owner, wire, toasts);
            using (var navigation = new CancellationTokenSource())
            {
                var abandoned = new MarkerEditorDialog("fixture") { XamlRoot = owner.XamlRoot }; abandoned.BindNavigation(navigation.Token); var abandonedShowing = abandoned.ShowAsync(); await Task.Delay(100); var writesBefore = wire.Writes.Count;
                navigation.Cancel(); await Until(() => abandonedShowing.Status != Windows.Foundation.AsyncStatus.Started); await abandonedShowing; Check(wire.Writes.Count == writesBefore, "Navigation cancellation writes or retains the old marker editor");
            }
            window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(460, 740)); await Task.Delay(100);
            await ReorderedMetadataAsync(owner, wire, "episode", "narrow");
            foreach (var dialog in new ItemScopedDialog[] { new MarkerEditorDialog("fixture"), new SeekPreviewsDialog("fixture", new Dictionary<string, string>()), new RedetectMarkersDialog("fixture", true), new SplitVersionsDialog(new MediaItemDetail { ContentId = "fixture", Title = "Fixture movie", Type = "movie" }, 1) })
            {
                dialog.XamlRoot = owner.XamlRoot; var showing = dialog.ShowAsync(); await Task.Delay(150); dialog.UpdateLayout();
                try
                {
                    var background = Descendants<Border>(dialog).Single(border => border.Name == "BackgroundElement");
                    Program.Log("TRACE " + dialog.GetType().Name + " narrow=" + background.ActualWidth + "x" + background.ActualHeight);
                    Check(background.ActualWidth <= 428.5 && background.ActualHeight <= 676.5, dialog.GetType().Name + " escapes the narrow viewport margin");
                    if (dialog is SplitVersionsDialog) Check(background.ActualHeight <= 629.5, "Split shell exceeds the current85vh bound");
                    var close = Descendants<Button>(dialog).Single(button => button.Name == "CloseButton"); var top = close.TransformToVisual(background).TransformPoint(new Windows.Foundation.Point());
                    Check(top.Y >= 0 && top.Y + close.ActualHeight <= background.ActualHeight + 1, "Narrow media tool footer is clipped");
                    Invoke(close); await showing;
                }
                finally { dialog.Hide(); await showing; }
            }
            var revoked = new MarkerEditorDialog("fixture") { XamlRoot = owner.XamlRoot }; var revokedShowing = revoked.ShowAsync();
            await Until(() => revoked.IsPrimaryButtonEnabled && Descendants<Button>(revoked).Any(button => button.Name == "PrimaryButton" && button.IsLoaded && button.IsEnabled));
            var count = wire.Writes.Count; var noticesBeforeRevocation = wire.Notices.Count; auth.SetCurrentUser(new() { Id = "fixture", Role = "user" });
            Invoke(Descendants<Button>(revoked).Single(button => button.Name == "PrimaryButton")); await Task.Delay(100); Check(wire.Writes.Count == count && wire.Notices.Count == noticesBeforeRevocation, "Revoked marker permission wrote or invalidated remotely"); revoked.Hide(); await revokedShowing;
            Program.Log("PASS: actual media tools load current contracts, gate pending commands, preview before split, invalidate stale plans, and retain visible narrow footers without live API writes.");
        }
        finally { toast.Unregister(); WeakReferenceMessenger.Default.UnregisterAll(wire); slot.SetValue(null, original); window.Close(); }
    }
    private static async Task MarkersAsync(FrameworkElement owner, Wire wire)
    {
        var unchanged = new MarkerEditorDialog("fixture") { XamlRoot = owner.XamlRoot }; var showing = unchanged.ShowAsync();
        await Until(() => unchanged.IsPrimaryButtonEnabled && Descendants<Button>(unchanged).Any(button => button.Name == "PrimaryButton" && button.IsLoaded && button.IsEnabled));
        Invoke(Descendants<Button>(unchanged).Single(button => button.Name == "PrimaryButton")); await Until(() => showing.Status != Windows.Foundation.AsyncStatus.Started); await showing;
        Check(wire.Writes.Count == 0, "Untouched marker dialog resaves detected markers");
        Check(wire.Notices.Count == 0, "Unchanged markers invalidated playback snapshots");
        wire.MarkerHistoryPath = null;
        var dialog = new MarkerEditorDialog("fixture") { XamlRoot = owner.XamlRoot }; showing = dialog.ShowAsync();
        try
        {
            var status = (TextBlock)typeof(ItemScopedDialog).GetField("Status", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(dialog)!;
            // Loading both the selected version and its history crosses the dispatcher.
            // Require a fresh read for this dialog before checking its rendered identity.
            await Until(() => wire.MarkerHistoryPath != null &&
                Descendants<TextBlock>(dialog).Any(text => text.Text.Contains("9007199254740993")));
            Check(status.Text.Length == 0 && status.Visibility == Visibility.Collapsed, "A ready marker dialog still reserves an empty status row");
            Check(wire.MarkerHistoryPath == "/api/v2/admin/markers/files/9007199254740993/history" &&
                Descendants<TextBlock>(dialog).Any(text => text.Text.Contains("9007199254740993")), "The displayed version and its history must preserve the exact file ID.");
            Check(Descendants<TextBlock>(dialog).Any(text => text.Text.Contains(", ") && text.Text.Contains("Oct") && !text.Text.Contains("2026")), "Marker history omits the current short-date/time presentation");
            var surface = Descendants<Border>(dialog).Single(border => border.Name == "BackgroundElement");
            var cancel = Descendants<Button>(dialog).Single(button => button.Name == "CloseButton");
            var save = Descendants<Button>(dialog).Single(button => button.Name == "PrimaryButton");
            Check(cancel.TransformToVisual(surface).TransformPoint(new Windows.Foundation.Point()).X < save.TransformToVisual(surface).TransformPoint(new Windows.Foundation.Point()).X, "Marker footer must place Cancel before Save");
            var start = Descendants<TextBox>(dialog).First(input => Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(input) == "Intro start");
            Check(start.Text == "1:30", "Marker times are not initialized from start_seconds"); start.Text = "1:31";
            wire.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously); Invoke(Descendants<Button>(dialog).Single(button => button.Name == "PrimaryButton")); await Until(() => wire.Writes.Count == 1);
            Check(!start.IsEnabled && !Descendants<Button>(dialog).Single(button => button.Name == "CloseButton").IsEnabled, "Pending marker mutation leaves dismiss/edit controls enabled");
            Check(wire.Writes.Single().Path == "/api/v2/markers/files/9007199254740993", "Title lookup must save the exact displayed file, including IDs beyond double precision.");
            var body = wire.Writes.Last().Body; Check(body.GetProperty("intro").GetProperty("start_seconds").GetDouble() == 91, "Edited marker did not use current contract"); Check(!body.TryGetProperty("credits", out _), "Unchanged absent marker is overwritten");
            wire.Gate.SetResult(); await Until(() => showing.Status != Windows.Foundation.AsyncStatus.Started); await showing; Check(dialog.HasSaved, "Saved marker response is not recorded");
            Check(wire.Notices.Count == 1 && wire.Notices[0].Kind == MediaSurfaceChangeKind.ItemMetadataRefreshed && wire.Notices[0].ContentId == "fixture", "Saved markers did not invalidate watch snapshots exactly once");
        }
        finally { wire.Gate?.TrySetResult(); wire.Gate = null; dialog.Hide(); await showing; }
    }
    private static async Task SeekAsync(FrameworkElement owner, Wire wire)
    {
        wire.SeekOff = true; var dialog = new SeekPreviewsDialog("fixture", new Dictionary<string, string> { ["1"] = "Fixture.mkv" }) { XamlRoot = owner.XamlRoot }; var showing = dialog.ShowAsync(); await Task.Delay(130);
        try { Check(!dialog.IsPrimaryButtonEnabled, "Off-library seek previews can regenerate"); Check(Descendants<TextBlock>(dialog).Any(text => text.Text == "Off for this library"), "Off seek state is omitted"); }
        finally { dialog.Hide(); await showing; wire.SeekOff = false; }
        dialog = new SeekPreviewsDialog("fixture", new Dictionary<string, string> { ["1"] = "Fixture.mkv" }) { XamlRoot = owner.XamlRoot }; showing = dialog.ShowAsync(); await Task.Delay(130);
        try { Check(dialog.IsPrimaryButtonEnabled, "Ready seek previews cannot regenerate"); Invoke(Descendants<Button>(dialog).Single(button => button.Name == "PrimaryButton")); await Until(() => wire.Writes.Any(write => write.Path.EndsWith("/trickplay/regenerate"))); Check(showing.Status == Windows.Foundation.AsyncStatus.Started, "Seek regeneration unexpectedly closes dialog"); }
        finally { dialog.Hide(); await showing; }
        await SeekSidecarsAsync(owner, wire);
    }
    // Imported seek previews (official #6098): each sidecar status and source a file row can carry.
    private static async Task SeekSidecarsAsync(FrameworkElement owner, Wire wire)
    {
        wire.SeekSidecars = true;
        var names = new[] { "Generated", "Trickplay", "Bif", "Awaiting", "Stale", "Invalid", "Retrying", "Kept" }
            .Select((name, index) => (Id: (index + 1).ToString(), Name: $"Fixture.{name}.mkv")).ToDictionary(file => file.Id, file => file.Name);
        var dialog = new SeekPreviewsDialog("fixture", names) { XamlRoot = owner.XamlRoot }; var showing = dialog.ShowAsync();
        try
        {
            await Until(() => Descendants<TextBlock>(dialog).Any(text => text.Text == "Fixture.Kept.mkv"));
            await Task.Delay(300); dialog.UpdateLayout();
            var texts = Descendants<TextBlock>(dialog).Select(text => text.Text).ToList();
            foreach (var label in new[] { "Awaiting sidecar", "Sidecar stale", "Invalid sidecar", "Retrying after 2 failures" })
                Check(texts.Contains(label), "Seek previews omit the state " + label);
            foreach (var ending in new[] { "Generated", "Sidecar (.trickplay)", "Sidecar (.bif)", "Sidecar (.trickplay) · Sidecar stale" })
                Check(texts.Any(text => text.StartsWith("720 previews · 320 px every 10 s · ", StringComparison.Ordinal) && text.Contains("· " + ending, StringComparison.Ordinal)),
                    "Seek previews omit the summary ending " + ending);
            Check(texts.Contains("Invalid sidecar"), "A failed generation hides why the sidecar was refused");
            Check(texts.Count(text => text == "Awaiting sidecar") == 1, "A parked file repeats its sidecar status in the summary");
            await MediaParityNativeFixture.CaptureAsync(dialog, "seek-previews-sidecars.png");
            var scroller = Descendants<ScrollViewer>(dialog).Single(viewer => viewer.MaxHeight == 320);
            scroller.ChangeView(null, scroller.ScrollableHeight, null, true); await Task.Delay(300); dialog.UpdateLayout();
            await MediaParityNativeFixture.CaptureAsync(dialog, "seek-previews-sidecars-end.png");
        }
        finally { dialog.Hide(); await showing; wire.SeekSidecars = false; }
    }
    private static async Task DetectAsync(FrameworkElement owner, Wire wire)
    {
        var dialog = new RedetectMarkersDialog("fixture", true) { XamlRoot = owner.XamlRoot }; var showing = dialog.ShowAsync(); await Task.Delay(130);
        try
        {
            Button Choice(string name) => Descendants<Button>(dialog).Single(button => Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(button) == name);
            Check(!Choice("Intro").IsEnabled && Choice("Credits").IsEnabled && !Choice("Intro and credits").IsEnabled, "Explicit off detection setting is ignored");
            var noticesBefore = wire.Notices.Count;
            Invoke(Choice("Credits")); await Until(() => showing.Status != Windows.Foundation.AsyncStatus.Started); await showing;
            Check(wire.Writes.Last().Body.GetProperty("kind").GetString() == "credits", "Detection kind changes during submission");
            Check(wire.Notices.Count == noticesBefore + 1 && wire.Notices.Last().Kind == MediaSurfaceChangeKind.ItemMetadataRefreshed, "Accepted redetection did not retire old watch snapshots");
        }
        finally { dialog.Hide(); await showing; }
    }
    private static async Task SplitAsync(FrameworkElement owner, Wire wire)
    {
        var dialog = new SplitVersionsDialog(new MediaItemDetail { ContentId = "fixture", Title = "Fixture movie", Type = "movie" }, 1) { XamlRoot = owner.XamlRoot }; var showing = dialog.ShowAsync(); await Task.Delay(130);
        try
        {
            Check(Descendants<TextBlock>(dialog).Any(text => text.Text == "Fixture movie   Movie"), "Split summary shows the raw API type instead of its label (official e2037e02d)");
            await MediaParityNativeFixture.CaptureAsync((FrameworkElement)dialog.Content, "split-summary-type-label.png");
            var first = Descendants<CheckBox>(dialog).First(check => Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(check) == "Select /folder/A.mkv"); first.IsChecked = true;
            var unmatched = Descendants<CheckBox>(dialog).Single(check => check.Content as string == "Detach as unmatched (identify later)"); unmatched.IsChecked = true;
            Check(!dialog.IsPrimaryButtonEnabled, "Split can commit before dry-run preview"); await Until(() => dialog.IsPrimaryButtonEnabled);
            var preview = wire.Writes.Last(); Check(preview.Body.GetProperty("dry_run").GetBoolean() && preview.Body.GetProperty("file_ids").GetArrayLength() == 1, "Split preview uses an invalid file set");
            first.IsChecked = false; Check(!dialog.IsPrimaryButtonEnabled, "Changing the split plan retains a valid old preview"); first.IsChecked = true; await Until(() => dialog.IsPrimaryButtonEnabled);
            var second = Descendants<CheckBox>(dialog).First(check => Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(check) == "Select /folder/B.mkv"); second.IsChecked = true;
            Check(!dialog.IsPrimaryButtonEnabled && Descendants<TextBlock>(dialog).Any(text => text.Text.StartsWith("All files are selected")), "Selecting every file still allows split"); second.IsChecked = false; await Until(() => dialog.IsPrimaryButtonEnabled);
            Invoke(Descendants<Button>(dialog).Single(button => button.Name == "PrimaryButton")); await Until(() => showing.Status != Windows.Foundation.AsyncStatus.Started); await showing;
            Check(dialog.HasSaved && !wire.Writes.Last().Body.GetProperty("dry_run").GetBoolean(), "Split confirmation never commits the previewed plan");
        }
        finally { dialog.Hide(); await showing; }
    }
    private static async Task LargeSplitAsync(FrameworkElement owner, Wire wire)
    {
        wire.FileCount = 2500;
        var dialog = new SplitVersionsDialog(new MediaItemDetail { ContentId = "fixture", Title = "Long series", Type = "series" }, 1) { XamlRoot = owner.XamlRoot };
        var showing = dialog.ShowAsync();
        try
        {
            await Until(() => Descendants<CheckBox>(dialog).Any(check => Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(check) == "Select /folder/0.mkv"));
            dialog.UpdateLayout();
            Check(Descendants<CheckBox>(dialog).Count() < 100, "A long series eagerly realizes thousands of split-file controls");
            var first = Descendants<CheckBox>(dialog).Single(check => Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(check) == "Select /folder/0.mkv"); first.IsChecked = true;
            var scroller = Descendants<ScrollViewer>(dialog).Single(view => Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(view) == "Files to move");
            scroller.ChangeView(null, scroller.ScrollableHeight, null, true); await Task.Delay(150); dialog.UpdateLayout();
            Check(Descendants<CheckBox>(dialog).Count() < 100, "Scrolling the split list retains offscreen controls");
            Check(Descendants<CheckBox>(dialog).Any(check => Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(check) == "Select /folder/2499.mkv"), "The virtual split list cannot reach the final file");
            scroller.ChangeView(null, 0, null, true); await Task.Delay(150); dialog.UpdateLayout();
            Check(Descendants<CheckBox>(dialog).Single(check => Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(check) == "Select /folder/0.mkv").IsChecked == true, "Recycling a file row loses its selection");
        }
        finally { dialog.Hide(); await showing; wire.FileCount = 2; }
    }
    // Scrollbar gutters on the viewer's modal dialogs: each scroller fits short content with no gutter and its full width, and
    // scrolls long content (or a short window) with its rows clear of the bar, nothing cut and the dialog's buttons outside the
    // scroll area and inside the window, at default and Extra Large text.
    private static async Task GuttersAsync(Grid owner, Window window, Wire wire, SiloApiClient client, AuthService auth, FieldInfo slot, IServiceProvider original)
    {
        void Size(int width, int height) { window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(width, height)); owner.UpdateLayout(); }
        async Task<Windows.Foundation.IAsyncOperation<ContentDialogResult>> Open(ContentDialog dialog)
        {
            dialog.XamlRoot = owner.XamlRoot; var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            dialog.Opened += (_, _) => opened.TrySetResult();
            var showing = dialog.ShowAsync(); await opened.Task.WaitAsync(TimeSpan.FromSeconds(8)); await Task.Delay(300); dialog.UpdateLayout();
            return showing;
        }
        async Task Close(ContentDialog dialog, Windows.Foundation.IAsyncOperation<ContentDialogResult> showing) { dialog.Hide(); await showing; await Task.Delay(100); }
        Action<ScrollViewer, string> Buttons(ContentDialog dialog, params FrameworkElement[] more) =>
            (viewer, at) => ScrollbarGutterSurfaces.Reachable(ScrollbarGutterSurfaces.Commands(dialog).Concat(more).ToList(), viewer, at);
        async Task Short(ContentDialog dialog, ScrollViewer viewer, string label, string name, params FrameworkElement[] more)
        {
            Size(1100, 420); await Task.Delay(300); dialog.UpdateLayout();
            ScrollbarGutterSurfaces.Reachable(ScrollbarGutterSurfaces.Commands(dialog).Concat(more).ToList(), viewer, label + ", 1100x420 window");
            await MediaParityNativeFixture.CaptureAsync(dialog, name + "-420.png");
            Size(1100, 900); await Task.Delay(300);
        }
        ScrollViewer Find(ContentDialog dialog, double maxHeight) => Descendants<ScrollViewer>(dialog).Single(viewer => viewer.MaxHeight == maxHeight);

        // Marker editor (ItemScopedDialog body and its 192px history list).
        Size(1100, 900); await Task.Delay(200);
        var marker = new MarkerEditorDialog("fixture"); var showing = await Open(marker);
        ScrollbarGutterSurfaces.Fits((ScrollViewer)marker.Content, 0, "Marker editor body, 1100x900");
        ScrollbarGutterSurfaces.Fits(Find(marker, 192), 0, "Marker editor history, one change");
        Size(1100, 420); await Task.Delay(300); marker.UpdateLayout();
        await ScrollbarGutterSurfaces.OverflowAsync(() => (ScrollViewer)marker.Content, (DependencyObject)((ScrollViewer)marker.Content).Content, "Marker editor body, 1100x420",
            marker, "gutter-marker-editor", Buttons(marker));
        Size(1100, 900); await Close(marker, showing);
        wire.HistoryCount = 12;
        marker = new MarkerEditorDialog("fixture"); showing = await Open(marker);
        await Until(() => Find(marker, 192).ScrollableHeight > .5);
        await ScrollbarGutterSurfaces.OverflowAsync(() => Find(marker, 192), Find(marker, 192).Content as DependencyObject ?? marker, "Marker editor history, twelve changes", marker, "gutter-marker-history");
        await Close(marker, showing); wire.HistoryCount = 1;

        // Seek previews (320px file list).
        var seek = new SeekPreviewsDialog("fixture", new Dictionary<string, string> { ["1"] = "Fixture.mkv" }); showing = await Open(seek);
        ScrollbarGutterSurfaces.Fits(Find(seek, 320), 0, "Seek previews, one file");
        await Close(seek, showing);
        wire.SeekFiles = 10;
        seek = new SeekPreviewsDialog("fixture", Enumerable.Range(1, 10).ToDictionary(index => index.ToString(), index => $"Fixture.Season.01.Episode.{index:00}.1080p.mkv")); showing = await Open(seek);
        await Until(() => Find(seek, 320).ScrollableHeight > .5);
        await ScrollbarGutterSurfaces.OverflowAsync(() => Find(seek, 320), (DependencyObject)Find(seek, 320).Content, "Seek previews, ten files", seek, "gutter-seek-previews", Buttons(seek));
        await Close(seek, showing); wire.SeekFiles = 1;

        // Split versions: the 256px file list (12px inset) and the 224px match candidates.
        var split = new SplitVersionsDialog(new MediaItemDetail { ContentId = "fixture", Title = "Fixture movie", Type = "movie" }, 1); showing = await Open(split);
        ScrollViewer Files() => Find(split, 256);
        await Until(() => Descendants<CheckBox>(split).Any(check => Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(check) == "Select /folder/A.mkv"));
        ScrollbarGutterSurfaces.Fits(Files(), 12, "Split versions files, two files");
        wire.Candidates = 2;
        await (Task)typeof(SplitVersionsDialog).GetMethod("SearchAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(split, null)!; await Task.Delay(200); split.UpdateLayout();
        ScrollbarGutterSurfaces.Fits(Find(split, 224), 0, "Split versions candidates, two candidates");
        wire.Candidates = 12;
        await (Task)typeof(SplitVersionsDialog).GetMethod("SearchAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(split, null)!; await Task.Delay(200); split.UpdateLayout();
        await ScrollbarGutterSurfaces.OverflowAsync(() => Find(split, 224), (DependencyObject)Find(split, 224).Content, "Split versions candidates, twelve candidates", split, "gutter-split-candidates");
        await Close(split, showing); wire.Candidates = 0;
        wire.FileCount = 30;
        split = new SplitVersionsDialog(new MediaItemDetail { ContentId = "fixture", Title = "Long series", Type = "series" }, 1); showing = await Open(split);
        await Until(() => Descendants<CheckBox>(split).Any(check => Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(check) == "Select /folder/0.mkv"));
        await ScrollbarGutterSurfaces.OverflowAsync(Files, (DependencyObject)Files().Content, "Split versions files, thirty files", split, "gutter-split-files", Buttons(split));
        await Short(split, (ScrollViewer)split.Content, "Split versions", "gutter-split-files");
        await Close(split, showing); wire.FileCount = 2;

        // Dialogs whose body is bounded by the window: they fit a tall window and scroll in a short one.
        async Task WindowBound(ContentDialog dialog, Func<ScrollViewer> viewer, string label, string name, double padding = 0, params FrameworkElement[] more)
        {
            Size(1100, 1300); await Task.Delay(300);
            var shown = await Open(dialog);
            try
            {
                if (viewer().ScrollableHeight <= .5) ScrollbarGutterSurfaces.Fits(viewer(), padding, label + ", 1100x1300");
                else Program.Log($"TRACE {label}: overflows even in a 1100x1300 window (range {viewer().ScrollableHeight:0.#}); it has no fitting state.");
                Size(1100, 440); await Task.Delay(400); dialog.UpdateLayout();
                await ScrollbarGutterSurfaces.OverflowAsync(viewer, (DependencyObject)viewer().Content, label + ", 1100x440", dialog, name, Buttons(dialog, more));
            }
            finally { Size(1100, 900); await Close(dialog, shown); }
        }
        var refresh = new RefreshMetadataDialog(_ => Task.CompletedTask);
        await WindowBound(refresh, () => (ScrollViewer)typeof(RefreshMetadataDialog).GetField("_scroller", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(refresh)!,
            "Refresh Metadata", "gutter-refresh-metadata", 0, (Button)typeof(RefreshMetadataDialog).GetField("_cancelButton", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(refresh)!);
        var person = new EditPersonDialog(new() { Name = "Fixture person", Bio = string.Join(" ", Enumerable.Repeat("A long biography sentence that wraps across the field.", 8)) });
        await WindowBound(person, () => (ScrollViewer)person.Content, "Edit person", "gutter-edit-person");
        var created = new NewCollectionDialog(new CollectionsApi(client), client);
        await WindowBound(created, () => (ScrollViewer)created.Content, "New collection", "gutter-new-collection");
        // Profile editor: its 690px body keeps the 8px inset it had as a margin while it fits.
        var editor = typeof(ProfileEditorDialog).GetConstructors(BindingFlags.NonPublic | BindingFlags.Instance).Single()
            .Invoke([owner.XamlRoot, new SiloPlayer.Core.Models.Auth.Profile { Id = "fixture", Name = "Primary", IsPrimary = true },
                Enumerable.Range(1, 6).Select(index => new Library { Id = index, Name = $"Fixture library {index}", Type = "movies", SortOrder = index }).ToList(), false, new AuthApi(client), true, false, false]);
        var profileDialog = (ContentDialog)typeof(ProfileEditorDialog).GetField("_dialog", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(editor)!;
        await WindowBound(profileDialog, () => Descendants<ScrollViewer>(profileDialog).First(viewer => viewer.MaxHeight == 690), "Profile editor", "gutter-profile-editor", 8);

        // Dialogs that read their rows through the app's services.
        var restore = slot.GetValue(null); slot.SetValue(null, new GutterServices(original, client, auth));
        try
        {
            auth.SelectProfile("fixture", profile: new() { Id = "fixture", Name = "Fixture", IsPrimary = true });
            wire.Collections = 2;
            var add = new AddToCollectionDialog("fixture", "Fixture movie"); showing = await Open(add);
            var collections = (ScrollViewer)add.FindName("CollectionsScroller");
            await Until(() => collections.Visibility == Visibility.Visible); await Task.Delay(200);
            ScrollbarGutterSurfaces.Fits(collections, 6, "Add to collection, two collections");
            await Close(add, showing);
            wire.Collections = 24;
            add = new AddToCollectionDialog("fixture", "Fixture movie"); showing = await Open(add);
            collections = (ScrollViewer)add.FindName("CollectionsScroller");
            await Until(() => collections.Visibility == Visibility.Visible && collections.ScrollableHeight > .5);
            await ScrollbarGutterSurfaces.OverflowAsync(() => collections, (DependencyObject)collections.Content, "Add to collection, twenty-four collections", add, "gutter-add-to-collection", Buttons(add));
            await Close(add, showing);

            wire.PlayRows = 2;
            var history = new PlayHistoryDialog("fixture"); showing = await Open(history);
            await Until(() => Descendants<TextBlock>(history).Any(text => text.Text.Contains("Profile 2")));
            ScrollbarGutterSurfaces.Fits((ScrollViewer)history.Content, 0, "Play history, two plays");
            await Close(history, showing);
            wire.PlayRows = 30;
            history = new PlayHistoryDialog("fixture"); showing = await Open(history);
            await Until(() => Descendants<TextBlock>(history).Any(text => text.Text.Contains("Profile 30")));
            await ScrollbarGutterSurfaces.OverflowAsync(() => (ScrollViewer)history.Content, (DependencyObject)((ScrollViewer)history.Content).Content, "Play history, thirty plays", history, "gutter-play-history", Buttons(history));
            await Close(history, showing);
        }
        finally { wire.Collections = 0; wire.PlayRows = 0; }

        // Subtitle search results: a ListView that takes its gutter on its own padding while it scrolls.
        var search = new SubtitleSearchDialog(42, "en", playerMode: false); showing = await Open(search);
        try
        {
            var results = (ListView)search.FindName("ResultsList");
            ScrollViewer List() => Descendants<ScrollViewer>(results).First();
            FrameworkElement Row(int index) => (FrameworkElement)typeof(SubtitleSearchDialog).GetMethod("BuildResultRow", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(search,
                [new SiloPlayer.Core.Api.SubtitleSearchResult { Provider = "subdl", SubtitleId = "fixture-" + index, Language = "en", Format = "srt", Score = 80 + index, Downloads = 1000 + index, ReleaseName = $"Fixture.Movie.2026.1080p.WEB-DL.Release.{index}" }])!;
            results.Items.Add(Row(1)); await Task.Delay(250); search.UpdateLayout();
            ScrollbarGutterSurfaces.Fits(List(), 0, "Subtitle search results, one result");
            Check(results.Padding.Right == 0, "Subtitle search results reserve a gutter while they fit");
            for (var index = 2; index <= 14; index++) results.Items.Add(Row(index));
            await Task.Delay(300); search.UpdateLayout();
            await ScrollbarGutterSurfaces.OverflowAsync(List, results, "Subtitle search results, fourteen results", search, "gutter-subtitle-search",
                (viewer, at) => { Check(results.Padding.Right == 16, at + ": the scrolling results list reserves its 16px gutter (" + results.Padding.Right + ")"); ScrollbarGutterSurfaces.Reachable([.. Descendants<Button>(search).Where(button => Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(button) == "Close"), (Button)search.FindName("SearchButton")], viewer, at); }, reservesGutter: false);
        }
        finally { await Close(search, showing); }
        slot.SetValue(null, restore);
        Program.Log("PASS: media tool, metadata, person, subtitle search, collection and history dialogs keep clear of their scrollbars.");
    }
    private sealed class GutterServices(IServiceProvider original, SiloApiClient client, AuthService auth) : IServiceProvider
    {
        private readonly CollectionsApi _collections = new(client);
        private readonly PlaybackApi _playback = new(client);
        private readonly SettingsApi _settings = new(client);
        public object? GetService(Type type) => type == typeof(SiloApiClient) ? client : type == typeof(AuthService) ? auth : type == typeof(CollectionsApi) ? _collections : type == typeof(PlaybackApi) ? _playback : type == typeof(SettingsApi) ? _settings : original.GetService(type);
    }
    private static async Task ReorderedMetadataAsync(FrameworkElement owner, Wire wire, string type, string size)
    {
        const string explanation = "This series uses its own episode order, so Reset to Provider works only on the whole series. To change the order, open the series and choose Manage → Episode Order.";
        var priorReads = wire.OrderReads.Count;
        var dialog = MetadataDialog(owner, type, "series-reordered");
        Check(wire.OrderReads.Count == priorReads, "Episode order was read before the metadata dialog opened");
        var showing = dialog.ShowAsync();
        try
        {
            await Until(() => Descendants<TextBlock>(dialog).Any(text =>
                text.Text == explanation && text.Visibility == Visibility.Visible && text.ActualHeight > 0));
            var reset = ResetButton(dialog);
            var note = Descendants<TextBlock>(dialog).Single(text => text.Text == explanation);
            var surface = Descendants<Border>(dialog).Single(border => border.Name == "BackgroundElement");
            dialog.UpdateLayout();
            var notePoint = note.TransformToVisual(surface).TransformPoint(new Windows.Foundation.Point());
            var resetPoint = reset.TransformToVisual(surface).TransformPoint(new Windows.Foundation.Point());
            Check(!reset.IsEnabled && dialog.IsPrimaryButtonEnabled, "Reordered child must disable Reset while retaining Save");
            Check(Microsoft.UI.Xaml.Automation.AutomationProperties.GetHelpText(reset) == explanation, "Reset has no accessible explanation");
            Check(notePoint.Y >= resetPoint.Y + reset.ActualHeight && notePoint.Y + note.ActualHeight <= surface.ActualHeight + 1,
                "The explanation is not visible below Reset and inside the footer");
            Check(notePoint.X >= 0 && notePoint.X + note.ActualWidth <= surface.ActualWidth + 1, "The explanation exceeds the dialog width");
            Check(wire.OrderReads.Count == priorReads + 1 &&
                wire.OrderReads.Last() == "/api/v2/admin/items/series-reordered/episode-order?orders=false",
                "The metadata dialog must read the parent series without asking providers for orders");
            await MediaParityNativeFixture.CaptureAsync(surface, $"edit-metadata-reordered-{type}-{size}.png");
            Program.Log($"PASS: reordered {type} metadata shows a disabled Reset and a visible explanation in its {size} footer.");
        }
        finally { dialog.Hide(); await showing; }
    }

    private static async Task ResetRefusalAsync(FrameworkElement owner, Wire wire, ToastContainer toasts)
    {
        var orderReads = wire.OrderReads.Count;
        var wholeSeries = MetadataDialog(owner, "series", "series-reordered");
        var showing = wholeSeries.ShowAsync();
        try
        {
            await Until(() => ResetButton(wholeSeries).IsEnabled);
            Check(wire.OrderReads.Count == orderReads, "Reset on the whole series unnecessarily reads episode order");
        }
        finally { wholeSeries.Hide(); await showing; }

        var olderServer = MetadataDialog(owner, "episode", "series-legacy");
        showing = olderServer.ShowAsync();
        try
        {
            await Until(() => wire.OrderReads.Count == orderReads + 1 && ResetButton(olderServer).IsEnabled);
            Check(Microsoft.UI.Xaml.Automation.AutomationProperties.GetHelpText(ResetButton(olderServer)) is "" or null,
                "An older server incorrectly disables Reset");
        }
        finally { olderServer.Hide(); await showing; }

        var dialog = MetadataDialog(owner, "episode", "series-inherited");
        showing = dialog.ShowAsync();
        try
        {
            await Until(() => wire.OrderReads.Count == orderReads + 2 && ResetButton(dialog).IsEnabled);
            var reset = ResetButton(dialog);
            Check(Microsoft.UI.Xaml.Automation.AutomationProperties.GetHelpText(reset) is "" or null,
                "An inherited series order shows the refusal explanation");
            reset.Flyout.ShowAt(reset);
            var confirmation = (StackPanel)((Flyout)reset.Flyout).Content;
            var confirm = confirmation.Children.OfType<Button>().Single();
            await Until(() => confirm.IsLoaded);
            Invoke(confirm);
            const string expected = "This series uses its own episode order. Reset the whole series instead of one season or episode.";
            await Until(() => Descendants<TextBlock>(toasts).Any(text => text.Text == expected));
            var write = wire.Writes.Last();
            Check(write.Path == "/api/v2/admin/items/episode-metadata/refresh-metadata" &&
                write.Body.GetProperty("mode").GetString() == "reset" && !dialog.HasSaved,
                "A reordered_series refusal was not observed on the actual atomic Reset command");
            Program.Log("PASS: whole-series, inherited and older-server Reset stay available, and a 422 reordered_series shows the catalog message.");
        }
        finally { dialog.Hide(); await showing; }
    }

    private static EditMetadataDialog MetadataDialog(FrameworkElement owner, string type, string seriesId)
        => new(new MediaItemDetail { ContentId = type + "-metadata", Type = type, SeriesId = seriesId, Title = "The Gate" })
        {
            XamlRoot = owner.XamlRoot,
        };

    private static Button ResetButton(EditMetadataDialog dialog)
        => (Button)typeof(EditMetadataDialog).GetField("_reset", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(dialog)!;

    private static void Check(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
    private static void Invoke(Button button) => ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
    private static async Task Until(Func<bool> ready) { for (var i = 0; i < 160; i++) { if (ready()) return; await Task.Delay(20); } throw new TimeoutException("Media tools did not settle"); }
    private static IEnumerable<T> Descendants<T>(DependencyObject node) where T : DependencyObject { if (node is T item) yield return item; for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++) foreach (var child in Descendants<T>(VisualTreeHelper.GetChild(node, i))) yield return child; }
    private sealed class Services : IServiceProvider
    {
        private readonly IServiceProvider _original;
        private readonly Dictionary<Type, object> _services;

        public Services(IServiceProvider original, SiloApiClient client, AuthService auth, ToastService toast)
        {
            _original = original;
            var maintenance = new MediaMaintenanceApi(client);
            _services = new()
            {
                [typeof(SiloApiClient)] = client,
                [typeof(AuthService)] = auth,
                [typeof(MediaMaintenanceApi)] = maintenance,
                [typeof(EpisodeOrderApi)] = new EpisodeOrderApi(client, maintenance),
                [typeof(CatalogApi)] = new CatalogApi(client),
                [typeof(ToastService)] = toast,
            };
        }

        public object? GetService(Type type) => _services.TryGetValue(type, out var service) ? service : _original.GetService(type);
    }
    private record Write(string Path, JsonElement Body);
    private sealed class Wire : HttpMessageHandler
    {
        public List<MediaSurfaceChanged> Notices = [];
        public string? MarkerHistoryPath;
        public List<string> OrderReads = [];
        public List<Write> Writes = []; public TaskCompletionSource? Gate; public bool SeekOff, SeekSidecars; public int FileCount = 2, HistoryCount = 1, SeekFiles = 1, Candidates, Collections, PlayRows;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath; var isWrite = request.Method != HttpMethod.Get; JsonElement body = default;
            static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value)) };
            if (!isWrite && path is "/api/v2/markers/items/fixture" or "/api/v2/markers/files/9007199254740993")
                return Json(new { file_id = "9007199254740993", intro = new { start_seconds = 90.4, end_seconds = 110.5 } });
            if (path.EndsWith("/history") && path.Contains("/admin/markers/")) MarkerHistoryPath = path;
            if (path.EndsWith("/history") && HistoryCount > 1)
                return Json(new { history = Enumerable.Range(0, HistoryCount).Select(index => new { created_at = "2026-10-09T16:04:00Z", username = "Fixture", segment = index % 2 == 0 ? "intro" : "credits", action = "set", before = (object?)null, after = new { start_seconds = 90 + index, end_seconds = 110 + index } }) });
            if (path.EndsWith("/trickplay") && SeekSidecars)
                return new(HttpStatusCode.OK) { Content = new StringContent("{\"files\":[" + string.Join(',', new[]
                {
                    "\"state\":\"ready\",\"source\":\"generated\",\"generated_at\":\"2026-10-09T16:04:00Z\",\"thumbnail_count\":720,\"thumbnail_width\":320,\"interval_ms\":10000,\"sheet_bytes\":2202009",
                    "\"state\":\"ready\",\"source\":\"sidecar_trickplay\",\"thumbnail_count\":720,\"thumbnail_width\":320,\"interval_ms\":10000",
                    "\"state\":\"ready\",\"source\":\"sidecar_bif\",\"thumbnail_count\":720,\"thumbnail_width\":320,\"interval_ms\":10000",
                    "\"state\":\"pending\",\"sidecar_status\":\"awaiting_sidecar\"",
                    "\"state\":\"pending\",\"sidecar_status\":\"sidecar_stale\"",
                    "\"state\":\"pending\",\"sidecar_status\":\"sidecar_invalid\"",
                    "\"state\":\"pending\",\"failures\":2,\"sidecar_status\":\"sidecar_invalid\",\"last_error\":\"Fixture FFmpeg failure\"",
                    "\"state\":\"ready\",\"servable\":true,\"source\":\"sidecar_trickplay\",\"sidecar_status\":\"sidecar_stale\",\"thumbnail_count\":720,\"thumbnail_width\":320,\"interval_ms\":10000",
                }.Select((file, index) => "{\"file_id\":\"" + (index + 1) + "\"," + file + "}")) + "]}") };
            if (path.EndsWith("/trickplay") && SeekFiles > 1)
                return Json(new { files = Enumerable.Range(1, SeekFiles).Select(index => new { file_id = index.ToString(), state = "ready", thumbnail_count = 100, thumbnail_width = 320, interval_ms = 10000 }) });
            if (path.EndsWith("/match/search") && Candidates > 0)
                return Json(new { truncated = false, candidates = Enumerable.Range(1, Candidates).Select(index => new { title = $"Fixture candidate {index} with a longer title", year = 2000 + index, content_type = "movie", provider_ids = new Dictionary<string, string> { ["tmdb"] = (1000 + index).ToString() } }) });
            if (path == "/api/v2/collections/capabilities") return Json(new { contains_item = true });
            if (path == "/api/v2/collections" && Collections > 0)
                return Json(new { items = Enumerable.Range(1, Collections).Select(index => new { id = $"collection-{index}", name = $"Fixture collection {index} with a longer name", collection_type = "manual", creator_profile_id = "fixture", contains = false }), groups = Array.Empty<object>() });
            if (path == "/api/v2/admin/playback-history")
                return Json(new { items = Enumerable.Range(1, PlayRows).Select(index => new { username = "Fixture", profile_name = $"Profile {index}", title = "Fixture movie", started_at = "2026-10-09T16:04:00Z", play_method = "DirectPlay", end_position_seconds = 600 + index }), page = new { has_more = false } });
            if (path == "/api/v2/libraries/capabilities")
                return new(HttpStatusCode.OK) { Content = new StringContent("""{"episode_ordering":true}""") };
            if (path == "/api/v2/admin/catalog/capabilities")
                return new(HttpStatusCode.OK) { Content = new StringContent("""{"item_metadata_reset":true}""") };
            if (path.EndsWith("/episode-order"))
            {
                OrderReads.Add(request.RequestUri.PathAndQuery);
                if (path.Contains("/series-legacy/")) return new(HttpStatusCode.NotFound);
                var inherited = path.Contains("/series-inherited/");
                var jsonOrder = JsonSerializer.Serialize(new
                {
                    inherited, library_provider = "tvdb", order_name = inherited ? "" : "DVD Order", providers = Array.Empty<object>(),
                    choice = new { provider = inherited ? "" : "tvdb", order_id = inherited ? "" : "dvd", file_order = "", layout = "seasons" },
                });
                return new(HttpStatusCode.OK) { Content = new StringContent(jsonOrder) };
            }
            if (path == "/api/v2/catalog/items/episode-metadata")
                return new(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"content_id":"episode-metadata","type":"episode","title":"The Gate","series_id":"series-inherited"}"""),
                };
            if (path.EndsWith("/files") && FileCount > 2)
                return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new { items = Enumerable.Range(0, FileCount).Select(index => new { id = index.ToString(), library_id = "1", observed_root_path = "/folder", file_path = $"/folder/{index}.mkv" }), page = new { has_more = false } })) };
            if (isWrite) { body = JsonSerializer.Deserialize<JsonElement>(request.Content == null ? "{}" : await request.Content.ReadAsStringAsync(ct)); Writes.Add(new(path, body)); if (Gate != null) await Gate.Task.WaitAsync(ct); }
            if (path.EndsWith("/refresh-metadata"))
                return new(HttpStatusCode.UnprocessableEntity)
                {
                    Content = new StringContent("""
                        {"type":"https://fixture.invalid/docs/api/v2/problems/validation_failed","detail":"Fixture validation refusal",
                         "errors":[{"location":"body.mode","code":"reordered_series","detail":"Fixture field detail"}]}
                        """, System.Text.Encoding.UTF8, "application/problem+json"),
                };
            var json = path.EndsWith("/history") ? "{\"history\":[{\"created_at\":\"2026-10-09T16:04:00Z\",\"username\":\"Fixture\",\"segment\":\"intro\",\"action\":\"set\",\"before\":null,\"after\":{\"start_seconds\":90,\"end_seconds\":110}}]}" : path.EndsWith("/effective") ? "{\"markers.detect_intros\":\"false\",\"markers.detect_credits\":\"true\"}" : path.EndsWith("/trickplay") ? "{\"files\":[{\"file_id\":\"1\",\"state\":\"" + (SeekOff ? "off" : "ready") + "\",\"thumbnail_count\":100,\"thumbnail_width\":320,\"interval_ms\":10000}]}" : path.EndsWith("/regenerate") ? "{\"queued\":1}" : path.EndsWith("/files") ? "{\"items\":[{\"id\":\"1\",\"library_id\":\"1\",\"observed_root_path\":\"/folder\",\"file_path\":\"/folder/A.mkv\"},{\"id\":\"2\",\"library_id\":\"1\",\"observed_root_path\":\"/folder\",\"file_path\":\"/folder/B.mkv\"}],\"page\":{\"has_more\":false}}" : path.EndsWith("/split") ? JsonSerializer.Serialize(new { dry_run = body.GetProperty("dry_run").GetBoolean(), files_moved = 1, target_content_id = "fixture-target", target_created = true, reattribution = new { progress_moved = 1, history_moved = 2, history_ambiguous = 0, downloads = 1 } }) : path.Contains("/markers/items/") ? "{\"intro\":{\"start_seconds\":90.4,\"end_seconds\":110.5}}" : "{}";
            return new(HttpStatusCode.OK) { Content = new StringContent(json) };
        }
    }
}
