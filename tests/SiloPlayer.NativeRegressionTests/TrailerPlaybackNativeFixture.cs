using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using SiloPlayer.Core.Services;
using SiloPlayer.Services;

// The trailer player in a real WebView2. The web view's data folder is this run's own; nothing
// of the user's app data or the installed player takes part.
//
// By default the request for the YouTube player is answered here, so the run needs no network.
// SILO_NATIVE_TRAILER_LIVE=1 lets it through to YouTube and waits for the video to play.
internal static class TrailerPlaybackNativeFixture
{
    private const string Key = "aqz-KE-bpKQ";

    internal static async Task RunAsync(StackPanel parent)
    {
        var live = Environment.GetEnvironmentVariable("SILO_NATIVE_TRAILER_LIVE") == "1";
        var directory = Path.Combine(Program.ResultDirectory, "trailer-webview");
        var previous = Environment.GetEnvironmentVariable(TrailerEmbedPolicy.DataDirectoryVariable);
        Environment.SetEnvironmentVariable(TrailerEmbedPolicy.DataDirectoryVariable, directory);
        var host = new Border { Width = 896, Height = 504 };
        parent.Children.Add(host);
        try
        {
            host.Measure(new Windows.Foundation.Size(896, 504));
            host.Arrange(new Windows.Foundation.Rect(0, 0, 896, 504));
            var player = new TrailerWebPlayer(host);
            await player.PlayAsync(Key).WaitAsync(TimeSpan.FromSeconds(30));
            var web = (WebView2)host.Child;
            var core = web.CoreWebView2;
            Check(core != null, "The trailer web view did not start.");
            Check(string.Equals(Path.GetFullPath(core!.Environment.UserDataFolder).TrimEnd('\\'), Path.GetFullPath(directory).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase),
                "The trailer web view did not use its named data folder: " + core.Environment.UserDataFolder);
            Program.Log("PASS: the trailer web view starts on its own named data folder, not the default beside the program.");

            // The page request has not been answered yet: it needs this thread.
            string? embedRequest = null, referrer = null;
            CoreWebView2Frame? frame = null;
            core.FrameCreated += (_, e) => frame ??= e.Frame;
            void ObserveEmbedRequests(CoreWebView2 playerCore)
            {
                playerCore.AddWebResourceRequestedFilter("https://www.youtube-nocookie.com/*", CoreWebView2WebResourceContext.All);
                playerCore.WebResourceRequested += (_, e) =>
                {
                    if (!e.Request.Uri.StartsWith("https://www.youtube-nocookie.com/embed/", StringComparison.Ordinal)) return;
                    embedRequest ??= e.Request.Uri;
                    referrer ??= e.Request.Headers.Contains("Referer") ? e.Request.Headers.GetHeader("Referer") : "";
                    if (!live)
                        e.Response = playerCore.Environment.CreateWebResourceResponse(new Windows.Storage.Streams.InMemoryRandomAccessStream(), 200, "OK", "Content-Type: text/html");
                };
            }
            ObserveEmbedRequests(core);
            await Until(() => embedRequest != null, 20, "The trailer page never asked for the YouTube player.");
            Check(core.Source == TrailerEmbedPolicy.PageUrl(Key), "The trailer page is not the document in the web view: " + core.Source);
            Check(embedRequest == TrailerEmbedPolicy.EmbedUrl(Key), "The trailer page asked for another player address: " + embedRequest);
            Check(referrer == $"https://{TrailerEmbedPolicy.PageHost}/", $"The YouTube player request named '{referrer}' as its embedding page; YouTube answers a missing one with Error 153.");
            Program.Log("PASS: the YouTube player is requested from the app's trailer page and the request names that page as its referrer.");

            if (live)
            {
                const string probe = "(()=>{const v=document.querySelector('video');return JSON.stringify({time:v?v.currentTime:-1,paused:v?v.paused:null,error:document.querySelector('.ytp-error')?.innerText??''})})()";
                var state = "";
                var deadline = DateTime.UtcNow.AddSeconds(45);
                while (DateTime.UtcNow < deadline)
                {
                    if (frame != null)
                    {
                        try { state = System.Text.Json.JsonSerializer.Deserialize<string>(await frame.ExecuteScriptAsync(probe)) ?? ""; }
                        catch (Exception ex) { state = ex.Message; }
                        if (state.StartsWith("{", StringComparison.Ordinal) && System.Text.Json.JsonDocument.Parse(state).RootElement.GetProperty("time").GetDouble() > 2) break;
                    }
                    await Task.Delay(250);
                }
                using (var preview = File.Create(Path.Combine(Program.ResultDirectory, "trailer-playing.png")))
                    await core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, preview.AsRandomAccessStream());
                Check(state.StartsWith("{", StringComparison.Ordinal) && System.Text.Json.JsonDocument.Parse(state).RootElement.GetProperty("time").GetDouble() > 2,
                    "The live trailer did not start playing: " + state);
                Program.Log("PASS: the live YouTube trailer played without a click: " + state);
            }

            player.Stop();
            await Until(() => core.Source == "about:blank", 10, "Closing the trailer left its page loaded.");
            Program.Log("PASS: closing the trailer unloads the player.");

            // Invalidate the cached controller without killing a process, then close again.
            var browserExited = false;
            core.Environment.BrowserProcessExited += (_, _) => browserExited = true;
            web.Close();
            player.Stop();
            Check(host.Child == null, "Closing with a dead controller left it attached.");
            await Until(() => browserExited, 20, "The original trailer browser process did not exit.");
            embedRequest = null;
            await player.PlayAsync(Key).WaitAsync(TimeSpan.FromSeconds(30));
            var replacement = (WebView2)host.Child;
            Check(!ReferenceEquals(web, replacement), "Reopening the trailer reused the closed web view.");
            ObserveEmbedRequests(replacement.CoreWebView2);
            await Until(() => embedRequest == TrailerEmbedPolicy.EmbedUrl(Key), 20, "The replacement web view did not request the trailer.");
            Program.Log("PASS: closing with a dead controller is safe and reopening plays in a fresh web view.");
        }
        finally
        {
            if (host.Child is WebView2 web) web.Close();
            parent.Children.Remove(host);
            Environment.SetEnvironmentVariable(TrailerEmbedPolicy.DataDirectoryVariable, previous);
        }
    }

    private static async Task Until(Func<bool> ready, int seconds, string message)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!ready() && DateTime.UtcNow < deadline) await Task.Delay(40);
        Check(ready(), message);
    }

    private static void Check(bool condition, string message)
    { if (!condition) throw new InvalidOperationException(message); }
}
