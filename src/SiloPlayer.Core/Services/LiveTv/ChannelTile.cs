using System.Globalization;
using System.Text.RegularExpressions;
using SiloPlayer.Core.Localization;

namespace SiloPlayer.Core.Services.LiveTv;

/// <summary>What a channel's color looks like on a dark ground, as 0xRRGGBB.</summary>
/// <param name="Edged">The fill is close to the ground: its tile has a hairline of the accent.</param>
public readonly record struct ChannelColor(int Tile, int Accent, bool Edged);

/// <summary>
/// The tile a channel is known by: the color an administrator gave it, and the initials that stand in
/// for its logo; the WebUI's <c>channelColor.ts</c> and <c>channelName.ts</c>.
/// </summary>
public static partial class ChannelTile
{
    /// <summary>The ground of a tile without a color.</summary>
    public const int PlainTile = 0x27272A;
    /// <summary>The plate under a logo of dark art.</summary>
    public const int LightPlate = 0xF4F4F5;
    /// <summary>The plate under a logo of light art.</summary>
    public const int DarkPlate = 0x27272A;

    /// <summary>A color this build can draw. The server only ever adds names; an unknown one reads as none.</summary>
    public static ChannelColor? ColorOf(string? name) => name switch
    {
        "red" => new(0xDC2626, 0xF87171, false),
        "orange" => new(0xC2410C, 0xFB923C, false),
        "amber" => new(0xB45309, 0xFBBF24, false),
        "green" => new(0x15803D, 0x4ADE80, false),
        "teal" => new(0x0F766E, 0x2DD4BF, false),
        "cyan" => new(0x0E7490, 0x22D3EE, false),
        "blue" => new(0x2563EB, 0x60A5FA, false),
        "indigo" => new(0x4F46E5, 0x818CF8, true),
        "purple" => new(0x7E22CE, 0xC084FC, true),
        "pink" => new(0xBE185D, 0xF472B6, false),
        "slate" => new(0x475569, 0x94A3B8, true),
        _ => null,
    };

    /// <summary>
    /// The first letter or digit of each of the first two words of the part of the name that tells the
    /// channel from its neighbours, or the first two of its only word. "(ABC 12) | Nature Hour" is "NH".
    /// </summary>
    public static string Monogram(string? name)
    {
        var words = Word().Matches(DistinguishingPart(name ?? ""));
        var letters = words.Count > 1 ? Leading(words[0].Value, 1) + Leading(words[1].Value, 1)
            : words.Count == 1 ? Leading(words[0].Value, 2) : "";
        return letters.Length > 0 ? AppStrings.Uppercase(letters) : "?";
    }

    private static string Leading(string text, int count)
    {
        var elements = StringInfo.GetTextElementEnumerator(text);
        var leading = "";
        while (count-- > 0 && elements.MoveNext()) leading += elements.GetTextElement();
        return leading;
    }

    /// <summary>
    /// A source often puts the same thing on every channel: a group before a "|", a bracketed tag at the
    /// start, a two-letter region before a colon, a quality tag after a "|". A name that is nothing but
    /// such parts keeps them: they are all there is.
    /// </summary>
    private static string DistinguishingPart(string name)
    {
        var pieces = name.Split('|').Where(piece => Word().IsMatch(piece)).ToList();
        while (pieces.Count > 1)
        {
            var last = pieces[^1].Trim();
            if (Word().IsMatch(WithoutLeadingBrackets(last)) && !VariantTag().IsMatch(last)) break;
            pieces.RemoveAt(pieces.Count - 1);
        }
        var part = pieces.Count > 0 ? pieces[^1] : "";
        var unbracketed = WithoutLeadingBrackets(part);
        var rest = Word().IsMatch(unbracketed) ? unbracketed : part;
        var named = RegionPrefix().Replace(rest, "");
        return Word().IsMatch(named) ? named : rest;
    }

    // Each opening bracket and the one that closes it.
    private const string Opening = "([{<«（【「『〔［";
    private const string Closing = ")]}>»）】」』〕］";

    private static string WithoutLeadingBrackets(string text)
    {
        var rest = text.TrimStart();
        while (rest.Length > 0 && Opening.IndexOf(rest[0]) is >= 0 and var kind)
        {
            var depth = 0;
            var end = -1;
            for (var at = 0; at < rest.Length; at++)
            {
                if (rest[at] == rest[0]) depth++;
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

    // Letters and digits, with the marks and joiners that belong to them.
    [GeneratedRegex("[\\p{L}\\p{N}][\\p{L}\\p{N}\\p{M}\\u200D]*", RegexOptions.CultureInvariant)]
    private static partial Regex Word();

    [GeneratedRegex(@"^(?:[UFS]?HD|SD|[248]K|HDR(?:10)?|HEVC|H\.?26[45]|(?:480|576|720|1080|2160)[pi]?|[0-9]{2,3}\s?fps|RAW|VIP|BACKUP|\+\s?[0-9]+)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VariantTag();

    [GeneratedRegex(@"^\s*\p{L}{2}\s*:\s*(?=\S)", RegexOptions.CultureInvariant)]
    private static partial Regex RegionPrefix();
}

/// <summary>A channel's logo on its tile, as a bitmap mpv lays over the drawn tile; pure pixel work.</summary>
public static class ChannelTileBitmap
{
    /// <summary>The logo stands this far inside the tile.</summary>
    public const double Inset = 0.12;

    /// <summary>
    /// Whether a logo's art is light (true) or dark (false), judged from its opaque pixels. Null for a
    /// logo that brings its own ground, and for mid-grey art.
    /// </summary>
    /// <param name="bgra">Straight alpha.</param>
    public static bool? IsLightArt(ReadOnlySpan<byte> bgra)
    {
        double weight = 0, light = 0;
        var clear = 0;
        for (var i = 0; i + 3 < bgra.Length; i += 4)
        {
            var alpha = bgra[i + 3] / 255d;
            if (alpha < 0.5) clear++;
            if (alpha == 0) continue;
            light += (0.2126 * bgra[i + 2] + 0.7152 * bgra[i + 1] + 0.0722 * bgra[i]) / 255 * alpha;
            weight += alpha;
        }
        if (weight == 0 || clear < bgra.Length / 4 * 0.05) return null;
        var mean = light / weight;
        return mean >= 0.6 ? true : mean <= 0.45 ? false : null;
    }

    /// <summary>The logo's size inside a tile of this size, its proportions kept.</summary>
    public static (int Width, int Height) LogoSize(int tile, int logoWidth, int logoHeight)
    {
        if (tile <= 0 || logoWidth <= 0 || logoHeight <= 0) return (0, 0);
        var room = tile * (1 - 2 * Inset);
        var scale = Math.Min(room / logoWidth, room / logoHeight);
        return (Math.Max(1, (int)Math.Round(logoWidth * scale)), Math.Max(1, (int)Math.Round(logoHeight * scale)));
    }

    /// <summary>
    /// The whole tile, premultiplied: its ground with round corners and the logo centered on it. It covers
    /// the initials that held its place.
    /// </summary>
    /// <param name="logo">Straight alpha, already at <see cref="LogoSize"/>.</param>
    public static byte[] Compose(int tile, double radius, int ground, ReadOnlySpan<byte> logo, int logoWidth, int logoHeight)
    {
        if (tile <= 0 || logoWidth <= 0 || logoHeight <= 0 || logoWidth > tile || logoHeight > tile || logo.Length < logoWidth * logoHeight * 4)
            throw new ArgumentException("Invalid channel tile dimensions.");
        var result = new byte[checked(tile * tile * 4)];
        var left = (tile - logoWidth) / 2;
        var top = (tile - logoHeight) / 2;
        ReadOnlySpan<int> plate = [ground & 0xFF, (ground >> 8) & 0xFF, (ground >> 16) & 0xFF];
        for (var y = 0; y < tile; y++)
            for (var x = 0; x < tile; x++)
            {
                var coverage = CornerCoverage(x + 0.5, y + 0.5, tile, radius);
                if (coverage <= 0) continue;
                var at = (y * tile + x) * 4;
                var lx = x - left;
                var ly = y - top;
                var source = lx >= 0 && ly >= 0 && lx < logoWidth && ly < logoHeight ? (ly * logoWidth + lx) * 4 : -1;
                var alpha = source < 0 ? 0 : logo[source + 3] / 255d;
                for (var channel = 0; channel < 3; channel++)
                {
                    var color = source < 0 ? plate[channel] : logo[source + channel] * alpha + plate[channel] * (1 - alpha);
                    result[at + channel] = (byte)Math.Round(color * coverage);
                }
                result[at + 3] = (byte)Math.Round(255 * coverage);
            }
        return result;
    }

    private static double CornerCoverage(double x, double y, int size, double radius)
    {
        var dx = Math.Max(radius - x, x - (size - radius));
        var dy = Math.Max(radius - y, y - (size - radius));
        return dx <= 0 || dy <= 0 ? 1 : Math.Clamp(radius + 0.5 - Math.Sqrt(dx * dx + dy * dy), 0, 1);
    }

    /// <summary>
    /// One picture in <paramref name="steps"/> strengths, one after the other: step k is k of them strong.
    /// mpv shows a bitmap as it is, so a fade goes through these by their offset in one file.
    /// </summary>
    public static byte[] InSteps(byte[] premultiplied, int steps)
    {
        var result = new byte[checked(premultiplied.Length * steps)];
        for (var step = 1; step <= steps; step++)
        {
            var offset = (step - 1) * premultiplied.Length;
            for (var i = 0; i < premultiplied.Length; i++)
                result[offset + i] = (byte)((premultiplied[i] * step + steps / 2) / steps);
        }
        return result;
    }
}
