using System.Globalization;

namespace SiloPlayer.Core.Services.LiveTv;

/// <param name="Discontinuity">The number of the run this segment belongs to, counted as the playlist counts its discontinuities.</param>
public sealed record LivePlaylistSegment(long Sequence, string Uri, double Duration, long Discontinuity);

/// <summary>One media playlist as it was read.</summary>
/// <param name="HoldBack">How far before its end the playlist says to play (<c>EXT-X-START</c>), when it does.</param>
public sealed record LivePlaylistDocument(double TargetDuration, long MediaSequence, double? HoldBack, bool HasEnded,
    IReadOnlyList<LivePlaylistSegment> Segments);

/// <summary>Reads the server's live playlists. A text that is not a playlist is a <see cref="FormatException"/>.</summary>
public static class LivePlaylistParser
{
    /// <summary>The address of the master's variant, as it is written there. The server names one.</summary>
    public static string ParseMaster(string text)
    {
        var variant = false;
        foreach (var line in Lines(text))
        {
            if (line.StartsWith("#EXT-X-STREAM-INF:", StringComparison.Ordinal)) variant = true;
            else if (variant && !line.StartsWith('#')) return line;
        }
        throw new FormatException("The master playlist names no stream.");
    }

    public static LivePlaylistDocument ParseMedia(string text)
    {
        double target = 0, duration = -1;
        long sequence = 0, discontinuity = 0;
        double? holdBack = null;
        var ended = false;
        var segments = new List<LivePlaylistSegment>();
        foreach (var line in Lines(text))
        {
            if (!line.StartsWith('#'))
            {
                if (duration < 0) throw new FormatException("A live segment has no length.");
                segments.Add(new(sequence + segments.Count, line, duration, discontinuity));
                duration = -1;
            }
            else if (Value(line, "#EXTINF:") is { } length) duration = Number(length.Split(',', 2)[0]);
            else if (Value(line, "#EXT-X-TARGETDURATION:") is { } longest) target = Number(longest);
            else if (Value(line, "#EXT-X-MEDIA-SEQUENCE:") is { } first) sequence = Whole(first);
            else if (Value(line, "#EXT-X-DISCONTINUITY-SEQUENCE:") is { } gone) discontinuity = Whole(gone);
            else if (line == "#EXT-X-DISCONTINUITY") discontinuity++;
            else if (line == "#EXT-X-ENDLIST") ended = true;
            else if (Value(line, "#EXT-X-START:") is { } start)
            {
                foreach (var attribute in start.Split(','))
                    // A place counted from the playlist's start would say nothing of live.
                    if (Value(attribute.Trim(), "TIME-OFFSET=") is { } offset && Signed(offset) is < 0 and var place) holdBack = -place;
            }
        }
        // A segment longer than the target the playlist names still has to be waited for.
        foreach (var segment in segments) target = Math.Max(target, Math.Round(segment.Duration));
        return new(target > 0 ? target : 2, sequence, holdBack, ended, segments);
    }

    private static IEnumerable<string> Lines(string text)
    {
        var first = true;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim().TrimStart('\uFEFF');
            if (line.Length == 0) continue;
            if (first && line != "#EXTM3U") throw new FormatException("Not a live playlist.");
            first = false;
            yield return line;
        }
        if (first) throw new FormatException("The live playlist is empty.");
    }

    private static string? Value(string line, string name) => line.StartsWith(name, StringComparison.Ordinal) ? line[name.Length..].Trim() : null;

    private static double Signed(string text)
        => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value)
            ? value : throw new FormatException("A number of the live playlist cannot be read.");

    private static double Number(string text) => Signed(text) is >= 0 and var value ? value : throw new FormatException("A length of the live playlist is negative.");

    private static long Whole(string text)
        => long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value)
            ? value : throw new FormatException("A count of the live playlist cannot be read.");
}
