using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace SiloPlayer.Core.Models.Admin;

// Read models of the channels a live source lists (official Silo Server cd3a4e46d, contracts/api/v2/openapi.json). Only the members the section
// uses are declared; a member a server leaves out stays at its default.

/// <summary>One channel of a source, with the validator its next write needs.</summary>
public sealed record AdminTvSourceChannel
{
    public string ChannelId { get; init; } = "";
    public string Etag { get; init; } = "";
    public string Name { get; init; } = "";
    public string? Number { get; init; }
    public bool Enabled { get; init; }
    /// <summary>False once the source stops listing the channel.</summary>
    public bool Present { get; init; } = true;
    /// <summary>How long until a channel the source no longer lists is removed; null for one listed now.</summary>
    public long? RemovalInSeconds { get; init; }
    public string? SourceGroup { get; init; }
    public string? SourceName { get; init; }
    public string? SourceNumber { get; init; }
    public string? GuideId { get; init; }
    public string? LogoUrl { get; init; }
    public string? ProgramKind { get; init; }
    public string? UnsupportedReason { get; init; }
    public DateTimeOffset? UnsupportedSince { get; init; }
    public string? VideoCodec { get; init; }
    public string? AudioCodec { get; init; }
    private readonly AdminTvGuideMapping _guide = new();
    public AdminTvGuideMapping Guide { get => _guide; init => _guide = value ?? new(); }

    /// <summary>Whether the channel shows programs from a guide source, not only placeholders.</summary>
    [JsonIgnore] public bool HasGuide => Guide.IsMapped;
}

/// <summary>Where a channel's guide comes from.</summary>
public sealed record AdminTvGuideMapping
{
    /// <summary><c>override</c>, <c>guide_id</c>, <c>name</c>, <c>none</c>, <c>shared_guide_id</c> or <c>off</c>.</summary>
    public string Match { get; init; } = "none";
    public string? GuideSourceId { get; init; }
    public string? ChannelKey { get; init; }
    public long PlaceholderSeconds { get; init; }

    [JsonIgnore] public bool IsMapped => Match is "override" or "guide_id" or "name";
    /// <summary>Chosen by hand: kept through every refresh.</summary>
    [JsonIgnore] public bool IsPicked => Match == "override";
    [JsonIgnore] public bool IsOff => Match == "off";
}

/// <summary>One page of a source's channels. <paramref name="Matching"/> is how many the filters keep in all, on the first page only.</summary>
public sealed record AdminTvSourceChannelPage(IReadOnlyList<AdminTvSourceChannel> Items, string? NextCursor, long? Matching);

public sealed record AdminTvSourceChannelsSwitched
{
    public long Matched { get; init; }
    public long Changed { get; init; }
}

/// <summary>What is written as a channel's guide: one picked by hand, none, or what automatic matching finds.</summary>
public sealed record AdminTvGuideChoice
{
    private AdminTvGuideChoice(string match) => Match = match;

    public string Match { get; }
    public string? GuideSourceId { get; private init; }
    public string? ChannelKey { get; private init; }

    public static AdminTvGuideChoice Auto { get; } = new("auto");
    public static AdminTvGuideChoice Off { get; } = new("off");
    public static AdminTvGuideChoice Pick(string guideSourceId, string channelKey) => new("override") { GuideSourceId = guideSourceId, ChannelKey = channelKey };
}

/// <summary>A guide channel the server thinks could be a channel's own, and why.</summary>
public sealed record AdminTvGuideSuggestion
{
    public string GuideSourceId { get; init; } = "";
    public string ChannelKey { get; init; } = "";
    public IReadOnlyList<string> DisplayNames { get; init; } = [];
    /// <summary><c>guide_id</c>, <c>same_name</c>, <c>similar</c>, or <c>shared_guide_id</c>, which is shown and not offered.</summary>
    public string Reason { get; init; } = "";

    [JsonIgnore] public string Label => DisplayNames is [var name, ..] ? name : ChannelKey;
}

public sealed record AdminTvGuideSuggestions
{
    public IReadOnlyList<AdminTvGuideSuggestion> Items { get; init; } = [];
    /// <summary>A guide was too large to compare its names.</summary>
    public bool Partial { get; init; }
}

/// <summary>A channel a guide source's document names.</summary>
public sealed record AdminTvGuideChannel
{
    public string Key { get; init; } = "";
    public IReadOnlyList<string> DisplayNames { get; init; } = [];

    [JsonIgnore] public string Label => DisplayNames is [var name, ..] ? name : Key;
}

/// <summary>A refresh of a guide source, as far as the section follows it.</summary>
public sealed record AdminTvGuideRefreshJob
{
    public string Id { get; init; } = "";
    public string State { get; init; } = "";
    /// <summary>Set when what was read was held: the job succeeds and publishes nothing.</summary>
    public AdminTvGuideRefreshHeld? Held { get; init; }

    [JsonIgnore] public bool IsRunning => State is "queued" or "running";
    [JsonIgnore] public bool Succeeded => State == "succeeded";
}

public sealed record AdminTvGuideRefreshHeld
{
    public string? Code { get; init; }
    public long From { get; init; }
    public long To { get; init; }
    public long FromPrograms { get; init; }
    public long ToPrograms { get; init; }
}

/// <summary>The source as far as its channel section says something of it.</summary>
public sealed record AdminTvSourceChannelsSource
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public bool Enabled { get; init; }
    /// <summary><c>source</c>, <c>ignore</c> or <c>list_order</c>.</summary>
    public string NumberMode { get; init; } = "source";
    public long ChannelCount { get; init; }
    public long EnabledCount { get; init; }
    public long MappedCount { get; init; }
    public long UnmappedCount { get; init; }
    public DateTimeOffset? LastRefreshAt { get; init; }
    public DateTimeOffset? LastSuccessAt { get; init; }

    internal static AdminTvSourceChannelsSource From(JsonObject record) => record.Deserialize<AdminTvSourceChannelsSource>(Json) ?? new();

    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
    };
}

/// <summary>A guide source as far as a channel can be matched to it.</summary>
public sealed record AdminTvSourceChannelsGuide
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public bool Enabled { get; init; }
    public bool ConfigPresent { get; init; }
    public string Status { get; init; } = "";
    public DateTimeOffset? LastSuccessAt { get; init; }
    public long? ConsecutiveFailures { get; init; }
    public DateTimeOffset? NextRetryAt { get; init; }

    /// <summary>
    /// It keeps failing, or holds a refresh (WebUI <c>sourceAttention</c>). One failure does not count while the server tries again by itself; a
    /// source that is off is not read.
    /// </summary>
    [JsonIgnore] public bool NeedsAttention => Enabled && (Status == "held" || Status == "failed" && ((ConsecutiveFailures ?? 2) >= 2 || NextRetryAt == null));
    /// <summary>It was read at least once. A try that failed is not a read.</summary>
    [JsonIgnore] public bool WasRead => Status == "ok" || LastSuccessAt != null;

    internal static AdminTvSourceChannelsGuide From(JsonObject record) => record.Deserialize<AdminTvSourceChannelsGuide>(AdminTvSourceChannelsSource.Json) ?? new();
}
