using System.Net;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Models.MediaMaintenance;
using SiloPlayer.Core.Services;
using SiloPlayer.Services;
using SiloPlayer.Views.Dialogs;

internal static partial class ConditionalEditorsNativeFixture
{
    internal static async Task RunMetadataWorkspaceAsync()
    {
        Failures.Clear();
        var servicesField = typeof(SiloPlayer.App).GetField("_services", BindingFlags.NonPublic | BindingFlags.Static)!;
        var previous = servicesField.GetValue(null);
        var owner = new Grid { Background = (Brush)Application.Current.Resources["AppBackgroundBrush"] };
        var window = new Window { Content = owner };
        using var wire = new WorkspaceWire();
        using var http = new HttpClient(wire);
        var client = new SiloApiClient(http);
        client.SetBaseUrl("https://metadata-workspace.invalid");
        using var auth = new AuthService(client, new AuthApi(client));
        auth.SetTokens("fixture-only", "fixture-refresh-only", 86400);
        Admin(auth);
        var toast = new ToastService();
        var toasts = new ToastContainer();
        var changeHub = new DetailMetadataChangeHub(null);
        owner.Children.Add(toasts);
        toast.Register(toasts, owner.DispatcherQueue);
        using var images = new ImageService(Path.Combine(Program.ResultDirectory, "metadata-workspace-images"));
        using var services = new ServiceCollection().AddSingleton(client).AddSingleton(auth).AddSingleton(new CatalogApi(client))
            .AddSingleton(images).AddSingleton(http)
            .AddSingleton(new MediaMaintenanceApi(client)).AddSingleton(toast).AddSingleton(changeHub).BuildServiceProvider();
        servicesField.SetValue(null, services);
        try
        {
            window.AppWindow.Move(new Windows.Graphics.PointInt32(-20000, -20000));
            window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(1320, 900));
            window.AppWindow.Show(false);
            await Task.Delay(180);
            await CaseAsync("metadata workspace movie artwork and text draft", () => MovieWorkspaceAsync(owner, window, wire));
            await CaseAsync("metadata workspace inline season artwork", () => SeasonArtworkAsync(owner, window, wire));
            await CaseAsync("metadata refresh completes after Done", () => RefreshAfterDoneAsync(owner, wire, client, changeHub));
            window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(520, 760));
            await Task.Delay(120);
            wire.TranslationAvailable = true;
            await CaseAsync("metadata workspace nested episode and still picker", () => EpisodeWorkspaceAsync(owner, window, wire));
            await CaseAsync("season summary and legacy all-artwork unlock", () => SeasonWorkspaceAsync(owner, window, wire));
            await CaseAsync("metadata workspace English labels and retry", () => SeasonWordingAsync(owner, window, wire));
            wire.CapabilityFailure = HttpStatusCode.InternalServerError;
            await CaseAsync("season editor survives capability failure", () => StandaloneEditorAsync(owner, wire.Season, resetEnabled: false));
            wire.CapabilityFailure = null;
            wire.SeriesFailure = HttpStatusCode.BadGateway;
            await CaseAsync("episode editor survives series read failure", () => StandaloneEditorAsync(owner, wire.Episode, resetEnabled: true));
            wire.SeriesFailure = null;
            wire.Curator = true;
            auth.SetCurrentUser(new() { Id = "fixture", Role = "user", Permissions = [AuthorizationPolicy.MetadataCuration] });
            await CaseAsync("metadata workspace curator locks without provider access", () => CuratorWorkspaceAsync(owner, wire));
            await CaseAsync("metadata workspace curator season artwork cards", () => CuratorSeasonArtworkAsync(owner, window, wire));
            wire.ListingFailure = HttpStatusCode.InternalServerError;
            await CaseAsync("failed curator listing preserves reset", () => StandaloneEditorAsync(owner, wire.Season, resetEnabled: true));
            wire.ListingFailure = null; wire.Curator = false; Admin(auth);
            window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(1320, 900));
            await Task.Delay(120);
            await CaseAsync("custom tags field, its suggestions and the save", () => CustomTagsAsync(owner, window, wire));
            await CaseAsync("metadata refresh warns about a hidden tag draft", () => RefreshWithCustomTagsAsync(owner, window, toasts, wire));
            await CaseAsync("legacy artwork retry preserves concurrent locks", () => LegacyArtworkLockAsync(owner, wire));
            if (Failures.Count != 0) throw new InvalidOperationException(string.Join(" | ", Failures));
        }
        finally { toast.Unregister(); servicesField.SetValue(null, previous); window.Close(); }
    }

    /// <summary>Official #5820: a curator's movie gets its own tags, listed from those in use; a detail without them gets no field.</summary>
    private static async Task CustomTagsAsync(FrameworkElement owner, Window window, WorkspaceWire wire)
    {
        Check(!Field<Dictionary<string, MetadataTagsInput>>(new EditMetadataDialog(new() { Type = "movie", ContentId = "movie", Title = "Fixture movie" }), "_tagInputs")
            .ContainsKey("custom_tags"), "a detail without custom tags still got a field for them");
        var item = new MediaItemDetail { Type = "movie", ContentId = "movie", Title = "Fixture movie", Genres = ["Drama"], Studios = ["Fixture studio"], CustomTags = ["gore"] };
        var dialog = new EditMetadataDialog(item) { XamlRoot = owner.XamlRoot };
        var showing = dialog.ShowAsync();
        try
        {
            await UntilAsync(() => dialog.CloseButtonText == "Done");
            Invoke(WorkspaceButton(dialog, "tags"));
            var input = Field<Dictionary<string, MetadataTagsInput>>(dialog, "_tagInputs")["custom_tags"];
            await UntilAsync(() => ScrollbarGutterProbe.Shown(input, dialog));
            var box = Descendants<TextBox>(input).Single();
            var texts = Descendants<TextBlock>(dialog).Select(text => text.Text).ToArray();
            Check(texts.Contains("Custom tags") && texts.Contains("Your own labels. A metadata refresh never changes them, and a profile can hide the titles that carry them.")
                && input.Values.SequenceEqual(["gore"]), "the custom tags field lacks its label, hint or saved tag");
            await CaptureAsync(dialog, "custom-tags-metadata-wide.png");
            foreach (var (width, height, size) in new[] { (1320, 900, "wide"), (520, 760, "narrow") })
            {
                window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(width, height));
                await Task.Delay(160);
                box.Focus(FocusState.Programmatic);
                box.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
                await Task.Delay(120);
                await UntilAsync(() => Field<Popup?>(input, "_popup")?.IsOpen == true, () => size + ": focus did not list the tags in use");
                var frame = Field<Border>(input, "_listFrame");
                await Task.Delay(120);
                Check(Field<string[]>(input, "_offered").SequenceEqual(["war", "family"]), size + ": the list does not hold the tags not yet added");
                var field = BoundsOnScreen(input); var list = BoundsOnScreen(frame);
                Program.Log($"TRACE {size} custom tags field {field}, list {list}, window {owner.XamlRoot.Size}");
                Check((Math.Abs(list.Top - field.Bottom - 4) <= 1 || Math.Abs(field.Top - list.Bottom - 4) <= 1) && Math.Abs(list.Width - field.Width) <= 1
                    && list.Top >= 0 && list.Bottom <= owner.XamlRoot.Size.Height, size + ": the list is not against the field and on screen");
                await CaptureAsync(dialog, "custom-tags-metadata-open-" + size + ".png");
                await CaptureAsync(frame, "custom-tags-metadata-list-" + size + ".png");
            }
            var writes = wire.Writes.Count;
            // A tag still being typed is added by the save, in the form the server keeps.
            box.Text = "  Slow   BURN ";
            await UntilAsync(() => dialog.IsPrimaryButtonEnabled);
            Save(dialog);
            await UntilAsync(() => wire.Writes.Count == writes + 1 && dialog.CloseButtonText == "Done");
            var write = wire.Writes.Last();
            Check(write.Path.EndsWith("/items/movie/metadata") && write.Body.EnumerateObject().Select(member => member.Name).SequenceEqual(["custom_tags"])
                && write.Body.GetProperty("custom_tags").EnumerateArray().Select(tag => tag.GetString()).SequenceEqual(["gore", "slow burn"]),
                "the save did not send exactly the changed custom tags: " + write.Body);
            // The fixture's authoritative movie refetch omits custom_tags.
            await UntilAsync(() => !Field<Dictionary<string, MetadataTagsInput>>(dialog, "_tagInputs").ContainsKey("custom_tags"));
            Check(!input.IsEnabled && !input.HasPending && Field<Popup?>(input, "_popup")?.IsOpen != true
                && Field<string[]>(input, "_offered").Length == 0, "retired tag input still holds suggestions or accepts edits");
            await UntilAsync(() => Descendants<TextBlock>(dialog).Any(text => text.Text.Contains("Custom tag editing is no longer available")),
                () => "withdrawn tag editing was not explained in the open workspace");
            Close(dialog);
            await showing;
        }
        finally { ForceClose(dialog); await showing; }
    }

    private static async Task RefreshWithCustomTagsAsync(FrameworkElement owner, Window window, ToastContainer toasts, WorkspaceWire wire)
    {
        window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(520, 760));
        await Task.Delay(120);
        var item = new MediaItemDetail { Type = "movie", ContentId = "movie", Title = "Fixture movie", CustomTags = ["gore"] };
        var dialog = new EditMetadataDialog(item) { XamlRoot = owner.XamlRoot };
        var gate = wire.RefreshGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var showing = dialog.ShowAsync();
        try
        {
            await UntilAsync(() => dialog.CloseButtonText == "Done");
            Invoke(WorkspaceButton(dialog, "tags"));
            var inputs = Field<Dictionary<string, MetadataTagsInput>>(dialog, "_tagInputs");
            var input = inputs["custom_tags"];
            await UntilAsync(() => ScrollbarGutterProbe.Shown(input, dialog));
            Descendants<TextBox>(input).Single().Text = "war";
            input.CommitPending();
            await UntilAsync(() => dialog.IsPrimaryButtonEnabled && input.Values.SequenceEqual(["gore", "war"]));
            Invoke(WorkspaceButton(dialog, "general"));
            await UntilAsync(() => !ScrollbarGutterProbe.Shown(input, dialog));
            bool Warned() => Descendants<TextBlock>(toasts).Any(text => text.Text.Contains("Custom tag editing is no longer available"));
            Check(!Warned(), "an accepted tag save was reported as a lost draft");
            Invoke(WorkspaceButton(dialog, "refresh"));
            await UntilAsync(() => !inputs.ContainsKey("custom_tags") && Warned(),
                () => "refresh retired the hidden tag draft without a toast");
            var general = Field<Dictionary<string, StackPanel>>(dialog, "_sections")["general"];
            var frame = Descendants<Border>(dialog).First(border => border.Name == "BackgroundElement");
            bool WarningVisible()
            {
                if (!ScrollbarGutterProbe.Shown(general, dialog)) return false;
                var bounds = BoundsOnScreen(frame);
                return Descendants<TextBlock>(dialog).Any(text =>
                {
                    if (!text.Text.Contains("Custom tag editing is no longer available") || !ScrollbarGutterProbe.Shown(text, dialog)) return false;
                    var rect = BoundsOnScreen(text);
                    return rect.Width > 0 && rect.Height > 0 && rect.Left >= Math.Max(0, bounds.Left) && rect.Top >= Math.Max(0, bounds.Top)
                        && rect.Right <= Math.Min(owner.XamlRoot.Size.Width, bounds.Right) && rect.Bottom <= Math.Min(owner.XamlRoot.Size.Height, bounds.Bottom);
                });
            }
            await UntilAsync(WarningVisible, () => "the narrow dialog hid the draft-loss warning on General");
            gate.TrySetResult();
            await UntilAsync(() => WorkspaceButton(dialog, "refresh").IsEnabled);
            foreach (var (width, height, size) in WorkspaceSizes)
            {
                window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(width, height));
                await Task.Delay(140);
                await UntilAsync(WarningVisible, () => size + ": the draft-loss warning did not persist on General after refresh");
            }
            Close(dialog);
            await showing;
        }
        finally { gate.TrySetResult(); ForceClose(dialog); await showing; wire.RefreshGate = null; }
    }

    private static Windows.Foundation.Rect BoundsOnScreen(FrameworkElement element)
        => element.TransformToVisual(null).TransformBounds(new Windows.Foundation.Rect(0, 0, element.ActualWidth, element.ActualHeight));

    private static Button WorkspaceButton(EditMetadataDialog dialog, string tag)
        => Descendants<Button>(dialog).First(button => Equals(button.Tag, tag) && button.Visibility == Visibility.Visible);

    private static async Task MovieWorkspaceAsync(FrameworkElement owner, Window window, WorkspaceWire wire)
    {
        var dialog = new EditMetadataDialog(wire.Movie) { XamlRoot = owner.XamlRoot };
        var showing = dialog.ShowAsync();
        try
        {
            await UntilAsync(() => dialog.CloseButtonText == "Done");
            Check(dialog.PrimaryButtonText == "" && wire.ImageReads == 0, "idle footer or lazy artwork read differs");
            Box(dialog, "Title").Text = "The Draft";
            await UntilAsync(() => dialog.IsPrimaryButtonEnabled);
            Check(dialog.PrimaryButtonText == "Save Changes", "text draft did not enable the save bar");
            Invoke(WorkspaceButton(dialog, "artwork"));
            await UntilAsync(() => wire.ImageReads == 1 && Descendants<ToggleButton>(dialog).Any(button => Equals(button.Tag, "lock-poster") && button.IsEnabled));
            var posterLock = Descendants<ToggleButton>(dialog).Single(button => Equals(button.Tag, "lock-poster"));
            Toggle(posterLock);
            await UntilAsync(() => wire.Movie.LockedFields.SequenceEqual([14, 15, 99]) && posterLock.IsEnabled);
            Check(wire.Writes.Single().Body.GetRawText() == "{\"lock_fields\":[14]}", "a slot lock sent the text draft or another lock");
            await CaptureAsync(dialog, "metadata-workspace-artwork-wide.png");

            Invoke(WorkspaceButton(dialog, "details"));
            await UntilAsync(() => dialog.IsPrimaryButtonEnabled);
            Check(Box(dialog, "Title").Text == "The Draft", "artwork write discarded the text draft");
            var shown = Field<MediaItemDetail>(dialog, "_item");
            Save(dialog);
            await UntilAsync(() => dialog.CloseButtonText == "Done" && wire.Writes.Count == 2 && !Box(dialog, "Title").IsReadOnly);
            Check(wire.Movie.Title == "The Draft" && wire.Movie.LockedFields.SequenceEqual([0, 14, 15, 99]), "text save replaced the artwork or unknown locks");
            // Force observer-first ordering: completion sees the very GET object already adopted by the editor.
            var shared = Field<MediaItemDetail>(dialog, "_item");
            var reconcile = typeof(EditMetadataDialog).GetMethod("ReconcileWrittenLocks", BindingFlags.Instance | BindingFlags.NonPublic)!;
            reconcile.Invoke(dialog, [shown, shared, new int[] { 0 }]);
            reconcile.Invoke(dialog, [shown, null, new int[] { 0 }]); // Observer recovered a failed registry read.
            Check(shared.LockedFields.SequenceEqual([0, 14, 15, 99]) && ReferenceEquals(shared, Field<MediaItemDetail>(dialog, "_item")),
                "the PATCH lock list replaced the observer's newer readback");
            Check(showing.Status == Windows.Foundation.AsyncStatus.Started, "modern Save closed the workspace");
            await CaptureAsync(dialog, "metadata-workspace-details-wide.png");
            var bounds = BoundsIn(Descendants<Border>(dialog).First(border => border.Name == "BackgroundElement"), dialog);
            var field = BoundsIn(Box(dialog, "Title"), dialog);
            Check(field.Width > 0 && field.Right <= bounds.Right, $"the wide workspace clips its title field: {field.Right} > {bounds.Right}");
            var tagline = Field<Dictionary<string, TextBox>>(dialog, "_textInputs")["tagline"];
            Check(tagline.PlaceholderText == "No tagline", "tagline placeholder differs from the WebUI");
            await CaptureWorkspaceSizesAsync(dialog, window, "tagline-placeholder", tagline);
            Invoke(WorkspaceButton(dialog, "tags"));
            await UntilAsync(() => Descendants<TextBox>(dialog).Any(box => box.PlaceholderText == "Add genre..." && ScrollbarGutterProbe.Shown(box, dialog)));
            var country = Descendants<TextBox>(dialog).Single(box => box.PlaceholderText == "Add country...");
            Check(Descendants<TextBox>(dialog).Any(box => box.PlaceholderText == "Add studio..."),
                "metadata tags do not use their individual field placeholders");
            await CaptureWorkspaceSizesAsync(dialog, window, "tags-placeholders", country);
            await CaptureResetWordingAsync(dialog, window);
            Close(dialog);
            await showing;
        }
        finally { ForceClose(dialog); await showing; }
    }

    private static async Task EpisodeWorkspaceAsync(FrameworkElement owner, Window window, WorkspaceWire wire)
    {
        var opening = new EditMetadataDialog(wire.Episode) { XamlRoot = owner.XamlRoot };
        var dialog = await PrepareWorkspaceAsync(opening);
        var showing = dialog.ShowAsync();
        try
        {
            await UntilAsync(() => Field<EditMetadataDialog?>(dialog, "_activeSeasonEditor") != null,
                () => "The episode editor did not open: " + string.Join(" | ", Descendants<TextBlock>(dialog).Select(text => text.Text).Where(text => text.Length > 0)));
            var editor = Field<EditMetadataDialog>(dialog, "_activeSeasonEditor");
            var frame = Field<Grid>(editor, "_embeddedFrame");
            Check(Box(editor, "Title").Text == wire.Episode.Title && Field<string>(dialog, "_workspaceTab") == "seasons", "episode route did not select the episode in its series");
            await UntilAsync(() => HasTranslation(editor), () => "episode translation panel is missing");
            await CaptureAsync(dialog, "metadata-workspace-episode-narrow.png");
            await CaptureWorkspaceSizesAsync(dialog, window, "episode-entry");
            var translate = Descendants<Button>(frame).Single(button => Equals(button.Content, "Translate"));
            await CaptureWorkspaceSizesAsync(dialog, window, "episode-translation", translate);
            Invoke(Descendants<Button>(frame).Single(button => Equals(button.Tag, "artwork")));
            await UntilAsync(() => Descendants<Button>(frame).Any(button => Equals(button.Tag, "file:///alternate-still.png")));
            var upload = Descendants<Button>(frame).Single(button => Equals(button.Tag, "upload"));
            Check(Name(upload) == "Upload still", "episode picker showed an upload for the wrong slot");
            Check(!Descendants<Button>(dialog).Contains(Field<Button>(editor, "_reset")), "the Details reset action remained visible in the still picker");
            var stillChoice = WorkspaceButton(dialog, "file:///alternate-still.png");
            var scroll = Field<ScrollViewer>(editor, "_scroll");
            await UntilAsync(() =>
            {
                var viewport = BoundsIn(scroll, dialog);
                var choice = BoundsIn(stillChoice, dialog);
                return choice.Height > 0 && choice.Top >= viewport.Top && choice.Bottom <= viewport.Bottom;
            }, () => "the still picker inherited the Details scroll offset");
            Invoke(stillChoice);
            await UntilAsync(() => dialog.IsPrimaryButtonEnabled && dialog.PrimaryButtonText == "Apply Still");
            await CaptureWorkspaceSizesAsync(dialog, window, "still-draft", stillChoice);
            Save(dialog);
            await UntilAsync(() => wire.Episode.LockedFields.SequenceEqual([17, 99]) && dialog.CloseButtonText == "Done");
            var apply = wire.Writes.Last();
            Check(apply.Path.EndsWith("/episode/images/apply") && apply.Body.GetProperty("type").GetString() == "still", "episode still apply targeted the wrong item or slot");
            Check(wire.Series.LockedFields.Count == 0 && wire.Season.LockedFields.Count == 0, "episode still locked its parent");
            Invoke(WorkspaceButton(dialog, "season-back"));
            await UntilAsync(() => Descendants<ToggleButton>(dialog).Any(button => Equals(button.Tag, "lock-episode-still") && button.IsEnabled));
            var stillLock = Descendants<ToggleButton>(dialog).Single(button => Equals(button.Tag, "lock-episode-still"));
            var episodeRow = Descendants<Grid>(dialog).Single(grid => Equals(grid.Tag, "episode"));
            Check(stillLock.IsChecked == true, "opened episode still lock did not adopt apply readback");
            wire.EpisodeLockGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var before = wire.Writes.Count;
            Toggle(stillLock);
            await UntilAsync(() => wire.Writes.Count > before && !stillLock.IsEnabled);
            await CaptureWorkspaceSizesAsync(dialog, window, "episode-still-lock-pending", episodeRow);
            wire.EpisodeLockGate.SetResult(HttpStatusCode.Conflict);
            await UntilAsync(() => stillLock.IsEnabled && stillLock.IsChecked == true);
            wire.EpisodeLockGate = null;
            Check(wire.Episode.LockedFields.SequenceEqual([17, 99]), "rejected still unlock changed a stored lock");
            await CaptureWorkspaceSizesAsync(dialog, window, "episode-still-lock-rejected", episodeRow);
            Toggle(stillLock);
            await UntilAsync(() => stillLock.IsEnabled && stillLock.IsChecked == false && wire.Episode.LockedFields.SequenceEqual([99]));
            Check(wire.Writes.Last().Path.EndsWith("/items/episode/metadata")
                && wire.Writes.Last().Body.GetRawText() == "{\"unlock_fields\":[17]}",
                "still unlock sent another field or targeted a different item");

            Invoke(WorkspaceButton(dialog, "artwork"));
            await UntilAsync(() => Descendants<Button>(dialog).Any(button => Equals(button.Tag, "lock-all") && button.IsEnabled));
            var all = WorkspaceButton(dialog, "lock-all");
            Invoke(all);
            await UntilAsync(() => wire.Series.LockedFields.Contains(ItemArtworkUpload.AllImagesLock) && all.IsEnabled);
            Invoke(WorkspaceButton(dialog, "seasons"));
            Check(!stillLock.IsEnabled && stillLock.IsChecked == true, "series lock did not cover episode still");
            await CaptureWorkspaceSizesAsync(dialog, window, "episode-still-lock-inherited", episodeRow);
            Invoke(WorkspaceButton(dialog, "artwork"));
            Invoke(all);
            await UntilAsync(() => wire.Series.LockedFields.Count == 0 && all.IsEnabled);
            Close(dialog);
            await showing;
        }
        finally { wire.EpisodeLockGate?.TrySetResult(HttpStatusCode.Conflict); wire.EpisodeLockGate = null; ForceClose(dialog); await showing; }
    }

    private static readonly (int Width, int Height, string Name)[] WorkspaceSizes = [(1320, 900, "wide"), (520, 760, "narrow")];

    private static async Task CaptureWorkspaceSizesAsync(EditMetadataDialog dialog, Window window, string state, FrameworkElement? focus = null)
    {
        foreach (var (width, height, size) in WorkspaceSizes)
        {
            window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(width, height));
            await Task.Delay(140);
            foreach (var text in ScrollbarGutterSurfaces.Sizes)
            {
                ScrollbarGutterProbe.TextSize(dialog, text);
                focus?.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
                await CaptureAsync(dialog, $"metadata-workspace-{state}-{size}-{text}.png");
            }
            ScrollbarGutterProbe.TextSize(dialog, "default");
        }
    }

    private static async Task CaptureResetWordingAsync(EditMetadataDialog dialog, Window window)
    {
        var reset = Field<Button>(dialog, "_reset");
        var flyout = (Flyout)reset.Flyout;
        var content = (FrameworkElement)flyout.Content;
        foreach (var (width, height, size) in WorkspaceSizes)
        {
            window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(width, height));
            await Task.Delay(140);
            await UntilAsync(() => reset.IsEnabled && reset.IsLoaded);
            flyout.ShowAt(reset);
            try
            {
                await UntilAsync(() => flyout.IsOpen && content.IsLoaded, () => "metadata reset confirmation did not open");
                foreach (var text in ScrollbarGutterSurfaces.Sizes)
                {
                    ScrollbarGutterProbe.TextSize(content, text);
                    Check(Descendants<TextBlock>(content).Any(block => block.Text == "Reset to Provider")
                        && Descendants<Button>(content).Any(button => Equals(button.Content, "Reset & Refresh")),
                        "metadata reset confirmation differs from the WebUI's labels");
                    await CaptureAsync(content, $"metadata-workspace-reset-wording-{size}-{text}.png");
                }
            }
            finally { flyout.Hide(); }
            await UntilAsync(() => !flyout.IsOpen);
            ScrollbarGutterProbe.TextSize(content, "default");
            await Task.Delay(160);
        }
    }

    private static async Task SeasonArtworkAsync(FrameworkElement owner, Window window, WorkspaceWire wire)
    {
        var dialog = new EditMetadataDialog(wire.Series) { XamlRoot = owner.XamlRoot };
        var showing = dialog.ShowAsync();
        try
        {
            var before = wire.Writes.Count;
            await UntilAsync(() => dialog.CloseButtonText == "Done");
            Box(dialog, "Title").Text = "Unsaved series title";
            wire.SeasonsGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Invoke(WorkspaceButton(dialog, "artwork"));
            await UntilAsync(() => Descendants<ProgressRing>(dialog).Any(ring => ring.IsActive));
            await CaptureWorkspaceSizesAsync(dialog, window, "season-artwork-loading");
            wire.SeasonsGate.SetResult(HttpStatusCode.BadGateway);
            await UntilAsync(() => Descendants<Button>(dialog).Any(button => Equals(button.Tag, "retry-artwork")));
            wire.SeasonsGate = null;
            var retry = WorkspaceButton(dialog, "retry-artwork");
            await CaptureWorkspaceSizesAsync(dialog, window, "season-artwork-load-failed", retry);
            Invoke(retry);
            await UntilAsync(() => Descendants<ToggleButton>(dialog).Any(toggle => Equals(toggle.Tag, "lock-season-poster") && toggle.IsEnabled));
            var posterLock = Descendants<ToggleButton>(dialog).Single(toggle => Equals(toggle.Tag, "lock-season-poster"));
            var poster = WorkspaceButton(dialog, "artwork-season-poster");
            await UntilAsync(() => Descendants<Image>(poster).Any(image => image.Source is BitmapImage { PixelWidth: > 0, PixelHeight: > 0 }),
                () => "season slot thumbnail did not decode");
            await UntilAsync(() => Descendants<TextBlock>(dialog).Any(text => text.Text.EndsWith(" · 1")));
            Toggle(posterLock);
            await UntilAsync(() => wire.Season.LockedFields.SequenceEqual([14]) && posterLock.IsEnabled);
            Check(wire.Writes[before].Path.EndsWith("/items/season/metadata")
                && wire.Writes[before].Body.GetRawText() == "{\"lock_fields\":[14]}"
                && wire.Series.LockedFields.Count == 0, "season poster lock wrote another item or another field");

            var backdrop = WorkspaceButton(dialog, "artwork-season-backdrop");
            Invoke(backdrop);
            await UntilAsync(() => Descendants<Button>(dialog).Any(button => Equals(button.Tag, "file:///alternate-backdrop.png")));
            Check(Field<string>(dialog, "_workspaceTab") == "artwork" && Field<EditMetadataDialog?>(dialog, "_activeSeasonEditor") == null,
                "season artwork picker left the Artwork tab");

            var picker = Field<EditMetadataDialog>(dialog, "_inlineSeasonPicker");
            var notice = Field<StackPanel>(picker, "_writeNotice");
            var pickerTitle = Box(picker, "Title");
            var recovery = wire.SeasonLockRecoveryGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Toggle(posterLock);
            await UntilAsync(() => Volatile.Read(ref wire.SeasonReadsAfterRejection) >= 2 && !Field<bool>(picker, "_observingWrite"),
                () => "the inline picker did not settle before the host's recovery read");
            Check(notice.Visibility == Visibility.Visible && pickerTitle.IsReadOnly, "inline controls unblocked during the host's recovery read");
            recovery.SetResult();
            await UntilAsync(() => posterLock.IsEnabled && notice.Visibility == Visibility.Collapsed && !pickerTitle.IsReadOnly,
                () => "inline controls stayed pending after a rejected season lock");
            wire.SeasonLockRecoveryGate = null;
            Check(posterLock.IsChecked == true && wire.Season.LockedFields.SequenceEqual([14]), "rejected season unlock changed the lock");

            Invoke(WorkspaceButton(dialog, "file:///alternate-backdrop.png"));
            await UntilAsync(() => dialog.PrimaryButtonText == "Apply Backdrop" && dialog.IsPrimaryButtonEnabled);
            var backdropCard = Descendants<Border>(dialog).Single(border => Equals(border.Tag, "artwork-card-season-backdrop"));
            await CaptureWorkspaceSizesAsync(dialog, window, "season-artwork-draft", backdropCard);
            {
                // Side by side, the slot list fills its column: when it has to scroll, Lock all ends at the body's bottom padding, and the body itself does not scroll.
                window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(WorkspaceSizes[0].Width, WorkspaceSizes[0].Height));
                var body = Field<ScrollViewer>(dialog, "_scroll");
                var slotList = Field<ScrollViewer>(dialog, "_artworkSlotScroll");
                var lockAll = WorkspaceButton(dialog, "lock-all");
                double RailGap() => body.ActualHeight - body.Padding.Bottom - lockAll.TransformToVisual(body).TransformPoint(new Windows.Foundation.Point(0, lockAll.ActualHeight)).Y;
                await Task.Delay(300);
                await UntilAsync(() => RailGap() >= -.5 && (slotList.ScrollableHeight < 1 || RailGap() < 12) && body.ScrollableHeight < 1,
                    () => $"the season slot list does not fill its column (gap {RailGap():0.#}, list scrolls {slotList.ScrollableHeight:0.#}, body scrolls {body.ScrollableHeight:0.#})");
                Program.Log($"TRACE: season slot list gap {RailGap():0.#}, list scrolls {slotList.ScrollableHeight:0.#}, max {slotList.MaxHeight:0.#}.");
                window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(WorkspaceSizes[^1].Width, WorkspaceSizes[^1].Height));
                await Task.Delay(140);
            }
            Save(dialog);
            await UntilAsync(() => dialog.CloseButtonText == "Done" && wire.Season.LockedFields.SequenceEqual([14, 15]));
            Check(wire.Writes.Last().Path.EndsWith("/season/images/apply"), "season backdrop apply targeted the wrong item");
            Check(Box(dialog, "Title").Text == "Unsaved series title" && wire.Series.Title == "Fixture show",
                "inline season artwork discarded or submitted the series text draft");
            var logo = WorkspaceButton(dialog, "artwork-logo");
            await UntilAsync(() => logo.IsEnabled, () => "the artwork rail stayed disabled after apply readback");
            Invoke(logo);
            await UntilAsync(() => Descendants<TextBlock>(dialog).Any(text => text.Text == "No images available."));
            await CaptureWorkspaceSizesAsync(dialog, window, "artwork-empty-slot", (FrameworkElement)VisualTreeHelper.GetParent(logo));
        }
        finally
        {
            wire.SeasonsGate?.TrySetResult(HttpStatusCode.BadGateway);
            wire.SeasonsGate = null;
            wire.SeasonLockRecoveryGate?.TrySetResult();
            wire.SeasonLockRecoveryGate = null;
            ForceClose(dialog);
            await showing;
            wire.Season.LockedFields.Clear();
        }
    }

    private static async Task CuratorSeasonArtworkAsync(FrameworkElement owner, Window window, WorkspaceWire wire)
    {
        wire.Season.LockedFields = [15, 99];
        var dialog = new EditMetadataDialog(wire.Series) { XamlRoot = owner.XamlRoot };
        var showing = dialog.ShowAsync();
        try
        {
            var images = wire.ImageReads;
            await UntilAsync(() => dialog.CloseButtonText == "Done");
            Invoke(WorkspaceButton(dialog, "artwork"));
            await UntilAsync(() => Descendants<ToggleButton>(dialog).Any(toggle => Equals(toggle.Tag, "lock-season-backdrop") && toggle.IsEnabled));
            Check(wire.ImageReads == images && !Descendants<Button>(dialog).Any(button => Equals(button.Tag, "artwork-season-backdrop")),
                "curator cards offered or queried the provider picker");
            var all = WorkspaceButton(dialog, "lock-all");
            var backdrop = Descendants<ToggleButton>(dialog).Single(toggle => Equals(toggle.Tag, "lock-season-backdrop"));
            Invoke(all);
            await UntilAsync(() => backdrop.IsChecked == true && !backdrop.IsEnabled && all.IsEnabled);
            await CaptureWorkspaceSizesAsync(dialog, window, "curator-season-posters-inherited",
                Descendants<Border>(dialog).Single(card => Equals(card.Tag, "artwork-card-season-poster")));
            await CaptureWorkspaceSizesAsync(dialog, window, "curator-season-backdrops-inherited",
                Descendants<Border>(dialog).Single(card => Equals(card.Tag, "artwork-card-season-backdrop")));
            Invoke(all);
            await UntilAsync(() => backdrop.IsChecked == true && backdrop.IsEnabled);
            Check(wire.Season.LockedFields.SequenceEqual([15, 99]), "inherited series lock changed season slot locks");
        }
        finally { ForceClose(dialog); await showing; }
    }

    private static Task<EditMetadataDialog> PrepareWorkspaceAsync(EditMetadataDialog opening)
    {
        var prepare = typeof(EditMetadataDialog).GetMethod("PrepareWorkspaceAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        return (Task<EditMetadataDialog>)prepare.Invoke(opening, [0L, CancellationToken.None])!;
    }

    private static bool HasTranslation(EditMetadataDialog editor)
        => Descendants<TextBlock>(Field<Dictionary<string, StackPanel>>(editor, "_sections")["general"])
            .Any(text => Localized.GetText(text) == "web.item.translate.heading");

    private static async Task SeasonWorkspaceAsync(FrameworkElement owner, Window window, WorkspaceWire wire)
    {
        wire.Season.LockedFields = [10, 15, 99];
        var episodeLocks = wire.Episode.LockedFields;
        wire.Episode.LockedFields = [17, 99];
        var opening = new EditMetadataDialog(wire.Season) { XamlRoot = owner.XamlRoot };
        var dialog = await PrepareWorkspaceAsync(opening);
        var showing = dialog.ShowAsync();
        try
        {
            await UntilAsync(() => Descendants<Button>(dialog).Any(button => Equals(button.Tag, "season") && Equals(button.Content, "Edit season")));
            Check(Field<string>(dialog, "_workspaceTab") == "seasons"
                && Field<Season>(dialog, "_selectedSeason").ContentId == wire.Season.ContentId
                && Field<EditMetadataDialog?>(dialog, "_activeSeasonEditor") == null,
                "season route did not stop at the selected season");
            await CaptureAsync(dialog, "metadata-workspace-season-entry-narrow.png");
            Check(Descendants<TextBlock>(dialog).Any(text => text.Text == wire.Season.Overview)
                && Descendants<TextBlock>(dialog).Any(text => text.Text == "Locked fields: 3"),
                "season summary does not show the overview and current locked field count");
            await UntilAsync(() => Descendants<ToggleButton>(dialog).Any(button => Equals(button.Tag, "lock-episode-still")
                && button.IsEnabled && button.IsChecked == true && button.Parent is Border { Visibility: Visibility.Visible }),
                () => "the episode row did not show its stored still lock before opening an editor");
            await CaptureWorkspaceSizesAsync(dialog, window, "season-summary");
            Invoke(WorkspaceButton(dialog, "season-artwork"));
            await UntilAsync(() => Field<EditMetadataDialog?>(dialog, "_activeSeasonEditor") is { } active && HasTranslation(active),
                () => "season translation panel is missing");
            var editor = Field<EditMetadataDialog>(dialog, "_activeSeasonEditor");
            Check(Field<string>(editor, "_workspaceTab") == "artwork", "Change artwork did not select the Artwork tab in the season editor");
            var rail = Field<StackPanel>(editor, "_artworkRail");
            var unlock = rail.Children.OfType<Button>().Single(button => Equals(button.Tag, "lock-all"));
            await UntilAsync(() => Descendants<ToggleButton>(rail).Any(button => Equals(button.Tag, "lock-poster")),
                () => "the embedded season Artwork rail did not realize its poster lock");
            var poster = Descendants<ToggleButton>(rail).Single(button => Equals(button.Tag, "lock-poster"));
            Check(unlock.Visibility == Visibility.Visible && Localized.GetContent(unlock) == "web.admin.metadata.artwork.unlockAll"
                && rail.Children.OfType<TextBlock>().Single().Visibility == Visibility.Visible
                && poster.IsChecked == true && !poster.IsEnabled, "own legacy season lock has no unlock action or hint");
            Invoke(unlock);
            await UntilAsync(() => poster.IsEnabled && unlock.Visibility == Visibility.Collapsed);
            Check(wire.Season.LockedFields.SequenceEqual([15, 99]) && wire.Series.LockedFields.Count == 0,
                "season unlock changed another lock or the parent series");
        }
        finally { wire.Episode.LockedFields = episodeLocks; ForceClose(dialog); await showing; }
    }

    private static async Task StandaloneEditorAsync(FrameworkElement owner, MediaItemDetail item, bool resetEnabled)
    {
        var opening = new EditMetadataDialog(item) { XamlRoot = owner.XamlRoot };
        var dialog = await PrepareWorkspaceAsync(opening);
        Check(ReferenceEquals(dialog, opening), "optional workspace failure did not leave the requested item openable");
        var showing = dialog.ShowAsync();
        try
        {
            await UntilAsync(() => HasTranslation(dialog)); // Runs after the Reset capability check.
            var title = Box(dialog, "Title");
            Check(title.Text == item.Title && !title.IsReadOnly, "fallback editor cannot edit the requested item");
            var atomicReset = Field<MetadataResetCapability?>(dialog, "_resetCapability")?.AtomicReset == true;
            Check(Field<Button>(dialog, "_reset").IsEnabled == resetEnabled && atomicReset == resetEnabled,
                "fallback editor did not preserve the expected atomic Reset availability");
        }
        finally { ForceClose(dialog); await showing; }
    }

    private static async Task SeasonWordingAsync(FrameworkElement owner, Window window, WorkspaceWire wire)
    {
        wire.SeasonsFailure = true;
        wire.Series.LockedFields = [0];
        var dialog = new EditMetadataDialog(wire.Series) { XamlRoot = owner.XamlRoot };
        var showing = dialog.ShowAsync();
        try
        {
            await UntilAsync(() => dialog.CloseButtonText == "Done");
            Invoke(WorkspaceButton(dialog, "seasons"));
            await UntilAsync(() => Descendants<Button>(dialog).Any(button => Equals(button.Tag, "retry") && button.Visibility == Visibility.Visible));
            var retry = WorkspaceButton(dialog, "retry");
            Check(Equals(retry.Content, "Try again"), "seasons retry does not use the official wording");
            Check(Descendants<TextBlock>(dialog).Any(text => text.Text == "This title could not be loaded.")
                && Field<TextBlock>(dialog, "_heroFacts").Text == "Show · Locked fields: 1",
                "season load error or workspace header differs from the official wording");
            await CaptureWorkspaceSizesAsync(dialog, window, "season-load-failed");
            wire.SeasonsFailure = false;
            Invoke(retry);
            await UntilAsync(() => Descendants<TextBlock>(dialog).Count(text => text.Text == "Episodes: 1") == 3);
        }
        finally { wire.SeasonsFailure = false; wire.Series.LockedFields.Clear(); ForceClose(dialog); await showing; }
    }

    private static async Task RefreshAfterDoneAsync(FrameworkElement owner, WorkspaceWire wire,
        SiloApiClient client, DetailMetadataChangeHub hub)
    {
        var identity = client.CaptureIdentityContext();
        var revision = MetadataRefreshFlow.GetCatalogRevision(identity);
        var notified = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var watch = hub.Watch(wire.Movie.ContentId, () => client.IsCurrentIdentityContext(identity), (structural, _) =>
        {
            notified.TrySetResult(structural);
            return Task.FromResult(true);
        });
        var dialog = new EditMetadataDialog(wire.Movie) { XamlRoot = owner.XamlRoot };
        var gate = wire.RefreshGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var showing = dialog.ShowAsync();
        try
        {
            await UntilAsync(() => dialog.CloseButtonText == "Done");
            Invoke(WorkspaceButton(dialog, "refresh"));
            await UntilAsync(() => Volatile.Read(ref wire.JobReads) > 0);
            Close(dialog);
            await showing;
            gate.TrySetResult();
            Check(await notified.Task.WaitAsync(TimeSpan.FromSeconds(5)), "refresh lost the structural detail change after Done");
            Check(MetadataRefreshFlow.GetCatalogRevision(identity) == revision + 1, "refresh completion did not advance the catalog revision after Done");
        }
        finally { gate.TrySetResult(); ForceClose(dialog); await showing; wire.RefreshGate = null; }
    }

    private static async Task CuratorWorkspaceAsync(FrameworkElement owner, WorkspaceWire wire)
    {
        var dialog = new EditMetadataDialog(wire.Movie) { XamlRoot = owner.XamlRoot };
        var showing = dialog.ShowAsync();
        try
        {
            var priorImageReads = wire.ImageReads;
            await UntilAsync(() => dialog.CloseButtonText == "Done");
            Invoke(WorkspaceButton(dialog, "artwork"));
            await UntilAsync(() => Descendants<ToggleButton>(dialog).Any(button => Equals(button.Tag, "lock-backdrop") && button.IsEnabled));
            Check(wire.ListingReads == 1 && wire.ImageReads == priorImageReads, "curator opened the admin image endpoint or did not probe scoped listing");
            Check(!Descendants<Button>(dialog).Any(button => Equals(button.Tag, "upload")), "curator was offered an image upload");
            var all = WorkspaceButton(dialog, "lock-all");
            Invoke(all);
            await UntilAsync(() => wire.Movie.LockedFields.Contains(10) && all.IsEnabled);
            var backdrop = Descendants<ToggleButton>(dialog).Single(button => Equals(button.Tag, "lock-backdrop"));
            Check(backdrop.IsChecked == true && !backdrop.IsEnabled, "legacy lock-all did not take precedence over a slot");
            Invoke(all);
            await UntilAsync(() => !wire.Movie.LockedFields.Contains(10) && backdrop.IsEnabled);
            Check(wire.Movie.LockedFields.SequenceEqual([0, 14, 15, 99]), "unlock all cleared individual or unknown locks");
            Close(dialog);
            await showing;
        }
        finally { ForceClose(dialog); await showing; }
    }

    private static async Task LegacyArtworkLockAsync(FrameworkElement owner, WorkspaceWire wire)
    {
        wire.Season.LockedFields = [3];
        var dialog = new EditMetadataDialog(wire.Series) { XamlRoot = owner.XamlRoot };
        var showing = dialog.ShowAsync();
        try
        {
            await UntilAsync(() => dialog.CloseButtonText == "Done");
            Invoke(WorkspaceButton(dialog, "artwork"));
            await UntilAsync(() => Descendants<ToggleButton>(dialog).Any(button => Equals(button.Tag, "lock-season-poster") && button.IsEnabled));
            var poster = Descendants<ToggleButton>(dialog).Single(button => Equals(button.Tag, "lock-season-poster"));
            var before = wire.Writes.Count;
            wire.RejectNextLockChange = true;
            Toggle(poster);
            await UntilAsync(() => wire.Writes.Count == before + 2 && poster.IsEnabled);
            Check(wire.Writes[before].Body.GetRawText() == "{\"lock_fields\":[14]}"
                && wire.Writes.Last().Body.GetRawText() == "{\"locked_fields\":[2,3,14]}"
                && wire.Season.LockedFields.SequenceEqual([2, 3, 14]), "legacy retry lost a concurrent season lock");
        }
        finally { wire.RejectNextLockChange = false; ForceClose(dialog); await showing; }
    }

    private static void Toggle(ToggleButton button)
        => ((IToggleProvider)new ToggleButtonAutomationPeer(button).GetPattern(PatternInterface.Toggle)!).Toggle();

    private static void ForceClose(EditMetadataDialog dialog)
    {
        typeof(EditMetadataDialog).GetField("_allowClose", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(dialog, true);
        dialog.Hide();
    }

    private sealed class WorkspaceWire : HttpMessageHandler
    {
        internal MediaItemDetail Movie { get; } = new() { Type = "movie", ContentId = "movie", Title = "Fixture movie", LockedFields = [15, 99] };
        internal MediaItemDetail Series { get; } = new() { Type = "series", ContentId = "show", Title = "Fixture show" };
        internal MediaItemDetail Season { get; } = new() { Type = "season", ContentId = "season", SeriesId = "show", SeasonNumber = 0, Title = "Specials",
            AirDate = "2026-01-02", Overview = "The season follows the crew on an unexpected detour while they look for a new home.",
            PosterUrl = "https://metadata-workspace.invalid/artwork/season.png", BackdropUrl = "https://metadata-workspace.invalid/artwork/backdrop.png" };
        internal MediaItemDetail FirstSeason { get; } = new() { Type = "season", ContentId = "season-one", SeriesId = "show", SeasonNumber = 1, Title = "Season 1",
            PosterUrl = "https://metadata-workspace.invalid/artwork/season-one.png" };
        internal MediaItemDetail Episode { get; } = new() { Type = "episode", ContentId = "episode", SeriesId = "show", SeasonNumber = 0, EpisodeNumber = 1, Title = "An episode", LockedFields = [99] };
        internal List<Write> Writes { get; } = [];
        internal int ImageReads, ListingReads, JobReads;
        internal bool Curator, TranslationAvailable, SeasonsFailure, RejectNextLockChange;
        internal HttpStatusCode? CapabilityFailure, ListingFailure, SeriesFailure;
        internal TaskCompletionSource? RefreshGate;
        internal TaskCompletionSource<HttpStatusCode>? EpisodeLockGate;
        internal TaskCompletionSource<HttpStatusCode>? SeasonsGate;
        internal TaskCompletionSource? SeasonLockRecoveryGate;
        internal int SeasonReadsAfterRejection = -1;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.Host != "metadata-workspace.invalid") throw new InvalidOperationException("Unexpected fixture server");
            var path = request.RequestUri.AbsolutePath;
            if (path.StartsWith("/artwork/"))
                return new(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aD1cAAAAASUVORK5CYII=")),
                };
            if (path.EndsWith("/catalog/capabilities"))
                return CapabilityFailure is { } capabilityFailure ? Response(capabilityFailure, "{}")
                    : Curator ? Response(HttpStatusCode.Forbidden, "{}")
                    : Ok(new { item_metadata_reset = true, metadata_listing = true, image_slot_locks = true, episode_stills = true });
            if (path.EndsWith("/admin/metadata/items"))
            {
                ListingReads++;
                if (ListingFailure is { } listingFailure) return Response(listingFailure, "{}");
                return Ok(new { items = Array.Empty<object>(), page = new { has_more = false } });
            }
            if (path.EndsWith("/items/show") && SeriesFailure is { } seriesFailure) return Response(seriesFailure, "{}");
            if (path.EndsWith("/items/movie/refresh-metadata")) return Ok(new { id = "workspace-refresh", state = "queued" });
            if (path.EndsWith("/admin/jobs/workspace-refresh") && RefreshGate is { } gate)
            {
                Interlocked.Increment(ref JobReads);
                await gate.Task.WaitAsync(ct);
                return Ok(new { state = "succeeded", terminal = true, item_result = new { new_files = 1 } });
            }
            if (path.EndsWith("/catalog/series/show/seasons"))
            {
                if (SeasonsGate is { } seasonsGate) return Response(await seasonsGate.Task.WaitAsync(ct), "{}");
                return SeasonsFailure ? Response(HttpStatusCode.BadGateway, "{}")
                    : Ok(new { items = new[] { Season, FirstSeason }.Select(season => new
                    {
                        content_id = season.ContentId, season_number = season.SeasonNumber, title = season.Title, episode_count = 1, poster_url = season.PosterUrl,
                    }) });
            }
            if (path.EndsWith("/episodes"))
            {
                var number = path.EndsWith("/0/episodes") ? 0 : 1;
                return Ok(new { items = new[] { new { content_id = "episode", season_number = number, episode_number = 1, title = "An episode",
                    still_url = "https://metadata-workspace.invalid/artwork/still.png" } } });
            }
            if (path.EndsWith("/images"))
            {
                if (Curator) throw new InvalidOperationException("Curator browsed providers");
                ImageReads++;
                var slots = path.Contains("/episode/") ? new[] { "still" } : path.Contains("/season/") ? new[] { "poster", "backdrop" } : new[] { "poster" };
                return Ok(new
                {
                    items = slots.Select(slot => new { type = slot, provider_id = "local", original_url = "file:///alternate-" + slot + ".png",
                        url = "https://metadata-workspace.invalid/artwork/alternate-" + slot + ".png" }),
                    current = slots.ToDictionary(slot => slot + "_url", slot => "local/current-" + slot),
                    page = new { has_more = false },
                });
            }
            if (path.EndsWith("/catalog/custom-tags"))
                return Ok(new { items = new[] { "gore", "war", "family" }.Select(tag => new { tag, title_count = 2 }) });
            if (path.Contains("metadata-ai")) return Ok(new { state = TranslationAvailable ? "available" : "disabled" });
            if (path.Contains("episode-order")) return Ok(new { inherited = true });
            var item = path.Contains("/items/episode") ? Episode : path.Contains("/items/season-one") ? FirstSeason
                : path.Contains("/items/season") ? Season : path.Contains("/items/show") ? Series : Movie;
            // Let the registry's first read settle the observer, but hold the host's recovery read.
            if (request.Method == HttpMethod.Get && item == Season && SeasonLockRecoveryGate is { } recovery
                && Volatile.Read(ref SeasonReadsAfterRejection) >= 0 && Interlocked.Increment(ref SeasonReadsAfterRejection) >= 2)
                await recovery.Task.WaitAsync(ct);
            if (request.Method != HttpMethod.Get)
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                Writes.Add(new(path, body.RootElement.Clone()));
                var changesLocks = body.RootElement.TryGetProperty("lock_fields", out var set) | body.RootElement.TryGetProperty("unlock_fields", out var cleared);
                if (changesLocks && RejectNextLockChange)
                {
                    RejectNextLockChange = false;
                    item.LockedFields.Add(2); // Another curator writes between the artwork pre-read and the 422.
                    return Response(HttpStatusCode.UnprocessableEntity,
                        """{"type":"https://siloserver.org/docs/api/v2/problems/validation_failed","title":"Validation failed","status":422,"errors":[{"location":"body.lock_fields","code":"unknown_field","message":"unexpected property"}]}""");
                }
                if (item == Episode && changesLocks && EpisodeLockGate is { } lockGate)
                    return Response(await lockGate.Task.WaitAsync(ct), "{}");
                if (item == Season && changesLocks && SeasonLockRecoveryGate != null)
                {
                    Volatile.Write(ref SeasonReadsAfterRejection, 0);
                    return Response(HttpStatusCode.Conflict, "{}");
                }
                if (path.EndsWith("/images/apply"))
                {
                    var slot = body.RootElement.GetProperty("type").GetString()!;
                    item.LockedFields = [.. MetadataLockChange.One(ItemArtworkUpload.SlotLock(slot), true).ApplyTo(item.LockedFields)];
                    return Ok(new { content_id = item.ContentId, stored_path = "local/current-" + slot });
                }
                static int[] Fields(JsonElement list) => list.ValueKind == JsonValueKind.Array ? [.. list.EnumerateArray().Select(value => value.GetInt32())] : [];
                if (changesLocks) item.LockedFields = [.. new MetadataLockChange(Fields(set), Fields(cleared)).ApplyTo(item.LockedFields)];
                else if (body.RootElement.TryGetProperty("locked_fields", out var whole)) item.LockedFields = [.. Fields(whole)];
                if (body.RootElement.TryGetProperty("title", out var title)) item.Title = title.GetString()!;
            }
            return Ok(item);
        }

        private static HttpResponseMessage Ok(object body) => Response(HttpStatusCode.OK, JsonSerializer.Serialize(body, Json));
    }
}
