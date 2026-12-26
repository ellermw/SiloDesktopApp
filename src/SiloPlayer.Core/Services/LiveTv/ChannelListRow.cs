using SiloPlayer.Core.Models.Tv;
using SiloPlayer.Core.Services.Tv;

namespace SiloPlayer.Core.Services.LiveTv;

/// <summary>
/// What one row of the player's channel list says (WebUI <c>ChannelTrayRow.tsx</c>), worked out once for a moment. Its first
/// line is the channel, its second the program on air, a later one the search found, or that there is nothing to say.
/// </summary>
public sealed record ChannelListRow
{
    /// <summary>Empty for a channel without one; its column is there all the same.</summary>
    public string Number { get; init; } = "";
    public string Name { get; init; } = "";
    public bool Favorite { get; init; }
    /// <summary>The channel that plays.</summary>
    public bool Current { get; init; }
    /// <summary>Nobody can play it: it is grey, and a mark stands where the time left would.</summary>
    public bool Unplayable { get; init; }

    /// <summary>The program on air, its year with it; null when the second line says something else.</summary>
    public string? Program { get; init; }
    public LiveMark Mark { get; init; }
    /// <summary>How far through the program the channel is, 0 to 1.</summary>
    public double Progress { get; init; }
    /// <summary>When the program ends, to count down to; null when nothing is counted.</summary>
    public DateTimeOffset? EndsAt { get; init; }
    /// <summary>"37m left", by the second in the last minute; empty when nothing is counted.</summary>
    public string Left { get; init; } = "";

    /// <summary>The later program a search found the channel by, and when it is on. The row opens the guide there.</summary>
    public string? LaterTitle { get; init; }
    public string LaterTime { get; init; } = "";

    /// <summary>In ash instead of a program: no listings, or nothing scheduled.</summary>
    public string Nothing { get; init; } = "";

    /// <summary>What the row is called where its own text does not say it: that it opens the guide.</summary>
    public string? Label { get; init; }

    /// <summary>The program the channel was found by, when it has not begun: what is on now does not say why it is listed.</summary>
    public static (string Title, DateTimeOffset StartAt)? Later(TvChannel channel, DateTimeOffset now)
        => channel.Matched is { By: "upcoming", ProgramTitle: { Length: > 0 } title, ProgramStartAt: { } start, ProgramEndAt: not null } && start > now
            ? (title, start) : null;

    /// <param name="now">The server's time.</param>
    /// <param name="unplayable">What this session learned stands over the server's word: <see cref="LiveChannelFindings.IsUnplayable"/>.</param>
    /// <param name="showsInGuide">There is a guide to open at a later program.</param>
    public static ChannelListRow Of(TvOnNowItem item, DateTimeOffset now, LiveTimeText times, bool current, bool unplayable, bool showsInGuide)
    {
        var channel = item.Channel;
        var row = new ChannelListRow
        {
            Number = channel.Number ?? "",
            Name = channel.Name,
            Favorite = channel.Favorite,
            Current = current,
            Unplayable = unplayable,
        };
        if (Later(channel, now) is { } later)
        {
            var time = times.Upcoming(later.StartAt, now);
            return row with
            {
                LaterTitle = later.Title,
                LaterTime = time,
                Label = !showsInGuide ? null : LiveProgramText.ChannelName(channel) + LiveProgramText.Separator
                    + LiveStrings.Get("web.tv.search.showInGuide", $"Show {later.Title} in the guide, {time}", ("title", later.Title), ("time", time)),
            };
        }
        // Between reads the row is stepped on by the clock: a program that has ended gives way to the next.
        var slot = OnNowSchedule.At(item, now).Now;
        if (slot?.Program is not { IsUnlisted: false } program)
            return row with
            {
                Nothing = slot != null ? LiveStrings.Get("tv.guide.noListings", "No listings") : LiveStrings.Get("web.tv.cell.unavailable", "Nothing scheduled"),
            };
        return row with
        {
            Program = LiveProgramText.Heading(program, slot.Summary),
            Mark = LiveMarks.Of(program, onNow: true),
            Progress = OnNowSchedule.Progress(program.StartAt, program.EndAt, now),
            EndsAt = unplayable ? null : program.EndAt,
            Left = unplayable ? "" : LiveProgramText.Left(LiveProgramText.TimeLeftExact(program.EndAt, now)),
        };
    }
}
