namespace SiloPlayer.Core.Services.Tv;

/// <summary>
/// The server's own routes for a live channel's logo as its source names it, and for the picture a guide names for a
/// program. Each path names the image; the query only authorizes the read and picks a size, so an address signed again is
/// the same picture (see <c>ImageService.NormalizeImageUrlForCache</c>). Either may answer 503 the first time, while the
/// server fetches the image, and 429 for its rate limit: ask again after <see cref="RetryAfter"/>, then give up.
/// Any other address (artwork an administrator uploaded, object storage) has one size and is left as it is.
/// </summary>
public static class TvImages
{
    public const string LogoPath = "/api/v2/tv/channel-logos/";
    public const string ProgramPath = "/api/v2/tv/program-images/";

    /// <summary>
    /// The one size every tile asks a source logo for, in device pixels: sharp at the largest tile on a 2x screen, so every
    /// tile of a channel shares one request and one picture.
    /// </summary>
    public const int LogoWidth = 128;

    private static readonly int[] ProgramWidths = [320, 640, 1280];

    public static readonly IReadOnlyList<TimeSpan> RetryAfter = [TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(6), TimeSpan.FromSeconds(12)];

    /// <summary>The server itself serves the image, so it can answer "ask again".</summary>
    public static bool IsServed(string url) => url.Contains(LogoPath, StringComparison.Ordinal) || url.Contains(ProgramPath, StringComparison.Ordinal);

    public static string Logo(string url) => url.Contains(LogoPath, StringComparison.Ordinal) ? Sized(url, LogoWidth) : url;

    /// <summary>A program's picture at the smallest width the server keeps that fills <paramref name="pixels"/> device pixels.</summary>
    public static string Program(string url, double pixels)
        => url.Contains(ProgramPath, StringComparison.Ordinal) ? Sized(url, ProgramWidths.FirstOrDefault(width => width >= pixels, ProgramWidths[^1])) : url;

    /// <summary>What an image is remembered by, whatever its signature: a tone read once, or that it is broken.</summary>
    public static string Identity(string url) => url.Split('?', 2)[0];

    private static string Sized(string url, int width) => url + (url.Contains('?') ? "&" : "?") + "w=" + width.ToString(System.Globalization.CultureInfo.InvariantCulture);
}
