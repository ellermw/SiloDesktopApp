using SiloPlayer.Core.Api;

namespace SiloPlayer.Core.Models.Tv;

/// <summary>
/// A list the TV answers carry, equal to another with the same members in the same order. It makes the records
/// below compare by what they say, so a view can keep what it drew when a re-read brings the same news. Treat it
/// as read-only once an answer is in.
/// </summary>
public sealed class TvList<T> : List<T>, IEquatable<TvList<T>>
{
    public TvList() { }
    public TvList(IEnumerable<T> items) : base(items) { }

    public bool Equals(TvList<T>? other) => ReferenceEquals(this, other) || (other != null && Count == other.Count && this.SequenceEqual(other));
    public override bool Equals(object? obj) => Equals(obj as TvList<T>);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (var item in this) hash.Add(item);
        return hash.ToHashCode();
    }
}

/// <summary><c>GET /api/v2/tv/capabilities</c>: whether live TV is on and the acting profile may use it.</summary>
public sealed record TvCapabilities
{
    public const string Available = "available";
    /// <summary>What a server without the TV routes is read as.</summary>
    public const string Unsupported = "unsupported";

    /// <summary><c>available</c>, <c>disabled</c>, <c>not_configured</c> or <c>unsupported</c>.</summary>
    public string State { get; init; } = Unsupported;
    public bool Allowed { get; init; }
    public TvList<string> SupportedModes { get; init => field = value ?? []; } = [];
    public bool HomeRows { get; init; }
    public string? Revision { get; init; }

    /// <summary>The one rule for showing Live at all.</summary>
    public bool IsAvailable => State == Available && Allowed;
}

/// <summary>A channel as the acting profile sees it. Its id is its identity: numbers and names repeat.</summary>
public sealed record TvChannel
{
    public string Id { get; init; } = "";
    public string? Number { get; init; }
    public string Name { get; init => field = value ?? ""; } = "";
    public string? Callsign { get; init; }
    /// <summary><c>scheduled</c> or <c>live</c>.</summary>
    public string Mode { get; init; } = "";
    public string? ContentRating { get; init; }
    public string? Group { get; init; }
    /// <summary>A name from the server's fixed list. One this build does not know reads as none.</summary>
    public string? Color { get; init; }
    public string? LogoUrl { get; init; }
    /// <summary><c>light</c> or <c>dark</c>: the tone of the logo's art, when the server knows it.</summary>
    public string? LogoTone { get; init; }
    /// <summary>Any value means nobody can play the channel now (<c>unsupported</c> today).</summary>
    public string? Unplayable { get; init; }
    public bool Favorite { get; init; }
    /// <summary>False for a channel the profile hid from its lists; it still tunes.</summary>
    public bool Listed { get; init; } = true;
    /// <summary>What a search found the channel by; absent outside a search.</summary>
    public TvSearchMatch? Matched { get; init; }
}

/// <summary>What a search found a channel by: its own name, the program on now, or one that has not begun.</summary>
public sealed record TvSearchMatch
{
    /// <summary><c>channel</c>, <c>program</c> or <c>upcoming</c>.</summary>
    public string By { get; init; } = "";
    public string? ProgramTitle { get; init; }
    public string? ProgramId { get; init; }
    public DateTimeOffset? ProgramStartAt { get; init; }
    public DateTimeOffset? ProgramEndAt { get; init; }
}

public sealed record TvProgramCredit
{
    public string Role { get; init; } = "";
    public string Name { get; init; } = "";
}

/// <summary>One airing: the same show at another time is another program with another id.</summary>
public sealed record TvProgram
{
    public string Id { get; init; } = "";
    public string ChannelId { get; init; } = "";
    public DateTimeOffset StartAt { get; init; }
    public DateTimeOffset EndAt { get; init; }
    public string Title { get; init => field = value ?? ""; } = "";
    public string? Subtitle { get; init; }
    public int? SeasonNumber { get; init; }
    public int? EpisodeNumber { get; init; }
    public string? Rating { get; init; }
    public int? Year { get; init; }
    public TvList<string> Categories { get; init => field = value ?? []; } = [];
    public bool IsLive { get; init; }
    public bool IsNew { get; init; }
    public bool IsPremiere { get; init; }
    public string? StarRating { get; init; }
    public string? Kind { get; init; }
    /// <summary><c>none</c> for time no guide listing covers: the title is only the channel's name again.</summary>
    public string? Listing { get; init; }
    public string? ImageUrl { get; init; }
    /// <summary>The library item the slot plays.</summary>
    public string? MediaItemId { get; init; }
    public string? Description { get; init; }
    public TvList<TvProgramCredit>? Credits { get; init; }

    public bool IsUnlisted => Listing == "none";
}

/// <summary>What the catalog shows the profile of the item a program plays, in the profile's metadata language.</summary>
public sealed record TvProgramSummary
{
    public string MediaItemId { get; init; } = "";
    /// <summary><c>movie</c> or <c>episode</c>.</summary>
    public string Type { get; init; } = "";
    public string? Title { get; init; }
    public TvList<string> Genres { get; init => field = value ?? []; } = [];
    public string? SeriesId { get; init; }
    public string? SeriesTitle { get; init; }
    public int? SeasonNumber { get; init; }
    public int? EpisodeNumber { get; init; }
    public int? Year { get; init; }
    public int? Runtime { get; init; }
    public string? ContentRating { get; init; }
    public string? Overview { get; init; }
    public string? BackdropUrl { get; init; }
    public string? BackdropThumbhash { get; init; }
    public bool BackdropIsEpisodeStill { get; init; }
    public string? PosterUrl { get; init; }
    public string? PosterThumbhash { get; init; }
    public string? LogoUrl { get; init; }
}

/// <summary>A program with its summary, when the catalog gave one.</summary>
public sealed record TvOnNowProgram
{
    public TvProgram Program { get; init => field = value ?? new(); } = new();
    public TvProgramSummary? Summary { get; init; }
}

/// <summary>What one channel shows at the instant of the read, and what follows.</summary>
public sealed record TvOnNowItem
{
    public TvChannel Channel { get; init => field = value ?? new(); } = new();
    public TvOnNowProgram? Now { get; init; }
    public string? Reason { get; init; }
    public TvOnNowProgram? Next { get; init; }
    /// <summary>Only in an answer that was asked for it; its first entry is <see cref="Next"/>.</summary>
    public TvList<TvOnNowProgram>? Upcoming { get; init; }

    /// <summary>The programs after the one on air, as far as the answer lists them.</summary>
    public IReadOnlyList<TvOnNowProgram> Following => Upcoming ?? (Next == null ? [] : (IReadOnlyList<TvOnNowProgram>)[Next]);
}

/// <summary>Where a page sits in its list, and the list's length.</summary>
public sealed record TvListPosition
{
    public int Offset { get; init; }
    public int Total { get; init; }
    public string? PreviousCursor { get; init; }
}

/// <summary>One page of On Now.</summary>
public sealed record TvOnNowPage
{
    public TvList<TvOnNowItem> Items { get; init => field = value ?? []; } = [];
    public ApiPageInfo? Page { get; init; }
    public TvListPosition? Position { get; init; }
    public string? LineupRevision { get; init; }
    public DateTimeOffset ServerTime { get; init; }
    public string? SearchRevision { get; init; }
    public bool SearchPartial { get; init; }
}

/// <summary>One page of the profile's channels.</summary>
public sealed record TvChannelPage
{
    public TvList<TvChannel> Items { get; init => field = value ?? []; } = [];
    public ApiPageInfo? Page { get; init; }
    public TvListPosition? Position { get; init; }
    public string? LineupRevision { get; init; }
    public string? SearchRevision { get; init; }
    public bool SearchPartial { get; init; }
}

public sealed record TvCollection
{
    public string Id { get; init; } = "";
    public string Name { get; init => field = value ?? ""; } = "";
    /// <summary>The channels of it the profile sees. <c>channel_ids</c> is empty for a synced collection, so count by this.</summary>
    public int ChannelCount { get; init; }
    public bool Hidden { get; init; }
}

public sealed record TvCollectionList
{
    public TvList<TvCollection> Items { get; init => field = value ?? []; } = [];
    /// <summary>How many listed channels no collection the profile is shown holds.</summary>
    public int UncollectedCount { get; init; }
    public string? LineupRevision { get; init; }
}

public sealed record TvGroup
{
    public string Name { get; init => field = value ?? ""; } = "";
    public int ChannelCount { get; init; }
}

/// <summary>One page of the lineup's groups, or every page joined (<c>TvGroups.LoadAsync</c>).</summary>
public sealed record TvGroupList
{
    public TvList<TvGroup> Items { get; init => field = value ?? []; } = [];
    public ApiPageInfo? Page { get; init; }
    public string? LineupRevision { get; init; }
}

/// <summary>A run of short programs the guide shows as one entry, with a count and no title.</summary>
public sealed record TvGuideRun
{
    public DateTimeOffset StartAt { get; init; }
    public DateTimeOffset EndAt { get; init; }
    public int ProgramCount { get; init; }
}

/// <summary>A stretch of one channel's time. A status this build does not know is drawn as nothing scheduled.</summary>
public sealed record TvGuideCell
{
    public DateTimeOffset StartAt { get; init; }
    public DateTimeOffset EndAt { get; init; }
    /// <summary><c>program</c>, <c>block</c> or <c>unavailable</c>.</summary>
    public string Status { get; init; } = "";
    public TvProgram? Program { get; init; }
    public TvGuideRun? Block { get; init; }
    public string? Reason { get; init; }
}

public sealed record TvGuideRow
{
    public TvChannel Channel { get; init => field = value ?? new(); } = new();
    public TvList<TvGuideCell> Cells { get; init => field = value ?? []; } = [];
}

/// <summary>One page of the guide: rows of channels over one window of time.</summary>
public sealed record TvGuidePage
{
    public TvList<TvGuideRow> Items { get; init => field = value ?? []; } = [];
    public ApiPageInfo? Page { get; init; }
    public TvListPosition? Position { get; init; }
    public string? LineupRevision { get; init; }
    /// <summary>The window the page covers; it ends before the one asked for when the page was cut short in time.</summary>
    public DateTimeOffset Start { get; init; }
    public DateTimeOffset End { get; init; }
    public DateTimeOffset ServerTime { get; init; }
    /// <summary>By <see cref="TvProgram.MediaItemId"/>.</summary>
    public Dictionary<string, TvProgramSummary> Summaries { get; init => field = value ?? []; } = [];
    public string? SearchRevision { get; init; }
    public bool SearchPartial { get; init; }
}
