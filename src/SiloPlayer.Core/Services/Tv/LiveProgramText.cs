using System.Globalization;
using System.Text.RegularExpressions;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Tv;

namespace SiloPlayer.Core.Services.Tv;

/// <summary>What every On Now layout says about one channel, worked out once.</summary>
public sealed record OnNowText
{
    /// <summary>The program on air; null when nothing is on, and when no guide says what is.</summary>
    public TvProgram? Program { get; init; }
    public TvProgramSummary? Summary { get; init; }
    /// <summary>The channel plays, and no guide listing says what.</summary>
    public bool Unlisted { get; init; }
    /// <summary>The program's title, that there are no listings, or why the channel shows nothing.</summary>
    public string Heading { get; init; } = "";
    /// <summary>The episode for a series, else a few facts: genres, rating.</summary>
    public string SecondLine { get; init; } = "";
    /// <summary>The program ran out and the next read has not answered yet: the channel stops counting it down.</summary>
    public bool Ended { get; init; }
    /// <summary>"37m left", while the program is on.</summary>
    public string? Left { get; init; }
    /// <summary>How far through the program the channel is, 0 to 1.</summary>
    public double Progress { get; init; }
    /// <summary>The title of what follows, when something does.</summary>
    public string? NextHeading { get; init; }
}

/// <summary>
/// What the Live page says of a program (WebUI <c>components/tv/programText.ts</c>, <c>onNowText.ts</c>, <c>lib/tv/onNow.ts</c>).
/// The catalog's words come first, in the profile's metadata language; the guide's own stand in.
/// </summary>
public static class LiveProgramText
{
    /// <summary>Punctuation between two facts on one line, not a word to translate.</summary>
    public const string Separator = " \u00b7 ";

    /// <summary>The kinds the page can filter and color by, in the menu's order. Any other kind reads as none.</summary>
    public static readonly IReadOnlyList<string> Kinds = ["movie", "series", "sports", "news", "kids", "music", "documentary", "shopping"];

    // The server cuts an overview to this many characters, and may give up a few more to keep the cut off a combining mark.
    private const int OverviewCut = 280, OverviewCutBackoff = 16;
    private static readonly Regex EndsASentence = new("[.!?\u2026\u3002\uFF01\uFF1F][\"'\u201D\u2019)\\]]*$", RegexOptions.CultureInvariant);
    private static readonly Regex TrailingPunctuation = new("[\\s,;:\u2013\u2014-]+$", RegexOptions.CultureInvariant);

    public static string? KnownKind(string? kind) => kind != null && Kinds.Contains(kind) ? kind : null;

    /// <summary>A channel as one phrase, for labels: its number, when it has one, and its name.</summary>
    public static string ChannelName(TvChannel channel) => string.IsNullOrEmpty(channel.Number) ? channel.Name : channel.Number + " " + channel.Name;

    /// <summary>What a control that plays a channel is called: also that it can't, where the channel is marked so.</summary>
    public static string WatchLabel(string channel, bool unplayable)
    {
        var label = AppStrings.Get("web.tv.channel.watch", Args(("channel", channel)), $"Watch {channel}");
        return unplayable ? label + Separator + AppStrings.Get("web.tv.live.unplayable", null, "Can\u2019t be played") : label;
    }

    /// <summary>The title a program is known by, with its year: its series for an episode, else its own.</summary>
    public static string Heading(TvProgram program, TvProgramSummary? summary)
        => WithYear(First(summary?.SeriesTitle, summary?.Title, program.Title), summary?.Year ?? program.Year);

    /// <summary>"The Glass Horizon (2024)". Left as it is without a year, and when it already ends with that year in brackets.</summary>
    public static string WithYear(string title, int? year)
    {
        if (year is not > 0) return title;
        var text = year.Value.ToString(CultureInfo.InvariantCulture);
        var end = title.TrimEnd();
        if (end.EndsWith(')') && end[..^1].TrimEnd() is var inner && inner.EndsWith(text, StringComparison.Ordinal)
            && inner[..^text.Length].TrimEnd().EndsWith('(')) return title;
        return AppStrings.Get("web.tv.program.titleYear", Args(("title", title), ("year", text)), $"{title} ({text})");
    }

    /// <summary>An episode's number ("S2:E6") and its own name, each empty when the program has none.</summary>
    public static (string Code, string Name) Episode(TvProgram program, TvProgramSummary? summary)
    {
        var season = summary?.SeasonNumber ?? program.SeasonNumber;
        var episode = summary?.EpisodeNumber ?? program.EpisodeNumber;
        var code = "";
        if (season != null && episode != null)
        {
            // A code is technical: the same digits in every language.
            var (s, e) = (season.Value.ToString(CultureInfo.InvariantCulture), episode.Value.ToString(CultureInfo.InvariantCulture));
            code = AppStrings.Get("web.player.episode.code", Args(("season", s), ("episode", e)), $"S{s}:E{e}");
        }
        var name = First(summary?.Type == "episode" ? summary.Title : null, program.Subtitle);
        // Beside its code an untitled episode needs no "Episode N"; without a code that is what names it.
        return (code, code.Length > 0 ? EpisodeLabels.OwnTitle(episode, name) ?? "" : EpisodeLabels.Name(episode, name));
    }

    /// <summary>"S2:E6 · The Lighthouse". Empty for a movie. Consecutive episodes share a title; this tells them apart.</summary>
    public static string EpisodeLine(TvProgram program, TvProgramSummary? summary)
    {
        var (code, name) = Episode(program, summary);
        return code.Length > 0 && name.Length > 0 ? code + Separator + name : code + name;
    }

    public static OnNowText Describe(TvOnNowItem item, DateTimeOffset now)
    {
        var unlisted = item.Now?.Program.IsUnlisted == true;
        var program = unlisted ? null : item.Now?.Program;
        var summary = item.Now?.Summary;
        var next = item.Next == null || unlisted ? null : Heading(item.Next.Program, item.Next.Summary);
        if (program == null)
            return new()
            {
                Summary = summary,
                Unlisted = unlisted,
                Heading = unlisted ? AppStrings.Get("tv.guide.noListings", null, "No listings")
                    : AppStrings.Get("web.tv.onNow.reason.noProgram", null, "Nothing is on right now"),
                NextHeading = next,
            };
        var ended = now >= program.EndAt;
        var episode = EpisodeLine(program, summary);
        return new()
        {
            Program = program,
            Summary = summary,
            Heading = Heading(program, summary),
            // The year is in the heading, after the title.
            SecondLine = episode.Length > 0 ? episode
                : string.Join(Separator, (summary?.Genres.Take(2) ?? []).Append(First(summary?.ContentRating, program.Rating)).Where(fact => fact.Length > 0)),
            Ended = ended,
            Left = ended ? null : Left(TimeLeft(program.EndAt, now)),
            Progress = OnNowSchedule.Progress(program.StartAt, program.EndAt, now),
            NextHeading = next,
        };
    }

    /// <summary>
    /// A summary's overview, to read. One the server cut short stops in the middle of a word; it is taken back to the last
    /// whole word and ends in an ellipsis. The server does not say whether it cut: a text of the cut's length that does not end
    /// a sentence is taken for one.
    /// </summary>
    public static string Overview(string? overview)
    {
        var text = (overview ?? "").Trim();
        if (text.Length == 0 || text.EnumerateRunes().Count() < OverviewCut - OverviewCutBackoff || EndsASentence.IsMatch(text)) return text;
        var lastSpace = text.Length - 1;
        while (lastSpace >= 0 && !char.IsWhiteSpace(text[lastSpace])) lastSpace--;
        // A text without spaces (many scripts have none) keeps every character.
        var kept = lastSpace > text.Length / 2 ? text[..lastSpace] : text;
        return TrailingPunctuation.Replace(kept, "") + "\u2026";
    }

    /// <summary>"37m left".</summary>
    public static string Left(string time) => AppStrings.Get("web.tv.progress.timeLeft", Args(("time", time)), $"{time} left");

    /// <summary>How long a span runs: "1h 20m". At least a minute.</summary>
    public static string Length(DateTimeOffset start, DateTimeOffset end) => Minutes(Math.Max(1, (int)Math.Round((end - start).TotalMinutes, MidpointRounding.AwayFromZero)));

    /// <summary>The time until a program ends: "37m". Rounded up, so it never says zero while on air.</summary>
    public static string TimeLeft(DateTimeOffset end, DateTimeOffset now) => Minutes(Math.Max(1, (int)Math.Ceiling((end - now).TotalMinutes)));

    /// <summary>The same with seconds under a minute, for a caller whose clock is good to the second.</summary>
    public static string TimeLeftExact(DateTimeOffset end, DateTimeOffset now)
        => end - now >= TimeSpan.FromMinutes(1) ? TimeLeft(end, now) : Seconds(Math.Max(1, (int)Math.Ceiling((end - now).TotalSeconds)));

    /// <summary>How long each of some programs in a span runs on average: "3m", and "12s" under a minute.</summary>
    public static string AverageLength(DateTimeOffset start, DateTimeOffset end, int count)
    {
        var each = (end - start) / Math.Max(1, count);
        return each >= TimeSpan.FromMinutes(1) ? Minutes((int)Math.Round(each.TotalMinutes, MidpointRounding.AwayFromZero))
            : Seconds(Math.Max(1, (int)Math.Round(each.TotalSeconds, MidpointRounding.AwayFromZero)));
    }

    /// <summary>A title's own length, as the library gives it in minutes.</summary>
    public static string Runtime(int minutes) => Minutes(minutes);

    private static string Minutes(int minutes)
    {
        var (hours, rest) = Math.DivRem(minutes, 60);
        return hours > 0
            ? AppStrings.Get("web.common.format.runtime.hoursMinutes", Args(("hours", hours), ("minutes", rest)), $"{hours}h {rest}m")
            : AppStrings.Get("web.common.format.runtime.minutes", Args(("count", rest), ("count_text", rest)), $"{rest}m");
    }

    private static string Seconds(int seconds)
        => AppStrings.Get("web.tv.block.seconds", Args(("count", seconds), ("count_text", seconds)), $"{seconds}s");

    private static string First(params ReadOnlySpan<string?> candidates)
    {
        foreach (var candidate in candidates)
            if (!string.IsNullOrEmpty(candidate)) return candidate;
        return "";
    }

    private static Dictionary<string, object?> Args(params ReadOnlySpan<(string Name, object? Value)> values)
    {
        var arguments = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (name, value) in values) arguments[name] = value;
        return arguments;
    }
}
