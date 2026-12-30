using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace SiloPlayer.Core.Services;

/// <summary>Identifies SRT and WebVTT tracks whose authors already moved punctuation for a left-to-right player.</summary>
public static partial class LtrAuthoredSubtitles
{
    private const int MinimumSignals = 3;
    private const int DominanceRatio = 3;
    private const char LeftToRight = '\u200e';
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static bool CanMark(string? extension) => extension is ".srt" or ".vtt";

    public static byte[] Mark(byte[] bytes, string? extension, CancellationToken cancellationToken = default)
    {
        if (!CanMark(extension)) return bytes;
        string text;
        try { text = StrictUtf8.GetString(bytes); }
        catch (DecoderFallbackException) { return bytes; }

        var insertions = new List<int>();
        var moved = 0;
        var logical = 0;
        var cue = false;
        var skip = false;
        for (var start = 0; start < text.Length;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var end = start;
            while (end < text.Length && text[end] is not ('\r' or '\n'))
            {
                if ((end & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
                end++;
            }
            var next = end;
            if (next < text.Length && text[next] == '\r') next++;
            if (next + 1 < text.Length && text[next] == '\r' && text[next + 1] == '\n') next++;
            if (next < text.Length && text[next] == '\n') next++;

            var line = text.AsSpan(start, end - start);
            var lineStart = start;
            start = next;
            if (line.Trim().IsEmpty)
            {
                cue = skip = false;
                continue;
            }
            if (skip) continue;
            if (!cue && extension == ".vtt" &&
                (line.SequenceEqual("NOTE") || line.StartsWith("NOTE ") || line.StartsWith("NOTE\t") ||
                 line.SequenceEqual("STYLE") || line.SequenceEqual("REGION")))
            {
                skip = true;
                continue;
            }
            if (Timing().IsMatch(line))
            {
                cue = true;
                continue;
            }
            // Leave implausibly long lines intact; bound entity decoding as well as tag scanning.
            if (!cue || line.Length > 4096) continue;
            var visible = WebUtility.HtmlDecode(StripMarkup(line)).Trim();
            if (!FirstStrongIsRtl(visible, out var directed)) continue;

            // Explicit RTL can confirm logical authoring but never needs an LTR mark.
            var content = visible.AsSpan();
            if (directed) content = content.Trim("\u200f\u061c\u202b\u202e\u2067\u202c\u2069").Trim();
            if (content[0] == '-' || SentencePunctuation(content[^1])) logical++;
            if (directed) continue;
            if (SentencePunctuation(content[0]) || content[^1] == '-') moved++;

            // Decoders recognize positional ASS overrides in text only at the start of a line.
            var offset = 0;
            while (offset < line.Length && line[offset] == '{' && line[offset..].IndexOf('}') is var close && close >= 0)
                offset += close + 1;
            insertions.Add(lineStart + offset);
        }
        if (moved < MinimumSignals || moved <= DominanceRatio * logical) return bytes;

        var marked = new StringBuilder(text.Length + insertions.Count);
        var from = 0;
        foreach (var offset in insertions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            marked.Append(text.AsSpan(from, offset - from)).Append(LeftToRight);
            from = offset;
        }
        return StrictUtf8.GetBytes(marked.Append(text.AsSpan(from)).ToString());
    }

    private static bool SentencePunctuation(char ch) => ch is '.' or '\u2026' or '!' or '?' or ',' or '\u060c';

    private static bool FirstStrongIsRtl(string line, out bool directed)
    {
        directed = false;
        foreach (var rune in line.EnumerateRunes())
        {
            var value = rune.Value;
            if (value is 0x200f or 0x061c or 0x202b or 0x202e or 0x2067)
            {
                directed = true;
                continue;
            }
            if (value is LeftToRight or 0x202a or 0x202c or 0x202d or 0x2066 or 0x2068 or 0x2069) return false;
            if (value is 0x05be or 0x05c0 or 0x05c3 or 0x05c6 or 0x05f3 or 0x05f4
                or 0x0608 or 0x060b or 0x060d or >= 0x061b and <= 0x061f or 0x066d or 0x06d4) return true;
            if (!Rune.IsLetter(rune)) continue;
            return value is >= 0x0590 and <= 0x08ff or >= 0xfb1d and <= 0xfdff or >= 0xfe70 and <= 0xfefe
                or >= 0x10800 and <= 0x10fff or >= 0x1e800 and <= 0x1efff;
        }
        return false;
    }

    [GeneratedRegex(@"^[\s\uFEFF]*(?:[0-9]{1,3}:)?[0-9]{2}:[0-9]{2}[,.][0-9]{1,3}\s+-->\s+(?:[0-9]{1,3}:)?[0-9]{2}:[0-9]{2}[,.][0-9]{1,3}(?:\s|$)",
        RegexOptions.CultureInvariant)]
    private static partial Regex Timing();

    private static string StripMarkup(ReadOnlySpan<char> line)
    {
        // Only search for a closing delimiter if it exists. Every successful
        // search consumes the whole tag, even among unmatched opening braces.
        var lastAngle = line.LastIndexOf('>');
        var lastBrace = line.LastIndexOf('}');
        StringBuilder? visible = null;
        var start = 0;
        for (var i = 0; i < line.Length; i++)
        {
            if (!(line[i] == '<' && i < lastAngle || line[i] == '{' && i < lastBrace)) continue;
            (visible ??= new StringBuilder(line.Length)).Append(line[start..i]);
            i += line[i..].IndexOf(line[i] == '<' ? '>' : '}');
            start = i + 1;
        }
        return visible == null ? line.ToString() : visible.Append(line[start..]).ToString();
    }
}
