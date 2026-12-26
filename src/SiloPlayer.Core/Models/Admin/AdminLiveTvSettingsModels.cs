namespace SiloPlayer.Core.Models.Admin;

// Read models of the Live settings page (official Silo Server cd3a4e46d, contracts/api/v2/openapi.json). Only the members
// the page uses are declared; one a server leaves out stays null and takes the official default.

/// <summary>GET and PATCH /api/v2/admin/tv/settings.</summary>
public sealed record AdminLiveTvSettings
{
    public const string Everyone = "everyone";
    public const string Restricted = "restricted";
    public const string FewestViewers = "fewest_viewers";
    public const string Oldest = "oldest";

    public bool Enabled { get; init; }
    public bool LiveEnabled { get; init; }
    public int TimeshiftWindowSeconds { get; init; }
    public string? AccessMode { get; init; }
    public bool? ShowSourceGroups { get; init; }
    public string? LiveTieBreak { get; init; }
    public int? UnratedLiveChannelCount { get; init; }
    public int? GuideRatedLiveChannelCount { get; init; }
    public AdminLiveTvRestrictedAccess? RestrictedAccess { get; init; }
}

/// <summary>Enabled accounts that keep Live in restricted mode: those with an allowance, and administrators.</summary>
public sealed record AdminLiveTvRestrictedAccess
{
    public int Accounts { get; init; }
    public int Administrators { get; init; }
}

/// <summary>The settings with the validator a write of them is guarded by.</summary>
public sealed record AdminLiveTvSettingsRead(AdminLiveTvSettings Settings, string ETag);

public sealed record AdminLiveTvSource
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
}

/// <summary>GET /api/v2/admin/tv/streams, as far as the tie preview reads it.</summary>
public sealed record AdminLiveTvStreams
{
    public IReadOnlyList<AdminLiveTvIngest>? Ingests { get; init; }
    public IReadOnlyList<AdminLiveTvViewer>? Viewers { get; init; }
    public IReadOnlyList<AdminLiveTvFirstToStop>? FirstToStop { get; init; }
}

public sealed record AdminLiveTvIngest
{
    public string Id { get; init; } = "";
    public DateTimeOffset StartedAt { get; init; }
}

public sealed record AdminLiveTvViewer
{
    public string IngestId { get; init; } = "";
    public string? ChannelName { get; init; }
}

public sealed record AdminLiveTvFirstToStop
{
    public string SourceId { get; init; } = "";
    public IReadOnlyList<string>? TiedIngestIds { get; init; }
    public string FewestViewersIngestId { get; init; } = "";
    public string OldestIngestId { get; init; } = "";
}

internal sealed record AdminLiveTvSourceList
{
    public IReadOnlyList<AdminLiveTvSource>? Items { get; init; }
}

internal sealed record AdminLiveTvAccountList
{
    public IReadOnlyList<AdminLiveTvAccount>? Items { get; init; }
    public AdminLiveTvPage? Page { get; init; }
}

internal sealed record AdminLiveTvAccount
{
    public string Id { get; init; } = "";
    public string? Username { get; init; }
    public string? Role { get; init; }
    public bool Enabled { get; init; }
}

internal sealed record AdminLiveTvPage
{
    public bool? HasMore { get; init; }
    public string? NextCursor { get; init; }
}
