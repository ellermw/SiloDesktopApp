using System.Net;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Auth;
using SiloPlayer.Core.Services;
using SiloPlayer.Services;
using SiloPlayer.Views.Admin;
using SiloPlayer.Views.Admin.Tv;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage;

/// <summary>
/// "One channel per genre" through its production registration, opened over a plain page against a made-up server. It shows the dialog counting,
/// loaded, without room, after a creation that stopped halfway and after a failed read, at 1440 and on narrow windows, checks that the dialog and
/// its table keep their places from counting to loaded, and drives ticking, the first number, creating and closing.
/// Dispatch SILO_NATIVE_TEST_ONLY=admin-tv-genre.
/// </summary>
internal static class AdminTvGenreNativeFixture
{
    private static readonly List<string> Failures = [];

    private static void Check(bool value, string text)
    {
        Program.Log((value ? "PASS: " : "FAIL: ") + text);
        if (!value) Failures.Add(text);
    }

    private static async Task Until(Func<bool> condition, string label, int milliseconds = 8000)
    {
        for (var i = 0; i < milliseconds / 25 && !condition(); i++) await Task.Delay(25);
        if (!condition()) throw new InvalidOperationException("Timed out: " + label);
    }

    private sealed class Server : HttpMessageHandler
    {
        private const string Channels = "/api/v2/admin/tv/channels";
        public static readonly string[] Library =
        [
            "Action & Adventure", "Animation", "Comedy", "Crime", "Documentary", "Drama", "Family", "History", "Horror", "Kids", "Music",
            "Mystery", "Romance", "Science Fiction & Fantasy and Everything Between", "Thriller", "War & Politics", "Western", "\u05D3\u05E8\u05DE\u05D4",
        ];
        public List<string> Genres = [.. Library];
        public List<(string Name, string Number)> Lineup = [("Comedy", "12"), ("western", "4")];
        public readonly List<JsonObject> Bulk = [];
        public TaskCompletionSource? HoldCounts, HoldWrite, HoldSecondWrite;
        public bool NoRoom, FailSecond, FailChannels;

        public List<JsonObject> Writes => [.. Bulk.Where(body => !body["dry_run"]!.GetValue<bool>())];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            var text = request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct);
            if (path == "/api/v2/catalog/filters") return Reply(new() { ["genres"] = Strings(Genres) });
            if (request.Method == HttpMethod.Get && path == Channels)
            {
                if (FailChannels) return Problem(503, "The channel list is being rebuilt.");
                var items = new JsonArray();
                foreach (var (name, number) in Lineup) items.Add((JsonNode)new JsonObject { ["id"] = name, ["name"] = name, ["number"] = number });
                return Reply(new() { ["items"] = items, ["page"] = new JsonObject { ["has_more"] = false } });
            }
            if (path != Channels + "/bulk-create") return Problem(404, "No such route.");
            var body = JsonNode.Parse(text)!.AsObject();
            Bulk.Add(body);
            var dry = body["dry_run"]!.GetValue<bool>();
            var drafts = body["items"]!.AsArray();
            var counting = dry && drafts[0]!["schedule_rule"] != null;
            if (counting && HoldCounts is { } counts) await counts.Task.WaitAsync(ct);
            if (!dry && HoldWrite is { } write) await write.Task.WaitAsync(ct);
            if (!dry && HoldSecondWrite is { } second && Writes.Count == 2) await second.Task.WaitAsync(ct);
            if (counting && NoRoom) return Problem(409, "The server holds 500 virtual channels.");
            if (!dry && FailSecond && Writes.Count == 2)
            {
                FailSecond = false;
                return Problem(500, "The database went away.");
            }
            var next = body["start_number"]?.GetValue<long>() ?? 1;
            var made = new JsonArray();
            foreach (var draft in drafts)
            {
                var name = draft!["name"]!.GetValue<string>();
                while (Lineup.Any(channel => channel.Number == next.ToString())) next++;
                var item = new JsonObject
                {
                    ["number"] = next.ToString(), ["number_in_use"] = false, ["number_used_by"] = new JsonArray(),
                    ["warnings"] = dry ? new JsonArray() : Strings(["schedule_not_built"]),
                };
                if (counting)
                {
                    var place = Genres.IndexOf(name);
                    var movies = name == "History" ? 0 : 3 + place * 7 % 41;
                    var series = name == "History" ? 0 : place % 4 == 0 ? 0 : place % 5 + 1;
                    (item["title_count"], item["movie_count"], item["series_count"]) = (JsonValue.Create(movies + series), JsonValue.Create(movies), JsonValue.Create(series));
                }
                made.Add((JsonNode)item);
                if (!dry) Lineup.Add((name, next.ToString()));
                next++;
            }
            return Reply(new() { ["dry_run"] = dry, ["items"] = made });
        }

        private static JsonArray Strings(IEnumerable<string> values)
        {
            var array = new JsonArray();
            foreach (var value in values) array.Add((JsonNode?)JsonValue.Create(value));
            return array;
        }

        private static HttpResponseMessage Reply(JsonObject body, int status = 200) =>
            new((HttpStatusCode)status) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };

        private static HttpResponseMessage Problem(int status, string detail) => Reply(new()
        {
            ["type"] = "https://silo.fixture/docs/api/v2/problems/refused", ["title"] = "Refused", ["status"] = status, ["detail"] = detail,
        }, status);
    }

    internal static async Task RunAsync(Window window)
    {
        var server = new Server();
        using var http = new HttpClient(server);
        var client = new SiloApiClient(http);
        client.SetBaseUrl("https://genre.fixture.invalid");
        using var auth = new AuthService(client, new AuthApi(client));
        auth.SetTokens("synthetic", "synthetic-refresh", 86400);
        auth.SetCurrentUser(new UserInfo { Id = "1", Role = "admin", Username = "synthetic" });
        auth.SelectProfile("p1", null, new Profile { Id = "p1", Name = "Primary", IsPrimary = true });
        using var authority = new AdminMonitorAuthority(client, auth);
        var toasts = new ToastService();
        await using var services = new ServiceCollection().AddSingleton(client).AddSingleton(toasts).AddSingleton(new SettingsService(Program.ResultDirectory))
            .AddAdminTvGenreChannels().BuildServiceProvider();
        var contract = typeof(AdminTvChannelsPage).Assembly.GetType("SiloPlayer.Views.Admin.Tv.IAdminTvGenreChannels", throwOnError: true)!;
        var genres = services.GetService(contract) ?? throw new InvalidOperationException("The production registration offers no genre channels.");

        var field = typeof(SiloPlayer.App).GetField("_services", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        var previousServices = field.GetValue(null);
        var previousContent = window.Content;
        var frame = new Frame();
        var toastHost = new ToastContainer();
        var root = new Grid { Background = (Brush)Application.Current.Resources["AppBackgroundBrush"] };
        root.Children.Add(frame);
        root.Children.Add(toastHost);
        var lease = authority.Capture();
        try
        {
            field.SetValue(null, services);
            window.Content = root;
            toasts.Register(toastHost, window.DispatcherQueue);
            Check(ClientPixels(1440, 900, 1.25) is { Width: 1800, Height: 1125 }, "125% scaling preserves the logical client size");
            await SizeAsync(1440);
            frame.Navigate(typeof(Page));
            await Until(() => frame.Content is Page { IsLoaded: true }, "the page under the dialog");
            var page = (Page)frame.Content;

            static Windows.Graphics.SizeInt32 ClientPixels(int width, int height, double scale) =>
                new((int)Math.Round(width * scale), (int)Math.Round(height * scale));

            async Task SizeAsync(int width, int height = 900)
            {
                await Until(() => root.XamlRoot != null, "the window scale");
                window.AppWindow.ResizeClient(ClientPixels(width, height, root.XamlRoot.RasterizationScale));
                await Until(() => Math.Abs(root.XamlRoot.Size.Width - width) < 1 && Math.Abs(root.XamlRoot.Size.Height - height) < 1
                    && Math.Abs(root.ActualWidth - root.XamlRoot.Size.Width) < 1,
                    "window of " + width);
                await Task.Delay(250);
            }

            Task<IReadOnlyList<string>?> Show() => (Task<IReadOnlyList<string>?>)contract.GetMethod("ShowAsync")!.Invoke(genres, [page, lease])!;

            async Task<ContentDialog> DialogAsync()
            {
                await Until(() => Dialog(root) is { IsLoaded: true } open && Tree(open).OfType<Border>().Any(border => border is { Name: "BackgroundElement", ActualHeight: > 0 }), "the dialog");
                await Task.Delay(450);
                return Dialog(root)!;
            }

            // --- Counting, then loaded ---------------------------------------------------------------------------------
            server.HoldCounts = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var result = Show();
            var dialog = await DialogAsync();
            T Part<T>(string id) where T : FrameworkElement => Find<T>(dialog, id) ?? throw new InvalidOperationException("Missing " + id);
            Button Command(string id) => Part<Button>(id);
            Border Ground() => Tree(dialog).OfType<Border>().First(border => border.Name == "BackgroundElement");
            Rect Place(string id) => Bounds(Part<FrameworkElement>(id), Ground());

            await Until(() => IsShown(Find<TextBlock>(dialog, "TvGenreCounting")), "counting");
            var countingGround = new Size(Ground().ActualWidth, Ground().ActualHeight);
            var countingTable = Place("TvGenreTable");
            var countingFooter = Place("TvGenreCancel");
            var countingControls = Place("TvGenreSelectAll");
            Check(Math.Abs(countingGround.Width - 1000) < 1.5 && Math.Abs(countingGround.Height - 836) < 1.5, $"the dialog is 1000 by 836 in a 1440 by 900 window ({countingGround.Width} x {countingGround.Height})");
            Check(!Command("TvGenreCreate").IsEnabled && !Command("TvGenreSelectAll").IsEnabled && !Command("TvGenreSelectNone").IsEnabled, "nothing can be chosen or created while counting");
            await CaptureAsync(Ground(), "admin-tv-genre-counting-1440.png");

            server.HoldCounts.SetResult();
            server.HoldCounts = null;
            await Until(() => Command("TvGenreCreate").IsEnabled, "the table");
            await Task.Delay(150);
            var loadedTable = Place("TvGenreTable");
            Check(Math.Abs(Ground().ActualWidth - countingGround.Width) < .5 && Math.Abs(Ground().ActualHeight - countingGround.Height) < .5, "the dialog keeps its size when the counts arrive");
            Check(Math.Abs(loadedTable.X - countingTable.X) < .5 && Math.Abs(loadedTable.Y - countingTable.Y) < .5 && Math.Abs(loadedTable.Width - countingTable.Width) < .5,
                $"the table stands where its placeholder stood ({countingTable} to {loadedTable})");
            Check(Math.Abs(Place("TvGenreSelectAll").Y - countingControls.Y) < .5 && Math.Abs(Place("TvGenreCancel").Y - countingFooter.Y) < .5, "the controls and the footer keep their places");
            var box = Part<TextBox>("TvGenreStart");
            CheckBox Tick(string genre) => Part<CheckBox>("TvGenreTick_" + genre);
            string Number(string genre) => Part<TextBlock>("TvGenreNumber_" + genre).Text;
            Check(Tick("Action & Adventure").IsChecked == true && Tick("Comedy").IsChecked == false && Tick("Western").IsChecked == false && Tick("History").IsChecked == false,
                "ticked are the genres with titles and no channel yet");
            Check(Number("Action & Adventure") == "1" && Number("Animation") == "2" && Number("Crime") == "3" && Number("Documentary") == "5" && Number("Comedy") == "\u2014",
                "ticked genres have the numbers the server offers, around those in use");
            Check(box.Text == "1", "the starting number is filled with the first one offered");
            var texts = Texts(dialog);
            Check(texts.Contains("Existing channel: 12 Comedy") && texts.Contains("Existing channel: 4 western") && texts.Contains("No matching titles") && texts.Contains("3 movies"),
                "duplicates, empty genres and counts are said");
            Check(Status() == "15 channels will be created" && Command("TvGenreCreate").Content as string == "Create 15 channels", "the footer says how many will be made: " + Status());
            string Status() => Part<TextBlock>("TvGenreStatus").Text;
            bool OrderIsWhole() => Tree(Part<ComboBox>("TvGenreOrder")).OfType<TextBlock>().Where(text => text.Text.Length > 0).All(text => !text.IsTextTrimmed);
            Check(OrderIsWhole(), "the chosen order is not cut");
            await CaptureAsync(Ground(), "admin-tv-genre-table-1440.png");

            // --- Ticking changes rows in place and keeps the scroll position ---------------------------------------------
            var body = Part<ScrollViewer>("TvGenreBody");
            var animation = Tick("Animation");
            await ToggleAsync(animation);
            await Until(() => Number("Crime") == "2", "the numbers after unticking");
            Check(Number("Animation") == "\u2014" && ReferenceEquals(animation, Tick("Animation")) && Status() == "14 channels will be created", "unticking renumbers the rest in the same rows");
            await ToggleAsync(animation);
            await Until(() => Number("Crime") == "3", "the numbers after ticking");
            body.ChangeView(null, 260, null, true);
            await Until(() => Math.Abs(body.VerticalOffset - 260) < 2, "scrolled");
            await Task.Delay(200);
            await ToggleAsync(Tick("Family"));
            await Task.Delay(600);
            Check(Math.Abs(body.VerticalOffset - 260) < 2, "ticking keeps the scroll position: " + body.VerticalOffset);
            await ToggleAsync(Tick("Family"));
            await Task.Delay(500);
            body.ChangeView(null, 0, null, true);
            await Until(() => body.VerticalOffset < 1, "back to the top");

            // --- The starting number -------------------------------------------------------------------------------------
            box.Text = "50";
            await Until(() => Number("Action & Adventure") == "50", "numbers from the typed start");
            Check(Number("Animation") == "51" && box.Text == "50", "a typed first number is where the server counts from");
            box.Text = "abc";
            await Until(() => Part<TextBlock>("TvGenreStartHelp").Text == "Enter a whole number from 1 to 1,000,000.", "the refusal");
            Check(!Command("TvGenreCreate").IsEnabled, "a text that is no number creates nothing");
            await CaptureAsync(Ground(), "admin-tv-genre-badstart-1440.png");
            box.Focus(FocusState.Programmatic);
            box.Text = "";
            await Task.Delay(400);
            Command("TvGenreSelectAll").Focus(FocusState.Programmatic);
            await Until(() => box.Text == "1", "the server's number again once the emptied box is left");
            Check(Part<TextBlock>("TvGenreStartHelp").Text == "Existing virtual channel numbers are skipped.", "the help returns");

            await PressAsync(Command("TvGenreSelectNone"));
            Check(Status() == "Select at least one genre" && !Command("TvGenreCreate").IsEnabled, "nothing ticked cannot be created");
            await PressAsync(Command("TvGenreSelectAll"));
            await Until(() => Status() == "18 channels will be created", "all ticked");

            // --- Narrow windows ------------------------------------------------------------------------------------------
            foreach (var width in new[] { 700, 420 })
            {
                await SizeAsync(width);
                await Task.Delay(350);
                var ground = Ground();
                var table = Place("TvGenreTable");
                var create = Place("TvGenreCreate");
                var all = Place("TvGenreSelectAll");
                var start = Place("TvGenreStart");
                Check(ground.ActualWidth <= width && table.Left >= 0 && table.Right <= ground.ActualWidth && create.Right <= ground.ActualWidth && create.Bottom <= ground.ActualHeight
                    && all.Right <= ground.ActualWidth && start.Right <= ground.ActualWidth, $"everything is inside the dialog at {width} ({ground.ActualWidth} x {ground.ActualHeight})");
                Check(!Overlap(Place("TvGenreCancel"), create) && !Overlap(Place("TvGenreStatus"), create) && !Overlap(start, all) && !Overlap(Place("TvGenreOrder"), start),
                    "nothing is stacked over its neighbour at " + width);
                Check(Math.Abs(start.X - Place("TvGenreOrder").X) < 1 || start.X > Place("TvGenreOrder").Right, "the number box stands under its label at " + width);
                Check(OrderIsWhole(), "the chosen order is not cut at " + width);
                await CaptureAsync(ground, $"admin-tv-genre-table-{width}.png");
            }
            await SizeAsync(1440);

            // --- Creating: the dialog cannot be closed -------------------------------------------------------------------
            await PressAsync(Command("TvGenreSelectNone"));
            await ToggleAsync(Tick("Crime"));
            await ToggleAsync(Tick("Drama"));
            await Until(() => Number("Drama") == "2", "two numbers");
            server.HoldWrite = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await PressAsync(Command("TvGenreCreate"));
            await Until(() => server.Writes.Count == 1, "the write");
            Check(!Command("TvGenreCreate").IsEnabled && Command("TvGenreCreate").Content as string != "Create 2 channels"
                && !Command("TvGenreCancel").IsEnabled && !Command("TvGenreClose").IsEnabled, "while creating nothing can be pressed: " + Command("TvGenreCreate").Content);
            Check(!Command("TvGenreSelectAll").IsEnabled && !Command("TvGenreSelectNone").IsEnabled && !Tick("Crime").IsEnabled
                && !box.IsEnabled && !Part<ComboBox>("TvGenreOrder").IsEnabled, "the selection, order and start are frozen during creation");
            // What Escape does.
            dialog.Hide();
            await Task.Delay(500);
            Check(Dialog(root) != null && !result.IsCompleted, "the dialog stays while channels are created");
            server.HoldWrite.SetResult();
            server.HoldWrite = null;
            await Until(() => result.IsCompleted && Dialog(root) == null, "the dialog closes when they are made");
            Check(result.Result is ["schedule_not_built"], "the page is told what the new schedules found, once");
            await Until(() => Texts(toastHost).Contains("Created 2 channels"), "the toast");
            var written = server.Writes[0]["items"]!.AsArray();
            Check(written.Select(item => item!["name"]!.GetValue<string>()).SequenceEqual(["Crime", "Drama"])
                && written[0]!["schedule_rule"]!["ordering"]!.GetValue<string>() == "shuffle_shows", "the ticked genres were made with the chosen order");

            // --- A creation that stops halfway ---------------------------------------------------------------------------
            (server.Genres, server.Lineup) = ([.. Enumerable.Range(1, 60).Select(index => $"Genre {index:00}")], []);
            server.Bulk.Clear();
            server.FailSecond = true;
            result = Show();
            dialog = await DialogAsync();
            await Until(() => Command("TvGenreCreate").IsEnabled, "sixty genres");
            var order = Part<ComboBox>("TvGenreOrder");
            order.SelectedIndex = 2;
            await Task.Delay(200);
            await PressAsync(Command("TvGenreCreate"));
            await Until(() => IsShown(Find<TextBlock>(dialog, "TvGenreError")) && Texts(dialog).Contains("Existing channel: 1 Genre 01"), "the failure and the list read again");
            await Task.Delay(400);
            Check(Part<TextBlock>("TvGenreError").Text == "The database went away." && Dialog(root) != null, "the dialog stays and says why it stopped");
            Check(Tick("Genre 01").IsChecked == false && server.Writes[0]["items"]!.AsArray().Count == 50 && server.Writes[0]["items"]![0]!["schedule_rule"]!["ordering"]!.GetValue<string>() == "oldest_first",
                "what was made is not ticked again");
            await CaptureAsync(Ground(), "admin-tv-genre-partial-1440.png");
            await PressAsync(Command("TvGenreCancel"));
            await Until(() => result.IsCompleted && Dialog(root) == null, "cancelled");
            Check(result.Result is { Count: 1 }, "what was made is told however the dialog is closed");

            // --- No room -------------------------------------------------------------------------------------------------
            (server.Genres, server.Lineup, server.NoRoom) = ([.. Server.Library], [], true);
            result = Show();
            dialog = await DialogAsync();
            await Until(() => IsShown(Find<Border>(dialog, "TvGenreNoRoom")) && Command("TvGenreSelectAll").IsEnabled, "no room");
            Check(Tick("Crime").IsChecked == false && !Command("TvGenreCreate").IsEnabled, "without counts nothing is ticked");
            await ToggleAsync(Tick("Crime"));
            await Until(() => Command("TvGenreCreate").IsEnabled, "picked by hand");
            await CaptureAsync(Ground(), "admin-tv-genre-noroom-1440.png");
            await SizeAsync(420);
            await Task.Delay(350);
            await CaptureAsync(Ground(), "admin-tv-genre-noroom-420.png");
            await SizeAsync(1440);
            await PressAsync(Command("TvGenreClose"));
            await Until(() => result.IsCompleted && Dialog(root) == null, "closed");
            Check(result.Result == null, "nothing made, nothing told");

            // --- A read that fails ---------------------------------------------------------------------------------------
            (server.NoRoom, server.FailChannels) = (false, true);
            result = Show();
            dialog = await DialogAsync();
            await Until(() => IsShown(Find<Button>(dialog, "TvGenreRetry")), "the failure", 30000);
            Check(Part<TextBlock>("TvGenreFailure").Text == "The channel list is being rebuilt." && !IsShown(Find<Border>(dialog, "TvGenreTable")) && !Command("TvGenreSelectAll").IsEnabled,
                "a failed read is said, with Retry and no table");
            await CaptureAsync(Ground(), "admin-tv-genre-failed-1440.png");
            server.FailChannels = false;
            await PressAsync(Command("TvGenreRetry"));
            await Until(() => Command("TvGenreCreate").IsEnabled, "read again");
            await PressAsync(Command("TvGenreCancel"));
            await Until(() => result.IsCompleted && Dialog(root) == null, "closed");

            // --- No genres, and the page's authority ending ---------------------------------------------------------------
            server.Genres = [];
            result = Show();
            dialog = await DialogAsync();
            await Until(() => IsShown(Find<TextBlock>(dialog, "TvGenreEmpty")), "no genres");
            Check(!Command("TvGenreCreate").IsEnabled, "a library without genres creates nothing");
            await CaptureAsync(Ground(), "admin-tv-genre-empty-1440.png");
            lease.Dispose();
            await Until(() => result.IsCompleted && Dialog(root) == null, "the dialog closes with the page's lease");
            Check(result.Result == null, "a dialog that ends with its page tells nothing");

            // A confirmed first batch has warnings, but they belong only to the original lease.
            lease = authority.Capture();
            server.Genres = [.. Enumerable.Range(1, 60).Select(index => $"Genre {index:00}")];
            server.Bulk.Clear();
            server.HoldSecondWrite = new(TaskCreationOptions.RunContinuationsAsynchronously);
            result = Show();
            dialog = await DialogAsync();
            await PressAsync(Command("TvGenreCreate"));
            await Until(() => server.Writes.Count == 2 && server.Lineup.Count == 50, "the second batch is pending");
            lease.Dispose();
            await Until(() => result.IsCompleted && Dialog(root) == null, "the partially completed dialog retires");
            server.HoldSecondWrite.TrySetResult();
            Check(result.Result == null && !Texts(toastHost).Contains("Created 60 channels"), "no warnings or toast cross a retired lease");
        }
        finally
        {
            Dialog(root)?.Hide();
            lease.Dispose();
            field.SetValue(null, previousServices);
            window.Content = previousContent;
        }
        if (Failures.Count > 0) throw new InvalidOperationException("admin-tv-genre: " + string.Join("; ", Failures));
    }

    private static ContentDialog? Dialog(FrameworkElement root) => root.XamlRoot == null ? null
        : VisualTreeHelper.GetOpenPopupsForXamlRoot(root.XamlRoot).Where(popup => popup.Child != null).SelectMany(popup => Tree(popup.Child)).OfType<ContentDialog>().FirstOrDefault();

    private static IEnumerable<DependencyObject> Tree(DependencyObject root)
    {
        yield return root;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++) foreach (var child in Tree(VisualTreeHelper.GetChild(root, i))) yield return child;
    }

    private static bool IsShown(FrameworkElement? element)
    {
        if (element is not { IsLoaded: true, ActualWidth: > 0 }) return false;
        for (DependencyObject? at = element; at != null; at = VisualTreeHelper.GetParent(at)) if (at is UIElement { Visibility: Visibility.Collapsed }) return false;
        return true;
    }

    private static T? Find<T>(DependencyObject root, string id) where T : FrameworkElement => Tree(root).OfType<T>().FirstOrDefault(element => AutomationProperties.GetAutomationId(element) == id);

    private static List<string> Texts(DependencyObject root)
    {
        var texts = new List<string>();
        void Add(DependencyObject at)
        {
            if (at is UIElement { Visibility: Visibility.Collapsed }) return;
            if (at is TextBlock text) texts.Add(text.Text);
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(at); i++) Add(VisualTreeHelper.GetChild(at, i));
        }
        Add(root);
        return texts;
    }

    private static Rect Bounds(FrameworkElement element, UIElement of) => element.TransformToVisual(of).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));

    private static bool Overlap(Rect a, Rect b) => a.Left < b.Right - .5 && b.Left < a.Right - .5 && a.Top < b.Bottom - .5 && b.Top < a.Bottom - .5;

    private static async Task PressAsync(Button button)
    {
        await Until(() => button is { IsLoaded: true, IsEnabled: true }, AutomationProperties.GetAutomationId(button) + " can be pressed");
        ((IInvokeProvider)FrameworkElementAutomationPeer.CreatePeerForElement(button).GetPattern(PatternInterface.Invoke)).Invoke();
        await Task.Delay(100);
    }

    private static async Task ToggleAsync(CheckBox box)
    {
        await Until(() => box is { IsLoaded: true, IsEnabled: true }, AutomationProperties.GetAutomationId(box) + " can be ticked");
        ((IToggleProvider)FrameworkElementAutomationPeer.CreatePeerForElement(box).GetPattern(PatternInterface.Toggle)).Toggle();
        await Task.Delay(100);
    }

    private static async Task CaptureAsync(FrameworkElement element, string name)
    {
        element.UpdateLayout();
        await Task.Delay(400);
        var bitmap = new RenderTargetBitmap();
        await bitmap.RenderAsync(element);
        Check(bitmap.PixelWidth > 0 && bitmap.PixelHeight > 0, name + " renders");
        var folder = await StorageFolder.GetFolderFromPathAsync(Path.GetFullPath(Program.ResultDirectory));
        var file = await folder.CreateFileAsync(name, CreationCollisionOption.ReplaceExisting);
        using var stream = await file.OpenAsync(FileAccessMode.ReadWrite);
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, (await bitmap.GetPixelsAsync()).ToArray());
        await encoder.FlushAsync();
    }
}
