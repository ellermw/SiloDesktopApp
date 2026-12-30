using System.Globalization;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Admin;
using static SiloPlayer.Core.Services.Admin.AdminLiveActivityText;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>
/// What Activity and the Dashboard say of somebody watching a live channel, in the library cards' form: short labels and values. The
/// player's sentences stay a tooltip (WebUI <c>liveActivityText.ts</c>, <c>liveTvText.ts</c>, <c>liveTvViewers.ts</c>,
/// <c>livePlaybackText.ts</c>). The server's codes are stable; one this build does not know is shown as itself.
/// </summary>
public static class AdminLiveActivityPresentation
{
    /// <summary>A reason as a short label and its value ("" when the label says it all), and its sentence.</summary>
    public sealed record ReasonParts(string Label, string Value, string Sentence)
    {
        public string Short => Value.Length > 0 ? T("activity.reasonValue", ("label", Label), ("value", Value)) : Label;
    }

    private const string Reason = "web.admin.insights.liveTv.reason.";

    private static readonly IReadOnlyDictionary<string, string> Labels = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["hevc_not_given"] = Reason + "hevcNotGiven",
        ["hdr"] = Reason + "hdr",
        ["reduced"] = Reason + "reduced",
        ["too_slow"] = "web.admin.insights.liveTv.failure.tooSlow",
        ["video_codec_not_h264"] = Reason + "videoCodec",
        ["interlaced"] = Reason + "interlaced",
        ["bit_depth"] = Reason + "bitDepth",
        ["chroma"] = Reason + "chroma",
        ["too_large"] = Reason + "tooLarge",
        ["copy_unsafe"] = Reason + "copyUnsafe",
        ["audio_codec"] = Reason + "audioCodec",
        ["audio_profile"] = Reason + "audioProfile",
        ["audio_channels"] = Reason + "audioChannels",
        ["audio_gaps"] = Reason + "audioGaps",
        // A reason the stream did not state, audio that may be HE-AAC, or HDR alone.
        ["hevc_not_given=not_hdr"] = Reason + "hevcNotGivenHdr",
        ["bit_depth=unknown"] = Reason + "bitDepthUnknown",
        ["chroma=unknown"] = Reason + "chromaUnknown",
        ["audio_profile=unknown"] = Reason + "audioProfileUnknown",
        ["audio_profile=may_be_he"] = Reason + "audioProfileMayBeHe",
        ["audio_channels=unknown"] = Reason + "audioChannelsUnknown",
    };

    /// <summary>The library's method bucket a live method shows as: a copy is Direct Play.</summary>
    public static string Method(string? method) => method switch
    {
        "copy" => "direct",
        "direct_stream" or "transcode" => method,
        _ => "unknown",
    };

    /// <summary>What the method means for a live channel, beside its badge.</summary>
    public static string MethodDescription(string? method) => method switch
    {
        "copy" => T("activity.method.copy"),
        "direct_stream" => T("activity.method.directStream"),
        "transcode" => T("activity.method.transcode"),
        _ => "",
    };

    /// <summary>The method in the player's words: Direct Play, Direct Streaming, Transcode.</summary>
    public static string MethodName(string? method) => method switch
    {
        "copy" => Viewer("web.player.info.delivery.directPlay", "Direct Play"),
        "direct_stream" => Viewer("web.player.info.delivery.directStream", "Direct Streaming"),
        "transcode" => Viewer("web.player.info.delivery.transcode", "Transcode"),
        _ => method ?? "",
    };

    public static string Channel(AdminLiveViewer viewer) => string.IsNullOrEmpty(viewer.ChannelName)
        ? T("streams.unknownChannel") : Join(viewer.ChannelNumber, viewer.ChannelName);

    public static string Client(AdminLiveViewer viewer) => Join(viewer.ClientName, viewer.ClientVersion);

    /// <summary>The player and what it runs on, as the card's line.</summary>
    public static string ClientAndPlatform(AdminLiveViewer viewer) => Join(Client(viewer), viewer.DevicePlatform);

    // ── Reasons ──────────────────────────────────────────────

    public static IReadOnlyList<ReasonParts> Reasons(AdminLivePlayback? playback) => (playback?.Reasons ?? []).Select(Parts).ToArray();

    public static ReasonParts Parts(AdminLiveReason? reason)
    {
        if (reason == null || string.IsNullOrWhiteSpace(reason.Code)) return new("", "", "");
        var raw = reason.Value ?? "";
        var own = raw is "unknown" or "may_be_he" or "not_hdr";
        var value = own || raw.Length == 0 ? "" : reason.Code switch
        {
            "video_codec_not_h264" or "audio_codec" => Codec(raw),
            "bit_depth" => Viewer("web.tv.live.info.formatValue", "{depth}-bit {chroma}", ("depth", raw), ("chroma", "")).Trim(),
            // The label says it, and the sentence says which.
            "hevc_not_given" => "",
            "hdr" => Hdr(raw),
            "copy_unsafe" => raw switch
            {
                "open_gop" => T("activity.copyFound.openGop"),
                "field_coding" => T("activity.copyFound.fields"),
                "not_8bit_420" => T("activity.copyFound.format"),
                "keyframes_too_far" => T("activity.copyFound.keyframes"),
                "parameter_sets" => T("activity.copyFound.parameterSets"),
                _ => "",
            },
            "audio_profile" => "AAC " + AacProfile(raw),
            "audio_channels" => int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var count) && Channels(count) is { Length: > 0 } text ? text : raw,
            _ => raw,
        };
        return new(Label(reason.Code, own ? raw : null), value, Sentence(reason));
    }

    private static string Label(string code, string? value)
    {
        if (value != null && Labels.TryGetValue(code + "=" + value, out var key) || Labels.TryGetValue(code, out key)) return T(key);
        return value != null ? code + "=" + value : code;
    }

    /// <summary>One reason as the player says it.</summary>
    private static string Sentence(AdminLiveReason reason)
    {
        var value = reason.Value ?? "";
        var unknown = value == "unknown";
        string Say(string key, string english, params (string, object?)[] values) => Viewer("web.tv.live.reason." + key, english, values);
        switch (reason.Code)
        {
            case "hevc_not_given":
                switch (value)
                {
                    case "not_declared": return Say("hevcNotGiven.notDeclared", "The channel is HEVC, and this player didn’t say it can play HEVC");
                    case "not_hdr": return Say("hevcNotGiven.notHdr", "The channel is in HDR, and this player didn’t say it can show HDR on this screen");
                    case "too_large": return Say("hevcNotGiven.tooLarge", "The channel is HEVC, and its picture is larger than this player supports");
                    case "too_fast": return Say("hevcNotGiven.tooFast", "The channel is HEVC, and its bitrate is above the limit set for this player");
                }
                break;
            case "hdr": return Say("hdr", "The video is HDR ({format}), so its colors are converted to SDR", ("format", Hdr(value)));
            case "reduced": return Say("reduced", "Converting 4K puts a heavy load on the server, so the picture is 720p at up to 30 frames a second");
            case "video_codec_not_h264": return Say("videoCodec", "The video is {codec}, not H.264", ("codec", Codec(value)));
            case "interlaced": return Say("interlaced", "The video is interlaced, so it is deinterlaced");
            case "bit_depth": return unknown ? Say("bitDepthUnknown", "The stream doesn’t say the video’s bit depth")
                : Say("bitDepth", "The video is {depth}-bit, not 8-bit", ("depth", value));
            case "chroma": return unknown ? Say("chromaUnknown", "The stream doesn’t say the video’s color format")
                : Say("chroma", "The video’s color format is {chroma}, not 4:2:0", ("chroma", value));
            case "too_large": return Say("tooLarge", "The picture ({size}) is larger than 1080p", ("size", value));
            case "copy_unsafe":
                const string failed = "Passing this stream through failed in the last hour";
                return value switch
                {
                    "open_gop" => Say("copyUnsafe.openGop", failed + ": its video has no clean start points, which some players can’t begin on"),
                    "field_coding" => Say("copyUnsafe.fields", failed + ": its video may be coded in fields"),
                    "not_8bit_420" => Say("copyUnsafe.format", failed + ": its video isn’t 8-bit 4:2:0"),
                    "keyframes_too_far" => Say("copyUnsafe.keyframes", failed + ": its keyframes are too far apart for live segments"),
                    "parameter_sets" => Say("copyUnsafe.parameterSets", failed + ": its video settings keep changing"),
                    _ => Say("copyUnsafe.unknown", failed),
                };
            case "audio_codec": return Say("audioCodec", "The audio is {codec}, which not every player plays", ("codec", Codec(value)));
            case "audio_profile":
                if (value == "may_be_he") return Say("audioProfileMayBeHe", "The audio may be HE-AAC (its sample rate is low), which not every player plays");
                return unknown ? Say("audioProfileUnknown", "The stream doesn’t say which kind of AAC its audio is")
                    : Say("audioProfile", "The audio is AAC {profile}, not AAC-LC", ("profile", AacProfile(value)));
            case "audio_gaps": return Say("audioGaps", "The audio is converted so playback keeps going if live audio briefly drops out");
            case "audio_channels": return unknown ? Say("audioChannelsUnknown", "The stream doesn’t say how many audio channels it has")
                : Say("audioChannels", "The audio has {channels} channels; players get stereo", ("channels", value));
        }
        return Say("unknownCode", "Another reason ({code})", ("code", reason.Code));
    }

    // ── Video, audio, bitrate ────────────────────────────────

    /// <summary>The source's video, short for a card ("1080i H.264") or whole for the details ("1920×1080i H.264 High, 29.97 fps").</summary>
    public static string SourceVideo(AdminLivePlayback playback, bool whole = false)
    {
        if (playback.Source is not { } source) return "";
        var picture = whole && source.Width > 0 && source.Height > 0 ? Dimensions(source.Width, source.Height, source.Interlaced) : Scan(source.Height, source.Interlaced);
        var profile = whole && !string.IsNullOrEmpty(source.VideoProfile) ? char.ToUpperInvariant(source.VideoProfile[0]) + source.VideoProfile[1..] : "";
        var rate = whole && source.FrameRate > 0
            ? Viewer("web.tv.live.info.fps", "{rate} fps", ("rate", source.FrameRate.Value.ToString("0.##", AppStrings.FormatCulture))) : "";
        return Listed(Join(picture, Codec(source.VideoCodec), profile), rate);
    }

    /// <summary>The video the player receives, in the same form; the source's for a copy.</summary>
    public static string DeliveredVideo(AdminLivePlayback playback, bool whole = false)
    {
        if (playback.Video is not { } video) return "";
        if (video.Action == "copy") return SourceVideo(playback, whole);
        var interlaced = playback.Source?.Interlaced == true && !video.Deinterlaced;
        return Join(whole && video.Width > 0 && video.Height > 0 ? Dimensions(video.Width, video.Height, interlaced) : Scan(video.Height, interlaced), Codec(video.Codec));
    }

    /// <summary>The source's audio ("AC-3 5.1"), with its sample rate in the details.</summary>
    public static string SourceAudio(AdminLivePlayback playback, bool whole = false)
    {
        if (playback.Source is not { } source) return "";
        var rate = whole && source.AudioSampleRate > 0
            ? Viewer("web.common.format.sampleRate", "{rate} Hz", ("rate", source.AudioSampleRate.Value.ToString("N0", AppStrings.FormatCulture))) : "";
        return Listed(Join(Codec(source.AudioCodec), Channels(source.AudioChannels)), rate);
    }

    /// <summary>The audio the player receives; the source's for a copy, "" for none.</summary>
    public static string DeliveredAudio(AdminLivePlayback playback, bool whole = false) => playback.Audio switch
    {
        null or { Action: "none" } => "",
        { Action: "copy" } => SourceAudio(playback, whole),
        var audio => Join(Codec(audio.Codec), Channels(audio.Channels)),
    };

    /// <summary>One stream as "source → delivered" when the server converts it, else the source.</summary>
    public static (string Text, bool Changed) Conversion(string source, string delivered) =>
        delivered.Length > 0 && delivered != source
            ? (AdminText.T("web.admin.activity.detail.conversion", new { source, output = delivered }), true) : (source, false);

    /// <summary>
    /// What the player receives, and what comes in. An untouched stream leaves at the rate it arrives: on its card a second figure, taken at another
    /// moment, would read as a change.
    /// </summary>
    public static (string Delivered, string Source) CardBitrate(AdminLiveEntry entry) =>
        (Bitrate(DeliveredKbps(entry.Playback)), entry.Method == "direct" ? "" : Bitrate(entry.Playback?.Source?.BitrateKbps));

    /// <summary>The rate the player receives. An untouched stream leaves as it comes.</summary>
    public static long? DeliveredKbps(AdminLivePlayback? playback) => playback?.Health?.OutputBitrateKbps is > 0 and var output ? output
        : playback?.Method == "copy" ? playback.Source?.BitrateKbps : null;

    public static string Bitrate(long? kbps) => kbps is > 0
        ? Viewer("web.common.format.bitrate.mbps", "{rate} Mbps", ("rate", (kbps.Value / 1000d).ToString("0.0", AppStrings.FormatCulture))) : "";

    public static string Speed(double? speed) => speed is > 0
        ? Viewer("web.tv.live.info.speedValue", "{speed}×", ("speed", speed.Value.ToString("0.00", AppStrings.FormatCulture))) : "";

    /// <summary>What the stream arrives as; "" when that is not known.</summary>
    public static string Input(AdminLivePlayback playback) => playback.Source?.Input switch
    {
        "hls" => Viewer("web.tv.live.info.inputHls", "HLS segments"),
        "ts" => Viewer("web.tv.live.info.inputTs", "Transport stream"),
        _ => "",
    };

    /// <summary>What changed in the picture besides its codec, as the details' tags.</summary>
    public static IReadOnlyList<string> VideoTags(AdminLivePlayback playback)
    {
        var tags = new List<string>(2);
        if (playback.Video?.Deinterlaced == true) tags.Add(Viewer("web.tv.live.info.deinterlaced", "deinterlaced"));
        if (playback.Video?.Scaled == true) tags.Add(Viewer("web.tv.live.info.scaled", "scaled down"));
        return tags;
    }

    /// <summary>"HDR10" and "10-bit" of what comes in; nothing for an ordinary picture.</summary>
    public static IReadOnlyList<string> SourceTags(AdminLivePlayback playback)
    {
        var tags = new List<string>(2);
        if (playback.Source?.DynamicRange is { Length: > 0 } range) tags.Add(Hdr(range));
        if (playback.Source?.BitDepth is > 8 and var depth) tags.Add(Viewer("web.tv.live.info.formatValue", "{depth}-bit {chroma}", ("depth", depth.ToString(AppStrings.FormatCulture)), ("chroma", "")).Trim());
        return tags;
    }

    /// <summary>The details' video row. An untouched picture's tags are what the player gets; those of a converted one are the source's alone.</summary>
    public static (string Source, IReadOnlyList<string> Tags) DetailedVideo(AdminLivePlayback playback)
    {
        var source = SourceVideo(playback, true);
        var tags = SourceTags(playback);
        return playback.Video?.Action == "copy" ? (source, [.. VideoTags(playback), .. tags]) : (Listed([source, .. tags]), VideoTags(playback));
    }

    /// <summary>What the player is given it as.</summary>
    public static string Container(AdminLiveViewer viewer) => viewer.PassedOn ? Viewer("web.tv.live.info.inputTs", "Transport stream") : "HLS";

    public static string StartupLabel => AdminLiveActivityText.T("activity.startup");
    public static string StartBufferLabel => AdminLiveActivityText.T("activity.startBuffer");
    public static string StallsLabel => Viewer("web.tv.live.info.stalls", "Playback stalls");

    /// <summary>"1.4 s".</summary>
    public static string Seconds(long milliseconds) => Viewer("web.tv.live.info.seconds", "{seconds} s", ("seconds", Decimals(milliseconds)));

    /// <summary>"2 times (3.5 s)"; "" when it never stalled.</summary>
    public static string Stalls(AdminLiveViewer viewer) => viewer.StallCount is > 0 and var count
        ? Viewer("web.tv.live.info.stallsValue", "{count, plural, one {# time ({seconds} s)} other {# times ({seconds} s)}}", ("count", count), ("seconds", Decimals(viewer.StalledMs ?? 0))) : "";

    private static string Decimals(long milliseconds) => (milliseconds / 1000d).ToString("0.0", AppStrings.FormatCulture);

    public static string EpochsLabel => Viewer("web.tv.live.info.epochs", "Stream restarts");
    public static string RedialsLabel => Viewer("web.tv.live.info.redials", "Source reconnects");
    public static string SpeedLabel => Viewer("web.tv.live.info.speed", "Packager speed");
    public static string ReplannedLabel => Viewer("web.tv.live.info.replanned", "Changed while playing");
    public static string ReplannedFrom(string? method) => Viewer("web.tv.live.info.replannedFrom", "Was {method}", ("method", MethodName(method)));

    /// <summary>How long they have watched by now: what the server counted, and the time since, unless they paused.</summary>
    public static double Watched(AdminLiveEntry entry, DateTimeOffset now) => entry.Viewer.Paused || entry.Viewer.State != "ready"
        ? entry.Viewer.WatchedSeconds : entry.Viewer.WatchedSeconds + Math.Max(0, (now - entry.ReadAt).TotalSeconds);

    /// <summary>The time since they tuned in: "1:05:09" or "5:09".</summary>
    public static string Elapsed(AdminLiveViewer viewer, DateTimeOffset now) =>
        AdminActivityPresentation.FormatClockTime(viewer.StartedAt is { } started ? (now - started).TotalSeconds : 0);

    private static string Codec(string? codec) => codec switch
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

    /// <summary>AAC profiles as people write them after "AAC".</summary>
    private static string AacProfile(string profile) => profile switch
    {
        "main" => "Main", "lc" => "LC", "ssr" => "SSR", "ltp" => "LTP", "he" => "HE", "he_v2" => "HE v2", _ => profile,
    };

    private static string Hdr(string format) => format switch { "hdr10" => "HDR10", "hlg" => "HLG", _ => format };

    private static string Channels(int? channels) => channels switch
    {
        null or <= 0 => "",
        8 => "7.1",
        6 => "5.1",
        2 => Viewer("web.common.format.channels.stereo", "stereo"),
        _ => Viewer("web.common.format.channels.count", "{count, plural, one {{count_text} ch} other {{count_text} ch}}",
            ("count", (long)channels.Value), ("count_text", channels.Value.ToString(AppStrings.FormatCulture))),
    };

    /// <summary>"1280×720", and "1920×1080i" for interlaced video.</summary>
    private static string Dimensions(int? width, int? height, bool interlaced) => $"{width}×{height}{(interlaced ? "i" : "")}";

    private static string Scan(int? height, bool interlaced) => height is > 0 ? $"{height}{(interlaced ? "i" : "p")}" : "";

    private static string Join(params string?[] parts) => string.Join(" ", parts.Where(part => !string.IsNullOrEmpty(part)));

    private static string Listed(params string[] parts) => AppStrings.JoinList(parts.Where(part => part.Length > 0).ToArray());
}
