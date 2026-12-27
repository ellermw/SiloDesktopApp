using SiloPlayer.Core.Localization;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>
/// Words of Insights › Live (official Silo Server cd3a4e46d). The admin labels are the English of <c>web.admin.insights.liveTv.*</c>
/// (<c>liveTvText.ts</c>), which the shared catalog leaves out; the sentences of a session's reasons and the play methods are viewer text
/// (<c>livePlaybackText.ts</c>) and come from the catalog in the interface language. A code this build does not know is shown as itself.
/// </summary>
public static class AdminLiveInsightsText
{
    private const string Prefix = "web.admin.insights.liveTv.";

    private static readonly IReadOnlyDictionary<string, string> English = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [Prefix + "col.channel"] = "Channel",
        [Prefix + "col.started"] = "Started",
        [Prefix + "col.viewer"] = "Viewer",
        [Prefix + "empty"] = "No Live sessions in this period.",
        [Prefix + "failed"] = "Failed",
        [Prefix + "failure.blocked"] = "Source address blocked",
        [Prefix + "failure.conversionLimit"] = "Transcode limit reached",
        [Prefix + "failure.conversionOff"] = "Video transcoding disabled",
        [Prefix + "failure.denied"] = "Source denied access",
        [Prefix + "failure.ingestEnded"] = "Channel stream stopped on server",
        [Prefix + "failure.limitAccount"] = "Account stream limit reached",
        [Prefix + "failure.limitServer"] = "Server stream limit reached",
        [Prefix + "failure.limitSource"] = "Source stream limit reached",
        [Prefix + "failure.lost"] = "Source disconnected",
        [Prefix + "failure.otherServer"] = "Could not reach peer server",
        [Prefix + "failure.repeatingClip"] = "Source sent a repeating placeholder clip",
        [Prefix + "failure.serverStopped"] = "Server restarted or shut down",
        [Prefix + "failure.stoppedByAdmin"] = "Stopped by an administrator",
        [Prefix + "failure.tooLargeToConvert"] = "Server cannot transcode 4K (HEVC players can still direct play)",
        [Prefix + "failure.tooSlow"] = "Server couldn’t transcode fast enough",
        [Prefix + "failure.unreachable"] = "Source unreachable",
        [Prefix + "failure.unsupported"] = "Unsupported stream format",
        [Prefix + "failures"] = "Failure reasons",
        [Prefix + "kpi.failed"] = "Failed sessions",
        [Prefix + "kpi.sessions"] = "Live sessions",
        [Prefix + "kpi.viewers"] = "Active accounts",
        [Prefix + "methods"] = "Play methods",
        [Prefix + "more"] = "Show more",
        [Prefix + "noFailures"] = "No failed sessions.",
        [Prefix + "noMethods"] = "No play methods recorded.",
        [Prefix + "noReasons"] = "No streams converted.",
        [Prefix + "reason.audioChannels"] = "More than 2 audio channels",
        [Prefix + "reason.audioChannelsUnknown"] = "Unknown audio channel count",
        [Prefix + "reason.audioCodec"] = "Non-AAC or incompatible AAC audio",
        [Prefix + "reason.audioGaps"] = "Audio converted for steady live playback",
        [Prefix + "reason.audioProfile"] = "Non-LC AAC profile",
        [Prefix + "reason.audioProfileMayBeHe"] = "Possible HE-AAC audio",
        [Prefix + "reason.audioProfileUnknown"] = "Unknown AAC profile",
        [Prefix + "reason.bitDepth"] = "Not 8-bit",
        [Prefix + "reason.bitDepthUnknown"] = "Unknown bit depth",
        [Prefix + "reason.chroma"] = "Not 4:2:0",
        [Prefix + "reason.chromaUnknown"] = "Unknown color format",
        [Prefix + "reason.copyUnsafe"] = "Stream copy failed",
        [Prefix + "reason.hdr"] = "HDR tone-mapped to SDR",
        [Prefix + "reason.hevcNotGiven"] = "Client didn’t report HEVC, or channel exceeds its limits",
        [Prefix + "reason.hevcNotGivenHdr"] = "HDR channel, client didn’t report HDR",
        [Prefix + "reason.interlaced"] = "Interlaced",
        [Prefix + "reason.reduced"] = "4K downscaled to 720p",
        [Prefix + "reason.tooLarge"] = "Above 1080p",
        [Prefix + "reason.videoCodec"] = "Non-H.264 video",
        [Prefix + "reasons"] = "Conversion reasons",
        [Prefix + "recent"] = "Sessions",
        [Prefix + "topChannels"] = "Top channels",
        ["web.admin.tv.live.activity.noProgram"] = "No guide data",
        ["web.admin.tv.live.streams.unknownChannel"] = "Deleted channel",
    };

    /// <summary>Every admin key this helper owns, for the tests.</summary>
    public static IReadOnlyCollection<string> Keys => (IReadOnlyCollection<string>)English.Keys;

    /// <summary>One of this helper's admin keys; any other is read from the Insights text.</summary>
    public static string T(string key) => English.TryGetValue(key, out var text) ? text : AdminInsightsText.T(key);

    // ── Counts: short labels (liveTvText.ts) ─────────────────

    private static readonly IReadOnlyDictionary<string, string> ReasonLabels = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["hevc_not_given"] = "reason.hevcNotGiven",
        ["hdr"] = "reason.hdr",
        ["reduced"] = "reason.reduced",
        ["too_slow"] = "failure.tooSlow",
        ["video_codec_not_h264"] = "reason.videoCodec",
        ["interlaced"] = "reason.interlaced",
        ["bit_depth"] = "reason.bitDepth",
        ["chroma"] = "reason.chroma",
        ["too_large"] = "reason.tooLarge",
        ["copy_unsafe"] = "reason.copyUnsafe",
        ["audio_codec"] = "reason.audioCodec",
        ["audio_profile"] = "reason.audioProfile",
        ["audio_channels"] = "reason.audioChannels",
        ["audio_gaps"] = "reason.audioGaps",
    };

    /// <summary>A reason the stream did not state, audio that may be HE-AAC, or HDR alone: counted apart.</summary>
    private static readonly IReadOnlyDictionary<string, string> ReasonValueLabels = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["hevc_not_given=not_hdr"] = "reason.hevcNotGivenHdr",
        ["bit_depth=unknown"] = "reason.bitDepthUnknown",
        ["chroma=unknown"] = "reason.chromaUnknown",
        ["audio_profile=unknown"] = "reason.audioProfileUnknown",
        ["audio_profile=may_be_he"] = "reason.audioProfileMayBeHe",
        ["audio_channels=unknown"] = "reason.audioChannelsUnknown",
    };

    private static readonly IReadOnlyDictionary<string, string> FailureLabels = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["limit_source"] = Prefix + "failure.limitSource",
        ["limit_server"] = Prefix + "failure.limitServer",
        ["limit_account"] = Prefix + "failure.limitAccount",
        ["unsupported_source"] = Prefix + "failure.unsupported",
        ["too_large_to_convert"] = Prefix + "failure.tooLargeToConvert",
        ["conversion_too_slow"] = Prefix + "failure.tooSlow",
        ["upstream_denied"] = Prefix + "failure.denied",
        ["blocked_address"] = Prefix + "failure.blocked",
        ["upstream_unavailable"] = Prefix + "failure.unreachable",
        ["upstream_lost"] = Prefix + "failure.lost",
        ["ingest_ended"] = Prefix + "failure.ingestEnded",
        ["repeating_clip"] = Prefix + "failure.repeatingClip",
        ["stopped_by_admin"] = Prefix + "failure.stoppedByAdmin",
        ["coordination"] = Prefix + "failure.otherServer",
        ["owner_unreachable"] = Prefix + "failure.otherServer",
        ["conversion_off"] = Prefix + "failure.conversionOff",
        ["conversion_limit"] = Prefix + "failure.conversionLimit",
        ["policy_denied"] = "web.admin.insights.problems.reason.policy_denied",
        ["server_stopping"] = Prefix + "failure.serverStopped",
    };

    /// <summary>A short label for a reason: by its code, or by its code and value where the server counts that value apart.</summary>
    public static string ReasonLabel(string code, string? value = null)
    {
        var key = !string.IsNullOrEmpty(value) && ReasonValueLabels.TryGetValue(code + "=" + value, out var apart) ? apart
            : ReasonLabels.GetValueOrDefault(code);
        if (key != null) return T(Prefix + key);
        return string.IsNullOrEmpty(value) ? code : code + "=" + value;
    }

    /// <summary>Why a live session failed: a refusal or an end reason.</summary>
    public static string FailureText(string code) => FailureLabels.TryGetValue(code, out var key) ? T(key) : code;

    // ── Sessions: viewer sentences (livePlaybackText.ts) ─────

    /// <summary>The method in the on-demand player's words.</summary>
    public static string MethodText(string? method) => method switch
    {
        "copy" => Viewer("web.player.info.delivery.directPlay", "Direct Play"),
        "direct_stream" => Viewer("web.player.info.delivery.directStream", "Direct Streaming"),
        "transcode" => Viewer("web.player.info.delivery.transcode", "Transcode"),
        _ => method ?? "",
    };

    private static readonly IReadOnlyDictionary<string, (string Key, string English)> CopyUnsafe = new Dictionary<string, (string, string)>(StringComparer.Ordinal)
    {
        ["open_gop"] = ("openGop", "Passing this stream through failed in the last hour: its video has no clean start points, which some players can’t begin on"),
        ["field_coding"] = ("fields", "Passing this stream through failed in the last hour: its video may be coded in fields"),
        ["not_8bit_420"] = ("format", "Passing this stream through failed in the last hour: its video isn’t 8-bit 4:2:0"),
        ["keyframes_too_far"] = ("keyframes", "Passing this stream through failed in the last hour: its keyframes are too far apart for live segments"),
        ["parameter_sets"] = ("parameterSets", "Passing this stream through failed in the last hour: its video settings keep changing"),
    };

    private static readonly IReadOnlyDictionary<string, (string Key, string English)> NoHevc = new Dictionary<string, (string, string)>(StringComparer.Ordinal)
    {
        ["not_declared"] = ("notDeclared", "The channel is HEVC, and this player didn’t say it can play HEVC"),
        ["not_hdr"] = ("notHdr", "The channel is in HDR, and this player didn’t say it can show HDR on this screen"),
        ["too_large"] = ("tooLarge", "The channel is HEVC, and its picture is larger than this player supports"),
        ["too_fast"] = ("tooFast", "The channel is HEVC, and its bitrate is above the limit set for this player"),
    };

    /// <summary>One reason, as a sentence.</summary>
    public static string ReasonText(string code, string? value = null)
    {
        const string reason = "web.tv.live.reason.";
        value ??= "";
        var unknown = value == "unknown";
        switch (code)
        {
            case "hevc_not_given" when NoHevc.TryGetValue(value, out var why):
                return Viewer(reason + "hevcNotGiven." + why.Key, why.English);
            case "hdr":
                var format = value switch { "hdr10" => "HDR10", "hlg" => "HLG", _ => value };
                return Viewer(reason + "hdr", $"The video is HDR ({format}), so its colors are converted to SDR", ("format", format));
            case "reduced":
                return Viewer(reason + "reduced", "Converting 4K puts a heavy load on the server, so the picture is 720p at up to 30 frames a second");
            case "video_codec_not_h264":
                var video = CodecName(value);
                return Viewer(reason + "videoCodec", $"The video is {video}, not H.264", ("codec", video));
            case "interlaced":
                return Viewer(reason + "interlaced", "The video is interlaced, so it is deinterlaced");
            case "bit_depth":
                return unknown ? Viewer(reason + "bitDepthUnknown", "The stream doesn’t say the video’s bit depth")
                    : Viewer(reason + "bitDepth", $"The video is {value}-bit, not 8-bit", ("depth", value));
            case "chroma":
                return unknown ? Viewer(reason + "chromaUnknown", "The stream doesn’t say the video’s color format")
                    : Viewer(reason + "chroma", $"The video’s color format is {value}, not 4:2:0", ("chroma", value));
            case "too_large":
                return Viewer(reason + "tooLarge", $"The picture ({value}) is larger than 1080p", ("size", value));
            case "copy_unsafe":
                return CopyUnsafe.TryGetValue(value, out var found) ? Viewer(reason + "copyUnsafe." + found.Key, found.English)
                    : Viewer(reason + "copyUnsafe.unknown", "Passing this stream through failed in the last hour");
            case "audio_codec":
                var audio = CodecName(value);
                return Viewer(reason + "audioCodec", $"The audio is {audio}, which not every player plays", ("codec", audio));
            case "audio_profile":
                if (value == "may_be_he")
                    return Viewer(reason + "audioProfileMayBeHe", "The audio may be HE-AAC (its sample rate is low), which not every player plays");
                if (unknown) return Viewer(reason + "audioProfileUnknown", "The stream doesn’t say which kind of AAC its audio is");
                var profile = value switch { "main" => "Main", "lc" => "LC", "ssr" => "SSR", "ltp" => "LTP", "he" => "HE", "he_v2" => "HE v2", _ => value };
                return Viewer(reason + "audioProfile", $"The audio is AAC {profile}, not AAC-LC", ("profile", profile));
            case "audio_gaps":
                return Viewer(reason + "audioGaps", "The audio is converted so playback keeps going if live audio briefly drops out");
            case "audio_channels":
                return unknown ? Viewer(reason + "audioChannelsUnknown", "The stream doesn’t say how many audio channels it has")
                    : Viewer(reason + "audioChannels", $"The audio has {value} channels; players get stereo", ("channels", value));
        }
        return Viewer(reason + "unknownCode", $"Another reason ({code})", ("code", code));
    }

    /// <summary>A codec as people write it: H.264, AC-3.</summary>
    public static string CodecName(string? codec) => codec switch
    {
        null or "" => "",
        "h264" => "H.264",
        "mpeg2video" => "MPEG-2",
        "mpeg1video" => "MPEG-1",
        "hevc" => "HEVC",
        "aac" => "AAC",
        "aac_latm" => "AAC (LATM)",
        "ac3" => "AC-3",
        "eac3" => "E-AC-3",
        "mp2" => "MP2",
        "mp3" => "MP3",
        "opus" => "Opus",
        "dts" => "DTS",
        _ => codec.ToUpperInvariant(),
    };

    // The catalog formats its message with the arguments; the fallback is finished English.
    private static string Viewer(string key, string english, params (string Name, object? Value)[] values)
    {
        var arguments = values.Length == 0 ? null : values.ToDictionary(value => value.Name, value => value.Value, StringComparer.Ordinal);
        return AppStrings.Get(key, arguments, fallback: english);
    }
}
