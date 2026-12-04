using System.Net;
using System.Reflection;
using System.Runtime.InteropServices.WindowsRuntime;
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
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Helpers;
using SiloPlayer.Core.Services;
using SiloPlayer.Services;
using SiloPlayer.Messaging;
using CommunityToolkit.Mvvm.Messaging;
using SiloPlayer.Views.Dialogs;
using Windows.Graphics.Imaging;
using Windows.Storage;

internal static partial class ConditionalEditorsNativeFixture
{
    private static readonly List<string> Failures = [];
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    internal static async Task RunAsync(StackPanel parent)
    {
        Failures.Clear();
        var field = typeof(SiloPlayer.App).GetField("_services", BindingFlags.NonPublic | BindingFlags.Static)!;
        var previous = field.GetValue(null);
        var window = new Window { Content = new Grid { Background = (Brush)Application.Current.Resources["AppBackgroundBrush"] } };
        var owner = (Grid)window.Content;
        using var wire = new Wire(); using var http = new HttpClient(wire);
        var client = new SiloApiClient(http); client.SetBaseUrl("https://editors-fixture.invalid");
        using var auth = new AuthService(client, new AuthApi(client));
        auth.SetTokens("fixture-only", "fixture-refresh-only", 86400); Admin(auth);
        var toast = new ToastService(); var toasts = new ToastContainer(); owner.Children.Add(toasts); toast.Register(toasts, owner.DispatcherQueue);
        using var services = new ServiceCollection().AddSingleton(client).AddSingleton(auth).AddSingleton(new PeopleApi(client)).AddSingleton(new CatalogApi(client))
            .AddSingleton(new MediaMaintenanceApi(client)).AddSingleton(new CardOverlayService(new SettingsApi(client))).AddSingleton(toast).BuildServiceProvider();
        field.SetValue(null, services);
        try
        {
            window.AppWindow.Move(new Windows.Graphics.PointInt32(-20000, -20000));
            window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(1100, 900)); window.AppWindow.Show(false); await Task.Delay(160);
            await CaseAsync("editor wide capture and Cancel", () => CaptureEditorsAsync(owner, wire, "wide"));
            await CaseAsync("metadata field names and lock toggles wide", () => FieldNamesAsync(owner, wire, "wide"));
            await CaseAsync("metadata overview box wide", () => OverviewBoxAsync(owner, wire, "wide"));
            await CaseAsync("metadata series season episode field rows", () => VariantRowsAsync(owner, wire));
            window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(460, 740)); await Task.Delay(160);
            await CaseAsync("editor narrow capture and Cancel", () => CaptureEditorsAsync(owner, wire, "narrow"));
            await CaseAsync("metadata field names and lock toggles narrow", () => FieldNamesAsync(owner, wire, "narrow"));
            await CaseAsync("metadata overview box narrow", () => OverviewBoxAsync(owner, wire, "narrow"));
            window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(1100, 900)); await Task.Delay(120);
            await CaseAsync("metadata unchanged save", () => UnchangedAsync(new EditMetadataDialog(Movie()), owner, wire));
            await CaseAsync("metadata tag entry duplicate removal and save", () => TagsAsync(owner, wire));
            await CaseAsync("audiobook form fields hidden controls and owned save", () => AudiobookAsync(owner, wire));
            await CaseAsync("audiobook save omits already satisfied locks", () => SatisfiedLocksAsync(owner, wire));
            await CaseAsync("audiobook Cancel during pre-save read", () => CancelLockReadAsync(owner, wire));
            await CaseAsync("scoped audiobook card curator hints search and match", () => AudiobookMatchAsync(owner, wire, auth));
            await CaseAsync("person unchanged save", () => UnchangedAsync(new EditPersonDialog(Person()), owner, wire));
            await CaseAsync("metadata diff clear pending rejection retry", () => MetadataSaveAsync(owner, wire));
            await CaseAsync("person diff clear pending rejection retry", () => PersonSaveAsync(owner, wire));
            await CaseAsync("image immediate apply Cancel", () => ImageAsync(owner, wire, false));
            await CaseAsync("image current lock merge with metadata save", () => ImageAsync(owner, wire, true));
            await CaseAsync("legacy image readback does not replay a remotely removed lock", () => ImageAsync(owner, wire, true, unlockRemotely: true));
            await CaseAsync("image pending tab switch keeps submitted type", () => ImageTabSwitchAsync(owner, wire));
            await CaseAsync("image close reopen retains write until refetch", () => ImageReopenAsync(owner, wire));
            await CaseAsync("save succeeds and publishes despite failed refetch", () => AcceptedWriteFailedRefetchAsync(owner, wire, false));
            await CaseAsync("image succeeds with Retry after failed refetch", () => AcceptedWriteFailedRefetchAsync(owner, wire, true));
            foreach (var translated in new[] { 0, 1, 3 })
                await CaseAsync("translation result " + translated, () => TranslationAsync(owner, wire, translated));
            window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(460, 740)); await Task.Delay(120);
            await CaseAsync("narrow translation visibility", () => TranslationVisibilityAsync(owner, wire));
            window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(1100, 900)); await Task.Delay(100);
            _toastHost = toasts;
            foreach (var width in new[] { 1440, 800 })
            {
                window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(width, 900)); await Task.Delay(180);
                await CaseAsync($"artwork upload controls {width}", () => UploadControlsAsync(owner, wire, auth, width));
                await CaseAsync($"artwork upload refused files {width}", () => UploadRefusedAsync(owner, wire, width));
                await CaseAsync($"artwork upload busy then current {width}", () => UploadBusyThenCurrentAsync(owner, wire, width));
            }
            window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(1100, 900)); await Task.Delay(120);
            await CaseAsync("artwork upload failure is not retried", () => UploadFailureAsync(owner, wire));
            await CaseAsync("artwork upload reply after account switch is dropped", () => UploadReplyAfterSwitchAsync(owner, wire, auth));
            await CaseAsync("permission revocation metadata/person/images", () => PermissionAsync(owner, wire, auth));
            if (Failures.Count > 0) throw new InvalidOperationException("Conditional editor native failures: " + string.Join(" | ", Failures));
            Program.Log("PASS conditional editor native wide/narrow, unchanged and Cancel no-write, diff-only/null, pending/rejection retry, immediate image/lock merge and revoked permissions");
        }
        finally { toast.Unregister(); field.SetValue(null, previous); window.Close(); }
    }
    private static void Admin(AuthService auth)
    {
        auth.SetCurrentUser(new() { Id = "fixture", Username = "Fixture", Role = "admin" });
        auth.SelectProfile("fixture", profile: new() { Id = "fixture", Name = "Primary", IsPrimary = true });
    }
    private static MediaItemDetail Movie() => new() { ContentId = "fixture-movie", Type = "movie", Title = "Fixture Movie", Overview = "An isolated movie overview.", Year = 2025, Runtime = 120, ReleaseDate = "2025-01-02", Genres = ["Drama"], LockedFields = [3] };
    private static Person Person() => new() { Id = "fixture-person", Name = "Fixture Person", Bio = "An isolated biography.", BirthDate = "1970-01-02", Birthplace = "Fixture City", Homepage = "https://fixture.invalid", TmdbId = "123" };
    private static async Task CaseAsync(string label, Func<Task> run)
    {
        try { await run(); Program.Log("PASS editor case " + label); }
        catch (Exception ex) { Failures.Add(label + ": " + ex.Message); Program.Log("FAIL editor case " + label + ": " + ex); }
    }
    private static void Check(bool condition, string message) { if (!condition) { Failures.Add(message); Program.Log("FAIL " + message); } }
    private static async Task CaptureEditorsAsync(FrameworkElement owner, Wire wire, string size)
    {
        wire.Reset();
        var metadata = new EditMetadataDialog(Movie()) { XamlRoot = owner.XamlRoot }; var showing = metadata.ShowAsync(); await Task.Delay(150);
        try
        {
            var expectedWidth = size == "wide" ? 1100 : 460;
            var expectedHeight = size == "wide" ? 900 : 740;
            Check(Math.Abs(owner.XamlRoot.Size.Width - expectedWidth) < 1 && Math.Abs(owner.XamlRoot.Size.Height - expectedHeight) < 1,
                "editor capture viewport does not match the requested client size");
            Program.Log("TRACE editor " + size + " viewport " + owner.XamlRoot.Size.Width + "x" + owner.XamlRoot.Size.Height);
            var texts = Descendants<TextBlock>(metadata).ToArray();
            Check(texts.Any(text => text.Text == "Movie" && Math.Abs(text.FontSize - 11) < .1), "metadata header type chip absent");
            Check(texts.Any(text => text.Text == "1 locked"), "metadata header locked count absent");
            var navigation = Field<StackPanel>(metadata, "_navigation");
            Check(navigation.Orientation == (size == "narrow" ? Orientation.Horizontal : Orientation.Vertical), "metadata navigation does not match viewport");
            Check(navigation.Children.OfType<Button>().First().BorderThickness == (size == "narrow" ? new Thickness(0, 0, 0, 2) : new Thickness(0, 0, 2, 0)),
                "metadata active tab has no responsive selection edge");
            var tabs = navigation.Children.OfType<Button>().ToArray();
            if (size == "wide")
            {
                var firstTab = tabs[0].TransformToVisual(metadata).TransformPoint(new Windows.Foundation.Point());
                var secondTab = tabs[1].TransformToVisual(metadata).TransformPoint(new Windows.Foundation.Point());
                Check(Math.Abs(secondTab.Y - firstTab.Y - 36) < 1, "metadata tabs retain an extra inter-tab gap absent from the WebUI");
            }
            var fields = Field<Dictionary<string, TextBox>>(metadata, "_textInputs");
            if (size == "narrow") Check(Math.Abs(fields["title"].ActualWidth - 426) < 1,
                "narrow metadata fields lose32px to a duplicate outer horizontal gutter");
            var sort = fields["sort_title"].TransformToVisual(metadata).TransformPoint(new Windows.Foundation.Point());
            var original = fields["original_title"].TransformToVisual(metadata).TransformPoint(new Windows.Foundation.Point());
            Check(size == "wide" ? Math.Abs(sort.Y - original.Y) < 2 && original.X > sort.X : original.Y > sort.Y,
                "metadata sort/original title fields do not follow responsive pairs");
            Check(fields["overview"].ActualHeight == 100 && fields["title"].ActualHeight == 36, "metadata input/overview geometry differs from current editor");
            Check(fields.Values.All(input => input.CornerRadius.TopLeft == 10), "metadata fields override the actual theme-derived10px source corners");
            var primary = Descendants<Button>(metadata).Single(button => button.Name == "PrimaryButton");
            Check(size == "narrow" || primary.ActualWidth < 180, "wide metadata Save still expands across the footer");
            Program.Log("TRACE metadata " + size + " body=" + Field<Grid>(metadata, "_root").ActualWidth + "x" + Field<Grid>(metadata, "_root").ActualHeight);
            Check(metadata.CornerRadius.TopLeft == 12, "metadata dialog corner radius differs from current editor");
            await CaptureAsync(metadata, $"edit-metadata-{size}-general.png");
            Section(metadata, "Dates & Ratings"); await Task.Delay(80);
            Check(Descendants<TextBlock>(metadata).Any(text => text.Text == "RATINGS"), "metadata ratings section heading disappears before its fields are realized");
            await CaptureAsync(metadata, $"edit-metadata-{size}-dates.png");
            Section(metadata, "Tags & Genres"); await Task.Delay(80); metadata.UpdateLayout();
            var tags = Field<Dictionary<string, MetadataTagsInput>>(metadata, "_tagInputs")["genres"];
            var tagEntry = Descendants<TextBox>(tags).Single();
            var tagRemove = Descendants<Button>(tags).First();
            var entryTop = tagEntry.TransformToVisual(tags).TransformPoint(new Windows.Foundation.Point()).Y;
            var chipTop = tagRemove.TransformToVisual(tags).TransformPoint(new Windows.Foundation.Point()).Y;
            Check(Math.Abs(entryTop - chipTop) < 10 && tags.ActualHeight <= 40, "metadata tags and entry are split into separate rows instead of one outlined field");
            await CaptureAsync(metadata, $"edit-metadata-{size}-tags.png");
            Section(metadata, "External IDs"); await Task.Delay(80);
            var imdb = fields["imdb_id"].TransformToVisual(metadata).TransformPoint(new Windows.Foundation.Point());
            var tmdb = fields["tmdb_id"].TransformToVisual(metadata).TransformPoint(new Windows.Foundation.Point());
            Check(Math.Abs(imdb.X - tmdb.X) < 1 && tmdb.Y > imdb.Y && Math.Abs(fields["imdb_id"].ActualWidth - fields["tmdb_id"].ActualWidth) < 1,
                "metadata External IDs are not full-width stacked rows");
            Section(metadata, "Images"); await Task.Delay(100); metadata.UpdateLayout();
            var imageSection = Field<Dictionary<string, StackPanel>>(metadata, "_sections")["images"];
            var artwork = imageSection.Children.OfType<WrapPanel>().Single();
            var firstImage = Descendants<Image>(artwork.Children.OfType<Button>().First()).Single();
            Check(size != "wide" || Math.Abs(firstImage.ActualWidth - 192.5) < 1,
                "metadata poster widths wrap the fourth desktop image into another row");
            if (size == "wide")
            {
                var posterCards = artwork.Children.OfType<Button>().ToArray();
                Check(posterCards.Length == 4 && Math.Abs(posterCards[3].TransformToVisual(artwork).TransformPoint(new Windows.Foundation.Point()).Y - posterCards[0].TransformToVisual(artwork).TransformPoint(new Windows.Foundation.Point()).Y) < 1,
                    "four actual poster choices must stay on the first desktop row after native layout rounding");
            }
            Check(imageSection.Children.OfType<Button>().Single().Visibility == Visibility.Collapsed,
                "metadata image Apply action occupies space before an image is selected");
            await CaptureAsync(metadata, $"edit-metadata-{size}-images.png");
            Close(metadata); await showing;
            Check(wire.Writes.Count == 0, "metadata Cancel performed a write");
        }
        finally { metadata.Hide(); await showing; }
        var person = new EditPersonDialog(Person()) { XamlRoot = owner.XamlRoot }; showing = person.ShowAsync(); await Task.Delay(150);
        try
        {
            var inputs = Field<Dictionary<string, TextBox>>(person, "_inputs");
            Check(inputs.Count == 9 && inputs["bio"].MinHeight == 128, "person nine-field biography contract absent");
            Check(inputs.Values.All(input => input.CornerRadius.TopLeft == 10), "person fields override the actual theme-derived10px source corners");
            Check(Grid.GetColumnSpan((FrameworkElement)inputs["birth_date"].Parent) == (size == "narrow" ? 2 : 1), "person dates do not follow responsive columns");
            Check(person.CornerRadius.TopLeft == 12, "person dialog corner radius differs from current editor");
            if (size == "narrow")
            {
                var backdrop = Descendants<Border>(person).Single(border => border.Name == "BackgroundElement");
                Check(backdrop.ActualHeight <= 676 && backdrop.ActualHeight > 650, "person narrow shell exceeds its reference viewport margin");
                Check(Math.Abs(backdrop.ActualWidth - 428) < 1, "person narrow shell shrinks away its reference scrollbar reserve");
                // The 378px body less the 16px scrollbar gutter (#415, #436); the buttons under the fields are inset to the same width.
                Check(Math.Abs(inputs["name"].ActualWidth - 362) < 1, "person narrow fields do not leave the scrollbar its 16px gutter");
            }
            var personSave = Descendants<Button>(person).Single(button => button.Name == "PrimaryButton");
            Check(size == "narrow" || personSave.ActualWidth < 180, "wide person Save still expands across the footer");
            await CaptureAsync(person, $"edit-person-{size}.png"); Close(person); await showing;
            Check(wire.Writes.Count == 0, "person Cancel performed a write");
        }
        finally { person.Hide(); await showing; }
    }
    private static async Task VariantRowsAsync(FrameworkElement owner, Wire wire)
    {
        foreach (var type in new[] { "series", "season", "episode" })
        {
            var dialog = new EditMetadataDialog(new MediaItemDetail { ContentId = "fixture-" + type, Type = type, Title = "Fixture " + type }) { XamlRoot = owner.XamlRoot };
            var showing = dialog.ShowAsync(); await Task.Delay(120);
            try
            {
                var groups = Field<Dictionary<string, FrameworkElement>>(dialog, "_fieldGroups");
                if (type == "series")
                {
                    Check(groups.ContainsKey("content_rating"), "series lost its content rating editor");
                    Check(!groups.ContainsKey("status"), "series exposes the retired status editor");
                }
                else
                    Check(!groups.ContainsKey("content_rating") && groups.ContainsKey("season_number"), type + " must expose its own number and omit the inherited rating");
                if (type == "season") Check(!groups.ContainsKey("sort_title"), "season exposes a sort title even though seasons order by number");
                if (type == "episode")
                {
                    var season = groups["season_number"].TransformToVisual(dialog).TransformPoint(new Windows.Foundation.Point());
                    var number = groups["episode_number"].TransformToVisual(dialog).TransformPoint(new Windows.Foundation.Point());
                    var runtime = groups["runtime"].TransformToVisual(dialog).TransformPoint(new Windows.Foundation.Point());
                    Check(number.Y > season.Y && Math.Abs(number.Y - runtime.Y) < 2 && runtime.X > number.X,
                        "episode number/runtime does not use the subsequent paired row");
                }
                var sections = Field<Dictionary<string, StackPanel>>(dialog, "_sections");
                if (type != "episode" && sections.ContainsKey("images")) { Section(dialog, "Images"); await Task.Delay(60); }
                var hints = sections.TryGetValue("images", out var images)
                    ? Descendants<TextBlock>(images).Where(text => text.Text.StartsWith("Only seeing one poster?", StringComparison.Ordinal)).ToArray() : [];
                Check(hints.Length == (type == "season" ? 1 : 0), "season artwork plugin-update notice must appear only for seasons");
                if (type == "season" && hints.Length == 1) Check(hints[0].FontSize == 11 && hints[0].TextWrapping == TextWrapping.Wrap, "season artwork notice must wrap at current source size");
                Close(dialog); await showing;
                Check(wire.Writes.Count == 0, "metadata variant inspection performed a write");
            }
            finally { dialog.Hide(); await showing; }
        }
    }

    private static async Task UnchangedAsync(ContentDialog dialog, FrameworkElement owner, Wire wire)
    {
        wire.Reset(); dialog.XamlRoot = owner.XamlRoot; var showing = dialog.ShowAsync(); await Task.Delay(140);
        try { Save(dialog); await UntilAsync(() => showing.Status != Windows.Foundation.AsyncStatus.Started); Check(wire.Writes.Count == 0, "unchanged editor saved fields"); }
        finally { dialog.Hide(); await showing; }
    }
    private static async Task MetadataSaveAsync(FrameworkElement owner, Wire wire)
    {
        wire.Reset(); wire.PatchGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var dialog = new EditMetadataDialog(Movie()) { XamlRoot = owner.XamlRoot }; var showing = dialog.ShowAsync(); await Task.Delay(150);
        try
        {
            Box(dialog, "Title").Text = "Changed Movie"; Section(dialog, "Dates & Ratings"); Box(dialog, "Release Date").Text = "";
            Program.Log("TRACE metadata before Save draft=" + JsonSerializer.Serialize(Field<MetadataEditState>(dialog, "_state").Changes(Movie().LockedFields)));
            Save(dialog); await UntilAsync(() => wire.Writes.Count == 1, () => "metadata initial PATCH: writes=" + wire.Writes.Count + ", primary=" + dialog.IsPrimaryButtonEnabled + ", text=" + dialog.PrimaryButtonText + ", draft=" + JsonSerializer.Serialize(Field<MetadataEditState>(dialog, "_state").Changes(Movie().LockedFields)) + ", visible=" + showing.Status + ", notifications=" + string.Join(";", Descendants<TextBlock>(owner).Select(text => text.Text)));
            Program.Log("TRACE metadata first PATCH=" + wire.Writes[0].Body.GetRawText());
            Check(!dialog.IsPrimaryButtonEnabled && dialog.PrimaryButtonText == "Saving...", "metadata save remains enabled while pending");
            var payload = wire.Writes[0].Body;
            Check(payload.GetProperty("title").GetString() == "Changed Movie" && payload.GetProperty("release_date").ValueKind == JsonValueKind.Null, "metadata title/date payload incorrect");
            Check(payload.EnumerateObject().Select(value => value.Name).Order().SequenceEqual(new[] { "locked_fields", "release_date", "title" }), "metadata save includes unchanged fields");
            Check(payload.GetProperty("locked_fields").EnumerateArray().Select(value => value.GetInt32()).SequenceEqual(new[] { 0, 3, 13 }), "metadata save lost inherited or automatic locks");
            await CaptureAsync(dialog, "edit-metadata-pending.png");
            wire.PatchGate.SetResult(Response(HttpStatusCode.UnprocessableEntity, "{\"error\":\"validation_failed\",\"message\":\"Fixture rejection\"}"));
            await UntilAsync(() => dialog.IsPrimaryButtonEnabled, () => "metadata rejection: writes=" + wire.Writes.Count + ", primary=" + dialog.IsPrimaryButtonEnabled + ", text=" + dialog.PrimaryButtonText); Program.Log("TRACE metadata rejected and draft restored"); Check(showing.Status == Windows.Foundation.AsyncStatus.Started, "metadata rejection closed the dialog");
            await CaptureAsync(dialog, "edit-metadata-rejected.png"); wire.PatchGate = null; Save(dialog); await showing;
            Check(wire.Writes.Count == 2 && wire.Writes[1].Body.GetRawText() == payload.GetRawText() && dialog.HasSaved, "metadata retry discarded draft or reported failure");
        }
        finally { wire.PatchGate?.TrySetResult(Response(HttpStatusCode.OK, JsonSerializer.Serialize(Movie(), Json))); dialog.Hide(); await showing; }
    }
    private static async Task PersonSaveAsync(FrameworkElement owner, Wire wire)
    {
        wire.Reset(); wire.PatchGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var dialog = new EditPersonDialog(Person()) { XamlRoot = owner.XamlRoot }; var showing = dialog.ShowAsync(); await Task.Delay(140);
        try
        {
            var inputs = Field<Dictionary<string, TextBox>>(dialog, "_inputs"); inputs["name"].Text = "Changed Person"; inputs["birth_date"].Text = "";
            Save(dialog); await UntilAsync(() => wire.Writes.Count == 1);
            Check(!dialog.IsPrimaryButtonEnabled, "person save remains enabled while pending");
            var payload = wire.Writes[0].Body;
            Check(payload.EnumerateObject().Count() == 2 && payload.GetProperty("name").GetString() == "Changed Person" && payload.GetProperty("birth_date").ValueKind == JsonValueKind.Null, "person diff-only/null payload incorrect");
            await CaptureAsync(dialog, "edit-person-pending.png");
            wire.PatchGate.SetResult(Response(HttpStatusCode.UnprocessableEntity, "{\"error\":\"validation_failed\",\"message\":\"Fixture rejection\"}"));
            await UntilAsync(() => dialog.IsPrimaryButtonEnabled); Check(showing.Status == Windows.Foundation.AsyncStatus.Started, "person rejection closed editor");
            wire.PatchGate = null; Save(dialog); await showing;
            Check(wire.Writes.Count == 2 && wire.Writes[1].Body.GetRawText() == payload.GetRawText() && dialog.HasSaved, "person retry discarded draft");
        }
        finally { wire.PatchGate?.TrySetResult(Response(HttpStatusCode.OK, JsonSerializer.Serialize(Person(), Json))); dialog.Hide(); await showing; }
    }
    private static async Task ImageAsync(FrameworkElement owner, Wire wire, bool saveMetadata, bool unlockRemotely = false)
    {
        wire.Reset(); wire.ImageGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var dialog = new EditMetadataDialog(Movie()) { XamlRoot = owner.XamlRoot }; var showing = dialog.ShowAsync(); await Task.Delay(150);
        try
        {
            if (!unlockRemotely) Box(dialog, "Title").Text = "Image and Title";
            Section(dialog, "Images"); await Task.Delay(100);
            var images = Field<Dictionary<string, StackPanel>>(dialog, "_sections")["images"];
            var grid = images.Children.OfType<WrapPanel>().Single(); Invoke(grid.Children.OfType<Button>().Last());
            var apply = images.Children.OfType<Button>().Single(); Invoke(apply); await UntilAsync(() => wire.Writes.Count == 1);
            Check(!dialog.IsPrimaryButtonEnabled && !apply.IsEnabled, "image apply did not inhibit metadata Save");
            Check(wire.Writes[0].Body.GetProperty("original_url").GetString() == "https://fixture.invalid/new-poster" && wire.Writes[0].Body.GetProperty("type").GetString() == "poster" && wire.Writes[0].Body.GetProperty("provider_id").GetString() == "fixture", "image apply request lost original/type/provider");
            await CaptureAsync(dialog, "edit-metadata-image-pending.png");
            wire.ImageGate.SetResult(Response(HttpStatusCode.OK, "{}")); await UntilAsync(() => dialog.IsPrimaryButtonEnabled);
            Check(dialog.HasSaved && Descendants<TextBlock>(grid).Any(text => text.Text == "Current"), "applied image did not immediately update current state");
            if (unlockRemotely)
            {
                Check(Field<MediaItemDetail>(dialog, "_item").LockedFields.Contains(10), "image readback did not confirm the artwork lock");
                wire.DetailItem = Movie(); // Another editor removes the artwork lock after readback.
                Invoke(Field<StackPanel>(dialog, "_navigation").Children.OfType<Button>().Single(button => Equals(button.Tag, "ids")));
                Field<Dictionary<string, TextBox>>(dialog, "_textInputs")["imdb_id"].Text = "tt1234567";
                Save(dialog); await UntilAsync(() => showing.Status != Windows.Foundation.AsyncStatus.Started);
                var payload = wire.Writes.Last().Body;
                Check(wire.Writes.Count == 2 && payload.EnumerateObject().Select(value => value.Name).SequenceEqual(["imdb_id"])
                    && payload.GetProperty("imdb_id").GetString() == "tt1234567", "an ID-only save replayed the removed artwork lock");
            }
            else if (saveMetadata)
            {
                Save(dialog); await showing; var payload = wire.Writes.Last().Body;
                Check(payload.GetProperty("title").GetString() == "Image and Title" && payload.GetProperty("locked_fields").EnumerateArray().Select(value => value.GetInt32()).SequenceEqual(new[] { 0, 3, 10 }), "metadata save did not merge current image lock");
            }
            else { Close(dialog); await showing; Check(wire.Writes.Count == 1, "Cancel wrote metadata or rolled back immediate image"); }
        }
        finally { wire.ImageGate?.TrySetResult(Response(HttpStatusCode.OK, "{}")); dialog.Hide(); await showing; }
    }
    private static async Task AcceptedWriteFailedRefetchAsync(FrameworkElement owner, Wire wire, bool image)
    {
        wire.Reset();
        if (image) wire.DetailGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        else wire.PatchGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var recipient = new object(); var broadcasts = 0;
        WeakReferenceMessenger.Default.Register<MediaSurfaceChanged>(recipient, (_, message) =>
        {
            if (message.Kind == MediaSurfaceChangeKind.ItemMetadataRefreshed && message.ContentId == Movie().ContentId) broadcasts++;
        });
        var dialog = new EditMetadataDialog(Movie()) { XamlRoot = owner.XamlRoot };
        var showing = dialog.ShowAsync();
        try
        {
            await Task.Delay(150);
            StackPanel? images = null;
            if (image)
            {
                Section(dialog, "Images");
                images = Field<Dictionary<string, StackPanel>>(dialog, "_sections")["images"];
                var grid = images.Children.OfType<WrapPanel>().Single();
                await UntilAsync(() => grid.Children.OfType<Button>().Count() == 4);
                Invoke(grid.Children.OfType<Button>().Last()); Invoke(images.Children.OfType<Button>().Single());
            }
            else
            {
                Box(dialog, "Title").Text = "Accepted title"; Save(dialog);
                await UntilAsync(() => wire.Writes.Count == 1);
                // Allow the pre-save lock read; gate only the read after the PATCH.
                wire.DetailGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
                wire.PatchGate!.SetResult(Response(HttpStatusCode.OK, JsonSerializer.Serialize(Movie(), Json)));
            }
            await UntilAsync(() => wire.DetailReads > 0 && broadcasts == 1);
            Check(dialog.HasSaved, "Accepted write was not recorded before reconciliation.");
            wire.DetailGate!.SetException(new HttpRequestException("Synthetic item read failure"));
            if (image)
            {
                await UntilAsync(() => !Field<bool>(dialog, "_imagePending") && Field<bool>(dialog, "_writeRefreshFailed"));
                Check(!dialog.IsPrimaryButtonEnabled && Field<Button>(dialog, "_retryWriteRefresh").Visibility == Visibility.Visible, "Failed reconciliation did not guard Save with Retry.");
                Check(Descendants<TextBlock>(images!).Any(text => text.Text == "Current"), "Accepted image did not update Current after refetch failed.");
                Check(Field<TextBlock>(dialog, "_lockedCount").Text == "2 locked"
                    && !Field<MetadataEditState>(dialog, "_state").CaptureLockEdits().ContainsKey(10),
                    "Accepted image lost its local lock indicator or added it to the metadata draft.");
                wire.DetailGate = null;
                Invoke(Field<Button>(dialog, "_retryWriteRefresh"));
                await UntilAsync(() => dialog.IsPrimaryButtonEnabled);
            }
            else await showing;
            Check(wire.Writes.Count == 1 && broadcasts == 1, "Reconciliation replayed or failed to publish an accepted write.");
        }
        finally
        {
            wire.PatchGate?.TrySetCanceled();
            wire.DetailGate?.TrySetException(new HttpRequestException("Fixture cleanup"));
            WeakReferenceMessenger.Default.UnregisterAll(recipient);
            dialog.Hide(); await showing;
        }
    }

    private static async Task ImageReopenAsync(FrameworkElement owner, Wire wire)
    {
        wire.Reset(); wire.ImageGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        wire.DetailGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var original = new EditMetadataDialog(Movie()) { XamlRoot = owner.XamlRoot };
        var firstShowing = original.ShowAsync();
        EditMetadataDialog? reopened = null;
        Windows.Foundation.IAsyncOperation<ContentDialogResult>? secondShowing = null;
        var registry = SiloPlayer.App.Services.GetRequiredService<MediaMaintenanceApi>().PendingWrites;
        var identity = SiloPlayer.App.Services.GetRequiredService<SiloApiClient>().CaptureIdentityContext();
        try
        {
            await Task.Delay(150); Section(original, "Images");
            var images = Field<Dictionary<string, StackPanel>>(original, "_sections")["images"];
            var grid = images.Children.OfType<WrapPanel>().Single();
            await UntilAsync(() => grid.Children.OfType<Button>().Count() == 4);
            Invoke(grid.Children.OfType<Button>().Last()); Invoke(images.Children.OfType<Button>().Single());
            await UntilAsync(() => wire.Writes.Count == 1);
            Close(original); await firstShowing;
            Check(registry.IsPending(identity, Movie().ContentId), "close canceled or released an accepted image write");
            reopened = new EditMetadataDialog(Movie()) { XamlRoot = owner.XamlRoot };
            secondShowing = reopened.ShowAsync(); await Task.Delay(150);
            Check(!reopened.IsPrimaryButtonEnabled && !Field<Button>(reopened, "_reset").IsEnabled, "reopened editor enabled Save or Reset during an earlier image write");
            Check(Field<TextBlock>(reopened, "_writeStatus").Text == "Saving...", "reopened editor has no visible pending state");
            wire.ImageGate.SetResult(Response(HttpStatusCode.OK, "{}"));
            await UntilAsync(() => wire.DetailReads > 0);
            Check(!reopened.IsPrimaryButtonEnabled && registry.IsPending(identity, Movie().ContentId), "image HTTP completion released Save before refetch");
            var fresh = Movie(); fresh.Title = "Current server title"; fresh.LockedFields = [3, 10];
            wire.DetailGate.SetResult(Response(HttpStatusCode.OK, JsonSerializer.Serialize(fresh, Json)));
            await UntilAsync(() => reopened.IsPrimaryButtonEnabled && Field<Button>(reopened, "_reset").IsEnabled);
            Check(Box(reopened, "Title").Text == fresh.Title, "reopened form saved its stale title over the refetch");
            Check(Field<MetadataEditState>(reopened, "_state").EffectiveLocks(fresh.LockedFields).Contains(10), "reopened form dropped the image lock");
            Close(reopened); await secondShowing;
            Check(wire.Writes.Count == 1, "reopened Cancel wrote metadata");
        }
        finally
        {
            wire.ImageGate.TrySetResult(Response(HttpStatusCode.OK, "{}"));
            var fresh = Movie(); fresh.LockedFields = [3, 10];
            wire.DetailGate.TrySetResult(Response(HttpStatusCode.OK, JsonSerializer.Serialize(fresh, Json)));
            original.Hide(); await firstShowing;
            reopened?.Hide(); if (secondShowing != null) await secondShowing;
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await registry.WaitForIdleAsync(identity, Movie().ContentId, cleanup.Token);
        }
    }
    private static async Task ImageTabSwitchAsync(FrameworkElement owner, Wire wire)
    {
        wire.Reset(); wire.ImageGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var dialog = new EditMetadataDialog(Movie()) { XamlRoot = owner.XamlRoot }; var showing = dialog.ShowAsync(); await Task.Delay(150);
        try
        {
            Section(dialog, "Images");
            var images = Field<Dictionary<string, StackPanel>>(dialog, "_sections")["images"];
            var grid = images.Children.OfType<WrapPanel>().Single();
            await UntilAsync(() => grid.Children.OfType<Button>().Count() == 4);
            Invoke(grid.Children.OfType<Button>().Last());
            Invoke(images.Children.OfType<Button>().Single()); await UntilAsync(() => wire.Writes.Count == 1);
            var tabs = Descendants<StackPanel>(images).Single(panel => panel.Children.OfType<Button>().Any(button => Equals(button.Content, "Backdrops")));
            var backdrop = tabs.Children.OfType<Button>().Single(button => Equals(button.Content, "Backdrops"));
            Check(backdrop.IsEnabled, "source image tabs were disabled during apply"); Invoke(backdrop);
            await UntilAsync(() => grid.Children.OfType<Button>().Count() == 0);
            wire.ImageGate.SetResult(Response(HttpStatusCode.OK, "{}")); await UntilAsync(() => dialog.IsPrimaryButtonEnabled);
            Invoke(tabs.Children.OfType<Button>().Single(button => Equals(button.Content, "Posters")));
            await UntilAsync(() => grid.Children.OfType<Button>().Count() == 4);
            dialog.UpdateLayout(); await Task.Delay(40);
            Check(wire.Writes[0].Body.GetProperty("type").GetString() == "poster", "pending image apply wire changed type");
            var correctCurrent = Descendants<TextBlock>(grid.Children.OfType<Button>().Last()).Any(text => text.Text == "Current")
                && !Descendants<TextBlock>(grid.Children.OfType<Button>().First()).Any(text => text.Text == "Current");
            Check(correctCurrent, "switching image tabs while apply was pending stored the submitted poster as a backdrop");
            Close(dialog); await showing; Check(wire.Writes.Count == 1, "tab switch wrote additional metadata");
            if (correctCurrent) Program.Log("PASS: real pending poster apply survives enabled Backdrops navigation; returning Posters marks the submitted poster Current without extra writes.");
        }
        finally { wire.ImageGate?.TrySetResult(Response(HttpStatusCode.OK, "{}")); dialog.Hide(); await showing; }
    }
    private static async Task TranslationAsync(FrameworkElement owner, Wire wire, int translated)
    {
        wire.Reset(); wire.TranslationTotal = translated;
        var dialog = new EditMetadataDialog(Movie()) { XamlRoot = owner.XamlRoot }; var showing = dialog.ShowAsync();
        try
        {
            await UntilAsync(() => Descendants<Button>(dialog).Any(button => Equals(button.Content, "Translate")),
                () => "translation controls absent; notifications=" + string.Join(";", Descendants<TextBlock>(owner).Select(text => text.Text)));
            var languages = Descendants<ComboBox>(dialog).Single(combo => Equals(combo.Header, "Language"));
            languages.SelectedItem = languages.Items.OfType<ComboBoxItem>().First();
            var button = Descendants<Button>(dialog).Single(button => Equals(button.Content, "Translate"));
            dialog.UpdateLayout();
            var translationY = button.TransformToVisual(dialog).TransformPoint(new Windows.Foundation.Point()).Y;
            var runtime = Field<Dictionary<string, NumberBox>>(dialog, "_numberInputs")["runtime"];
            var runtimeY = runtime.TransformToVisual(dialog).TransformPoint(new Windows.Foundation.Point()).Y;
            Check(translationY < runtimeY, "translation controls are placed after runtime rather than before the content-rating row");
            var scroll = Field<ScrollViewer>(dialog, "_scroll");
            Check(scroll.ScrollableHeight < 1, "wide metadata translation form scrolls despite sufficient viewport space");
            var expected = translated == 0 ? "Nothing to translate — all descriptions are already localized."
                : $"Translated {translated} description{(translated == 1 ? "" : "s")}.";
            Invoke(button); await UntilAsync(() => wire.Writes.Count == 1 && button.IsEnabled && dialog.HasSaved);
            await UntilAsync(() => Descendants<TextBlock>(owner).Any(text => text.Text == expected),
                () => "actual translation completion did not report the precise result: " + expected);
            var payload = wire.Writes[0].Body;
            Check(payload.GetProperty("target_language").GetString() != "" && !payload.GetProperty("include_children").GetBoolean()
                && !payload.GetProperty("force").GetBoolean(), "translation request lost language/movie/force contract");
            Close(dialog); await showing; Check(wire.Writes.Count == 1, "Cancel wrote metadata after immediate translation");
        }
        finally { dialog.Hide(); await showing; wire.TranslationTotal = null; }
    }
    private static async Task TagsAsync(FrameworkElement owner, Wire wire)
    {
        wire.Reset(); var dialog = new EditMetadataDialog(Movie()) { XamlRoot = owner.XamlRoot }; var showing = dialog.ShowAsync(); await Task.Delay(120);
        try
        {
            Section(dialog, "Tags & Genres"); await Task.Delay(60);
            var tags = Field<Dictionary<string, MetadataTagsInput>>(dialog, "_tagInputs")["genres"];
            var input = Descendants<TextBox>(tags).Single();
            // Official #4287: a comma inside an active IME composition is not a tag commit.
            var composition = SiloPlayer.Helpers.ImeCompositionGuard.For(input);
            Check(composition != null, "metadata tag entry has no IME composition tracker");
            if (composition != null)
            {
                composition.Start(); input.Text = "kome,"; await Task.Delay(60);
                Check(tags.Values.SequenceEqual(new[] { "Drama" }) && input.Text == "kome,", "IME composition text with a comma committed a tag mid-conversion");
                composition.Reset(); input.Text = ""; await Task.Delay(30);
            }
            input.Text = "Comedy, Drama"; await Task.Delay(60);
            Check(tags.Values.SequenceEqual(new[] { "Drama", "Comedy" }), "comma tag entry loses input or duplicates an existing value");
            var remove = Descendants<Button>(tags).Single(button => Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(button) == "Remove Drama");
            Invoke(remove); await Task.Delay(60);
            Check(tags.Values.SequenceEqual(new[] { "Comedy" }) && Descendants<TextBox>(tags).Single().Text.Length == 0,
                "inline tag removal loses the remaining value or restores committed text");
            Save(dialog); await UntilAsync(() => wire.Writes.Count == 1 && dialog.HasSaved); await showing;
            Check(wire.Writes[0].Body.GetProperty("genres").EnumerateArray().Select(value => value.GetString()).SequenceEqual(new[] { "Comedy" }),
                "tag changes do not reach the metadata diff write");
        }
        finally { dialog.Hide(); await showing; }
    }
    private static async Task AudiobookAsync(FrameworkElement owner, Wire wire)
    {
        wire.Reset(); wire.TranslationTotal = 3;
        var book = new MediaItemDetail { ContentId = "fixture-audiobook", Type = "audiobook", Title = "Fixture Book", Year = 2019, ReleaseDate = "2019-01-02", Genres = ["Fiction"], LockedFields = [9, 10, 42] };
        wire.DetailItem = book;
        var dialog = new EditMetadataDialog(book) { XamlRoot = owner.XamlRoot }; var showing = dialog.ShowAsync(); await Task.Delay(140);
        try
        {
            var sections = Field<Dictionary<string, StackPanel>>(dialog, "_sections");
            Check(sections.Keys.Order().SequenceEqual(new[] { "dates", "general", "tags" }), "audiobook exposes video IDs or image sections");
            var text = Field<Dictionary<string, TextBox>>(dialog, "_textInputs");
            Check(text.Keys.Order().SequenceEqual(new[] { "content_rating", "original_title", "overview", "release_date", "sort_title", "tagline", "title" }), "audiobook text field set differs from upstream");
            var numbers = Field<Dictionary<string, NumberBox>>(dialog, "_numberInputs");
            Check(numbers.Keys.SequenceEqual(new[] { "year" }), "audiobook exposes video ratings, runtime or episode numbers");
            var tags = Field<Dictionary<string, MetadataTagsInput>>(dialog, "_tagInputs");
            Check(tags.Keys.Order().SequenceEqual(new[] { "countries", "genres", "studios" }), "audiobook tag field set differs from upstream");
            var reset = Field<Button>(dialog, "_reset");
            Check(reset.Visibility == Visibility.Collapsed && !reset.IsEnabled, "audiobook exposes Reset to Provider");
            Check(!wire.Reads.Any(path => path.Contains("metadata-ai") || path.EndsWith("/images") || path.EndsWith("/catalog/capabilities")), "audiobook requested a hidden video-only capability");
            await CaptureAsync(dialog, "edit-metadata-audiobook-general.png");
            var toggles = Field<List<(string Field, ToggleButton Button)>>(dialog, "_lockButtons");
            var overviewLock = toggles.Single(pair => pair.Field == "overview").Button;
            var ratingLock = toggles.Single(pair => pair.Field == "content_rating").Button;
            Check(overviewLock.IsChecked == false && ratingLock.IsChecked == true, "audiobook starting lock states are wrong");
            overviewLock.IsChecked = true; ratingLock.IsChecked = false;
            await UntilAsync(() => Field<MetadataEditState>(dialog, "_state").HasChanges(book.LockedFields));
            overviewLock.IsChecked = false; ratingLock.IsChecked = true;
            text["title"].Text = "Edited Book";
            Section(dialog, "Dates & Ratings"); numbers["year"].Value = 2001; text["release_date"].Text = "";
            await CaptureAsync(dialog, "edit-metadata-audiobook-dates.png");
            Section(dialog, "Tags & Genres");
            Descendants<TextBox>(tags["genres"]).Single().Text = "Fantasy,";
            await CaptureAsync(dialog, "edit-metadata-audiobook-tags.png");
            // While open, another writer locks Overview and unlocks Content Rating, and Audiobookshelf adds a series lock.
            wire.DetailItem = new() { ContentId = book.ContentId, Type = book.Type, Title = book.Title, LockedFields = [1, 10, 18, 42] };
            Save(dialog); await UntilAsync(() => wire.Writes.Count == 1 && dialog.HasSaved); await showing;
            var write = wire.Writes.Single();
            Check(write.Path == "/api/v2/admin/items/fixture-audiobook/metadata", "audiobook saved to the wrong item");
            Check(write.Body.EnumerateObject().Select(value => value.Name).Order().SequenceEqual(new[] { "genres", "locked_fields", "release_date", "title", "year" }), "audiobook save includes hidden or unchanged fields");
            Check(write.Body.GetProperty("title").GetString() == "Edited Book" && write.Body.GetProperty("year").GetInt32() == 2001 && write.Body.GetProperty("release_date").ValueKind == JsonValueKind.Null, "audiobook edits did not reach the PATCH");
            Check(write.Body.GetProperty("genres").EnumerateArray().Select(value => value.GetString()).SequenceEqual(new[] { "Fiction", "Fantasy" }), "audiobook tag edit did not reach the PATCH");
            Check(write.Body.GetProperty("locked_fields").EnumerateArray().Select(value => value.GetInt32()).SequenceEqual(new[] { 0, 1, 2, 10, 13, 18, 42 }), "audiobook save lost an automatic or foreign lock or replayed a reverted toggle");
        }
        finally { dialog.Hide(); await showing; wire.TranslationTotal = null; }
    }
    private static async Task SatisfiedLocksAsync(FrameworkElement owner, Wire wire)
    {
        foreach (var editTitle in new[] { true, false })
        {
            wire.Reset();
            wire.FailDetailAfterFirst = !editTitle;
            var book = new MediaItemDetail { ContentId = "fixture-audiobook", Type = "audiobook", Title = "Fixture Book" };
            wire.DetailItem = new() { ContentId = book.ContentId, Type = book.Type, Title = book.Title, LockedFields = [42, 0] };
            var dialog = new EditMetadataDialog(book) { XamlRoot = owner.XamlRoot }; var showing = dialog.ShowAsync();
            try
            {
                await UntilAsync(() => Descendants<Button>(dialog).Any(button => button.Name == "PrimaryButton" && button.IsEnabled));
                if (editTitle) Box(dialog, "Title").Text = "Edited Book";
                else Field<List<(string Field, ToggleButton Button)>>(dialog, "_lockButtons").Single(pair => pair.Field == "title").Button.IsChecked = true;
                Save(dialog);
                await UntilAsync(() => showing.Status != Windows.Foundation.AsyncStatus.Started);
                Check(wire.Reads.Contains("/api/v2/catalog/items/fixture-audiobook"), "save did not check the server's locks");
                if (editTitle)
                {
                    var body = wire.Writes.Single().Body;
                    Check(dialog.HasSaved && body.GetProperty("title").GetString() == "Edited Book" && !body.TryGetProperty("locked_fields", out _),
                        "metadata PATCH carried an already satisfied lock or lost the field edit");
                }
                else Check(wire.Writes.Count == 0 && !dialog.HasSaved
                    && wire.Reads.Count(path => path == "/api/v2/catalog/items/fixture-audiobook") == 1
                    && !Field<bool>(dialog, "_writeRefreshFailed"), "a satisfied lock-only draft dispatched, reported or reconciled a write");
            }
            finally { dialog.Hide(); await showing; }
        }
    }

    private static async Task CancelLockReadAsync(FrameworkElement owner, Wire wire)
    {
        wire.Reset();
        var book = new MediaItemDetail { ContentId = "fixture-audiobook", Type = "audiobook", Title = "Fixture Book" };
        wire.DetailItem = book;
        var held = wire.DetailGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceled = wire.DetailReadCanceled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var registry = SiloPlayer.App.Services.GetRequiredService<MediaMaintenanceApi>().PendingWrites;
        var identity = SiloPlayer.App.Services.GetRequiredService<SiloApiClient>().CaptureIdentityContext();
        var dialog = new EditMetadataDialog(book) { XamlRoot = owner.XamlRoot }; var showing = dialog.ShowAsync();
        try
        {
            await UntilAsync(() => Descendants<Button>(dialog).Any(button => button.Name == "PrimaryButton" && button.IsEnabled));
            Box(dialog, "Title").Text = "Must not save";
            Save(dialog); await UntilAsync(() => wire.DetailReads > 0);
            Close(dialog); await showing;
            await canceled.Task.WaitAsync(TimeSpan.FromSeconds(3));
        }
        finally
        {
            held.TrySetResult(Response(HttpStatusCode.OK, JsonSerializer.Serialize(book, Json)));
            dialog.Hide(); await showing;
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await registry.WaitForIdleAsync(identity, book.ContentId, cleanup.Token);
            await UntilAsync(() => !Field<bool>(dialog, "_pending"));
        }
        Check(wire.Writes.Count == 0 && !dialog.HasSaved && wire.DetailReads == 1,
            "Cancel during pre-save read dispatched or reconciled a PATCH");
    }

    private static async Task AudiobookMatchAsync(FrameworkElement owner, Wire wire, AuthService auth)
    {
        wire.Reset();
        // Use the production card menu, not a dialog supplied with the scope by the test.
        // A delegated curator has no inventory picker to recover a lost launching library.
        auth.SetCurrentUser(new() { Id = "fixture", Role = "user", Permissions = [AuthorizationPolicy.MetadataCuration] });
        wire.DetailItem = new() { ContentId = "fixture-audiobook", Title = "Fixture Book", Year = 2019, Type = "audiobook" };
        var host = new Grid { Tag = new ItemDetailNavigationArgs("fixture-audiobook", 7) };
        var card = new LibraryGridCard();
        var item = new MediaItem { ContentId = "fixture-audiobook", Title = "Fixture Book", Type = "audiobook" };
        card.Bind(item, null); host.Children.Add(card); ((Grid)owner).Children.Add(host);
        MatchItemDialog? active = null; MenuFlyout? menu = null; MenuFlyoutItem? action = null;
        try
        {
            await UntilAsync(() => card.IsLoaded);
            menu = MediaItemMenu.Build(item, owner: card);
            menu.ShowAt(card); await Task.Delay(140);
            action = menu.Items.OfType<MenuFlyoutItem>().Single(row => row.Text == "Match Item");
            ((IInvokeProvider)new MenuFlyoutItemAutomationPeer(action).GetPattern(PatternInterface.Invoke)).Invoke();
            menu.Hide();
            await UntilAsync(() => (active = OpenDialogs(owner.XamlRoot).OfType<MatchItemDialog>().SingleOrDefault()) != null);
            var dialog = active ?? throw new InvalidOperationException("Audiobook card Match did not open its dialog.");
            await UntilAsync(() => ((Button)dialog.FindName("SearchButton")).IsEnabled);
            Check(wire.MatchHintsUri?.Query.TrimStart('?').Split('&').Contains("library_id=7") == true, "audiobook card hints lost the launching library scope");
            Check(((FrameworkElement)dialog.FindName("LibraryScopeHost")).Visibility == Visibility.Collapsed, "delegated curator unexpectedly has a library scope picker");
            Check(((FrameworkElement)dialog.FindName("VideoSearchFields")).Visibility == Visibility.Collapsed && ((FrameworkElement)dialog.FindName("GenericSearchFields")).Visibility == Visibility.Visible, "audiobook Match uses video provider fields");
            ((TextBox)dialog.FindName("GenericTitleBox")).Text = "Book Search";
            ((TextBox)dialog.FindName("GenericYearBox")).Text = "2001";
            var providerFields = Descendants<TextBox>((StackPanel)dialog.FindName("ProviderIdsPanel")).ToArray();
            providerFields[0].Text = " ISBN "; providerFields[1].Text = " 9781234567890 ";
            await (Task)typeof(MatchItemDialog).GetMethod("DoSearchAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(dialog, null)!;
            var search = wire.Writes.Single(write => write.Path.EndsWith("/match/search")).Body;
            Check(search.GetProperty("title").GetString() == "Book Search" && search.GetProperty("year").GetInt32() == 2001 && search.GetProperty("library_id").GetString() == "7", "audiobook search lost title/year/library scope");
            Check(search.GetProperty("provider_ids").GetProperty("isbn").GetString() == "9781234567890" && !search.TryGetProperty("imdb_id", out _) && !search.TryGetProperty("tmdb_id", out _) && !search.TryGetProperty("tvdb_id", out _), "audiobook search lost the generic provider contract");
            Invoke(((StackPanel)dialog.FindName("ResultsPanel")).Children.OfType<Button>().Single());
            await CaptureAsync(dialog, "match-audiobook-provider.png");
            Invoke((Button)dialog.FindName("ApplyMatchButton"));
            await UntilAsync(() => dialog.HasAppliedMatch && action.IsEnabled);
            var apply = wire.Writes.Single(write => write.Path.EndsWith("/match/apply")).Body;
            Check(apply.GetProperty("library_id").GetString() == "7" && apply.GetProperty("provider_ids").GetProperty("isbn").GetString() == "9781234567890", "audiobook apply lost candidate provider IDs/library scope");
            Check(dialog.AppliedContentId == "audiobook-isbn-9781234567890", "audiobook match discarded replacement identity");
        }
        finally
        {
            active?.Hide(); menu?.Hide();
            try { if (action != null) await UntilAsync(() => action.IsEnabled); }
            finally { ((Grid)owner).Children.Remove(host); Admin(auth); }
        }
    }
    private static IEnumerable<ContentDialog> OpenDialogs(XamlRoot root)
    {
        var found = new HashSet<ContentDialog>();
        foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(root))
        {
            foreach (var dialog in Descendants<ContentDialog>(popup.Child)) found.Add(dialog);
            for (DependencyObject? node = popup.Child; node != null; node = VisualTreeHelper.GetParent(node))
                if (node is ContentDialog dialog) found.Add(dialog);
        }
        return found;
    }
    private static async Task TranslationVisibilityAsync(FrameworkElement owner, Wire wire)
    {
        wire.Reset(); wire.TranslationTotal = 0;
        var dialog = new EditMetadataDialog(Movie()) { XamlRoot = owner.XamlRoot }; var showing = dialog.ShowAsync();
        try
        {
            await UntilAsync(() => Descendants<Button>(dialog).Any(button => Equals(button.Content, "Translate")),
                () => "narrow translation controls absent; notifications=" + string.Join(";", Descendants<TextBlock>(owner).Select(text => text.Text)));
            dialog.UpdateLayout(); await Task.Delay(60);
            var shell = Descendants<Border>(dialog).Single(border => border.Name == "BackgroundElement");
            var cancel = Descendants<Button>(dialog).Single(button => button.Name == "CloseButton");
            var shellTop = shell.TransformToVisual(owner).TransformPoint(new Windows.Foundation.Point()).Y;
            var cancelTop = cancel.TransformToVisual(owner).TransformPoint(new Windows.Foundation.Point()).Y;
            Check(shellTop >= 31 && shellTop + shell.ActualHeight <= owner.ActualHeight - 31,
                "narrow translation dialog escapes its viewport margins");
            Check(cancelTop >= 0 && cancelTop + cancel.ActualHeight <= owner.ActualHeight - 31,
                "narrow translation dialog hides its Cancel footer");
            var scroll = Field<ScrollViewer>(dialog, "_scroll");
            scroll.ChangeView(null, scroll.ScrollableHeight, null, true); await Task.Delay(80);
            var runtime = Field<Dictionary<string, NumberBox>>(dialog, "_numberInputs")["runtime"];
            var runtimeTop = runtime.TransformToVisual(scroll).TransformPoint(new Windows.Foundation.Point()).Y;
            Check(runtimeTop >= 0 && runtimeTop + runtime.ActualHeight <= scroll.ActualHeight,
                "narrow translation form cannot scroll to its final runtime field");
            await CaptureAsync(dialog, "edit-metadata-narrow-translation-bottom.png");
            Close(dialog); await showing; Check(wire.Writes.Count == 0, "translation inspection Cancel performed a write");
        }
        finally { dialog.Hide(); await showing; wire.TranslationTotal = null; }
    }
    private static async Task PermissionAsync(FrameworkElement owner, Wire wire, AuthService auth)
    {
        wire.Reset(); var dialog = new EditMetadataDialog(Movie()) { XamlRoot = owner.XamlRoot }; var showing = dialog.ShowAsync(); await Task.Delay(150);
        try
        {
            Box(dialog, "Title").Text = "Must not save"; auth.SetCurrentUser(new() { Id = "fixture", Role = "user" }); await Task.Delay(100);
            Check(!dialog.IsPrimaryButtonEnabled, "metadata Save remains enabled after permission revocation");
            Check(wire.Writes.Count == 0 && showing.Status == Windows.Foundation.AsyncStatus.Started, "metadata save ignored permission revocation");
        }
        finally { dialog.Hide(); await showing; Admin(auth); }
        // Revocation permanently retires an editor; restoring permission requires a new visit.
        dialog = new EditMetadataDialog(Movie()) { XamlRoot = owner.XamlRoot }; showing = dialog.ShowAsync(); await Task.Delay(150);
        try
        {
            Section(dialog, "Images"); await Task.Delay(100); var images = Field<Dictionary<string, StackPanel>>(dialog, "_sections")["images"];
            var apply = images.Children.OfType<Button>().Single();
            Invoke(images.Children.OfType<WrapPanel>().Single().Children.OfType<Button>().Last());
            await UntilAsync(() => apply.IsEnabled);
            auth.SetCurrentUser(new() { Id = "fixture", Role = "user" });
            await UntilAsync(() => !apply.IsEnabled, () => "image Apply remained available after permission revocation");
            Check(wire.Writes.Count == 0, "image apply ignored revoked admin permission");
        }
        finally { dialog.Hide(); await showing; Admin(auth); }
        var person = new EditPersonDialog(Person()) { XamlRoot = owner.XamlRoot }; showing = person.ShowAsync(); await Task.Delay(140);
        try { Field<Dictionary<string, TextBox>>(person, "_inputs")["name"].Text = "Must not save"; auth.SetCurrentUser(new() { Id = "fixture", Role = "user" }); Save(person); await Task.Delay(100); Check(wire.Writes.Count == 0, "person save ignored revoked admin permission"); }
        finally { person.Hide(); await showing; Admin(auth); }
    }
    private static void Section(EditMetadataDialog dialog, string label) => Invoke(Field<StackPanel>(dialog, "_navigation").Children.OfType<Button>().Single(button => Equals(button.Content, label)));
    private static TextBox Box(EditMetadataDialog dialog, string label)
    {
        var key = label switch { "Title" => "title", "Release Date" => "release_date", _ => throw new ArgumentOutOfRangeException(nameof(label)) };
        return Field<Dictionary<string, TextBox>>(dialog, "_textInputs")[key];
    }

    private static void Save(ContentDialog dialog) => Invoke(Descendants<Button>(dialog).First(button => button.Name == "PrimaryButton"));
    private static void Close(ContentDialog dialog) => Invoke(Descendants<Button>(dialog).First(button => button.Name == "CloseButton"));
    private static void Invoke(Button button) => ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
    private static T Field<T>(object target, string name) => (T)target.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(target)!;
    private static async Task UntilAsync(Func<bool> ready, Func<string>? detail = null) { for (var attempt = 0; attempt < 150; attempt++) { if (ready()) return; await Task.Delay(20); } throw new TimeoutException(detail?.Invoke() ?? "Editor fixture did not settle"); }
    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    { if (root is T match) yield return match; for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++) foreach (var item in Descendants<T>(VisualTreeHelper.GetChild(root, i))) yield return item; }
    private static async Task CaptureAsync(FrameworkElement element, string name)
    {
        element.UpdateLayout(); await Task.Delay(60); var bitmap = new RenderTargetBitmap(); await bitmap.RenderAsync(element);
        if (bitmap.PixelWidth == 0 || bitmap.PixelHeight == 0) throw new InvalidOperationException("Editor capture has no rendered pixels");
        var pixels = await bitmap.GetPixelsAsync(); var folder = await StorageFolder.GetFolderFromPathAsync(Path.GetFullPath(Program.ResultDirectory));
        var file = await folder.CreateFileAsync(name, CreationCollisionOption.ReplaceExisting); using var stream = await file.OpenAsync(FileAccessMode.ReadWrite);
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream); encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, pixels.ToArray()); await encoder.FlushAsync();
    }
    private static HttpResponseMessage Response(HttpStatusCode status, string json) => new(status) { Content = new StringContent(json) };
    private sealed record Write(string Path, JsonElement Body);
    private sealed record UploadRequest(string Path, string? Slot, string? FileName, string? ContentType, long Length, string PartOrder, bool Authorized);
    private sealed class Wire : HttpMessageHandler
    {
        private readonly List<Write> _writes = []; private bool _applied;
        private readonly List<string> _reads = [];
        public IReadOnlyList<Write> Writes { get { lock (_writes) return _writes.ToArray(); } }
        public IReadOnlyList<string> Reads { get { lock (_reads) return _reads.ToArray(); } }
        public MediaItemDetail? DetailItem;
        public Uri? MatchHintsUri;
        public TaskCompletionSource<HttpResponseMessage>? PatchGate, ImageGate, DetailGate;
        public TaskCompletionSource? DetailReadCanceled;
        public int DetailReads;
        public bool FailDetailAfterFirst;
        public int? TranslationTotal;
        // Artwork upload: every multipart request, a gate to hold the reply, a failure to answer with, and the slot whose upload the list now offers.
        private readonly List<UploadRequest> _uploads = [];
        public IReadOnlyList<UploadRequest> Uploads { get { lock (_uploads) return _uploads.ToArray(); } }
        public TaskCompletionSource<HttpResponseMessage>? UploadGate;
        public HttpResponseMessage? UploadFailure;
        public bool RichImages;
        private string? _uploadedSlot;
        public int ImageListReads;
        public void Reset()
        {
            lock (_writes) _writes.Clear(); lock (_reads) _reads.Clear(); lock (_uploads) _uploads.Clear();
            _applied = false; PatchGate = ImageGate = DetailGate = null; DetailReadCanceled = null; DetailReads = 0; DetailItem = null; MatchHintsUri = null;
            FailDetailAfterFirst = false;
            UploadGate = null; UploadFailure = null; RichImages = false; _uploadedSlot = null; ImageListReads = 0;
        }
        private string ImageList()
        {
            if (!RichImages && _uploadedSlot == null) return """{"items":[{"type":"poster","url":"","original_url":"https://fixture.invalid/old-poster","provider_id":"fixture","language":"en"},{"type":"poster","url":"","original_url":"https://fixture.invalid/alternate-poster-1","provider_id":"fixture","language":"en"},{"type":"poster","url":"","original_url":"https://fixture.invalid/alternate-poster-2","provider_id":"fixture","language":"en"},{"type":"poster","url":"","original_url":"https://fixture.invalid/new-poster","provider_id":"fixture","language":"en"}],"current":{"poster_url":"https://fixture.invalid/old-poster"},"provider_errors":{},"page":{"has_more":false,"next_cursor":""}}""";
            var items = new List<object>();
            // The server lists an upload first, as a local choice, while the item shows it.
            if (_uploadedSlot != null) items.Add(new { type = _uploadedSlot, url = "", original_url = "upload://sha256:0123abcd", provider_id = "local", language = "" });
            foreach (var n in new[] { "old-poster", "alternate-poster-1", "alternate-poster-2", "new-poster" }) items.Add(new { type = "poster", url = "", original_url = "https://fixture.invalid/" + n, provider_id = "fixture", language = "en" });
            if (RichImages)
            {
                foreach (var n in new[] { "old-backdrop", "alternate-backdrop-1", "alternate-backdrop-2" }) items.Add(new { type = "backdrop", url = "", original_url = "https://fixture.invalid/" + n, provider_id = "fixture", language = "" });
                foreach (var n in new[] { "old-logo", "alternate-logo-1" }) items.Add(new { type = "logo", url = "", original_url = "https://fixture.invalid/" + n, provider_id = "fixture", language = "en" });
            }
            var current = new Dictionary<string, string> { ["poster_url"] = "https://fixture.invalid/old-poster" };
            if (RichImages) { current["backdrop_url"] = "https://fixture.invalid/old-backdrop"; current["logo_url"] = "https://fixture.invalid/old-logo"; }
            if (_uploadedSlot != null) current[_uploadedSlot + "_url"] = "local/" + _uploadedSlot;
            return JsonSerializer.Serialize(new { items, current, provider_errors = new { }, page = new { has_more = false, next_cursor = "" } });
        }
        private async Task<HttpResponseMessage> UploadAsync(HttpRequestMessage request, string path, CancellationToken ct)
        {
            var form = (MultipartFormDataContent)request.Content!; string? slot = null; string? name = null, type = null; long length = 0; var order = new List<string>();
            foreach (var part in form)
            {
                var partName = part.Headers.ContentDisposition!.Name!.Trim('"'); order.Add(partName);
                if (partName == "type") slot = await part.ReadAsStringAsync(ct);
                else { name = part.Headers.ContentDisposition.FileName?.Trim('"'); type = part.Headers.ContentType?.MediaType; length = (await part.ReadAsByteArrayAsync(ct)).Length; }
            }
            lock (_uploads) _uploads.Add(new(path, slot, name, type, length, string.Join(",", order), request.Headers.Authorization != null));
            if (UploadGate != null) { var held = await UploadGate.Task.WaitAsync(ct); if (held.IsSuccessStatusCode) { _uploadedSlot = slot; _applied = true; } return held; }
            if (UploadFailure != null) return UploadFailure;
            _uploadedSlot = slot; _applied = true;
            return Response(HttpStatusCode.OK, """{"content_id":"fixture-movie","stored_path":"local/poster","thumbhash":"AAAA"}""");
        }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.Host != "editors-fixture.invalid") throw new InvalidOperationException("Fixture attempted external networking");
            var path = request.RequestUri.AbsolutePath;
            if (request.Method == HttpMethod.Get) { lock (_reads) _reads.Add(path); }
            if (request.Method == HttpMethod.Post && path.EndsWith("/images/upload")) return await UploadAsync(request, path, ct);
            if (request.Method == HttpMethod.Patch || request.Method == HttpMethod.Post)
            {
                using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)); lock (_writes) _writes.Add(new(path, document.RootElement.Clone()));
                if (path.EndsWith("/match/search")) return Response(HttpStatusCode.OK, """{"candidates":[{"title":"Book Result","content_type":"audiobook","provider_ids":{"isbn":"9781234567890"},"sources":["books"]}]}""");
                if (path.EndsWith("/match/apply")) return Response(HttpStatusCode.OK, """{"content_id":"audiobook-isbn-9781234567890","updated":true}""");
                if (path.EndsWith("/metadata-translation")) return Response(HttpStatusCode.OK, "{\"id\":\"fixture-translation\",\"status\":\"queued\"}");
                if (path.EndsWith("/images/apply")) { _applied = true; if (ImageGate != null) return await ImageGate.Task.WaitAsync(ct); return Response(HttpStatusCode.OK, "{}"); }
                if (request.Method == HttpMethod.Patch && PatchGate != null) return await PatchGate.Task.WaitAsync(ct);
            }
            if (path.EndsWith("/match/hints"))
            {
                MatchHintsUri = request.RequestUri;
                return Response(HttpStatusCode.OK, """{"title":"Fixture Book","year":2019,"provider_ids":{}}""");
            }
            if (path.EndsWith("/images")) { Interlocked.Increment(ref ImageListReads); return Response(HttpStatusCode.OK, ImageList()); }
            if (path.EndsWith("/metadata-translation/jobs")) return Response(HttpStatusCode.OK, JsonSerializer.Serialize(new { jobs = new[] { new { id = "fixture-translation", status = "completed", fields_total = TranslationTotal ?? 0, fields_done = TranslationTotal ?? 0 } } }, Json));
            if (path.Contains("metadata-ai")) return Response(HttpStatusCode.OK, TranslationTotal == null ? "{\"state\":\"disabled\"}" : "{\"state\":\"available\"}");
            if (path.Contains("/people/")) return Response(HttpStatusCode.OK, JsonSerializer.Serialize(Person(), Json));
            if (request.Method == HttpMethod.Get && path.StartsWith("/api/v2/catalog/items/") && DetailGate is { } held)
            {
                Interlocked.Increment(ref DetailReads);
                try { return await held.Task.WaitAsync(ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { DetailReadCanceled?.TrySetResult(); throw; }
            }
            if (FailDetailAfterFirst && request.Method == HttpMethod.Get && path.StartsWith("/api/v2/catalog/items/")
                && Reads.Count(read => read == path) > 1) return Response(HttpStatusCode.ServiceUnavailable, "{}");
            var movie = DetailItem ?? Movie(); if (_applied && DetailItem == null) movie.LockedFields = [3, 10];
            return Response(HttpStatusCode.OK, JsonSerializer.Serialize(movie, Json));
        }
    }
}
