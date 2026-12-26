using System.Text.RegularExpressions;
using SiloPlayer.Core.Localization;

namespace SiloPlayer.Core.Services.Tv;

/// <summary>
/// The initials a channel's tile shows in place of a logo (WebUI <c>channelMonogram</c>): the first letter or digit of each of
/// the first two words of the part of its name that tells it from its neighbours, or the first two of its only word.
/// Every place that draws a channel's tile uses this, so a channel looks the same everywhere.
/// </summary>
public static class ChannelMonogram
{
    // A word: letters and digits, with the marks and joiners that belong to them.
    private static readonly Regex Word = new(@"[\p{L}\p{N}][\p{L}\p{N}\p{M}\u200D]*", RegexOptions.CultureInvariant);

    // Each opening bracket and the one that closes it.
    private const string Opening = "([{<\u00ab\uff08\u3010\u300c\u300e\u3014\uff3b";
    private const string Closing = ")]}>\u00bb\uff09\u3011\u300d\u300f\u3015\uff3d";

    // A tag for quality or a variant of a channel, which says nothing of which channel it is.
    private static readonly Regex VariantTag = new(
        @"^(?:[UFS]?HD|SD|[248]K|HDR(?:10)?|HEVC|H\.?26[45]|(?:480|576|720|1080|2160)[pi]?|\d{2,3}\s?fps|RAW|VIP|BACKUP|\+\s?\d+)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Two letters and a colon at the start: a region before the name, as in "ZZ: Name".
    private static readonly Regex RegionPrefix = new(@"^\s*\p{L}{2}\s*:\s*(?=\S)", RegexOptions.CultureInvariant);

    public static string Of(string? name)
    {
        var words = Word.Matches(DistinguishingPart(name ?? ""));
        var letters = words.Count > 1
            ? AvatarInitials.Leading(words[0].Value, 1) + AvatarInitials.Leading(words[1].Value, 1)
            : AvatarInitials.Leading(words.Count == 1 ? words[0].Value : "", 2);
        return letters.Length > 0 ? letters : "?";
    }

    /// <summary>
    /// A source often puts the same thing on every channel: a group before a "|", a bracketed tag at the start, a region before a
    /// colon, a quality tag after a "|". Of the pieces between bars, those at the end that are only a bracketed part or such a
    /// tag are set aside, and the last of what is left is the channel: "ZZ | Daily News | HD" is "Daily News". A name that is
    /// nothing but such parts keeps them: they are all there is.
    /// </summary>
    private static string DistinguishingPart(string name)
    {
        var pieces = name.Split('|').Where(piece => Word.IsMatch(piece)).ToList();
        while (pieces.Count > 1)
        {
            var last = pieces[^1].Trim();
            if (Word.IsMatch(WithoutLeadingBrackets(last)) && !VariantTag.IsMatch(last)) break;
            pieces.RemoveAt(pieces.Count - 1);
        }
        var part = pieces.Count > 0 ? pieces[^1] : "";
        var unbracketed = WithoutLeadingBrackets(part);
        var rest = Word.IsMatch(unbracketed) ? unbracketed : part;
        var named = RegionPrefix.Replace(rest, "");
        return Word.IsMatch(named) ? named : rest;
    }

    /// <summary>The text without the bracketed parts it starts with; each bracket closes with its own kind.</summary>
    private static string WithoutLeadingBrackets(string text)
    {
        var rest = text.TrimStart();
        while (rest.Length > 0 && Opening.IndexOf(rest[0]) is >= 0 and var kind)
        {
            var depth = 0;
            var end = -1;
            for (var at = 0; at < rest.Length; at++)
            {
                if (rest[at] == Opening[kind]) depth++;
                else if (rest[at] == Closing[kind] && --depth == 0)
                {
                    end = at;
                    break;
                }
            }
            // A bracket that never closes is not a bracketed part.
            if (end < 0) return rest;
            rest = rest[(end + 1)..].TrimStart();
        }
        return rest;
    }
}
