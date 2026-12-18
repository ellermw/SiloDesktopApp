namespace SiloPlayer.Core.Services;

internal static class MediaCodecLabels
{
    private static readonly IReadOnlyDictionary<string, string> CodecLabels = new Dictionary<string, string>
    {
        ["aac"] = "AAC", ["ac3"] = "AC3", ["av1"] = "AV1", ["dts"] = "DTS", ["dtshd"] = "DTS-HD", ["eac3"] = "EAC3",
        ["flac"] = "FLAC", ["h264"] = "H.264", ["hevc"] = "HEVC", ["mp3"] = "MP3", ["opus"] = "Opus", ["truehd"] = "TrueHD",
    };

    /// <summary>WebUI <c>formatCodecLabel</c>: exact-match label, unknown codecs uppercased.</summary>
    internal static string? Format(string? codec)
    {
        var trimmed = codec?.Trim();
        if (string.IsNullOrEmpty(trimmed)) return null;
        return CodecLabels.TryGetValue(trimmed.ToLowerInvariant(), out var label) ? label : trimmed.ToUpperInvariant();
    }
}
