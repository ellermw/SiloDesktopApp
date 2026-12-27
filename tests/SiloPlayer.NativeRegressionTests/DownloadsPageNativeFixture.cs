using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SiloPlayer;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Services;
using SiloPlayer.ViewModels;
using SiloPlayer.Views;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

/// <summary>
/// The Downloads page against a loopback server: titles and posters from one batch read, preparation
/// progress polled while something is preparing and only while the page is shown, rows changed in place,
/// prepare-again, revoked entries, and placeholders the size of the rows.
/// </summary>
internal static class DownloadsPageNativeFixture
{
    internal static async Task RunAsync(StackPanel parent)
    {
        var servicesField = typeof(App).GetField("_services", BindingFlags.Static | BindingFlags.NonPublic)!;
        var previous = (IServiceProvider)servicesField.GetValue(null)!;
        using var server = new Loopback(await PosterAsync());
        using var http = SiloHttpClientFactory.CreateClient();
        var client = new SiloApiClient(http); client.SetBaseUrl(server.Origin); client.SetProfile("fixture");
        var toasts = new ToastService(); var notices = new ToastContainer();
        using var images = new ImageService(Path.Combine(Program.ResultDirectory, "downloads-page-images"));
        using var owned = new ServiceCollection().AddSingleton(client).AddSingleton(http).AddSingleton(images).AddSingleton(toasts)
            .AddSingleton(new DownloadsViewModel(new DownloadsApi(client))).BuildServiceProvider();
        servicesField.SetValue(null, new Services(owned, previous));
        parent.Children.Add(notices); toasts.Register(notices, parent.DispatcherQueue);
        var page = new DownloadsPage { Width = 1440, Height = 1040 };
        try
        {
            parent.Children.Add(page);
            var placeholders = (StackPanel)page.FindName("Placeholders");
            await Until(() => placeholders.Visibility == Visibility.Visible && ((FrameworkElement)placeholders.Children[0]).ActualHeight > 0);
            var placeholder = Bounds((FrameworkElement)placeholders.Children[0], page);
            var secondPlaceholder = Bounds((FrameworkElement)placeholders.Children[1], page);
            await MediaParityNativeFixture.CaptureAsync(page, "downloads-page-loading.png");
            server.ReleaseList.TrySetResult(true);

            await Until(() => Rows().Count == 7 && Text(Row("Dune: Part Two"), "Preparing the file · 42% · about 3 min left"));
            await Task.Delay(700); // posters decode and fade in
            var first = Bounds((FrameworkElement)Row("Dune: Part Two").Content, page);
            var second = Bounds((FrameworkElement)Row("Severance", "S1 E2 · Half Loop").Content, page);
            Check(Near(first, placeholder) && Near(second, secondPlaceholder),
                $"Placeholders must be where the rows arrive: {placeholder} / {first}, {secondPlaceholder} / {second}.");
            Check(Rows().All(row => Math.Abs(row.ActualHeight - 114) < 0.5), "Every row has one height.");
            Program.Log("PASS: placeholders have the size and place of the loaded rows.");

            Check(server.Batches.Count == 1 && server.Batches[0].Contains("series-1") && server.Batches[0].Contains("episode-2"), "Titles come from one batch read.");
            Check(Text(Row("Severance", "S1 E2 · Half Loop"), "Waiting to be prepared · number 3 in the queue"), "A queued row says its place.");
            Check(Text(Row("Severance", "S1 E1 · Good News About Hell"), "Ready") && Text(Row("Heat"), "Downloaded") && Text(Row("Heat"), "1995"), "Statuses and years read.");
            Check(Text(Row("Arrival"), "Revoked by an administrator. Delete any saved copy, then remove it."), "A revoked row says so.");
            Check(!Elements<TextBlock>(page).Any(t => t.Text.StartsWith("movie-", StringComparison.Ordinal) || t.Text.StartsWith("episode-", StringComparison.Ordinal) || t.Text.StartsWith("series-", StringComparison.Ordinal)),
                "No row shows a content id.");
            Check(Save(Row("Heat")).Visibility == Visibility.Visible && Save(Row("Severance", "S1 E1 · Good News About Hell")).Visibility == Visibility.Visible
                && Save(Row("Arrival")).Visibility == Visibility.Collapsed && Save(Row("Dune: Part Two")).Visibility == Visibility.Collapsed,
                "Ready and finished rows can be saved; preparing and revoked rows cannot.");
            Check(Elements<ProgressBar>(Row("Dune: Part Two")).Single() is { Visibility: Visibility.Visible, Value: > 0.41 and < 0.43 }, "Progress shows.");
            Check(Rows().Count(row => Elements<Image>(row).Any(image => image.Source != null && image.ActualWidth >= 59)) >= 6, "Posters are drawn in their boxes.");
            Check(Text(page, "7") && Text(page, "files"), "The count reads.");
            Program.Log("PASS: rows show titles, posters, statuses and preparation progress.");
            await MediaParityNativeFixture.CaptureAsync(page, "downloads-page-wide.png");

            page.Width = 800;
            await Task.Delay(250);
            foreach (var row in Rows())
            {
                var remove = Bounds(Remove(row), page);
                Check(remove.Right <= 761 && remove.Left > 600, $"The buttons stay inside the narrow page: {remove}.");
                if (Save(row).Visibility != Visibility.Visible) continue;
                Check(Bounds(Elements<TextBlock>(row).First(), page).Right <= Bounds(Save(row), page).Left, "Text does not run under the buttons.");
            }
            await MediaParityNativeFixture.CaptureAsync(page, "downloads-page-narrow.png");
            page.Width = 1440;
            await Task.Delay(100);
            Program.Log("PASS: the rows fit a narrow window.");

            // Polled while preparing: the same row changes, nothing moves, and titles are not asked for again.
            var dune = Row("Dune: Part Two"); var heatBefore = Bounds(Row("Heat"), page);
            server.Progress = 0.8;
            await Until(() => Text(dune, "Preparing the file · 80% · about 3 min left"));
            Check(ReferenceEquals(dune, Row("Dune: Part Two")) && Near(Bounds(Row("Heat"), page), heatBefore), "A poll changes rows in place.");
            server.Ready = true;
            await Until(() => Text(dune, "Ready") && Save(dune).Visibility == Visibility.Visible);
            Check(ReferenceEquals(dune, Row("Dune: Part Two")) && Near(Bounds(Row("Heat"), page), heatBefore) && server.Batches.Count == 1, "Becoming ready moves nothing.");
            await MediaParityNativeFixture.CaptureAsync(page, "downloads-page-ready.png");
            await Task.Delay(500);
            var reads = server.ListReads;
            await Task.Delay(6500);
            Check(server.ListReads == reads, "Nothing preparing, nothing polled.");
            Program.Log("PASS: preparation is polled in place and the polling stops with it.");

            // The server's download event reads the registry once.
            using (var data = JsonDocument.Parse("""{"download_id":"d-ready","status":"ready"}"""))
                typeof(DownloadsPage).GetMethod("OnServerEvent", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page, ["user_state", "download", data.RootElement.Clone()]);
            await Until(() => server.ListReads == reads + 1);
            Program.Log("PASS: a download event reads the registry again.");

            Invoke(Remove(Row("Arrival")));
            await Until(() => Rows().Count == 6);
            Check(server.Deletes.SequenceEqual(["/api/v2/downloads/d-revoked"]), "Removing a revoked entry confirms it to the server: " + string.Join(", ", server.Deletes));
            // A recycled container may still hold the old words; the rows on screen are what counts.
            Check(!Rows().Any(row => Text(row, "Arrival")), "The revoked row leaves.");
            Program.Log("PASS: a revoked entry is removed.");

            // The server cleaned up its prepared copy of a finished entry: Save asks for it again.
            var heat = Row("Heat");
            Invoke(Save(heat));
            await Until(() => Text(heat, "Preparing") && Text(notices, "The server removed its prepared copy and is preparing the file again. Save it when it is ready."));
            Check(server.Prepares == 1 && Save(heat).Visibility == Visibility.Collapsed && ReferenceEquals(heat, Row("Heat")), "The entry prepares again in place.");
            await MediaParityNativeFixture.CaptureAsync(page, "downloads-page-prepare-again.png");
            await MediaParityNativeFixture.CaptureAsync(notices, "downloads-page-prepare-again-notice.png");
            Program.Log("PASS: an expired prepared file is prepared again.");

            // Leaving the page ends the polling although a row is still preparing.
            parent.Children.Remove(page);
            await Task.Delay(500);
            reads = server.ListReads;
            await Task.Delay(6500);
            Check(server.ListReads == reads, "A page that is not shown does not poll.");
            Program.Log("PASS: leaving the page stops the polling.");
        }
        finally
        {
            server.ReleaseList.TrySetResult(true);
            toasts.Unregister(); parent.Children.Remove(notices); parent.Children.Remove(page); servicesField.SetValue(null, previous);
        }

        List<DownloadRow> Rows() => Elements<DownloadRow>(page).Where(row => row.ActualHeight > 0).ToList();
        DownloadRow Row(string title, string? subtitle = null) => Rows().Single(row => Text(row, title) && (subtitle == null || Text(row, subtitle)));
    }

    // Save is named "Save ..." or "Cancel saving ...", the other button "Delete ..." or "Remove ...".
    private static Button Save(DownloadRow row) => Elements<Button>(row).First();
    private static Button Remove(DownloadRow row) => Elements<Button>(row).Last();
    private static bool Text(DependencyObject root, string text) => Elements<TextBlock>(root).Any(t => t.Text == text);
    private static void Check(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
    private static Windows.Foundation.Rect Bounds(FrameworkElement element, UIElement root)
        => element.TransformToVisual(root).TransformBounds(new(0, 0, element.ActualWidth, element.ActualHeight));
    private static bool Near(Windows.Foundation.Rect a, Windows.Foundation.Rect b)
        => Math.Abs(a.X - b.X) < 1 && Math.Abs(a.Y - b.Y) < 1 && Math.Abs(a.Width - b.Width) < 1 && Math.Abs(a.Height - b.Height) < 1;
    private static IEnumerable<T> Elements<T>(DependencyObject root) where T : DependencyObject { if (root is T t) yield return t; for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++) foreach (var child in Elements<T>(VisualTreeHelper.GetChild(root, i))) yield return child; }
    private static async Task Until(Func<bool> condition)
    {
        var end = DateTime.UtcNow.AddSeconds(14);
        while (true)
        {
            try { if (condition()) return; }
            catch (InvalidOperationException) { /* A row that is not there yet. */ }
            if (DateTime.UtcNow > end) throw new TimeoutException("Downloads page native condition timed out.");
            await Task.Delay(30);
        }
    }
    private static void Invoke(Button button) { var peer = FrameworkElementAutomationPeer.CreatePeerForElement(button) as ButtonAutomationPeer; ((IInvokeProvider)peer!.GetPattern(PatternInterface.Invoke)).Invoke(); }
    private sealed class Services(IServiceProvider own, IServiceProvider previous) : IServiceProvider
    {
        // No event channel: the fixture raises the page's event itself.
        public object? GetService(Type t) => t == typeof(EventChannelClient) ? null : own.GetService(t) ?? previous.GetService(t);
    }

    private static async Task<byte[]> PosterAsync()
    {
        var pixels = new byte[60 * 90 * 4];
        for (var y = 0; y < 90; y++)
            for (var x = 0; x < 60; x++)
            {
                var at = (y * 60 + x) * 4;
                pixels[at] = (byte)(90 + y); pixels[at + 1] = (byte)(40 + x * 2); pixels[at + 2] = (byte)(60 + y / 2); pixels[at + 3] = 255;
            }
        using var stream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, 60, 90, 96, 96, pixels);
        await encoder.FlushAsync();
        var bytes = new byte[stream.Size];
        stream.Seek(0);
        await stream.ReadAsync(bytes.AsBuffer(), (uint)bytes.Length, InputStreamOptions.None);
        return bytes;
    }

    private sealed class Loopback : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly byte[] _poster;
        internal readonly TaskCompletionSource<bool> ReleaseList = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly List<string> Batches = [];
        internal readonly List<string> Deletes = [];
        internal volatile int ListReads;
        internal volatile int Prepares;
        internal volatile bool Ready;
        internal double Progress = 0.42;
        internal string Origin { get; }

        internal Loopback(byte[] poster)
        {
            _poster = poster;
            _listener.Start();
            Origin = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";
            _ = Task.Run(async () =>
            {
                try { while (true) { var connection = await _listener.AcceptTcpClientAsync(_stop.Token); _ = Task.Run(() => AnswerAsync(connection)); } }
                catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException) { }
            });
        }

        private async Task AnswerAsync(TcpClient connection)
        {
            using var owned = connection;
            try
            {
                var stream = connection.GetStream();
                var head = new StringBuilder(); var one = new byte[1];
                while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
                {
                    if (await stream.ReadAsync(one, _stop.Token) == 0) return;
                    head.Append((char)one[0]);
                }
                var lines = head.ToString().Split("\r\n");
                var request = "";
                if (lines.FirstOrDefault(l => l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) is { } length)
                {
                    var body = new byte[int.Parse(length[15..].Trim(), System.Globalization.CultureInfo.InvariantCulture)];
                    await stream.ReadExactlyAsync(body, _stop.Token);
                    request = Encoding.UTF8.GetString(body);
                }
                var parts = lines[0].Split(' ');
                var path = parts[1].Split('?')[0];
                var status = "200 OK"; var type = "application/json"; byte[] bytes;
                if (path.StartsWith("/art/", StringComparison.Ordinal)) { type = "image/png"; bytes = _poster; }
                else
                {
                    if (path == "/api/v2/downloads" && parts[0] == "GET") { ListReads++; await ReleaseList.Task.WaitAsync(_stop.Token); }
                    (status, var text) = Answer(parts[0], path, request);
                    bytes = Encoding.UTF8.GetBytes(text);
                }
                var response = $"HTTP/1.1 {status}\r\nContent-Type: {type}\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(response), _stop.Token);
                if (parts[0] != "HEAD") await stream.WriteAsync(bytes, _stop.Token);
                await stream.FlushAsync(_stop.Token);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
        }

        private (string Status, string Body) Answer(string method, string path, string body)
        {
            if (path == "/api/v2/capabilities/downloads")
                return ("200 OK", """{"enabled":true,"download_allowed":true,"allowed":true,"ordered_status":true,"preparation_progress":true,"prepare_again":true}""");
            if (path == "/api/v2/catalog/search/capabilities") return ("200 OK", """{"items_batch":true}""");
            if (path == "/api/v2/catalog/items/batch") { lock (Batches) Batches.Add(body); return ("200 OK", Cards()); }
            if (path == "/api/v2/downloads" && method == "GET") return ("200 OK", List());
            if (method == "DELETE") { lock (Deletes) Deletes.Add(path); return ("204 No Content", ""); }
            if (path == "/api/v2/downloads/d-done/file") return ("409 Conflict", "");
            if (path == "/api/v2/downloads/d-done/prepare") { Prepares++; return ("200 OK", Entry("d-done", "movie-2", null, "preparing", "10mbps", "transcode", 3_100_000_000, 4)); }
            return ("404 Not Found", "{}");
        }

        private static string Entry(string id, string content, string? episode, string status, string quality, string format, long size, int hour, string preparation = "")
            => $$"""{"id":"{{id}}","content_id":"{{content}}",{{(episode == null ? "" : $"\"episode_id\":\"{episode}\",")}}"device_id":"device","media_file_id":"4","file_size":{{size}},"bytes_sent":0,"kind":"queued","status":"{{status}}","quality":"{{quality}}","effective_quality":"{{quality}}","delivery_format":"{{format}}","target_bitrate_kbps":0,"revision":1,"created_at":"2026-12-20T{{hour:D2}}:00:00Z"{{preparation}}}""";

        private string List()
        {
            var removed = Deletes.Contains("/api/v2/downloads/d-revoked");
            var entries = new List<string>
            {
                Entry("d-running", "movie-1", null, Ready ? "ready" : "preparing", "10mbps", "transcode", 4_500_000_000, 20,
                    Ready ? "" : $$""","preparation":{"state":"running","progress":{{Progress.ToString(System.Globalization.CultureInfo.InvariantCulture)}},"remaining_seconds":180}"""),
                Entry("d-queued", "series-1", "episode-2", Ready ? "ready" : "preparing", "5mbps", "transcode", 900_000_000, 19,
                    Ready ? "" : ""","preparation":{"state":"queued","queue_position":3}"""),
                Entry("d-ready", "series-1", "episode-1", "ready", "original", "original", 2_400_000_000, 18),
                Entry("d-done", "movie-2", null, Prepares > 0 ? "preparing" : "completed", "10mbps", "transcode", 3_100_000_000, 17),
                Entry("d-revoked", "movie-3", null, "revoked", "original", "original", 8_000_000_000, 16),
                Entry("d-failed", "movie-4", null, "failed", "2mbps", "transcode", 0, 15),
                Entry("d-hidden", "movie-5", null, "ready", "original", "remux", 1_200_000, 14),
            };
            if (removed) entries.RemoveAll(entry => entry.Contains("\"d-revoked\"", StringComparison.Ordinal));
            return "{\"items\":[" + string.Join(",", entries) + "],\"page\":{\"has_more\":false}}";
        }

        private string Cards()
        {
            string Movie(string id, string title, int year) => $$"""{"content_id":"{{id}}","type":"movie","title":"{{title}}","year":{{year}},"poster_url":"/art/{{id}}.png"}""";
            string Episode(string id, int number, string title) => $$"""{"content_id":"{{id}}","type":"episode","title":"{{title}}","series_title":"Severance","season_number":1,"episode_number":{{number}},"series_poster_url":"/art/series.png"}""";
            return $$"""{"items":[{{string.Join(",",
                Movie("movie-1", "Dune: Part Two", 2024), Movie("movie-2", "Heat", 1995), Movie("movie-3", "Arrival", 2016),
                Movie("movie-4", "The Lord of the Rings: The Fellowship of the Ring (Extended Edition, Remastered for the Twentieth Anniversary)", 2001),
                """{"content_id":"series-1","type":"series","title":"Severance","poster_url":"/art/series.png"}""",
                Episode("episode-1", 1, "Good News About Hell"), Episode("episode-2", 2, "Half Loop"))}}],"missing_ids":["movie-5"]}""";
        }

        public void Dispose() { _stop.Cancel(); _listener.Stop(); _stop.Dispose(); }
    }
}
