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
        owner.Children.Add(toasts);
        toast.Register(toasts, owner.DispatcherQueue);
        using var services = new ServiceCollection().AddSingleton(client).AddSingleton(auth).AddSingleton(new CatalogApi(client))
            .AddSingleton(new MediaMaintenanceApi(client)).AddSingleton(toast).BuildServiceProvider();
        servicesField.SetValue(null, services);
        try
        {
            window.AppWindow.Move(new Windows.Graphics.PointInt32(-20000, -20000));
            window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(1320, 900));
            window.AppWindow.Show(false);
            await Task.Delay(180);
            await CaseAsync("metadata workspace movie artwork and text draft", () => MovieWorkspaceAsync(owner, wire));
            window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(520, 760));
            await Task.Delay(120);
            await CaseAsync("metadata workspace nested episode and still picker", () => EpisodeWorkspaceAsync(owner, wire));
            wire.Curator = true;
            auth.SetCurrentUser(new() { Id = "fixture", Role = "user", Permissions = [AuthorizationPolicy.MetadataCuration] });
            await CaseAsync("metadata workspace curator locks without provider access", () => CuratorWorkspaceAsync(owner, wire));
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

    private static async Task EpisodeWorkspaceAsync(FrameworkElement owner, WorkspaceWire wire)
    {
        var opening = new EditMetadataDialog(wire.Episode) { XamlRoot = owner.XamlRoot };
        var prepare = typeof(EditMetadataDialog).GetMethod("PrepareWorkspaceAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var dialog = await (Task<EditMetadataDialog>)prepare.Invoke(opening, [0L, CancellationToken.None])!;
        var showing = dialog.ShowAsync();
        try
        {
            await UntilAsync(() => Field<EditMetadataDialog?>(dialog, "_activeSeasonEditor") != null,
                () => "The episode editor did not open: " + string.Join(" | ", Descendants<TextBlock>(dialog).Select(text => text.Text).Where(text => text.Length > 0)));
            var editor = Field<EditMetadataDialog>(dialog, "_activeSeasonEditor");
            var frame = Field<Grid>(editor, "_embeddedFrame");
            Check(Box(editor, "Title").Text == wire.Episode.Title && Field<string>(dialog, "_workspaceTab") == "seasons", "episode route did not select the episode in its series");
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
            Close(dialog);
            await showing;
        }
        finally { ForceClose(dialog); await showing; }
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
        internal MediaItemDetail Season { get; } = new() { Type = "season", ContentId = "season", SeriesId = "show", SeasonNumber = 0, Title = "Specials" };
        internal MediaItemDetail Episode { get; } = new() { Type = "episode", ContentId = "episode", SeriesId = "show", SeasonNumber = 0, EpisodeNumber = 1, Title = "An episode", LockedFields = [99] };
        internal List<Write> Writes { get; } = [];
        internal int ImageReads, ListingReads;
        internal bool Curator;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.Host != "metadata-workspace.invalid") throw new InvalidOperationException("Unexpected fixture server");
            var path = request.RequestUri.AbsolutePath;
            if (path.EndsWith("/catalog/capabilities"))
                return Curator ? Response(HttpStatusCode.Forbidden, "{}")
                    : Ok(new { item_metadata_reset = true, metadata_listing = true, image_slot_locks = true, episode_stills = true });
            if (path.EndsWith("/admin/metadata/items"))
            {
                ListingReads++;
                return Ok(new { items = Array.Empty<object>(), page = new { has_more = false } });
            }
            if (path.EndsWith("/catalog/series/show/seasons"))
                return Ok(new { items = new[] { new { content_id = "season", season_number = 0, title = "Specials", episode_count = 1 } } });
            if (path.EndsWith("/catalog/series/show/seasons/0/episodes"))
                return Ok(new { items = new[] { new { content_id = "episode", season_number = 0, episode_number = 1, title = "An episode" } } });
            if (path.EndsWith("/images"))
            {
                if (Curator) throw new InvalidOperationException("Curator browsed providers");
                ImageReads++;
                var slot = path.Contains("/episode/") ? "still" : "poster";
                return Ok(new
                {
                    items = new[] { new { type = slot, provider_id = "local", original_url = "file:///alternate-" + slot + ".png", url = "" } },
                    current = new Dictionary<string, string> { [slot + "_url"] = "local/current-" + slot },
                    page = new { has_more = false },
                });
            }
            if (path.Contains("metadata-ai")) return Ok(new { state = "disabled" });
            if (path.Contains("episode-order")) return Ok(new { inherited = true });
            var item = path.Contains("/items/episode") ? Episode : path.Contains("/items/season") ? Season : path.Contains("/items/show") ? Series : Movie;
            if (request.Method != HttpMethod.Get)
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                Writes.Add(new(path, body.RootElement.Clone()));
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
