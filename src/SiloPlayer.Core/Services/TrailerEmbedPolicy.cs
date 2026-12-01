namespace SiloPlayer.Core.Services;

/// <summary>
/// What the detail page's trailer player loads. YouTube answers an embed whose request names no
/// embedding page with "Error 153", so the embed is an iframe on a page the app serves to its own
/// web view under <see cref="PageHost"/>, the same arrangement as the WebUI's TrailerModal.
/// </summary>
public static class TrailerEmbedPolicy
{
    public const string PageHost = "silo-trailer.local";
    public const string DataDirectoryVariable = "SILOPLAYER_TRAILER_WEBVIEW_DIRECTORY";

    /// <summary>
    /// The web view's data folder. It has to be named: the default is a folder beside
    /// SiloPlayer.exe, which the installed app cannot create under Program Files, and the web
    /// view then never starts.
    /// </summary>
    public static string DataDirectory => Environment.GetEnvironmentVariable(DataDirectoryVariable) is { Length: > 0 } isolated
        ? Path.GetFullPath(isolated)
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SiloPlayer", "trailer-webview");

    public static bool IsSafeYouTubeKey(string? value) =>
        !string.IsNullOrWhiteSpace(value)
        && value.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_');

    public static string PageUrl(string key) => $"https://{PageHost}/?v={key}";

    public static string EmbedUrl(string key) => $"https://www.youtube-nocookie.com/embed/{key}?autoplay=1";

    public static string WatchUrl(string key) => $"https://www.youtube.com/watch?v={key}";

    public static bool IsPageHost(string? uri) =>
        Uri.TryCreate(uri, UriKind.Absolute, out var parsed)
        && parsed.Scheme == Uri.UriSchemeHttps && parsed.IsDefaultPort && string.IsNullOrEmpty(parsed.UserInfo)
        && string.Equals(parsed.Host, PageHost, StringComparison.OrdinalIgnoreCase);

    /// <summary>The document for a <see cref="PageUrl"/> address; null for anything else.</summary>
    public static string? PageHtml(string? uri)
    {
        if (!IsPageHost(uri)) return null;
        var parsed = new Uri(uri!);
        if (parsed.AbsolutePath != "/" || !parsed.Query.StartsWith("?v=", StringComparison.Ordinal)) return null;
        var key = parsed.Query[3..];
        if (!IsSafeYouTubeKey(key)) return null;
        return "<!doctype html><html><head><meta charset=\"utf-8\">"
            + "<meta name=\"referrer\" content=\"strict-origin-when-cross-origin\">"
            + "<style>html,body{margin:0;height:100%;background:#000;overflow:hidden}"
            + "iframe{display:block;width:100%;height:100%;border:0}</style></head><body>"
            + $"<iframe src=\"{EmbedUrl(key)}\" allow=\"autoplay; encrypted-media; fullscreen\""
            + " referrerpolicy=\"strict-origin-when-cross-origin\"></iframe></body></html>";
    }
}
