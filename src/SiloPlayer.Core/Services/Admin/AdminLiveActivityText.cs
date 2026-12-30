using SiloPlayer.Core.Localization;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>
/// English of the people watching live channels, copied from the official web/src/locales/en.json at Silo-Server/silo-server cd3a4e46d. The key is
/// what follows <c>web.admin.tv.live.</c>; a key that names another prefix is written in full. What the player says too (<c>web.tv.live.*</c>)
/// comes from the shared catalog through <see cref="Viewer"/>.
/// </summary>
public static class AdminLiveActivityText
{
    private static readonly IReadOnlyDictionary<string, string> English = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["activity.title"] = "Live",
        ["activity.startBuffer"] = "Buffer at start",
        ["activity.startup"] = "Time to start",
        ["activity.watched"] = "Watched",
        ["activity.watching"] = "Watching for {time}",
        ["activity.reasonValue"] = "{label}: {value}",
        ["activity.method.copy"] = "Direct play",
        ["activity.method.directStream"] = "Direct stream (audio transcoded)",
        ["activity.method.transcode"] = "Transcode",
        ["activity.copyFound.openGop"] = "Open GOP",
        ["activity.copyFound.fields"] = "Field-coded video",
        ["activity.copyFound.format"] = "Not 8-bit 4:2:0",
        ["activity.copyFound.keyframes"] = "Keyframes too far apart",
        ["activity.copyFound.parameterSets"] = "Changing stream parameters",
        ["streams.loadFailed"] = "Could not load active streams.",
        ["streams.unknownChannel"] = "Deleted channel",
        ["streams.unknownUser"] = "Unknown viewer",
        ["web.admin.activity.summary.library"] = "Library playback",
        ["web.admin.dashboard.widgets.liveUnread"] = "Couldn’t load live viewers",
        ["web.admin.insights.liveTv.failure.tooSlow"] = "Server couldn’t transcode fast enough",
        ["web.admin.insights.liveTv.reason.audioChannels"] = "More than 2 audio channels",
        ["web.admin.insights.liveTv.reason.audioChannelsUnknown"] = "Unknown audio channel count",
        ["web.admin.insights.liveTv.reason.audioCodec"] = "Non-AAC or incompatible AAC audio",
        ["web.admin.insights.liveTv.reason.audioGaps"] = "Audio converted for steady live playback",
        ["web.admin.insights.liveTv.reason.audioProfile"] = "Non-LC AAC profile",
        ["web.admin.insights.liveTv.reason.audioProfileMayBeHe"] = "Possible HE-AAC audio",
        ["web.admin.insights.liveTv.reason.audioProfileUnknown"] = "Unknown AAC profile",
        ["web.admin.insights.liveTv.reason.bitDepth"] = "Not 8-bit",
        ["web.admin.insights.liveTv.reason.bitDepthUnknown"] = "Unknown bit depth",
        ["web.admin.insights.liveTv.reason.chroma"] = "Not 4:2:0",
        ["web.admin.insights.liveTv.reason.chromaUnknown"] = "Unknown color format",
        ["web.admin.insights.liveTv.reason.copyUnsafe"] = "Stream copy failed",
        ["web.admin.insights.liveTv.reason.hdr"] = "HDR tone-mapped to SDR",
        ["web.admin.insights.liveTv.reason.hevcNotGiven"] = "Client didn’t report HEVC, or channel exceeds its limits",
        ["web.admin.insights.liveTv.reason.hevcNotGivenHdr"] = "HDR channel, client didn’t report HDR",
        ["web.admin.insights.liveTv.reason.interlaced"] = "Interlaced",
        ["web.admin.insights.liveTv.reason.reduced"] = "4K downscaled to 720p",
        ["web.admin.insights.liveTv.reason.tooLarge"] = "Above 1080p",
        ["web.admin.insights.liveTv.reason.videoCodec"] = "Non-H.264 video",
    };

    public static string T(string key, params (string Name, object? Value)[] values)
    {
        if (!English.TryGetValue(key, out var pattern)) throw new ArgumentException("Unknown live activity text: " + key, nameof(key));
        return values.Length == 0 ? pattern : AdminText.Format(pattern, Arguments(values));
    }

    /// <summary>Text the viewers' screens have too, in the interface language. <paramref name="english"/> is the official pattern.</summary>
    internal static string Viewer(string key, string english, params (string Name, object? Value)[] values)
    {
        var arguments = Arguments(values);
        return AppStrings.Get(key, arguments, values.Length == 0 ? english : AdminText.Format(english, arguments));
    }

    private static Dictionary<string, object?> Arguments((string Name, object? Value)[] values) =>
        values.ToDictionary(value => value.Name, value => value.Value, StringComparer.Ordinal);
}
