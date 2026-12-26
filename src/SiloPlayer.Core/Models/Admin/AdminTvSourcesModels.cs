using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace SiloPlayer.Core.Models.Admin;

/// <summary>
/// A channel source or a guide source, as far as the two are alike (official <c>AdminTVSource</c>, <c>AdminTVGuideSource</c>, silo-server
/// cd3a4e46d). It never holds an address: a stored one is only said to be present, with its host.
/// </summary>
public abstract record AdminTvAnySource
{
    public required string Id { get; init; }
    public required string Etag { get; init; }
    public required string Name { get; init; }
    public bool Enabled { get; init; }
    public bool ConfigPresent { get; init; }
    /// <summary>Scheme, host and port of the stored address. Absent for a file.</summary>
    public string? AddressOrigin { get; init; }
    /// <summary>The file it is read from, by its path in the server's import folder.</summary>
    public string? AddressFile { get; init; }
    public long RefreshIntervalSeconds { get; init; }
    /// <summary><c>never_refreshed</c>, <c>ok</c>, <c>failed</c> or <c>held</c>.</summary>
    public string Status { get; init; } = "never_refreshed";
    public string? StatusCode { get; init; }
    /// <summary>The file the last refresh did not find.</summary>
    public string? MissingFile { get; init; }
    public DateTimeOffset? LastRefreshAt { get; init; }
    public DateTimeOffset? LastSuccessAt { get; init; }
    public DateTimeOffset? NextRetryAt { get; init; }
    public DateTimeOffset? FailingSince { get; init; }
    public long? ConsecutiveFailures { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }
    public long ChannelCount { get; init; }

    /// <summary>The record as the server sent it, for a part of the page that reads it by itself.</summary>
    [JsonIgnore] public JsonObject Raw { get; internal init; } = new();
    [JsonIgnore] public bool IsFailed => Status == "failed";
    [JsonIgnore] public bool IsHeld => Status == "held";
    [JsonIgnore] public bool IsNeverRefreshed => Status == "never_refreshed";

    // A record prints its members: these hold what an address may show.
    public sealed override string ToString() => GetType().Name + " " + Id;
}

/// <summary>A tuner or a playlist that channels come from.</summary>
public sealed record AdminTvSourceRecord : AdminTvAnySource
{
    public string Kind { get; init; } = "playlist";
    public long StreamLimit { get; init; }
    /// <summary><c>source</c>, <c>ignore</c> or <c>list_order</c>.</summary>
    public string NumberMode { get; init; } = "source";
    public long NumberStart { get; init; } = 1;
    /// <summary><c>off</c>, <c>on</c> or <c>groups</c>.</summary>
    public string NewChannels { get; init; } = "off";
    public List<string>? FollowedGroups { get; init; }
    public long RemoveUnlistedAfterDays { get; init; }
    public bool ChangesHeavily { get; init; }
    public bool InferProgramKinds { get; init; }
    public long EnabledCount { get; init; }
    public long PresentCount { get; init; }
    public long PresentEnabledCount { get; init; }
    public long MappedCount { get; init; }
    public long RemovalDueCount { get; init; }
    public bool RemovalStalled { get; init; }
    /// <summary>Only in the answer to a write: the channels it enabled.</summary>
    public long? TurnedOn { get; init; }
    public AdminTvSourceHeldRead? Held { get; init; }

    [JsonIgnore] public bool IsTuner => Kind == "tuner";
}

public sealed record AdminTvSourceHeldRead
{
    public long Absent { get; init; }
    public long Listed { get; init; }
    public long New { get; init; }
    public DateTimeOffset Since { get; init; }
}

/// <summary>An XMLTV guide that programs come from.</summary>
public sealed record AdminTvGuideSourceRecord : AdminTvAnySource
{
    public long ProgramCount { get; init; }
    public long? ChannelsGained { get; init; }
    public long? ChannelsLost { get; init; }
    public AdminTvGuideSourceHeldRead? Held { get; init; }
}

public sealed record AdminTvGuideSourceHeldRead
{
    public long Channels { get; init; }
    public long Programs { get; init; }
    public DateTimeOffset Since { get; init; }
}

/// <summary>What these pages need of the Live settings.</summary>
public sealed record AdminTvSourcesSettings
{
    public bool Enabled { get; init; }
    public bool LiveEnabled { get; init; }
    /// <summary>The server's folder for playlist and guide files; absent when it has none.</summary>
    public string? ImportDir { get; init; }
    [JsonIgnore] public bool IsLiveOn => Enabled && LiveEnabled;
}

/// <summary>Why entries of a document are not channels, counted.</summary>
public sealed record AdminTvSourcesRejected
{
    public string Reason { get; init; } = "";
    public long Count { get; init; }
}

/// <summary>What a test of a source found. A failure is a code; the server never sends an error's text.</summary>
public sealed record AdminTvSourcesTestResult
{
    public bool Ok { get; init; }
    public string? Failure { get; init; }
    public long ChannelCount { get; init; }
    public long Capacity { get; init; }
    public string? Model { get; init; }
    public List<AdminTvSourcesRejected>? Rejected { get; init; }
}

/// <summary>A tuner that answered on the server's network.</summary>
public sealed record AdminTvSourcesTuner
{
    public required string DeviceId { get; init; }
    public string? Model { get; init; }
    public long TunerCount { get; init; }
    /// <summary>The source it is already used by.</summary>
    public string? SourceId { get; init; }
}

/// <summary>A refresh of a source or a guide source.</summary>
public sealed record AdminTvSourcesJob
{
    public required string Id { get; init; }
    public string Kind { get; init; } = "";
    /// <summary><c>queued</c>, <c>running</c>, <c>succeeded</c> or <c>failed</c>.</summary>
    public string State { get; init; } = "";
    public bool Forced { get; init; }
    public string? Failure { get; init; }
    public AdminTvSourcesJobHeld? Held { get; init; }
    public AdminTvSourcesJobRefresh? Refresh { get; init; }
    public AdminTvSourcesJobPublish? Publish { get; init; }
    [JsonIgnore] public bool IsRunning => State is "queued" or "running";
}

public sealed record AdminTvSourcesJobHeld
{
    public string? Code { get; init; }
    public long From { get; init; }
    public long To { get; init; }
    public long? Absent { get; init; }
    public long? New { get; init; }
    public long? FromPrograms { get; init; }
    public long? ToPrograms { get; init; }
}

public sealed record AdminTvSourcesJobRefresh
{
    public long Added { get; init; }
    public long Updated { get; init; }
    public long Unchanged { get; init; }
    public long Absent { get; init; }
    public long Removed { get; init; }
    public List<AdminTvSourcesRejected>? Rejected { get; init; }
}

public sealed record AdminTvSourcesJobPublish
{
    public long Channels { get; init; }
    public long Programs { get; init; }
    public long Capped { get; init; }
}

/// <summary>What is open on the server now, and who watches it.</summary>
public sealed record AdminTvSourcesStreams
{
    public List<AdminTvSourcesIngest> Ingests { get; init; } = [];
    public List<AdminTvSourcesResting> Resting { get; init; } = [];
    public List<AdminTvSourcesViewer> Viewers { get; init; } = [];
    public long ScratchBytes { get; init; }
    public long ScratchBudgetBytes { get; init; }
}

/// <summary>One stream of a channel. Every viewer of the channel shares it, and it is streams that a source's limit counts.</summary>
public sealed record AdminTvSourcesIngest
{
    public required string Id { get; init; }
    public string ChannelId { get; init; } = "";
    public string SourceId { get; init; } = "";
    /// <summary><c>starting</c>, <c>ready</c>, <c>reconnecting</c>, <c>grace</c> or <c>ended</c>.</summary>
    public string State { get; init; } = "";
    public long? Height { get; init; }
    public bool Interlaced { get; init; }
    public string? VideoCodec { get; init; }
    public string? AudioCodec { get; init; }
    public bool Transcoding { get; init; }
    public bool StopsFirst { get; init; }
}

public sealed record AdminTvSourcesViewer
{
    public string SessionId { get; init; } = "";
    public string? IngestId { get; init; }
    public string ChannelId { get; init; } = "";
    public string? ChannelName { get; init; }
    public string UserId { get; init; } = "";
    public string State { get; init; } = "";
    /// <summary><c>reserved</c> or <c>conditional</c>.</summary>
    public string? StreamKind { get; init; }
    public long? StreamPriority { get; init; }
}

/// <summary>A channel left alone for a while after a failure.</summary>
public sealed record AdminTvSourcesResting
{
    public string ChannelId { get; init; } = "";
    public string SourceId { get; init; } = "";
    public string Reason { get; init; } = "";
    public string? Output { get; init; }
    public DateTimeOffset Until { get; init; }
}

public sealed record AdminTvSourcesGroup
{
    /// <summary>Empty for the channels in no group.</summary>
    public string Name { get; init; } = "";
    public long ChannelCount { get; init; }
    public long PresentCount { get; init; }
    public long EnabledCount { get; init; }
}

public sealed record AdminTvSourcesGuideChannel
{
    public required string Key { get; init; }
    public List<string>? DisplayNames { get; init; }
}

public sealed record AdminTvSourcesPerformance
{
    public List<AdminTvSourcesPlayed> Channels { get; init; } = [];
}

/// <summary>How one channel has arrived and played in the last days.</summary>
public sealed record AdminTvSourcesPlayed
{
    public required string ChannelId { get; init; }
    public string ChannelName { get; init; } = "";
    public string? ChannelNumber { get; init; }
    public string SourceName { get; init; } = "";
    public long CountedSessions { get; init; }
    public double CountedWatchedSeconds { get; init; }
    public long StallCount { get; init; }
    public long StalledMs { get; init; }
    public double? GapSeconds { get; init; }
    public long AutomaticDelaySeconds { get; init; }
    public long? FixedDelaySeconds { get; init; }
}

/// <summary>Who may watch a source, before profile and rating rules.</summary>
public sealed record AdminTvSourcesReach
{
    public string Mode { get; init; } = "everyone";
    public long Channels { get; init; }
    public List<AdminTvSourcesReachItem> Items { get; init; } = [];
    public SiloPlayer.Core.Api.ApiPageInfo? Page { get; init; }
}

public sealed record AdminTvSourcesReachItem
{
    public required AdminTvSourcesReachSubject Subject { get; init; }
    public List<AdminTvSourcesReachTarget> Via { get; init; } = [];
    public bool Whole { get; init; }
}

public sealed record AdminTvSourcesReachSubject
{
    public string Kind { get; init; } = "";
    public string Name { get; init; } = "";
    public string? UserName { get; init; }
    public bool Child { get; init; }
}

public sealed record AdminTvSourcesReachTarget
{
    public string Kind { get; init; } = "";
    public string? SourceId { get; init; }
    public string? CollectionId { get; init; }
    public string? Group { get; init; }
}
