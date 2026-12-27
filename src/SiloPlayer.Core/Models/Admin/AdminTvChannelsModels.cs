using System.Text.Json;
using System.Text.Json.Serialization;

namespace SiloPlayer.Core.Models.Admin;

// Read models of the administrator's Channels page (official Silo Server cd3a4e46d, contracts/api/v2/openapi.json). Only the
// members the page uses are declared; a member a server leaves out stays at its default.

/// <summary>GET /api/v2/admin/tv/settings: what decides whether viewers see the channels at all.</summary>
public sealed record AdminTvListSettings
{
    public bool Enabled { get; init; }
    public bool LiveEnabled { get; init; }
}

/// <summary>One channel of the administrator's list, with the validator its next write needs.</summary>
public sealed record AdminTvListChannel
{
    public string Id { get; init; } = "";
    public string Etag { get; init; } = "";
    public string Name { get; init; } = "";
    public string? Number { get; init; }
    public string? Callsign { get; init; }
    public string? Color { get; init; }
    public string? ContentRating { get; init; }
    public bool Enabled { get; init; }
    public string? LogoUrl { get; init; }
    /// <summary>Set for a channel of a live source; null for a virtual one.</summary>
    public AdminTvListLive? Live { get; init; }
    /// <summary>What a virtual channel plays. The list only needs to know whether there is one: <see cref="HasRule"/>.</summary>
    public JsonElement? ScheduleRule { get; init; }
    public AdminTvListSchedule? Schedule { get; init; }
    public IReadOnlyList<string>? CollectionIds { get; init; }
    public bool SharesNumber { get; init; }

    [JsonIgnore] public bool HasRule => ScheduleRule is { ValueKind: JsonValueKind.Object };
    [JsonIgnore] public IReadOnlyList<string> Collections => CollectionIds ?? [];
}

public sealed record AdminTvListLive
{
    public AdminTvListLiveSource Source { get; init; } = new();
    /// <summary>False once the source stops listing the channel.</summary>
    public bool Present { get; init; }
    public bool NumberOverridden { get; init; }
    public bool NameOverridden { get; init; }
    public string? SourceGroup { get; init; }
    public string? SourceLogoUrl { get; init; }
}

public sealed record AdminTvListLiveSource
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public bool Enabled { get; init; }
}

public sealed record AdminTvListSchedule
{
    public DateTimeOffset? BuiltAt { get; init; }
    public long? CandidateCount { get; init; }
    public DateTimeOffset? HorizonAt { get; init; }
}

/// <summary>The counts every page of the list carries, of the same moment as its rows.</summary>
public sealed record AdminTvListCounts
{
    // Recovery must distinguish an explicit zero from a missing count.
    internal long? ReportedMatching { get; private init; }
    public long Matching { get => ReportedMatching ?? 0; init => ReportedMatching = value; }
    public long Total { get; init; }
    public long Enabled { get; init; }
    public long Available { get; init; }
}

/// <summary>One page of the list as the server filters, orders and counts it.</summary>
public sealed record AdminTvListPage(IReadOnlyList<AdminTvListChannel> Items, string? NextCursor, AdminTvListCounts Counts);

/// <summary>A live source, as far as the list names it and says that it keeps failing.</summary>
public sealed record AdminTvListSource
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public bool Enabled { get; init; }
    public string Status { get; init; } = "";
    public DateTimeOffset? LastSuccessAt { get; init; }
    public long? ConsecutiveFailures { get; init; }
    public DateTimeOffset? NextRetryAt { get; init; }

    /// <summary>
    /// WebUI <c>sourceAttention</c> "failing". One failure does not count while the server tries again by itself; a source that is off is not read.
    /// </summary>
    [JsonIgnore] public bool IsFailing => Enabled && Status == "failed" && ((ConsecutiveFailures ?? 2) >= 2 || NextRetryAt == null);
}

/// <summary>A channel collection. The list asks for summaries; the channel ids are filled only by the read of one collection.</summary>
public sealed record AdminTvListCollection
{
    public string Id { get; init; } = "";
    public string Etag { get; init; } = "";
    public string Name { get; init; } = "";
    public IReadOnlyList<string>? ChannelIds { get; init; }
    public IReadOnlyList<AdminTvSyncedGroup>? Groups { get; init; }
}

public sealed record AdminTvListGroup
{
    public string Name { get; init; } = "";
}

/// <summary>The next free channel number.</summary>
public sealed record AdminTvListNumbers
{
    public string? NextNumber { get; init; }
}

public sealed record AdminTvListIds
{
    public IReadOnlyList<string> Ids { get; init; } = [];
    /// <summary>How many channels the filter keeps in all: more than <see cref="Ids"/> holds when the limit cut them.</summary>
    public long Matching { get; init; }
}

/// <summary>A channel as a write answers it, with what rebuilding its schedule found.</summary>
public sealed record AdminTvListWritten
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public IReadOnlyList<string>? Warnings { get; init; }
}

/// <summary>What a switch of everything a filter keeps did.</summary>
public sealed record AdminTvListSwitched
{
    public long Matched { get; init; }
    public long Changed { get; init; }
    public long Failed { get; init; }
    public IReadOnlyList<AdminTvListSwitchFailure>? Failures { get; init; }
    public IReadOnlyList<string>? Warnings { get; init; }
}

public sealed record AdminTvListSwitchFailure
{
    public long Count { get; init; }
    public string Reason { get; init; } = "";
    public string? SourceId { get; init; }
}

public sealed record AdminTvListDeleted
{
    public long Matched { get; init; }
    public long Deleted { get; init; }
    public long Failed { get; init; }
}

/// <summary>One channel whose number a move changes: one of those moved, or one that makes room.</summary>
public sealed record AdminTvNumberChange
{
    public string ChannelId { get; init; } = "";
    public string Name { get; init; } = "";
    public string From { get; init; } = "";
    public string To { get; init; } = "";
    public bool Placed { get; init; }
    public bool FollowedSource { get; init; }
    public bool FollowsSource { get; init; }
}

/// <summary>The changes of a numbering, and the plan that names them while nothing is written.</summary>
public sealed record AdminTvNumbering
{
    public bool Written { get; init; }
    public IReadOnlyList<AdminTvNumberChange> Changes { get; init; } = [];
    public string? Plan { get; init; }
}

/// <summary>GET /api/v2/admin/tv/streams, as far as it says who is watching what.</summary>
public sealed record AdminTvListStreams
{
    public IReadOnlyList<AdminTvListViewer> Viewers { get; init; } = [];
}

public sealed record AdminTvListViewer
{
    public string ChannelId { get; init; } = "";
    public string State { get; init; } = "";
}

/// <summary>What the latest switch of a whole filtered list did, as the activity log has it.</summary>
public sealed record AdminTvLastSwitch(DateTimeOffset At, bool Enabled, long Changed, long Failed);

/// <summary>GET /api/v2/tv/on-now, as far as the list names what is on.</summary>
public sealed record AdminTvOnNow
{
    public DateTimeOffset ServerTime { get; init; }
    public IReadOnlyList<AdminTvOnNowItem> Items { get; init; } = [];
    public SiloPlayer.Core.Api.ApiPageInfo? Page { get; init; }
}

public sealed record AdminTvOnNowItem
{
    public AdminTvOnNowChannel Channel { get; init; } = new();
    public AdminTvOnNowSlot? Now { get; init; }
    public AdminTvOnNowSlot? Next { get; init; }
}

public sealed record AdminTvOnNowChannel
{
    public string Id { get; init; } = "";
}

public sealed record AdminTvOnNowSlot
{
    public AdminTvOnNowProgram Program { get; init; } = new();
    public AdminTvOnNowSummary? Summary { get; init; }
}

public sealed record AdminTvOnNowProgram
{
    public string Title { get; init; } = "";
    public DateTimeOffset StartAt { get; init; }
    public DateTimeOffset EndAt { get; init; }
    public int? Year { get; init; }
}

public sealed record AdminTvOnNowSummary
{
    public string? SeriesTitle { get; init; }
    public string? Title { get; init; }
    public int? Year { get; init; }
}
