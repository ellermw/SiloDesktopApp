using SiloPlayer.Core.Localization;

namespace SiloPlayer.Core.Services.LiveTv;

/// <summary>
/// Words for what the server does with a live channel's stream: the method and each reason it changes the
/// stream; the WebUI's <c>livePlaybackText.ts</c>. The server's codes are stable; a code this build does
/// not know is shown as itself.
/// </summary>
public static class LivePlaybackText
{
    private static readonly Dictionary<string, (string Key, string English)> Methods = new(StringComparer.Ordinal)
    {
        ["copy"] = ("web.player.info.delivery.directPlay", "Direct Play"),
        ["direct_stream"] = ("web.player.info.delivery.directStream", "Direct Streaming"),
        ["transcode"] = ("web.player.info.delivery.transcode", "Transcode"),
    };

    private static readonly Dictionary<string, string> Codecs = new(StringComparer.Ordinal)
    {
        ["h264"] = "H.264", ["mpeg2video"] = "MPEG-2", ["mpeg1video"] = "MPEG-1", ["hevc"] = "HEVC", ["aac"] = "AAC",
        ["aac_latm"] = "AAC (LATM)", ["ac3"] = "AC-3", ["eac3"] = "E-AC-3", ["mp2"] = "MP2", ["mp3"] = "MP3", ["opus"] = "Opus", ["dts"] = "DTS",
    };

    // AAC profiles as people write them after "AAC".
    private static readonly Dictionary<string, string> AacProfiles = new(StringComparer.Ordinal)
    {
        ["main"] = "Main", ["lc"] = "LC", ["ssr"] = "SSR", ["ltp"] = "LTP", ["he"] = "HE", ["he_v2"] = "HE v2",
    };

    /// <summary>The method in the library player's words; one this build does not know is shown as sent.</summary>
    public static string Method(string? method)
        => method != null && Methods.TryGetValue(method, out var text) ? T(text.Key, text.English) : method ?? "";

    /// <summary>A codec as people write it: H.264, AC-3. Empty for none.</summary>
    public static string Codec(string? codec)
        => string.IsNullOrEmpty(codec) ? "" : Codecs.TryGetValue(codec, out var name) ? name : codec.ToUpperInvariant();

    /// <summary>One reason, as a sentence.</summary>
    public static string Reason(string code, string? value)
    {
        value ??= "";
        var unknown = value == "unknown";
        switch (code)
        {
            case "hevc_not_given":
                switch (value)
                {
                    case "not_declared": return T("web.tv.live.reason.hevcNotGiven.notDeclared", "The channel is HEVC, and this player didn’t say it can play HEVC");
                    case "not_hdr": return T("web.tv.live.reason.hevcNotGiven.notHdr", "The channel is in HDR, and this player didn’t say it can show HDR on this screen");
                    case "too_large": return T("web.tv.live.reason.hevcNotGiven.tooLarge", "The channel is HEVC, and its picture is larger than this player supports");
                    case "too_fast": return T("web.tv.live.reason.hevcNotGiven.tooFast", "The channel is HEVC, and its bitrate is above the limit set for this player");
                }
                break;
            case "hdr":
                var format = value switch { "hdr10" => "HDR10", "hlg" => "HLG", _ => value };
                return T("web.tv.live.reason.hdr", "format", format, $"The video is HDR ({format}), so its colors are converted to SDR");
            case "reduced":
                return T("web.tv.live.reason.reduced", "Converting 4K puts a heavy load on the server, so the picture is 720p at up to 30 frames a second");
            case "video_codec_not_h264":
                return T("web.tv.live.reason.videoCodec", "codec", Codec(value), $"The video is {Codec(value)}, not H.264");
            case "interlaced":
                return T("web.tv.live.reason.interlaced", "The video is interlaced, so it is deinterlaced");
            case "bit_depth":
                return unknown ? T("web.tv.live.reason.bitDepthUnknown", "The stream doesn’t say the video’s bit depth")
                    : T("web.tv.live.reason.bitDepth", "depth", value, $"The video is {value}-bit, not 8-bit");
            case "chroma":
                return unknown ? T("web.tv.live.reason.chromaUnknown", "The stream doesn’t say the video’s color format")
                    : T("web.tv.live.reason.chroma", "chroma", value, $"The video’s color format is {value}, not 4:2:0");
            case "too_large":
                return T("web.tv.live.reason.tooLarge", "size", value, $"The picture ({value}) is larger than 1080p");
            case "copy_unsafe":
                return value switch
                {
                    "open_gop" => T("web.tv.live.reason.copyUnsafe.openGop", "Passing this stream through failed in the last hour: its video has no clean start points, which some players can’t begin on"),
                    "field_coding" => T("web.tv.live.reason.copyUnsafe.fields", "Passing this stream through failed in the last hour: its video may be coded in fields"),
                    "not_8bit_420" => T("web.tv.live.reason.copyUnsafe.format", "Passing this stream through failed in the last hour: its video isn’t 8-bit 4:2:0"),
                    "keyframes_too_far" => T("web.tv.live.reason.copyUnsafe.keyframes", "Passing this stream through failed in the last hour: its keyframes are too far apart for live segments"),
                    "parameter_sets" => T("web.tv.live.reason.copyUnsafe.parameterSets", "Passing this stream through failed in the last hour: its video settings keep changing"),
                    _ => T("web.tv.live.reason.copyUnsafe.unknown", "Passing this stream through failed in the last hour"),
                };
            case "audio_codec":
                return T("web.tv.live.reason.audioCodec", "codec", Codec(value), $"The audio is {Codec(value)}, which not every player plays");
            case "audio_profile":
                if (value == "may_be_he") return T("web.tv.live.reason.audioProfileMayBeHe", "The audio may be HE-AAC (its sample rate is low), which not every player plays");
                var profile = AacProfiles.TryGetValue(value, out var written) ? written : value;
                return unknown ? T("web.tv.live.reason.audioProfileUnknown", "The stream doesn’t say which kind of AAC its audio is")
                    : T("web.tv.live.reason.audioProfile", "profile", profile, $"The audio is AAC {profile}, not AAC-LC");
            case "audio_gaps":
                return T("web.tv.live.reason.audioGaps", "The audio is converted so playback keeps going if live audio briefly drops out");
            case "audio_channels":
                return unknown ? T("web.tv.live.reason.audioChannelsUnknown", "The stream doesn’t say how many audio channels it has")
                    : T("web.tv.live.reason.audioChannels", "channels", value, $"The audio has {value} channels; players get stereo");
        }
        return T("web.tv.live.reason.unknownCode", "code", code, $"Another reason ({code})");
    }

    private static string T(string key, string english) => AppStrings.Get(key, null, english);

    private static string T(string key, string name, string value, string english)
        => AppStrings.Get(key, new Dictionary<string, object?> { [name] = value }, english);
}
