using System.Globalization;
using System.Text.Json.Nodes;
using SiloPlayer.Core.Services.Admin.Users;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>
/// The live stream limits of an account and an access group (official <c>LiveStreamCountInput.tsx</c> and <c>policySources.ts</c>). A server without
/// them returns none of these members, so nothing is drawn or sent for them.
/// </summary>
public static class AdminLiveStreamLimits
{
    /// <summary>A standard live stream count without a limit; 0 is none.</summary>
    public const long Unlimited = -1;
    public const long DefaultPriority = 50;
    public const long MaxPriority = 100;
    /// <summary>The highest count the server stores.</summary>
    public const long MaxStreams = int.MaxValue;

    /// <summary>The standard live streams of an access group or an account override.</summary>
    public const string Standard = "conditional_live_streams";
    /// <summary>The account's reserved live streams; no access group sets them.</summary>
    public const string Reserved = "reserved_live_streams";
    public const string Priority = "live_stream_priority";

    /// <summary>Only a standard override can inherit. Never turn a malformed account member into a default edit.</summary>
    public static bool ValidAccountField(JsonObject account, string key)
    {
        if (!account.TryGetPropertyValue(key, out var node)) return false;
        if (node == null) return key == Standard;
        if (!UserJson.TryInteger(node, out var value)) return false;
        return key switch
        {
            Standard => value is >= Unlimited and <= MaxStreams,
            Reserved => value is >= 0 and <= MaxStreams,
            Priority => value is >= 0 and <= MaxPriority,
            _ => false,
        };
    }

    /// <summary>
    /// A whole number box while it is typed in: false when the text is not digits (the box keeps what it had). An empty box is kept empty with no new value;
    /// a number above <paramref name="max"/> becomes the maximum. <paramref name="value"/> is null when nothing at or above <paramref name="min"/> is typed.
    /// </summary>
    public static bool Typed(string raw, long min, long max, out string text, out long? value)
    {
        text = raw; value = null;
        if (raw.Length == 0) return true;
        if (raw.Any(character => character is < '0' or > '9')) return false;
        var next = long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? Math.Min(number, max) : max;
        text = next.ToString(CultureInfo.InvariantCulture);
        if (next >= min) value = next;
        return true;
    }

    /// <summary>What a video transcoding limit comes to: no more of one kind can play at once than the total of all streams allows (0 is no total).</summary>
    public static AdminUserVideoTranscoding WithinTotal(AdminUserVideoTranscoding video, long total)
    {
        if (video.Mode == AdminUserVideoTranscoding.Off || total <= 0) return video;
        return new(AdminUserVideoTranscoding.Limit, video.Mode == AdminUserVideoTranscoding.Limit ? Math.Min(video.Max, total) : total);
    }

    /// <summary>Whether a limit (null while nothing valid is typed; unlimited is larger than any total) goes past a limited total.</summary>
    public static bool AboveTotal(long? limit, long? total) => limit is { } value && total is > 0 && value > total;

    /// <summary>Whether any live stream is allowed at all; with none, a priority decides nothing. An unknown standard count counts as allowed.</summary>
    public static bool AnyLive(long reserved, long? standard) => reserved != 0 || standard != 0;
}
