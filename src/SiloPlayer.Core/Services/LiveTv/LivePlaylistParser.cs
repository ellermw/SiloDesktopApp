using System.Globalization;

namespace SiloPlayer.Core.Services.LiveTv;

/// <param name="Discontinuity">The number of the run this segment belongs to, counted as the playlist counts its discontinuities.</param>
/// <param name="Map">The init file it is read after (<c>EXT-X-MAP</c>), when it is a fragmented MP4.</param>
public sealed record LivePlaylistSegment(long Sequence, string Uri, double Duration, long Discontinuity, string? Map = null);

/// <summary>One media playlist as it was read.</summary>
/// <param name="HoldBack">How far before its end the playlist says to play (<c>EXT-X-START</c>), when it does.</param>
public sealed record LivePlaylistDocument(double TargetDuration, long MediaSequence, double? HoldBack, bool HasEnded,
    IReadOnlyList<LivePlaylistSegment> Segments);

/// <summary>The one stream a master names, by the address of its playlist as it is written there.</summary>
/// <param name="Sound">The playlist of its sound, when that comes apart from the picture.</param>
public sealed record LiveMasterDocument(string Stream, string? Sound);

/// <summary>Reads the server's live playlists. A text that is not a playlist is a <see cref="FormatException"/>.</summary>
public static class LivePlaylistParser
{
    /// <summary>The address of the master's variant, as it is written there. The server names one.</summary>
    public static string ParseMaster(string text) => ParseMasterDocument(text).Stream;

    public static LiveMasterDocument ParseMasterDocument(string text)
    {
        string? group = null, stream = null;
        var variant = false;
        var sounds = new Dictionary<string, string>();
        foreach (var line in Lines(text))
        {
            if (Value(line, "#EXT-X-STREAM-INF:") is { } described)
            {
                variant = true;
                group = Attribute(described, "AUDIO");
            }
            else if (Value(line, "#EXT-X-MEDIA:") is { } media)
            {
                if (Attribute(media, "TYPE") == "AUDIO" && Attribute(media, "GROUP-ID") is { } name && Attribute(media, "URI") is { } sound) sounds.TryAdd(name, sound);
            }
            else if (variant && stream == null && !line.StartsWith('#')) stream = line;
        }
        // The sound may be named behind the stream it goes with.
        return new(stream ?? throw new FormatException("The master playlist names no stream."), group == null ? null : sounds.GetValueOrDefault(group));
    }

    public static LivePlaylistDocument ParseMedia(string text)
    {
        double target = 0, duration = -1;
        long sequence = 0, discontinuity = 0;
        double? holdBack = null;
        string? map = null;
        var ended = false;
        var segments = new List<LivePlaylistSegment>();
        foreach (var line in Lines(text))
        {
            if (!line.StartsWith('#'))
            {
                if (duration < 0) throw new FormatException("A live segment has no length.");
                segments.Add(new(sequence + segments.Count, line, duration, discontinuity, map));
                duration = -1;
            }
            else if (Value(line, "#EXTINF:") is { } length) duration = Number(length.Split(',', 2)[0]);
            else if (Value(line, "#EXT-X-TARGETDURATION:") is { } longest) target = Number(longest);
            else if (Value(line, "#EXT-X-MEDIA-SEQUENCE:") is { } first) sequence = Whole(first);
            else if (Value(line, "#EXT-X-DISCONTINUITY-SEQUENCE:") is { } gone) discontinuity = Whole(gone);
            else if (line == "#EXT-X-DISCONTINUITY") discontinuity++;
            else if (line == "#EXT-X-ENDLIST") ended = true;
            else if (Value(line, "#EXT-X-MAP:") is { } init) map = Attribute(init, "URI") ?? throw new FormatException("An init file of the live playlist has no address.");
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

    /// <summary>One attribute of a tag, without the quotes around it: a comma inside them belongs to it.</summary>
    private static string? Attribute(string list, string name)
    {
        for (var at = 0; at < list.Length;)
        {
            var equals = list.IndexOf('=', at);
            if (equals < 0) return null;
            var quoted = equals + 1 < list.Length && list[equals + 1] == '"';
            var from = quoted ? equals + 2 : equals + 1;
            var to = list.IndexOf(quoted ? '"' : ',', from);
            if (to < 0) to = list.Length;
            if (list.AsSpan(at, equals - at).Trim().SequenceEqual(name)) return list[from..to];
            var comma = list.IndexOf(',', to);
            if (comma < 0) return null;
            at = comma + 1;
        }
        return null;
    }

    private static double Signed(string text)
        => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value)
            ? value : throw new FormatException("A number of the live playlist cannot be read.");

    private static double Number(string text) => Signed(text) is >= 0 and var value ? value : throw new FormatException("A length of the live playlist is negative.");

    private static long Whole(string text)
        => long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value)
            ? value : throw new FormatException("A count of the live playlist cannot be read.");
}
