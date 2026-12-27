using System.Text.Json.Serialization;
using SiloPlayer.Core.Api;

namespace SiloPlayer.Core.Models.Admin;

// Read models of the administrator's channel collections (official Silo Server cd3a4e46d, contracts/api/v2/openapi.json). Only the members the
// pages use are declared. Channels are read as AdminTvListChannel.

/// <summary>A channel collection with the validator its next write needs. The list of all of them comes without channel ids.</summary>
public sealed record AdminTvCollectionRecord
{
    public string Id { get; init; } = "";
    public string Etag { get; init; } = "";
    public string Name { get; init; } = "";
    /// <summary><c>manual</c>, <c>number</c> or <c>name</c>.</summary>
    public string ChannelOrder { get; init; } = "manual";
    public bool DefaultVisible { get; init; }
    /// <summary>Its own channels in manual order. Those of its groups are the sources' and are read a page at a time.</summary>
    public IReadOnlyList<string> ChannelIds { get; init; } = [];
    /// <summary>Everything it holds: its own channels and its groups' switched-on ones, less those left out.</summary>
    public long ChannelCount { get; init; }
    public IReadOnlyList<AdminTvCollectionGroup> Groups { get; init; } = [];
    public IReadOnlyList<string> LeftOutChannelIds { get; init; } = [];
    public long GrantedProfileCount { get; init; }
}

/// <summary>A source group a collection keeps in sync, as the server counts it. One chosen and not saved yet has the counts of the source's list.</summary>
public sealed record AdminTvCollectionGroup
{
    public string SourceId { get; init; } = "";
    /// <summary>The group exactly as the source names it.</summary>
    public string Group { get; init; } = "";
    public string State { get; init; } = "following";
    public long ChannelCount { get; init; }
    public long LeftOutCount { get; init; }

    [JsonIgnore] public AdminTvCollectionGroupKey Key => new(SourceId, Group);
    /// <summary>It gives nothing now: the source no longer lists it, or is deleted.</summary>
    [JsonIgnore] public bool IsMissing => State != "following";
    [JsonIgnore] public bool IsSourceMissing => State == "source_missing";
}

public readonly record struct AdminTvCollectionGroupKey(string SourceId, string Group);

/// <summary>A profile a collection is granted to, or could be.</summary>
public sealed record AdminTvCollectionProfile
{
    public string UserId { get; init; } = "";
    public string ProfileId { get; init; } = "";
    /// <summary>The account's sign-in name. Empty when it has none.</summary>
    public string UserName { get; init; } = "";
    public string ProfileName { get; init; } = "";
    /// <summary>A child profile sees only the collections granted to it.</summary>
    public bool IsChild { get; init; }

    [JsonIgnore] public (string, string) Key => (UserId, ProfileId);
}

public sealed record AdminTvCollectionProfiles
{
    public IReadOnlyList<AdminTvCollectionProfile> Profiles { get; init; } = [];
}

/// <summary>An account whose profiles can be granted a collection.</summary>
public sealed record AdminTvCollectionAccount(string Id, string Name, string Email);

/// <summary>One channel of a live source, as far as a synced group shows it.</summary>
public sealed record AdminTvCollectionSourceChannel
{
    public string ChannelId { get; init; } = "";
    public string Name { get; init; } = "";
    public string? Number { get; init; }
}

public sealed record AdminTvCollectionSourceGroup
{
    /// <summary>Empty for the channels the source puts in no group.</summary>
    public string Name { get; init; } = "";
    public long EnabledCount { get; init; }
}

/// <summary>One page of a list the server reads by cursor.</summary>
public sealed record AdminTvCollectionPage<T>(IReadOnlyList<T> Items, string? NextCursor);

/// <summary>GET access/reach: who may watch the collection, before profile and rating rules.</summary>
public sealed record AdminTvCollectionReachPage
{
    /// <summary><c>everyone</c> or <c>restricted</c>.</summary>
    public string Mode { get; init; } = "";
    public long Channels { get; init; }
    public IReadOnlyList<AdminTvCollectionReachItem> Items { get; init; } = [];
    public ApiPageInfo? Page { get; init; }

    [JsonIgnore] public string? NextCursor => Page is { HasMore: true, NextCursor: { Length: > 0 } next } ? next : null;
}

public sealed record AdminTvCollectionReachItem
{
    public AdminTvCollectionReachSubject Subject { get; init; } = new();
    public IReadOnlyList<AdminTvCollectionReachTarget> Via { get; init; } = [];
    public bool Whole { get; init; }
}

public sealed record AdminTvCollectionReachSubject
{
    public string Kind { get; init; } = "";
    public string Name { get; init; } = "";
    public string? UserName { get; init; }
    public bool Child { get; init; }
}

public sealed record AdminTvCollectionReachTarget
{
    public string Kind { get; init; } = "";
    public string? SourceId { get; init; }
    public string? Group { get; init; }
    public string? CollectionId { get; init; }
}
