using System.Text;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Services;

/// <summary>
/// Plays a YouTube trailer in one web view. The view is started here, with a named data folder,
/// and never through its Source property: that would start it on the default folder beside
/// SiloPlayer.exe, which the installed app cannot create.
/// </summary>
public sealed class TrailerWebPlayer(WebView2 view)
{
    private static Task<CoreWebView2Environment>? _environment;
    private Task? _ready;
    private int _request;

    /// <summary>Throws when the web view cannot start; the caller decides what the viewer sees.</summary>
    public async Task PlayAsync(string key)
    {
        if (!TrailerEmbedPolicy.IsSafeYouTubeKey(key)) return;
        var request = ++_request;
        try { await (_ready ??= InitializeAsync()); }
        catch { _ready = null; throw; }
        // Closed, or another trailer chosen, while the web view was starting.
        if (request != _request) return;
        view.CoreWebView2.Navigate(TrailerEmbedPolicy.PageUrl(key));
    }

    public void Stop()
    {
        _request++;
        if (_ready is { IsCompletedSuccessfully: true }) view.CoreWebView2.Navigate("about:blank");
    }

    private async Task InitializeAsync()
    {
        CoreWebView2Environment environment;
        try { environment = await (_environment ??= CreateEnvironmentAsync()); }
        catch { _environment = null; throw; }
        await view.EnsureCoreWebView2Async(environment);
        var core = view.CoreWebView2;
        var settings = core.Settings;
        settings.AreHostObjectsAllowed = false;
        settings.IsWebMessageEnabled = false;
        settings.AreDevToolsEnabled = false;
        settings.AreDefaultContextMenusEnabled = false;
        settings.IsStatusBarEnabled = false;
        settings.IsPasswordAutosaveEnabled = false;
        settings.IsGeneralAutofillEnabled = false;
        core.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
        core.DownloadStarting += (_, e) => e.Cancel = true;
        // "Watch on YouTube" and the other links in the player belong in the viewer's browser.
        core.NewWindowRequested += (_, e) =>
        {
            e.Handled = true;
            if (Uri.TryCreate(e.Uri, UriKind.Absolute, out var target) && target.Scheme == Uri.UriSchemeHttps)
                Windows.System.Launcher.LaunchUriAsync(target).AsTask();
        };
        core.NavigationStarting += (_, e) =>
        {
            if (e.Uri != "about:blank" && TrailerEmbedPolicy.PageHtml(e.Uri) == null) e.Cancel = true;
        };
        core.AddWebResourceRequestedFilter($"https://{TrailerEmbedPolicy.PageHost}/*", CoreWebView2WebResourceContext.All);
        core.WebResourceRequested += (_, e) =>
        {
            if (!TrailerEmbedPolicy.IsPageHost(e.Request.Uri)) return;
            var html = TrailerEmbedPolicy.PageHtml(e.Request.Uri);
            var body = new MemoryStream(html == null ? [] : Encoding.UTF8.GetBytes(html));
            e.Response = core.Environment.CreateWebResourceResponse(
                body.AsRandomAccessStream(), html == null ? 404 : 200, html == null ? "Not Found" : "OK",
                "Content-Type: text/html; charset=utf-8\nCache-Control: no-store");
        };
    }

    private static async Task<CoreWebView2Environment> CreateEnvironmentAsync() =>
        await CoreWebView2Environment.CreateWithOptionsAsync(null, TrailerEmbedPolicy.DataDirectory,
            // The viewer already pressed play on the trailer card.
            new CoreWebView2EnvironmentOptions { AdditionalBrowserArguments = "--autoplay-policy=no-user-gesture-required" });
}
