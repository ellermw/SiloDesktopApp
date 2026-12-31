using System.Text.Json.Nodes;

namespace SiloPlayer.Core.Models.Admin;

public sealed record AdminTvChannelOnAir(AdminTvOnAirProgram? Program, int? ViewerCount);

public sealed record AdminTvOnAirProgram(string? Id, string? Title, string? Subtitle, DateTimeOffset? StartAt, DateTimeOffset? EndAt);

// Read models of one channel's page (official Silo Server cd3a4e46d, contracts/api/v2/openapi.json). Only the members the page uses are declared;
// a member a server leaves out stays at its default.

/// <summary>GET /api/v2/admin/tv/channels/{channel_id}: a channel as the server last answered it.</summary>
public sealed record AdminTvChannelRecord
{
    public string Id { get; init; } = "";
    public string Etag { get; init; } = "";
    public string Name { get; init; } = "";
    public string? Number { get; init; }
    public string? Callsign { get; init; }
    public string? ContentRating { get; init; }
    public string? Color { get; init; }
    /// <summary>The kind set for every program, "none" for no kind; null while each is worked out.</summary>
    public string? ProgramKind { get; init; }
    public bool Enabled { get; init; }
    public long GuideMinDurationSeconds { get; init; }
    public string? LogoUrl { get; init; }
    /// <summary>How the logo shows over the picture; null while it was never set, and on a live channel.</summary>
    public AdminTvOnScreenLogo? OnScreenLogo { get; init; }
    /// <summary>The image that shows over the picture in place of the logo.</summary>
    public string? OnScreenLogoUrl { get; init; }
    /// <summary>The channel collections that list it. The channel's validator does not cover them.</summary>
    public IReadOnlyList<string>? CollectionIds { get; init; }
    public AdminTvChannelSchedule? Schedule { get; init; }
    /// <summary>What a virtual channel plays, as the server sent it: the schedule section reads it.</summary>
    public JsonObject? ScheduleRule { get; init; }
    /// <summary>Set for a channel of a live source; null for a virtual one.</summary>
    public AdminTvChannelLive? Live { get; init; }
    /// <summary>What a write found about the schedule, on the answer of a write only.</summary>
    public IReadOnlyList<string>? Warnings { get; init; }
}

public sealed record AdminTvChannelSchedule
{
    public DateTimeOffset? BuiltAt { get; init; }
    public long? CandidateCount { get; init; }
    public DateTimeOffset? HorizonAt { get; init; }
}

/// <summary>What a live channel's source says of it, and which values an administrator set over the source's.</summary>
public sealed record AdminTvChannelLive
{
    public AdminTvChannelLiveSource Source { get; init; } = new();
    /// <summary>False once the source stops listing the channel.</summary>
    public bool Present { get; init; }
    public string? SourceName { get; init; }
    public string? SourceNumber { get; init; }
    public string? SourceGroup { get; init; }
    public string? SourceLogoUrl { get; init; }
    public bool? NameOverridden { get; init; }
    public bool? NumberOverridden { get; init; }
}

public sealed record AdminTvChannelLiveSource
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public bool Enabled { get; init; }
    /// <summary>source, list_order or ignore.</summary>
    public string NumberMode { get; init; } = "";
}

/// <summary>How a channel's logo shows over its picture. Its defaults are what turning it on for the first time sets.</summary>
public sealed record AdminTvOnScreenLogo
{
    public bool Enabled { get; init; } = true;
    /// <summary>top_left, top_right, bottom_left or bottom_right.</summary>
    public string Corner { get; init; } = "bottom_right";
    /// <summary>What the corner is of: "picture", inside any bars the player adds, or "screen".</summary>
    public string Anchor { get; init; } = "picture";
    /// <summary>"color", or "white" for every pixel white with its transparency kept.</summary>
    public string Style { get; init; } = "color";
    /// <summary>In percent of the width of what <see cref="Anchor"/> names; the height stays within the same length.</summary>
    public int WidthPercent { get; init; } = 9;
    /// <summary>Both distances are percents of the width, so that equal numbers are equal distances.</summary>
    public int MarginXPercent { get; init; } = 4;
    public int MarginYPercent { get; init; } = 4;
    public int OpacityPercent { get; init; } = 60;
    /// <summary>0 keeps the logo up.</summary>
    public int EverySeconds { get; init; } = 900;
    public int ShowSeconds { get; init; } = 20;
    public bool AvoidCredits { get; init; } = true;
    public bool ShowOnTune { get; init; } = true;
}

/// <summary>A channel with the validator its next write needs.</summary>
public sealed record AdminTvHeldChannel(AdminTvChannelRecord Value, string Etag);

/// <summary>A channel as a write left it, with what the write found about its schedule.</summary>
public sealed record AdminTvWrittenChannel(AdminTvHeldChannel Channel, IReadOnlyList<string> Warnings);

/// <summary>Who has a number, and the next free one.</summary>
public sealed record AdminTvChannelNumberUse
{
    /// <summary>Absent when no next whole number is left.</summary>
    public string? NextNumber { get; init; }
    /// <summary>The number asked about, when one was.</summary>
    public string? Number { get; init; }
    public IReadOnlyList<AdminTvNamedChannel>? UsedBy { get; init; }
}

public sealed record AdminTvNamedChannel
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
}

/// <summary>A channel collection in its summary form, as the channel's page offers it.</summary>
public sealed record AdminTvOfferedCollection
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public long ChannelCount { get; init; }
    public bool DefaultVisible { get; init; }
    /// <summary>The source groups the collection keeps in sync.</summary>
    public IReadOnlyList<AdminTvSyncedGroup>? Groups { get; init; }
}

public sealed record AdminTvSyncedGroup
{
    public string SourceId { get; init; } = "";
    public string Group { get; init; } = "";
}

/// <summary>A live channel as its source's channel list has it: here only which guide channel it was matched with.</summary>
public sealed record AdminTvStation
{
    public string ChannelId { get; init; } = "";
    public AdminTvStationGuide? Guide { get; init; }
}

public sealed record AdminTvStationGuide
{
    /// <summary>override, guide_id, name, none, shared_guide_id or off.</summary>
    public string Match { get; init; } = "";
}

/// <summary>An image chosen from the computer. One above the server's limit has no bytes: it is never sent.</summary>
public sealed record AdminTvImageFile(string Name, string MediaType, long Size, byte[] Bytes);
