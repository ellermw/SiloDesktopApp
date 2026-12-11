using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace SiloPlayer.Core.Services;

/// <summary>Names the local cue file of a live subtitle translation.</summary>
public static class LiveSubtitleFile
{
    private const int MaxSessionIdLength = 80;

    /// <summary>
    /// Returns a file name with no directory part. The session id comes from the server's playback
    /// decision, so only an id made of letters, digits, '-' and '_' is used as it is. Any other value
    /// (a separator, a drive, "..", an over-long or empty id) is replaced by a digest of itself, which
    /// keeps one stable name per session and job without letting the server choose the folder.
    /// </summary>
    public static string NameFor(string? sessionId, long jobId)
    {
        var id = sessionId ?? "";
        var usable = id.Length is > 0 and <= MaxSessionIdLength &&
            id.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');
        if (!usable)
            id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id)), 0, 16).ToLowerInvariant();
        return $"{id}-{jobId.ToString(CultureInfo.InvariantCulture)}.vtt";
    }
}
