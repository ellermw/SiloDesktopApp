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
        using var services = new ServiceCollection().AddSingleton(client).AddSingleton(auth).AddSingleton(new CatalogApi(client))
            .AddSingleton(new MediaMaintenanceApi(client)).AddSingleton(toast).AddSingleton(changeHub).BuildServiceProvider();
        servicesField.SetValue(null, services);
        try
        {
            window.AppWindow.Move(new Windows.Graphics.PointInt32(-20000, -20000));
            window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(1320, 900));
            window.AppWindow.Show(false);
            await Task.Delay(180);
            await CaseAsync("metadata workspace movie artwork and text draft", () => MovieWorkspaceAsync(owner, wire));
            await CaseAsync("metadata workspace inline season artwork", () => SeasonArtworkAsync(owner, window, wire));
            await CaseAsync("metadata refresh completes after Done", () => RefreshAfterDoneAsync(owner, wire, client, changeHub));
            window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(520, 760));
            await Task.Delay(120);
            wire.TranslationAvailable = true;
            await CaseAsync("metadata workspace nested episode and still picker", () => EpisodeWorkspaceAsync(owner, window, wire));
            await CaseAsync("season summary and legacy all-artwork unlock", () => SeasonWorkspaceAsync(owner, window, wire));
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
            if (Failures.Count != 0) throw new InvalidOperationException(string.Join(" | ", Failures));
        }
        finally { toast.Unregister(); servicesField.SetValue(null, previous); window.Close(); }
    }

    private static Button WorkspaceButton(EditMetadataDialog dialog, string tag)
        => Descendants<Button>(dialog).First(button => Equals(button.Tag, tag) && button.Visibility == Visibility.Visible);

    private static async Task MovieWorkspaceAsync(FrameworkElement owner, WorkspaceWire wire)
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
            Check(wire.Writes.Single().Body.EnumerateObject().Select(member => member.Name).SequenceEqual(["locked_fields"]), "a slot lock sent the text draft");
            await CaptureAsync(dialog, "metadata-workspace-artwork-wide.png");

            Invoke(WorkspaceButton(dialog, "details"));
            await UntilAsync(() => dialog.IsPrimaryButtonEnabled);
            Check(Box(dialog, "Title").Text == "The Draft", "artwork write discarded the text draft");
            Save(dialog);
            await UntilAsync(() => dialog.CloseButtonText == "Done" && wire.Writes.Count == 2);
            Check(wire.Movie.Title == "The Draft" && wire.Movie.LockedFields.SequenceEqual([0, 14, 15, 99]), "text save replaced the artwork or unknown locks");
            Check(showing.Status == Windows.Foundation.AsyncStatus.Started, "modern Save closed the workspace");
            await CaptureAsync(dialog, "metadata-workspace-details-wide.png");
            var bounds = BoundsIn(Descendants<Border>(dialog).First(border => border.Name == "BackgroundElement"), dialog);
            var field = BoundsIn(Box(dialog, "Title"), dialog);
            Check(field.Width > 0 && field.Right <= bounds.Right, $"the wide workspace clips its title field: {field.Right} > {bounds.Right}");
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
            Invoke(Descendants<Button>(frame).Single(button => Equals(button.Tag, "artwork")));
            await UntilAsync(() => Descendants<Button>(frame).Any(button => Equals(button.Tag, "file:///alternate-still.png")));
            var upload = Descendants<Button>(frame).Single(button => Equals(button.Tag, "upload"));
            Check(Name(upload) == "Upload still", "episode picker showed an upload for the wrong slot");
            Check(!Descendants<Button>(dialog).Contains(Field<Button>(editor, "_reset")), "the Details reset action remained visible in the still picker");
            Invoke(WorkspaceButton(dialog, "file:///alternate-still.png"));
            await UntilAsync(() => dialog.IsPrimaryButtonEnabled && dialog.PrimaryButtonText == "Apply Still");
            await CaptureAsync(dialog, "metadata-workspace-still-draft-narrow.png");
            Save(dialog);
            await UntilAsync(() => wire.Episode.LockedFields.SequenceEqual([17, 99]) && dialog.CloseButtonText == "Done");
            var apply = wire.Writes.Last();
            Check(apply.Path.EndsWith("/episode/images/apply") && apply.Body.GetProperty("type").GetString() == "still", "episode still apply targeted the wrong item or slot");
            Check(wire.Series.LockedFields.Count == 0 && wire.Season.LockedFields.Count == 0, "episode still locked its parent");
            Invoke(WorkspaceButton(dialog, "season-back"));
            await UntilAsync(() => Descendants<ToggleButton>(dialog).Any(button => Equals(button.Tag, "lock-episode-still") && button.IsEnabled));
            var stillLock = Descendants<ToggleButton>(dialog).Single(button => Equals(button.Tag, "lock-episode-still"));
            Check(stillLock.IsChecked == true, "opened episode still lock did not adopt apply readback");
            wire.EpisodeLockGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var before = wire.Writes.Count;
            Toggle(stillLock);
            await UntilAsync(() => wire.Writes.Count > before && !stillLock.IsEnabled);
            await CaptureWorkspaceSizesAsync(dialog, window, "episode-still-lock-pending");
            wire.EpisodeLockGate.SetResult(HttpStatusCode.Conflict);
            await UntilAsync(() => stillLock.IsEnabled && stillLock.IsChecked == true);
            wire.EpisodeLockGate = null;
            Check(wire.Episode.LockedFields.SequenceEqual([17, 99]), "rejected still unlock changed a stored lock");
            await CaptureWorkspaceSizesAsync(dialog, window, "episode-still-lock-rejected");
            Toggle(stillLock);
            await UntilAsync(() => stillLock.IsEnabled && stillLock.IsChecked == false && wire.Episode.LockedFields.SequenceEqual([99]));
            Check(wire.Writes.Last().Path.EndsWith("/items/episode")
                && wire.Writes.Last().Body.EnumerateObject().Select(member => member.Name).SequenceEqual(["locked_fields"]),
                "still unlock sent another field or targeted a different item");

            Invoke(WorkspaceButton(dialog, "artwork"));
            await UntilAsync(() => Descendants<Button>(dialog).Any(button => Equals(button.Tag, "lock-all") && button.IsEnabled));
            var all = WorkspaceButton(dialog, "lock-all");
            Invoke(all);
            await UntilAsync(() => wire.Series.LockedFields.Contains(ItemArtworkUpload.AllImagesLock) && all.IsEnabled);
            Invoke(WorkspaceButton(dialog, "seasons"));
            Check(!stillLock.IsEnabled && stillLock.IsChecked == true, "series lock did not cover episode still");
            await CaptureWorkspaceSizesAsync(dialog, window, "episode-still-lock-inherited");
            Invoke(WorkspaceButton(dialog, "artwork"));
            Invoke(all);
            await UntilAsync(() => wire.Series.LockedFields.Count == 0 && all.IsEnabled);
            Close(dialog);
            await showing;
        }
        finally { wire.EpisodeLockGate?.TrySetResult(HttpStatusCode.Conflict); wire.EpisodeLockGate = null; ForceClose(dialog); await showing; }
    }

    private static async Task CaptureWorkspaceSizesAsync(EditMetadataDialog dialog, Window window, string state)
    {
        foreach (var (width, height, size) in new[] { (1320, 900, "wide"), (520, 760, "narrow") })
        {
            window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(width, height));
            await Task.Delay(140);
            foreach (var text in ScrollbarGutterSurfaces.Sizes)
            {
                ScrollbarGutterProbe.TextSize(dialog, text);
                await CaptureAsync(dialog, $"metadata-workspace-{state}-{size}-{text}.png");
            }
            ScrollbarGutterProbe.TextSize(dialog, "default");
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
            Invoke(WorkspaceButton(dialog, "artwork"));
            await UntilAsync(() => Descendants<ToggleButton>(dialog).Any(toggle => Equals(toggle.Tag, "lock-season-poster") && toggle.IsEnabled));
            var posterLock = Descendants<ToggleButton>(dialog).Single(toggle => Equals(toggle.Tag, "lock-season-poster"));
            await UntilAsync(() => Descendants<TextBlock>(dialog).Any(text => text.Text.EndsWith(" · 1")));
            Toggle(posterLock);
            await UntilAsync(() => wire.Season.LockedFields.SequenceEqual([14]) && posterLock.IsEnabled);
            Check(wire.Writes[before].Path.EndsWith("/items/season")
                && wire.Writes[before].Body.EnumerateObject().Select(member => member.Name).SequenceEqual(["locked_fields"])
                && wire.Series.LockedFields.Count == 0, "season poster lock wrote another item or another field");

            Invoke(WorkspaceButton(dialog, "artwork-season-backdrop"));
            await UntilAsync(() => Descendants<Button>(dialog).Any(button => Equals(button.Tag, "file:///alternate-backdrop.png")));
            Check(Field<string>(dialog, "_workspaceTab") == "artwork" && Field<EditMetadataDialog?>(dialog, "_activeSeasonEditor") == null,
                "season artwork picker left the Artwork tab");
            Invoke(WorkspaceButton(dialog, "file:///alternate-backdrop.png"));
            await UntilAsync(() => dialog.PrimaryButtonText == "Apply Backdrop" && dialog.IsPrimaryButtonEnabled);
            await CaptureWorkspaceSizesAsync(dialog, window, "season-artwork-draft");
            Save(dialog);
            await UntilAsync(() => dialog.CloseButtonText == "Done" && wire.Season.LockedFields.SequenceEqual([14, 15]));
            Check(wire.Writes.Last().Path.EndsWith("/season/images/apply"), "season backdrop apply targeted the wrong item");
        }
        finally { ForceClose(dialog); await showing; wire.Season.LockedFields.Clear(); }
    }

    private static async Task CuratorSeasonArtworkAsync(FrameworkElement owner, Window window, WorkspaceWire wire)
    {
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
            await CaptureWorkspaceSizesAsync(dialog, window, "curator-season-artwork-inherited");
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
            await CaptureWorkspaceSizesAsync(dialog, window, "season-summary");
            Invoke(WorkspaceButton(dialog, "season-artwork"));
            await UntilAsync(() => Field<EditMetadataDialog?>(dialog, "_activeSeasonEditor") is { } active && HasTranslation(active),
                () => "season translation panel is missing");
            var editor = Field<EditMetadataDialog>(dialog, "_activeSeasonEditor");
            Check(Field<string>(editor, "_workspaceTab") == "artwork", "Change artwork did not select the Artwork tab in the season editor");
            var rail = Field<StackPanel>(editor, "_artworkRail");
            var unlock = rail.Children.OfType<Button>().Single(button => Equals(button.Tag, "lock-all"));
            var poster = Descendants<ToggleButton>(rail).Single(button => Equals(button.Tag, "lock-poster"));
            Check(unlock.Visibility == Visibility.Visible && Localized.GetContent(unlock) == "web.admin.metadata.artwork.unlockAll"
                && rail.Children.OfType<TextBlock>().Single().Visibility == Visibility.Visible
                && poster.IsChecked == true && !poster.IsEnabled, "own legacy season lock has no unlock action or hint");
            Invoke(unlock);
            await UntilAsync(() => poster.IsEnabled && unlock.Visibility == Visibility.Collapsed);
            Check(wire.Season.LockedFields.SequenceEqual([15, 99]) && wire.Series.LockedFields.Count == 0,
                "season unlock changed another lock or the parent series");
        }
        finally { ForceClose(dialog); await showing; }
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
            AirDate = "2026-01-02", Overview = "The season follows the crew on an unexpected detour while they look for a new home." };
        internal MediaItemDetail Episode { get; } = new() { Type = "episode", ContentId = "episode", SeriesId = "show", SeasonNumber = 0, EpisodeNumber = 1, Title = "An episode", LockedFields = [99] };
        internal List<Write> Writes { get; } = [];
        internal int ImageReads, ListingReads, JobReads;
        internal bool Curator, TranslationAvailable;
        internal HttpStatusCode? CapabilityFailure, ListingFailure, SeriesFailure;
        internal TaskCompletionSource? RefreshGate;
        internal TaskCompletionSource<HttpStatusCode>? EpisodeLockGate;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.Host != "metadata-workspace.invalid") throw new InvalidOperationException("Unexpected fixture server");
            var path = request.RequestUri.AbsolutePath;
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
                return Ok(new { items = new[] { new { content_id = "season", season_number = 0, title = "Specials", episode_count = 1 } } });
            if (path.EndsWith("/catalog/series/show/seasons/0/episodes"))
                return Ok(new { items = new[] { new { content_id = "episode", season_number = 0, episode_number = 1, title = "An episode" } } });
            if (path.EndsWith("/images"))
            {
                if (Curator) throw new InvalidOperationException("Curator browsed providers");
                ImageReads++;
                var slots = path.Contains("/episode/") ? new[] { "still" } : path.Contains("/season/") ? new[] { "poster", "backdrop" } : new[] { "poster" };
                return Ok(new
                {
                    items = slots.Select(slot => new { type = slot, provider_id = "local", original_url = "file:///alternate-" + slot + ".png", url = "" }),
                    current = slots.ToDictionary(slot => slot + "_url", slot => "local/current-" + slot),
                    page = new { has_more = false },
                });
            }
            if (path.Contains("metadata-ai")) return Ok(new { state = TranslationAvailable ? "available" : "disabled" });
            if (path.Contains("episode-order")) return Ok(new { inherited = true });
            var item = path.Contains("/items/episode") ? Episode : path.Contains("/items/season") ? Season : path.Contains("/items/show") ? Series : Movie;
            if (request.Method != HttpMethod.Get)
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                Writes.Add(new(path, body.RootElement.Clone()));
                if (item == Episode && body.RootElement.TryGetProperty("locked_fields", out _) && EpisodeLockGate is { } lockGate)
                    return Response(await lockGate.Task.WaitAsync(ct), "{}");
                if (path.EndsWith("/images/apply"))
                {
                    var slot = body.RootElement.GetProperty("type").GetString()!;
                    item.LockedFields = [.. ItemArtworkUpload.UpdateLocks(item.LockedFields, ItemArtworkUpload.SlotLock(slot), true)];
                    return Ok(new { content_id = item.ContentId, stored_path = "local/current-" + slot });
                }
                if (body.RootElement.TryGetProperty("locked_fields", out var locks))
                    item.LockedFields = locks.EnumerateArray().Select(value => value.GetInt32()).ToList();
                if (body.RootElement.TryGetProperty("title", out var title)) item.Title = title.GetString()!;
            }
            return Ok(item);
        }

        private static HttpResponseMessage Ok(object body) => Response(HttpStatusCode.OK, JsonSerializer.Serialize(body, Json));
    }
}
