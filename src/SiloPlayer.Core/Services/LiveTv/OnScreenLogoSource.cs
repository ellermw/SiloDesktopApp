namespace SiloPlayer.Core.Services.LiveTv;

/// <summary>Limits for signed artwork supplied by the channel's playback server.</summary>
public static class OnScreenLogoSource
{
    private const int MaxBytes = 4 * 1024 * 1024;

    public static bool Fits(uint width, uint height) => width is > 0 and <= 4096 && height is > 0 and <= 4096
        && width * height <= 8 * 1024 * 1024;

    public static async Task<byte[]> ReadAsync(HttpClient http, string server, string address, CancellationToken token)
    {
        var origin = new Uri(server.TrimEnd('/') + "/", UriKind.Absolute);
        var target = new Uri(origin, address);
        if (target.Scheme is not ("http" or "https") || target.Scheme != origin.Scheme || target.IdnHost != origin.IdnHost
            || target.Port != origin.Port || target.UserInfo.Length != 0)
            throw new InvalidDataException("Channel logo is not on the playback server.");
        NativeApiRetirement.RequireCurrentResource(target.AbsoluteUri);

        // The playback client does not follow redirects. Bound the body even without Content-Length.
        using var response = await http.GetAsync(target, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > MaxBytes) throw new InvalidDataException("Channel logo is too large.");
        using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var bytes = new MemoryStream();
        var buffer = new byte[16384];
        int read;
        while ((read = await stream.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
        {
            if (bytes.Length + read > MaxBytes) throw new InvalidDataException("Channel logo is too large.");
            bytes.Write(buffer, 0, read);
        }
        return bytes.ToArray();
    }
}
