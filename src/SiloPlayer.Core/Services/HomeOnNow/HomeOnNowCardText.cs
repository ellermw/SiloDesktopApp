using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace SiloPlayer.Core.Services.HomeOnNow;

/// <summary>What one channel's card says at an instant (the WebUI's <c>describeOnNow</c>).</summary>
public sealed record HomeOnNowCardText(
    bool Plays, bool Unlisted, string Heading, string SecondLine, string? Left, double Progress, bool Ended,
    string? Badge, DateTimeOffset? NextAt, string? NextHeading)
{
    private const string Separator = " \u00b7 ";

    public static HomeOnNowCardText Describe(HomeOnNowItem item, DateTimeOffset now)
    {
        var unlisted = item.Now?.Program.Listing == "none";
        var program = unlisted ? null : item.Now?.Program;
        var summary = item.Now?.Summary;
        var ended = program != null && now >= program.EndAt;
        string heading, second = "";
        string? badge = null;
        if (program != null)
        {
            heading = ProgramHeading(program, summary);
            second = EpisodeLine(program, summary);
            if (second.Length == 0)
            {
                var rating = string.IsNullOrEmpty(summary?.ContentRating) ? program.Rating : summary.ContentRating;
                second = string.Join(Separator, (summary?.Genres ?? []).Take(2).Append(rating ?? "").Where(fact => !string.IsNullOrEmpty(fact)));
            }
            badge = !ended && program.IsLive ? "live" : program.IsPremiere ? "premiere" : program.IsNew ? "new" : null;
        }
        else
        {
            heading = unlisted
                ? HomeOnNowText.T("tv.guide.noListings", "No listings")
                : HomeOnNowText.T("web.tv.onNow.reason.noProgram", "Nothing is on right now");
        }
        string? left = null;
        if (program != null && !ended)
        {
            var time = TimeLeft(program.EndAt - now);
            left = HomeOnNowText.T("web.tv.progress.timeLeft", time + " left", ("time", time));
        }
        var next = item.Next != null && !unlisted ? item.Next : null;
        return new(program != null || unlisted, unlisted, heading, second, left,
            program == null ? 0 : ProgressThrough(program.StartAt, program.EndAt, now), ended, badge,
            next?.Program.StartAt, next == null ? null : ProgramHeading(next.Program, next.Summary));
    }

    /// <summary>The series for an episode, else the program's own title, with its year.</summary>
    public static string ProgramHeading(HomeOnNowProgram program, HomeOnNowSummary? summary)
    {
        var title = First(summary?.SeriesTitle, summary?.Title, program.Title);
        if ((summary?.Year ?? program.Year) is not { } year || year <= 0) return title;
        var text = year.ToString(CultureInfo.InvariantCulture);
        if (Regex.IsMatch(title, $@"\(\s*{text}\s*\)\s*$", RegexOptions.CultureInvariant)) return title;
        return HomeOnNowText.T("web.tv.program.titleYear", $"{title} ({text})", ("title", title), ("year", text));
    }

    private static string First(params string?[] values) => values.FirstOrDefault(value => !string.IsNullOrEmpty(value)) ?? "";

    /// <summary>"S2:E6 · The Lighthouse"; empty for a movie.</summary>
    private static string EpisodeLine(HomeOnNowProgram program, HomeOnNowSummary? summary)
    {
        var season = summary?.SeasonNumber ?? program.SeasonNumber;
        var episode = summary?.EpisodeNumber ?? program.EpisodeNumber;
        var code = "";
        if (season != null && episode != null)
        {
            var s = season.Value.ToString(CultureInfo.InvariantCulture);
            var e = episode.Value.ToString(CultureInfo.InvariantCulture);
            code = HomeOnNowText.T("web.player.episode.code", $"S{s}:E{e}", ("season", s), ("episode", e));
        }
        var name = First(summary?.Type == "episode" ? summary.Title : null, program.Subtitle);
        return string.Join(Separator, new[] { code, name }.Where(part => part.Length > 0));
    }

    /// <summary>"37m", "1h 20m": rounded up, so it never says zero while on air.</summary>
    public static string TimeLeft(TimeSpan remaining)
    {
        var minutes = (int)Math.Max(1, Math.Ceiling(remaining.TotalMinutes));
        var hours = minutes / 60;
        var rest = minutes % 60;
        var text = rest.ToString(CultureInfo.InvariantCulture);
        return hours > 0
            ? HomeOnNowText.T("web.common.format.runtime.hoursMinutes", $"{hours}h {text}m", ("hours", hours), ("minutes", rest))
            : HomeOnNowText.T("web.common.format.runtime.minutes", $"{text}m", ("count", rest), ("count_text", text));
    }

    public static double ProgressThrough(DateTimeOffset start, DateTimeOffset end, DateTimeOffset now)
        => end > start ? Math.Clamp((now - start) / (end - start), 0, 1) : 0;
}

/// <summary>The initials and the colours a channel is drawn with (official channelName.ts and app.css).</summary>
public static partial class HomeOnNowChannelLook
{
    /// <summary>The colours an administrator can pick, in the picker's order; slate, the grey, last.</summary>
    private static readonly (string Name, uint Tile, uint Accent)[] Colors =
    [
        ("red", 0xdc2626, 0xf87171), ("orange", 0xc2410c, 0xfb923c), ("amber", 0xb45309, 0xfbbf24),
        ("green", 0x15803d, 0x4ade80), ("teal", 0x0f766e, 0x2dd4bf), ("cyan", 0x0e7490, 0x22d3ee),
        ("blue", 0x2563eb, 0x60a5fa), ("indigo", 0x4f46e5, 0x818cf8), ("purple", 0x7e22ce, 0xc084fc),
        ("pink", 0xbe185d, 0xf472b6), ("slate", 0x475569, 0x94a3b8),
    ];

    /// <summary>The tile and accent of a colour name, as 0xRRGGBB; null for none, or one this build does not know.</summary>
    public static (uint Tile, uint Accent)? Color(string? name)
        => Colors.Where(color => color.Name == name).Select(color => ((uint, uint)?)(color.Tile, color.Accent)).FirstOrDefault();

    /// <summary>Indigo, purple and slate tiles sit close to the dark page and get an edge of their accent.</summary>
    public static bool HasEdge(string? name) => name is "indigo" or "purple" or "slate";

    /// <summary>For a channel with neither a colour nor a logo: always the same one for a name.</summary>
    public static string PlaceholderColor(string name)
    {
        var hash = 0u;
        foreach (var rune in name.EnumerateRunes()) hash = unchecked(hash * 31 + (uint)rune.Value);
        return Colors[(int)(hash % (uint)(Colors.Length - 1))].Name;
    }

    /// <summary>A per-channel blend, as CSS <c>color-mix(in srgb, over p, under)</c>.</summary>
    public static uint Mix(uint over, uint under, double share)
    {
        uint Channel(int shift) => (uint)Math.Round(((over >> shift) & 0xff) * share + ((under >> shift) & 0xff) * (1 - share));
        return Channel(16) << 16 | Channel(8) << 8 | Channel(0);
    }

    [GeneratedRegex(@"[\p{L}\p{N}][\p{L}\p{N}\p{M}\u200D]*")]
    private static partial Regex Word();

    [GeneratedRegex(@"^(?:[UFS]?HD|SD|[248]K|HDR(?:10)?|HEVC|H\.?26[45]|(?:480|576|720|1080|2160)[pi]?|\d{2,3}\s?fps|RAW|VIP|BACKUP|\+\s?\d+)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VariantTag();

    [GeneratedRegex(@"^\s*\p{L}{2}\s*:\s*(?=\S)")]
    private static partial Regex RegionPrefix();

    private const string Opening = "([{<\u00ab\uff08\u3010\u300c\u300e\u3014\uff3b";
    private const string Closing = ")]}>\u00bb\uff09\u3011\u300d\u300f\u3015\uff3d";

    private static string WithoutLeadingBrackets(string text)
    {
        var rest = text.TrimStart();
        while (rest.Length > 0 && Opening.IndexOf(rest[0]) is var kind && kind >= 0)
        {
            int depth = 0, end = -1;
            for (var at = 0; at < rest.Length; at++)
            {
                if (rest[at] == rest[0]) depth++;
                else if (rest[at] == Closing[kind] && --depth == 0) { end = at; break; }
            }
            if (end < 0) return rest;
            rest = rest[(end + 1)..].TrimStart();
        }
        return rest;
    }

    /// <summary>The part of a name that tells a channel from its neighbours.</summary>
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
        var named = RegionPrefix().Replace(rest, "", 1);
        return Word().IsMatch(named) ? named : rest;
    }

    /// <summary>The first letter of each of the first two words, or the first two of the only one.</summary>
    public static string Monogram(string name)
    {
        var words = Word().Matches(DistinguishingPart(name)).Select(match => match.Value).ToList();
        var letters = words.Count > 1 ? Leading(words[0], 1) + Leading(words[1], 1) : Leading(words.Count == 1 ? words[0] : "", 2);
        return letters.Length == 0 ? "?" : letters;
    }

    private static string Leading(string text, int count)
    {
        var builder = new StringBuilder();
        var elements = StringInfo.GetTextElementEnumerator(text);
        while (count-- > 0 && elements.MoveNext()) builder.Append(elements.GetTextElement());
        return builder.ToString().ToUpper(CultureInfo.CurrentCulture);
    }
}

/// <summary>What a logo's pixels say of the plate it needs and of the colour its art is mostly (official channelLogo.ts).</summary>
public readonly record struct HomeOnNowLogoPalette(string? Tone, uint? Color)
{
    /// <summary><paramref name="pixels"/>: straight-alpha RGBA, a small copy of the logo.</summary>
    public static HomeOnNowLogoPalette Of(ReadOnlySpan<byte> pixels)
    {
        double red = 0, green = 0, blue = 0, coloured = 0, weight = 0, light = 0;
        int count = pixels.Length / 4, clear = 0;
        for (var i = 0; i + 3 < pixels.Length; i += 4)
        {
            var alpha = pixels[i + 3] / 255d;
            if (alpha < .5) clear++;
            if (alpha == 0) continue;
            byte r = pixels[i], g = pixels[i + 1], b = pixels[i + 2];
            var most = Math.Max(r, Math.Max(g, b));
            var chroma = most == 0 ? 0 : (most - Math.Min(r, Math.Min(g, b))) / (double)most * (most / 255d);
            var counted = alpha * chroma * chroma;
            red += r * counted; green += g * counted; blue += b * counted; coloured += counted;
            light += (0.2126 * r + 0.7152 * g + 0.0722 * b) / 255 * alpha;
            weight += alpha;
        }
        uint? color = count == 0 || coloured < count * 0.02 ? null
            : (uint)Math.Round(red / coloured) << 16 | (uint)Math.Round(green / coloured) << 8 | (uint)Math.Round(blue / coloured);
        string? tone = null;
        if (weight > 0 && clear >= count * 0.05)
        {
            var mean = light / weight;
            tone = mean >= 0.6 ? "light" : mean <= 0.45 ? "dark" : null;
        }
        return new(tone, color);
    }
}
