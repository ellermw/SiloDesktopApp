using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.LiveTv;

namespace SiloPlayer.Core.Services.LiveTv;

/// <param name="Id">Stable across languages: the screen reader's announcement follows each row by it.</param>
/// <param name="Label">Empty for a row that goes on from the one above.</param>
public sealed record LiveInfoRow(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("value")] string Value);

public sealed record LiveInfoSection(
    [property: JsonPropertyName("header")] string Header,
    [property: JsonPropertyName("rows")] IReadOnlyList<LiveInfoRow> Rows);

/// <summary>What this player measures of itself. Null for what it cannot tell.</summary>
public sealed record LivePlayerReading(int? PlayerWidth = null, int? PlayerHeight = null, int? VideoWidth = null, int? VideoHeight = null,
    long? DroppedFrames = null, double? BufferAhead = null, double? BehindLive = null);

/// <summary>
/// A live channel's playback information, in the WebUI's sections and rows (<c>liveInfoSections.ts</c>):
/// what the channel's stream is, what the server does with it and why, how the channel runs on the server,
/// what this player measures, and the session id support asks for. It is for display: nothing is decided
/// from the session's <c>playback</c>, and whatever it leaves out reads as a dash.
/// </summary>
public static class LiveInfoSections
{
    private const string Dash = "—";
    private const int MaxReasons = 64;
    // Allow up to 4K fully escaped code units plus the quotes, before decoding any display string.
    private const int MaxTokenBytes = 4096 * 6 + 2;
    // Leave room in the 64 KiB snapshot for 28 other rows (64 label + 128 value,
    // even at six JSON characters per code unit), headers, stable ids and framing.
    private const int ReasonBudget = 24_000;

    public static IReadOnlyList<LiveInfoSection> Build(string sessionId, JsonElement? playback, LivePlayerReading player, TvPlayStalls stalls)
    {
        var playerSection = Section("web.player.info.section.player", "Player",
        [
            Row("live.player.size", "web.player.info.playerDimensions", "Player dimensions", Size(player.PlayerWidth, player.PlayerHeight)),
            Row("live.player.video", "web.player.info.videoResolution", "Video resolution", Size(player.VideoWidth, player.VideoHeight)),
            Row("live.player.bufferAhead", "web.tv.live.info.bufferAhead", "Buffer ahead", Seconds(player.BufferAhead)),
            Row("live.player.behindLive", "web.tv.live.info.behindLive", "Behind live", Seconds(player.BehindLive)),
            Row("live.player.stalls", "web.tv.live.info.stalls", "Playback stalls", Stalls(stalls)),
            Row("live.player.dropped", "web.player.info.droppedFrames", "Dropped frames", player.DroppedFrames is { } dropped ? Number(dropped) : Dash),
        ]);
        var support = Section("web.tv.live.info.section.support", "For Support",
            [Row("live.support.session", "web.tv.live.info.session", "Session", sessionId)]);
        if (playback is not { ValueKind: JsonValueKind.Object } facts)
            return
            [
                Section("web.player.info.section.stream", "Playback Stream Info",
                    [Row("live.stream.method", "web.player.info.playMethod", "Play method", T("web.tv.live.info.notYet", "Not known yet"))]),
                playerSection,
                support,
            ];

        var source = Member(facts, "source");
        var video = Member(facts, "video");
        var audio = Member(facts, "audio");
        var health = Member(facts, "health");
        var method = Text(facts, "method");

        var videoAction = Text(video, "action");
        var audioAction = Text(audio, "action");
        var picture = new List<string> { Size(Whole(video, "width"), Whole(video, "height")) };
        if (Is(video, "deinterlaced")) picture.Add(T("web.tv.live.info.deinterlaced", "deinterlaced"));
        if (Is(video, "scaled")) picture.Add(T("web.tv.live.info.scaled", "scaled down"));
        List<LiveInfoRow> stream =
        [
            Row("live.stream.method", "web.player.info.playMethod", "Play method", Or(LivePlaybackText.Method(method))),
            Row("live.stream.video", "web.player.info.videoCodec", "Video codec", Delivery(videoAction, Text(video, "codec"))),
            Row("live.stream.resolution", "web.player.info.videoResolution", "Video resolution", string.Join(", ", picture)),
            Row("live.stream.audio", "web.player.info.audioCodec", "Audio codec", Delivery(audioAction, Text(audio, "codec"))),
            Row("live.stream.channels", "web.player.info.audioChannels", "Audio channels", Or(Channels(Whole(audio, "channels")))),
            Row("live.stream.bitrate", "web.player.info.bitrate", "Bitrate", Bitrate(Whole(health, "output_bitrate_kbps"))),
        ];
        // Bound inspected entries too: a malformed reason still uses one slot.
        var why = Member(facts, "reasons");
        var count = 0;
        var remaining = ReasonBudget;
        if (why.ValueKind == JsonValueKind.Array)
        {
            foreach (var reason in why.EnumerateArray().Take(MaxReasons))
            {
                if (Text(reason, "code") is not { } code) continue;
                var sentence = Limit(LivePlaybackText.Reason(code, Text(reason, "value")), 256);
                remaining -= JsonEncodedText.Encode(sentence).EncodedUtf8Bytes.Length;
                if (remaining < 0) break;
                var label = count == 0 ? Limit(T("web.tv.live.info.why", "Why"), 64) : "";
                stream.Add(new($"live.stream.why.{count}", label, sentence));
                count++;
            }
        }
        if (count == 0)
        {
            var unchanged = method == "copy" && why.ValueKind == JsonValueKind.Array && why.GetArrayLength() == 0
                && (videoAction is null or "copy") && (audioAction is null or "copy" or "none");
            stream.Add(Row("live.stream.why.0", "web.tv.live.info.why", "Why",
                unchanged ? T("web.tv.live.info.noChange", "Nothing to change: the stream plays as it comes") : Dash));
        }
        if (Member(facts, "replanned") is { ValueKind: JsonValueKind.Object } replanned)
        {
            var from = LivePlaybackText.Method(Text(replanned, "from"));
            stream.Add(Row("live.stream.replanned", "web.tv.live.info.replanned", "Changed while playing",
                AppStrings.Get("web.tv.live.info.replannedFrom", new Dictionary<string, object?> { ["method"] = from }, $"Was {from}")));
        }

        var frameRate = Amount(source, "frame_rate");
        var depth = Whole(source, "bit_depth");
        var chroma = Text(source, "chroma");
        List<LiveInfoRow> arrives =
        [
            Row("live.source.input", "web.tv.live.info.input", "Arrives as", Text(source, "input") switch
            {
                "hls" => T("web.tv.live.info.inputHls", "HLS segments"),
                "ts" => T("web.tv.live.info.inputTs", "Transport stream"),
                _ => Dash,
            }),
            Row("live.source.video", "web.player.info.videoCodec", "Video codec",
                VideoCodec(Text(source, "video_codec"), Text(source, "video_profile"), Whole(source, "video_level"))),
            Row("live.source.resolution", "web.player.info.videoResolution", "Video resolution", Size(Whole(source, "width"), Whole(source, "height"))),
            Row("live.source.frameRate", "web.tv.live.info.frameRate", "Frame rate", frameRate is > 0 ? Fps(Decimal(frameRate.Value, "0.##")) : Dash),
            Row("live.source.scan", "web.tv.live.info.scan", "Scan", Member(source, "interlaced").ValueKind switch
            {
                JsonValueKind.True => T("web.tv.live.info.interlaced", "Interlaced"),
                JsonValueKind.False => T("web.tv.live.info.progressive", "Progressive"),
                _ => Dash,
            }),
            Row("live.source.format", "web.tv.live.info.format", "Pixel format", depth is > 0 && !string.IsNullOrEmpty(chroma)
                ? AppStrings.Get("web.tv.live.info.formatValue", new Dictionary<string, object?> { ["depth"] = Number(depth.Value), ["chroma"] = chroma }, $"{Number(depth.Value)}-bit {chroma}")
                : Dash),
            Row("live.source.audio", "web.player.info.audioCodec", "Audio codec", Or(LivePlaybackText.Codec(Text(source, "audio_codec")))),
            Row("live.source.channels", "web.player.info.audioChannels", "Audio channels", Or(Channels(Whole(source, "audio_channels")))),
            Row("live.source.sampleRate", "web.player.info.audioSampleRate", "Audio sample rate", SampleRate(Whole(source, "audio_sample_rate"))),
            Row("live.source.bitrate", "web.player.info.bitrate", "Bitrate", Bitrate(Whole(source, "bitrate_kbps"))),
        ];

        var speed = Amount(health, "speed");
        List<LiveInfoRow> runs =
        [
            Row("live.health.restarts", "web.tv.live.info.epochs", "Stream restarts", Whole(health, "restarts") is { } restarts ? Number(restarts) : Dash),
            Row("live.health.reconnects", "web.tv.live.info.redials", "Source reconnects", Whole(health, "reconnects") is { } reconnects ? Number(reconnects) : Dash),
            Row("live.health.speed", "web.tv.live.info.speed", "Packager speed", speed is null or 0 ? Dash
                : AppStrings.Get("web.tv.live.info.speedValue", new Dictionary<string, object?> { ["speed"] = Decimal(speed.Value, "0.00") }, $"{Decimal(speed.Value, "0.00")}×")),
        ];
        if (videoAction == "transcode")
        {
            var encoder = Amount(health, "encoder_fps");
            runs.Add(Row("live.health.encoder", "web.tv.live.info.encoderFps", "Encoder speed", encoder is null or 0 ? Dash : Fps(Decimal(encoder.Value, "0.0"))));
        }

        return
        [
            Section("web.player.info.section.stream", "Playback Stream Info", stream),
            Section("web.tv.live.info.section.source", "Channel Stream", arrives),
            Section("web.tv.live.info.section.health", "Channel Health", runs),
            playerSection,
            support,
        ];
    }

    private static LiveInfoSection Section(string key, string english, IReadOnlyList<LiveInfoRow> rows)
        => new(Limit(AppStrings.Uppercase(T(key, english)), 64), rows);

    private static LiveInfoRow Row(string id, string key, string english, string value)
        => new(id, Limit(T(key, english), 64), Limit(value, 128));

    private static string Limit(string text, int max)
    {
        if (text.Length <= max) return text;
        var end = char.IsHighSurrogate(text[max - 2]) ? max - 2 : max - 1;
        return text[..end] + "…";
    }

    private static string T(string key, string english) => AppStrings.Get(key, null, english);

    private static string Or(string text) => text.Length > 0 ? text : Dash;

    private static string Delivery(string? action, string? rawCodec)
    {
        if (rawCodec == null) return Dash;
        var codec = LivePlaybackText.Codec(rawCodec);
        return action switch
        {
            "copy" => AppStrings.Get("web.player.info.codec.copy", new Dictionary<string, object?> { ["codec"] = codec }, $"{codec} (copy)"),
            "transcode" => AppStrings.Get("web.player.info.codec.transcoded", new Dictionary<string, object?> { ["codec"] = codec }, $"{codec} (transcoded)"),
            _ => Dash,
        };
    }

    private static string Number(long value) => value.ToString(AppStrings.FormatCulture);

    private static string Decimal(double value, string format) => value.ToString(format, AppStrings.FormatCulture);

    private static string Size(int? width, int? height)
        => width is > 0 && height is > 0 ? string.Create(CultureInfo.InvariantCulture, $"{width}×{height}") : Dash;

    private static string Seconds(double? value)
    {
        if (value is not { } seconds || !double.IsFinite(seconds)) return Dash;
        var text = Decimal(Math.Max(0, seconds), "0.0");
        return AppStrings.Get("web.tv.live.info.seconds", new Dictionary<string, object?> { ["seconds"] = text }, $"{text} s");
    }

    private static string Stalls(TvPlayStalls stalls)
    {
        if (stalls.Count == 0) return Number(0);
        var seconds = Decimal(stalls.Ms / 1000d, "0");
        return AppStrings.Get("web.tv.live.info.stallsValue", new Dictionary<string, object?> { ["count"] = stalls.Count, ["seconds"] = seconds },
            stalls.Count == 1 ? $"1 time ({seconds} s)" : $"{Number(stalls.Count)} times ({seconds} s)");
    }

    private static string VideoCodec(string? codec, string? profile, int? level)
    {
        var parts = new List<string>();
        if (LivePlaybackText.Codec(codec) is { Length: > 0 } name) parts.Add(name);
        if (!string.IsNullOrEmpty(profile)) parts.Add(char.ToUpperInvariant(profile[0]) + profile[1..]);
        if (level is > 0) parts.Add(Decimal(level.Value / 10d, "0.0"));
        return Or(string.Join(' ', parts));
    }

    private static string Fps(string rate)
        => AppStrings.Get("web.tv.live.info.fps", new Dictionary<string, object?> { ["rate"] = rate }, $"{rate} fps");

    private static string Channels(int? channels) => channels switch
    {
        not > 0 => "",
        8 => "7.1",
        6 => "5.1",
        2 => T("web.common.format.channels.stereo", "stereo"),
        _ => AppStrings.Get("web.common.format.channels.count", new Dictionary<string, object?> { ["count"] = channels.Value, ["count_text"] = Number(channels.Value) }, $"{Number(channels.Value)} ch"),
    };

    private static string SampleRate(int? rate)
    {
        if (rate is not > 0) return Dash;
        var text = rate.Value.ToString("N0", AppStrings.FormatCulture);
        return AppStrings.Get("web.common.format.sampleRate", new Dictionary<string, object?> { ["rate"] = text }, $"{text} Hz");
    }

    private static string Bitrate(int? kbps)
    {
        if (kbps is not > 0) return Dash;
        var text = kbps.Value.ToString("N0", AppStrings.FormatCulture);
        return AppStrings.Get("web.common.format.bitrate.kbps", new Dictionary<string, object?> { ["rate"] = text }, $"{text} kbps");
    }

    private static JsonElement Member(JsonElement parent, string name)
    {
        try { return parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var value) ? value : default; }
        catch (InvalidOperationException) { return default; } // Lookup can unescape malformed property names too.
    }

    private static string? Text(JsonElement parent, string name)
    {
        if (Member(parent, name) is not { ValueKind: JsonValueKind.String } value) return null;
        if (JsonMarshal.GetRawUtf8Value(value).Length > MaxTokenBytes) return null;
        try
        {
            var text = value.GetString();
            if (text == null || text.AsSpan(0, Math.Min(text.Length, 64)).IsWhiteSpace()) return null;
            return Limit(text, 64);
        }
        catch (InvalidOperationException) { return null; } // Invalid escaped UTF-16 in a display-only field.
    }

    private static bool Is(JsonElement parent, string name) => Member(parent, name).ValueKind == JsonValueKind.True;

    private static double? Amount(JsonElement parent, string name)
        => Member(parent, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetDouble(out var number) && double.IsFinite(number) ? number : null;

    private static int? Whole(JsonElement parent, string name)
        => Amount(parent, name) is { } number && number is >= 0 and <= int.MaxValue ? (int)Math.Round(number) : null;
}
