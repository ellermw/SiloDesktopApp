using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SiloPlayer;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;
using SiloPlayer.Services;
using SiloPlayer.ViewModels;
using SiloPlayer.Views;

/// <summary>
/// Official #7046: a download the account's limit refuses says so, and a refused or cut off single-file save
/// leaves no truncated file. A real loopback socket answers, so HttpClient raises what it raises in the app.
/// </summary>
internal static class DownloadLimitNativeFixture
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private const string Limit = "This account has reached its download limit. Wait for another download to finish or try again later.";
    private const string Interrupted = "Save failed: the server connection was interrupted or returned an incomplete response. Check your connection and try again.";

    internal static async Task RunAsync(StackPanel parent)
    {
        var servicesField = typeof(App).GetField("_services", BindingFlags.Static | BindingFlags.NonPublic)!;
        var previous = (IServiceProvider)servicesField.GetValue(null)!;
        using var server = new Loopback();
        using var http = SiloHttpClientFactory.CreateClient();
        var client = new SiloApiClient(http); client.SetBaseUrl(server.Origin); client.SetProfile("fixture");
        using var auth = new AuthService(client, new AuthApi(client));
        auth.SetCurrentUser(new() { Id = "fixture", DownloadAllowed = true });
        var catalog = new CatalogApi(client); var settings = new SettingsApi(client);
        var toasts = new ToastService(); ToastContainer? notices = null;
        using var owned = new ServiceCollection().AddSingleton(client).AddSingleton(http).AddSingleton(auth).AddSingleton(catalog)
            .AddTransient(_ => new ItemDetailViewModel(catalog, new ItemDetailPrefetchCache((id, _) => Task.FromResult(
                new MediaItemDetail { ContentId = id, Type = "movie", Title = "Native fixture", UserState = new(), UserRating = 3 }))))
            .AddSingleton(settings).AddSingleton(new UICustomizationService(settings)).AddSingleton(toasts).BuildServiceProvider();
        servicesField.SetValue(null, new Services(owned, previous));
        var page = new ItemDetailPage { Width = 900, Height = 720 }; parent.Children.Add(page);
        var vm = page.ViewModel;
        using var navigation = new CancellationTokenSource();
        typeof(ItemDetailPage).GetField("_navigationCts", Private)!.SetValue(page, navigation);
        var folder = Path.Combine(Program.ResultDirectory, "download-limit-files");
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, "Native fixture.mkv");
        try
        {
            await Task.Delay(150);
            vm.Item = new MediaItemDetail { ContentId = "movie-1", Type = "movie", Title = "Native fixture" };
            typeof(ItemDetailPage).GetField("_currentContentId", Private)!.SetValue(page, "movie-1");

            // The save picker leaves an empty file at the chosen path; a refusal writes nothing into it.
            File.WriteAllBytes(file, []);
            server.FileAnswer = "limit"; FreshNotices();
            Check(!await Save(), "A refused direct download must not report success.");
            var expected = Limit + DownloadFileTransfer.GetEmptyDestinationNotice(file);
            await Notice(expected);
            Check(new FileInfo(file).Length == 0 && Directory.GetFiles(folder).Length == 1, "A refusal must write no bytes and leave no partial file.");
            await Task.Delay(400);
            await MediaParityNativeFixture.CaptureAsync(notices!, "download-limit.png");
            // The narrowest toast the container can be squeezed to still wraps the whole message.
            notices!.Width = 300;
            await Task.Delay(100);
            var text = Elements<TextBlock>(notices).Single(t => t.Text == expected);
            Check(!text.IsTextTrimmed && text.ActualWidth <= 300 && text.ActualHeight > 40, "The limit message must wrap inside a narrow toast.");
            await MediaParityNativeFixture.CaptureAsync(notices, "download-limit-narrow.png");
            Program.Log("PASS: a direct download refused with 429 shows the download limit message and writes nothing.");

            // A response cut off part way keeps the file that was there and removes the partial one.
            File.WriteAllText(file, "previous");
            server.FileAnswer = "short"; FreshNotices();
            Check(!await Save(), "A cut off download must not report success.");
            await Notice(Interrupted);
            Check(File.ReadAllText(file) == "previous" && Directory.GetFiles(folder).Length == 1, "A cut off transfer must leave no truncated or partial file.");
            await Task.Delay(400);
            await MediaParityNativeFixture.CaptureAsync(notices!, "download-limit-interrupted.png");
            Program.Log("PASS: a direct download cut off by the server keeps the chosen file and says the connection was interrupted.");

            server.FileAnswer = "forbidden"; FreshNotices();
            Check(!await Save(), "A forbidden download must not report success.");
            await Notice("Download could not be started. Check access and try again.");
            Check(File.ReadAllText(file) == "previous" && Directory.GetFiles(folder).Length == 1, "A forbidden download must leave the file alone.");
            Program.Log("PASS: another refusal reads as in the WebUI's version picker.");

            // Change servers while the OS picker is outstanding. No file ID may be sent under new credentials.
            FreshNotices();
            var chosen = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var picking = await StartSave(41, chosen.Task);
            var requests = server.FileRequests;
            client.SetBaseUrl(server.Origin + "/replacement");
            chosen.SetResult(file);
            await picking.Shown.WaitAsync(TimeSpan.FromSeconds(12));
            Check(server.FileRequests == requests, "A retired picker must not launch a request on the replacement server.");
            client.SetBaseUrl(server.Origin); auth.SelectProfile("fixture");

            // Changing viewer must cancel the body read, not just suppress its eventual toast.
            server.FileAnswer = "held";
            var retired = await StartSave(41);
            await Until(() => Directory.GetFiles(folder, "*.partial").Length == 1);
            auth.SelectProfile("replacement");
            await retired.Shown.WaitAsync(TimeSpan.FromSeconds(12));
            await Until(() => Directory.GetFiles(folder, "*.partial").Length == 0);
            Check(File.ReadAllText(file) == "previous" && !Elements<TextBlock>(notices!).Any(t => t.Text == Interrupted || t.Text == "Download saved"),
                "The previous viewer's transfer must not commit or notify the new viewer.");
            auth.SelectProfile("fixture");

            FreshNotices();
            var revoked = await StartSave(41);
            await Until(() => Directory.GetFiles(folder, "*.partial").Length == 1);
            auth.SetCurrentUser(new() { Id = "fixture", DownloadAllowed = false });
            await revoked.Shown.WaitAsync(TimeSpan.FromSeconds(12));
            await Until(() => Directory.GetFiles(folder, "*.partial").Length == 0);
            await Notice("Save canceled: you no longer have permission to download this file.");
            Check(File.ReadAllText(file) == "previous", "Revoking download permission must preserve the destination.");
            auth.SetCurrentUser(new() { Id = "fixture", DownloadAllowed = true });

            // Leave the first response held across Cancel and a successful save to the same destination.
            FreshNotices();
            var first = await StartSave(41);
            await Until(() => Directory.GetFiles(folder, "*.partial").Length == 1);
            Invoke(Elements<Button>(first.Dialog).Single(b => Equals(b.Content, first.Dialog.CloseButtonText)));
            await first.Shown.WaitAsync(TimeSpan.FromSeconds(12));
            server.FileAnswer = "complete";
            Check(await Save(), "A complete download must report success.");
            await Notice("Download saved");
            await Until(() => Directory.GetFiles(folder, "*.partial").Length == 0);
            server.ReleaseBody.TrySetResult(true);
            Check(!Elements<TextBlock>(notices!).Any(t => t.Text == Interrupted), "Cancel must not show a transfer error.");
            Program.Log("PASS: Cancel retires the held transfer before a newer save can be overwritten.");
            Check(File.ReadAllText(file) == "complete bytes" && Directory.GetFiles(folder).Length == 1, "A complete download must replace the file with exactly the received bytes.");
            Program.Log("PASS: a complete direct download replaces the chosen file through the staged save.");

            // Season registration refused before anything was accepted: the same dialog says why and can retry.
            vm.Item = new MediaItemDetail { ContentId = "season-1", Type = "season", Title = "Native fixture", SeriesId = "series-1", SeasonNumber = 1 };
            typeof(ItemDetailPage).GetField("_currentContentId", Private)!.SetValue(page, "season-1");
            FreshNotices();
            foreach (var partial in new[] { false, true })
            {
                server.AcceptFirstPage = partial; server.Registrations = 0;
                var shown = (Task)Call(page, "ShowBatchDownloadDialogAsync", "series-1", (object)1, "Native fixture")!;
                var dialog = await Dialog(parent);
                await Until(() => Elements<Button>(dialog).Any(b => Equals(b.Content, "Start Download")));
                await Task.Delay(250);
                var start = Elements<Button>(dialog).Single(b => Equals(b.Content, "Start Download"));
                var width = start.ActualWidth; var left = Left(start);
                Invoke(start);
                if (!partial)
                {
                    await Until(() => Elements<TextBlock>(dialog).Any(t => t.Text == "No downloads were registered. " + Limit) && start.IsEnabled);
                }
                else
                {
                    await Until(() => Elements<TextBlock>(dialog).Any(t => t.Text == Limit + " Some downloads may already be registered. Check Downloads before starting another batch."));
                    Check(Elements<Button>(dialog).Any(b => Equals(b.Content, "View Downloads")), "A partly registered batch keeps a route to Downloads.");
                }
                await Task.Delay(250);
                Check(Math.Abs(start.ActualWidth - width) < 1 && Math.Abs(Left(start) - left) < 1, "The refusal must not widen or shift the dialog.");
                await MediaParityNativeFixture.CaptureAsync(dialog, partial ? "download-limit-batch-partial.png" : "download-limit-batch.png");
                dialog.Hide(); await shown;
                Program.Log(partial
                    ? "PASS: a later batch page refused with 429 shows the limit message and the reconciliation."
                    : "PASS: a batch refused with 429 shows the limit message and can be retried in place.");
            }

            // Reconnect replaces a leaf detail while its independent HTTP body is still held.
            FreshNotices();
            server.FileAnswer = "held";
            server.ReleaseBody = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var frame = new Frame { Width = 900, Height = 720 };
            var routes = new SiloPlayer.Helpers.NavigationService { Frame = frame };
            parent.Children.Add(frame);
            try
            {
                Check(routes.Navigate<ItemDetailPage>("movie-1"), "Could not open the movie route.");
                var movie = (ItemDetailPage)frame.Content;
                await Until(() => movie.IsLoaded && movie.ViewModel.Item?.ContentId == "movie-1");
                var running = await StartSave(41, detail: movie);
                await Until(() => Directory.GetFiles(folder, "*.partial").Length == 1);
                Check(client.TryInvalidateAccessContext(client.CaptureContext(), out _, transportCatchUp: true), "Catch-up failed.");
                Check(routes.RefreshCurrentEntry(), "Could not refresh the movie route.");
                await Until(() => frame.Content is ItemDetailPage refreshed && !ReferenceEquals(movie, refreshed)
                    && refreshed.IsLoaded && refreshed.ViewModel.Item?.ContentId == "movie-1");
                auth.SetCurrentUser(new() { Id = "fixture", DownloadAllowed = true });
                server.ReleaseBody.SetResult(true);
                await running.Shown.WaitAsync(TimeSpan.FromSeconds(12));
                await Notice("Download saved");
                Check(File.ReadAllText(file) == "older bytes" && Directory.GetFiles(folder).Length == 1,
                    "A same-viewer remount must finish the held save without leaving a partial file.");
                Program.Log("PASS: a direct download survives a same-viewer movie remount.");
            }
            finally
            {
                frame.Navigate(typeof(Page));
                parent.Children.Remove(frame);
            }
        }
        finally
        {
            toasts.Unregister(); if (notices != null) parent.Children.Remove(notices);
            navigation.Cancel(); parent.Children.Remove(page); servicesField.SetValue(null, previous);
            try { Directory.Delete(folder, recursive: true); } catch (IOException) { }
        }

        // Substitute only the OS picker, so the real version button owns cancellation and request dispatch.
        async Task<(Task Shown, ContentDialog Dialog, Button Version)> StartSave(int fileId, Task<string?>? destination = null, ItemDetailPage? detail = null)
        {
            var picked = false;
            Func<FileVersion, string, Task<string?>> pick = (_, _) => { picked = true; return destination ?? Task.FromResult<string?>(file); };
            var shown = (Task)Call(detail ?? page, "ShowDirectDownloadPickerAsync", "Native fixture", new[] { new FileVersion { FileId = fileId } }, true, pick)!;
            var dialog = await Dialog(parent);
            var version = ((StackPanel)dialog.Content).Children.OfType<Button>().Single();
            Invoke(version);
            await Until(() => picked);
            return (shown, dialog, version);
        }
        async Task<bool> Save()
        {
            var save = await StartSave(42);
            await Until(() => save.Shown.IsCompleted || save.Version.IsEnabled);
            var saved = save.Shown.IsCompleted;
            if (!saved) save.Dialog.Hide();
            await save.Shown;
            return saved;
        }
        void FreshNotices()
        {
            toasts.Unregister(); if (notices != null) parent.Children.Remove(notices);
            notices = new ToastContainer(); parent.Children.Add(notices); toasts.Register(notices, parent.DispatcherQueue);
        }
        async Task Notice(string message) => await Until(() => Elements<TextBlock>(notices!).Any(t => t.Text == message));
    }

    private static object? Call(object target, string name, params object?[] args) => target.GetType().GetMethod(name, Private)!.Invoke(target, args);
    private static void Check(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
    private static double Left(FrameworkElement element) => element.TransformToVisual(null).TransformPoint(default).X;
    private static IEnumerable<T> Elements<T>(DependencyObject root) where T : DependencyObject { if (root is T t) yield return t; for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++) foreach (var child in Elements<T>(VisualTreeHelper.GetChild(root, i))) yield return child; }
    private static async Task Until(Func<bool> condition) { var end = DateTime.UtcNow.AddSeconds(12); while (!condition()) { if (DateTime.UtcNow > end) throw new TimeoutException("Download limit native condition timed out."); await Task.Delay(20); } }
    private static async Task<ContentDialog> Dialog(StackPanel parent) { ContentDialog? dialog = null; await Until(() => NativeDialogs.IsRealized(dialog = VisualTreeHelper.GetOpenPopupsForXamlRoot(parent.XamlRoot).Select(p => p.Child).OfType<ContentDialog>().FirstOrDefault())); await Task.Delay(60); return dialog!; }
    private static void Invoke(Button button) { var peer = FrameworkElementAutomationPeer.CreatePeerForElement(button) as ButtonAutomationPeer; ((IInvokeProvider)peer!.GetPattern(PatternInterface.Invoke)).Invoke(); }
    private sealed class Services(IServiceProvider own, IServiceProvider previous) : IServiceProvider { public object? GetService(Type t) => own.GetService(t) ?? previous.GetService(t); }

    private sealed class Loopback : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        internal volatile string FileAnswer = "limit";
        internal volatile int FileRequests;
        internal volatile TaskCompletionSource<bool> ReleaseBody = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal volatile bool AcceptFirstPage;
        internal volatile int Registrations;
        internal string Origin { get; }

        internal Loopback()
        {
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
                // The whole request is read first: closing with unread bytes would reset the connection.
                var head = new StringBuilder(); var one = new byte[1];
                while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
                {
                    if (await stream.ReadAsync(one, _stop.Token) == 0) return;
                    head.Append((char)one[0]);
                }
                var lines = head.ToString().Split("\r\n");
                var length = lines.FirstOrDefault(l => l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase));
                if (length != null)
                {
                    var body = new byte[int.Parse(length[15..].Trim(), System.Globalization.CultureInfo.InvariantCulture)];
                    await stream.ReadExactlyAsync(body, _stop.Token);
                }
                var parts = lines[0].Split(' ');
                var (status, headers, text, claimed) = Answer(parts[0], parts[1].Split('?')[0]);
                var bytes = Encoding.UTF8.GetBytes(text);
                var response = $"HTTP/1.1 {status}\r\n{headers}Content-Length: {claimed ?? bytes.Length}\r\nConnection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(response), _stop.Token);
                if (text == "older bytes") await ReleaseBody.Task.WaitAsync(_stop.Token);
                await stream.WriteAsync(bytes, _stop.Token);
                await stream.FlushAsync(_stop.Token);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
        }

        private (string Status, string Headers, string Body, int? ClaimedLength) Answer(string method, string path)
        {
            const string Json = "Content-Type: application/json\r\n";
            var limited = ("429 Too Many Requests", "Content-Type: application/problem+json\r\nRetry-After: 30\r\n",
                """{"type":"https://silo.invalid/docs/api/v2/problems/rate_limited","title":"Rate limited","status":429,"detail":"Concurrent download limit reached."}""", (int?)null);
            // This deployment delegates the proxy route. The plain route still serves the file directly.
            if (path == "/api/v2/direct-download-proxy")
                return ("307 Temporary Redirect", "Location: https://proxy.invalid/signed\r\n", "", null);
            if (path == "/api/v2/direct-download")
            {
                FileRequests++;
                return FileAnswer switch
                {
                    "limit" => limited,
                    "held" => ("200 OK", "Content-Type: video/x-matroska\r\n", "older bytes", null),
                    "short" => ("200 OK", "Content-Type: video/x-matroska\r\n", "only the start", 4096),
                    "forbidden" => ("403 Forbidden", Json, "{}", null),
                    _ => ("200 OK", "Content-Type: video/x-matroska\r\n", "complete bytes", null)
                };
            }
            if (path == "/api/v2/capabilities/downloads")
                return ("200 OK", Json, """{"enabled":true,"download_allowed":true,"allowed":true,"bounded_creation":true,"season_download":true,"batch_version":false,"bulk_quality":true,"quality_presets":["original","5mbps"]}""", null);
            if (path == "/api/v2/downloads" && method == "POST")
                return AcceptFirstPage && ++Registrations == 1
                    ? ("200 OK", Json, """{"items":[{"id":"download-1"}],"skipped":[],"page":{"has_more":true,"next_cursor":"next"}}""", null)
                    : limited;
            return ("404 Not Found", Json, "{}", null);
        }

        public void Dispose() { _stop.Cancel(); _listener.Stop(); _stop.Dispose(); }
    }
}
