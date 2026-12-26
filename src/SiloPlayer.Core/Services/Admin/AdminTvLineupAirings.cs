using System.Globalization;
using System.Text.RegularExpressions;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Admin;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>What is on a channel now, and how far through it is, from 0 to 1.</summary>
public sealed record AdminTvAiring(string Title, double Progress);

/// <summary>The one read of what is on for a page of the list: a window of the viewer's lineup.</summary>
public sealed partial record AdminTvAiringQuery(string? CollectionId, string? Search, string? FromNumber)
{
    /// <summary>A viewer's search takes fewer terms than the administrator's.</summary>
    private const int MaxTerms = 8;

    /// <summary>The read for a page, or null when nothing on it can be on: the feature is off, or no channel of the page is available.</summary>
    public static AdminTvAiringQuery? For(IReadOnlyList<AdminTvListChannel> rows, AdminTvListSettings? settings, AdminTvChannelFilter filter, AdminTvChannelSort sort)
    {
        if (settings is not { Enabled: true }) return null;
        var first = rows.FirstOrDefault(row => row.Enabled
            && (row.Live == null || (settings.LiveEnabled && row.Live.Present && row.Live.Source.Enabled)));
        if (first == null) return null;
        if (filter.CollectionId != null) return new(filter.CollectionId, null, null);
        if (filter.Q != null && filter.Q.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length <= MaxTerms) return new(null, filter.Q, null);
        // The window starts at the page's first channel, where the page is in the lineup's order.
        return new(null, null, sort == AdminTvChannelSort.Number && first.Number != null && LineupNumber().IsMatch(first.Number) ? first.Number : null);
    }

    internal IEnumerable<KeyValuePair<string, string>> ToQuery()
    {
        if (CollectionId != null) yield return new("collection_id", CollectionId);
        else if (Search != null) yield return new("q", Search);
        else if (FromNumber != null) yield return new("from_number", FromNumber);
    }

    [GeneratedRegex(@"^[0-9]{1,6}([.-][0-9]{1,4})?\z", RegexOptions.CultureInvariant)]
    private static partial Regex LineupNumber();
}

/// <summary>
/// What is on the channels of a page (WebUI <c>useLineupPrograms</c>). The list includes channels the viewer's lineup does not hold, so they are
/// joined by id alone, and "nothing is on" is said only where the window surely holds the whole page.
/// </summary>
public sealed class AdminTvLineupAirings
{
    private readonly Dictionary<string, AdminTvAiring> _airings;
    private readonly bool _more;

    private AdminTvLineupAirings(Dictionary<string, AdminTvAiring> airings, bool more) { _airings = airings; _more = more; }

    public static AdminTvLineupAirings From(AdminTvOnNow answer)
    {
        var airings = new Dictionary<string, AdminTvAiring>(StringComparer.Ordinal);
        foreach (var item in answer.Items)
            if (PlayingAt(item, answer.ServerTime) is { } slot)
                airings[item.Channel.Id] = new(Heading(slot), Progress(slot.Program.StartAt, slot.Program.EndAt, answer.ServerTime));
        return new(airings, answer.Page is { HasMore: true });
    }

    /// <summary>
    /// What is on <paramref name="channelId"/>. <c>Known</c> is false where nothing can be said, and the airing is null when nothing is on.
    /// </summary>
    public (bool Known, AdminTvAiring? Airing) Of(string channelId, AdminTvAiringQuery query, AdminTvChannelFilter filter)
    {
        if (_airings.TryGetValue(channelId, out var airing)) return (true, airing);
        // The channels no switch keeps out are the lineup itself, so that filter leaves its order.
        var inOrder = query.FromNumber != null && filter with { Available = false } == new AdminTvChannelFilter();
        // A viewer's search does not find all that the administrator's does.
        return (filter.Q == null && (inOrder || !_more), null);
    }

    /// <summary>WebUI <c>playingAt</c>: an item is for the instant it was read, and its programs carry their own times.</summary>
    private static AdminTvOnNowSlot? PlayingAt(AdminTvOnNowItem item, DateTimeOffset at) =>
        new[] { item.Now, item.Next }.FirstOrDefault(slot => slot != null && slot.Program.EndAt > at && slot.Program.StartAt <= at);

    /// <summary>WebUI <c>programHeading</c>: the series of an episode, else the title, with its year.</summary>
    private static string Heading(AdminTvOnNowSlot slot)
    {
        var title = First(slot.Summary?.SeriesTitle, slot.Summary?.Title, slot.Program.Title);
        if ((slot.Summary?.Year ?? slot.Program.Year) is not { } year || year <= 0) return title;
        var text = year.ToString(CultureInfo.InvariantCulture);
        if (Regex.IsMatch(title, @"\(\s*" + text + @"\s*\)\s*$", RegexOptions.CultureInvariant)) return title;
        return AppStrings.Get("web.tv.program.titleYear", new Dictionary<string, object?> { ["title"] = title, ["year"] = text }, $"{title} ({text})");

        static string First(params string?[] values) => values.FirstOrDefault(value => !string.IsNullOrEmpty(value)) ?? "";
    }

    private static double Progress(DateTimeOffset start, DateTimeOffset end, DateTimeOffset at) =>
        end > start ? Math.Clamp((at - start) / (end - start), 0, 1) : 0;
}
