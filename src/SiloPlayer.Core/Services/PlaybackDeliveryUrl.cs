namespace SiloPlayer.Core.Services;

public static class PlaybackDeliveryUrl
{
    public static string Resolve(string baseUrl, string pathOrUrl)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pathOrUrl);
        var value = pathOrUrl.Trim();
        if (value.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || value.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            NativeApiRetirement.RequireCurrentResource(value);
            return value; // Preserve distributed delivery origins and signed query bytes.
        }
        if (!value.StartsWith('/')) value = "/" + value;
        // playback-api.md explicitly projects these local delivery mounts into
        // v2 without changing st. Other API/proxy paths remain server-owned.
        if (value.StartsWith("/api/v1/stream/", StringComparison.OrdinalIgnoreCase) ||
            value.StartsWith("/api/v1/playback/transcode/", StringComparison.OrdinalIgnoreCase))
            value = "/api/v2/" + value[8..];
        else if (!value.StartsWith("/api/", StringComparison.OrdinalIgnoreCase)) value = "/api/v2" + value;
        NativeApiRetirement.RequireCurrentResource(value);
        return baseUrl.TrimEnd('/') + value;
    }

    public static bool AllowsAccountToken(Uri? serverOrigin, Uri destination) =>
        IsServerOrigin(serverOrigin, destination) && !IsSignedNodeUrl(destination);

    internal static bool IsServerOrigin(Uri? serverOrigin, Uri destination) =>
        serverOrigin is not null &&
        IsHttpUrl(serverOrigin) &&
        IsHttpUrl(destination) &&
        serverOrigin.Scheme == destination.Scheme &&
        string.Equals(serverOrigin.IdnHost, destination.IdnHost, StringComparison.OrdinalIgnoreCase) &&
        serverOrigin.Port == destination.Port;

    internal static bool IsHttpUrl(Uri uri) =>
        uri.IsAbsoluteUri &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) &&
        string.IsNullOrEmpty(uri.UserInfo);

    private static bool IsSignedNodeUrl(Uri uri) =>
        uri.AbsolutePath.Contains("/stream/direct/", StringComparison.OrdinalIgnoreCase) ||
        uri.AbsolutePath.Contains("/stream/remux/", StringComparison.OrdinalIgnoreCase) ||
        uri.AbsolutePath.Contains("/stream/transcode/", StringComparison.OrdinalIgnoreCase);

    // The server uses signed paths or st for playback credentials. The token
    // parameter is the account credential fallback and must never be relayed.
    internal static Uri WithoutAccountToken(Uri uri)
    {
        var parts = uri.Query.TrimStart('?').Split('&');
        var retained = parts.Where(part =>
        {
            var separator = part.IndexOf('=');
            var name = separator >= 0 ? part[..separator] : part;
            return !string.Equals(Uri.UnescapeDataString(name), "token", StringComparison.OrdinalIgnoreCase);
        }).ToArray();
        return retained.Length == parts.Length
            ? uri
            : new UriBuilder(uri) { Query = string.Join("&", retained) }.Uri;
    }
}
