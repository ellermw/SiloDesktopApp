namespace SiloPlayer.Core.Services.Admin;

/// <summary>The official <c>web.admin.streamLimits.*</c> wording, shared by the account, new user and access group forms.</summary>
public static class AdminLiveStreamLimitsText
{
    private static readonly IReadOnlyDictionary<string, string> English = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["aboveTotal"] = "Total streams is {total_text}, so no more than that can play.",
        ["conditional"] = "Standard live streams",
        ["conditionalHelp"] = "Can be stopped for a higher-ranked stream when a source is full.",
        ["conditionalMemberHelp"] = "How many each member can play at once, on top of any reserved for them.",
        ["headingLive"] = "Live stream sources",
        ["headingQuality"] = "Quality and bitrate",
        ["headingStreams"] = "Streams",
        ["priority"] = "Live stream priority",
        ["priorityHelp"] = "0 to 100. Higher goes first. Reserved streams always go before standard ones.",
        ["reserved"] = "Reserved live streams",
        ["reservedHelp"] = "Added to the standard live streams. Used first, and go before them when a source is full.",
        ["total"] = "Total streams",
        ["totalHelp"] = "Everything playing at once. The streams below count toward this total.",
        ["totalHint"] = "Everything playing at once. The streams below count toward this total. 0 = unlimited",
        ["video"] = "Video transcoding streams",
        ["zeroTotal"] = "0 = up to the total",
    };

    public static string T(string key, params (string Name, object? Value)[] args) =>
        English.TryGetValue(key, out var pattern) ? args.Length == 0 ? pattern : AdminText.Format(pattern, args.ToDictionary(x => x.Name, x => x.Value, StringComparer.Ordinal)) : key;

    public static string AboveTotal(long total) => T("aboveTotal", ("total_text", total.ToString("N0", System.Globalization.CultureInfo.CurrentCulture)));
}
