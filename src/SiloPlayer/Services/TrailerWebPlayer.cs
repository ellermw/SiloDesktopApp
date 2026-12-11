using System.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Services;

/// <summary>
/// Plays a YouTube trailer in a replaceable web view. The view is started with a named data folder,
/// and never through its Source property: that would start it on the default folder beside
/// SiloPlayer.exe, which the installed app cannot create.
/// </summary>
public sealed class TrailerWebPlayer(Border host)
{
    private static Task<CoreWebView2Environment>? _environment;
    private Task<CoreWebView2Environment>? _viewEnvironment;
    private Task? _ready;
    private int _request;
    private int _viewGeneration;

    private bool EnvironmentInvalidated => _viewEnvironment != null && !ReferenceEquals(_environment, _viewEnvironment);
    private CoreWebView2 Core => (host.Child as WebView2)?.CoreWebView2
        ?? throw new InvalidOperationException("The trailer web view is unavailable.");

    /// <summary>Throws when the web view cannot start or navigate; the caller decides what the viewer sees.</summary>
    public async Task PlayAsync(string key)
    {
        if (!TrailerEmbedPolicy.IsSafeYouTubeKey(key)) return;
        var request = ++_request;
        if (EnvironmentInvalidated) ResetView();
        var ready = _ready ??= InitializeAsync(_viewGeneration);
        try
        {
            await ready;
            // Closed, or another trailer chosen, while the web view was starting.
            if (request != _request) return;
            if (EnvironmentInvalidated) throw new InvalidOperationException("The trailer browser environment was invalidated.");
            Core.Navigate(TrailerEmbedPolicy.PageUrl(key));
        }
        catch
        {
            if (request != _request) return;
            ResetView();
            throw;
        }
    }

    public void Stop()
    {
        _request++;
        if (EnvironmentInvalidated)
        {
            ResetView();
            return;
        }
        if (_ready is not { IsCompletedSuccessfully: true }) return;
        try { Core.Navigate("about:blank"); }
        catch (Exception) { ResetView(); } // The process can die before its exit callbacks arrive.
    }

    public void Close()
    {
        _request++;
        ResetView(invalidateEnvironment: false);
    }

    private void ResetView(bool invalidateEnvironment = true)
    {
        _viewGeneration++;
        _ready = null;
        if (invalidateEnvironment && ReferenceEquals(_environment, _viewEnvironment)) _environment = null;
        _viewEnvironment = null;

        // A dead controller cannot be reused. Leave the host ready for a new one.
        if (host.Child is not WebView2 view) return;
        try { view.Close(); }
        catch (Exception) { /* The controller may already be closed or disconnected. */ }
        host.Child = null;
    }

    private async Task InitializeAsync(int generation)
    {
        if (_environment is { IsCompleted: true, IsCompletedSuccessfully: false }) _environment = null;
        var environmentTask = _viewEnvironment = _environment ??= CreateEnvironmentAsync();
        var environment = await environmentTask;
        if (generation != _viewGeneration) return;
        if (!ReferenceEquals(_environment, environmentTask))
            throw new InvalidOperationException("The trailer browser environment was invalidated.");
        var view = new WebView2 { DefaultBackgroundColor = Microsoft.UI.Colors.Black };
        AutomationProperties.SetName(view, "Trailer video player");
        Localized.SetName(view, "web.detail.trailers.playerDescription");
        host.Child = view;
        await view.EnsureCoreWebView2Async(environment);
        if (generation != _viewGeneration) return;
        if (!ReferenceEquals(_environment, environmentTask))
            throw new InvalidOperationException("The trailer browser environment was invalidated.");
        var core = Core;
        core.ProcessFailed += (_, e) =>
        {
            // Invalidate every view sharing this environment; recreate them outside the callback.
            if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.BrowserProcessExited
                && ReferenceEquals(_environment, environmentTask)) _environment = null;
        };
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
            if (ExternalBrowserUrlPolicy.TryGetSafeUri(e.Uri, out var target) && target.Scheme == Uri.UriSchemeHttps)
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

    private static async Task<CoreWebView2Environment> CreateEnvironmentAsync()
    {
        var environment = await CoreWebView2Environment.CreateWithOptionsAsync(null, TrailerEmbedPolicy.DataDirectory,
            // The viewer already pressed play on the trailer card.
            new CoreWebView2EnvironmentOptions { AdditionalBrowserArguments = "--autoplay-policy=no-user-gesture-required" });
        environment.BrowserProcessExited += static (sender, _) =>
        {
            if (_environment is { IsCompletedSuccessfully: true } cached && ReferenceEquals(cached.Result, sender))
                _environment = null;
        };
        return environment;
    }
}
