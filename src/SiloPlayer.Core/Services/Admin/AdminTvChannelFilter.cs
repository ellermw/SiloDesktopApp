using System.Text.Json.Nodes;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>The orders the Channels page offers (WebUI <c>ChannelSort</c>).</summary>
public enum AdminTvChannelSort { Number, Name, Newest, Oldest }

/// <summary>What "Show" narrows the list to (WebUI <c>ChannelState</c>).</summary>
public enum AdminTvChannelState { All, On, Off, NoRule, SourceOff, Shared }

/// <summary>Where the listed channels come from: anywhere, the schedules, the live sources, or one live source.</summary>
public sealed record AdminTvChannelOrigin
{
    private AdminTvChannelOrigin(string kind, string? sourceId = null) { Kind = kind; SourceId = sourceId; }

    internal string Kind { get; }
    /// <summary>The one live source, or null.</summary>
    public string? SourceId { get; }

    public static AdminTvChannelOrigin All { get; } = new("all");
    public static AdminTvChannelOrigin Virtual { get; } = new("scheduled");
    public static AdminTvChannelOrigin Live { get; } = new("live");
    public static AdminTvChannelOrigin Source(string id) => new("source", id);
}

/// <summary>Which collection the list is narrowed to: every channel, one collection's, or those in none.</summary>
public sealed record AdminTvChannelCollection
{
    private AdminTvChannelCollection(bool none, string? id) { IsNone = none; Id = id; }

    public bool IsNone { get; }
    public string? Id { get; }

    public static AdminTvChannelCollection All { get; } = new(false, null);
    public static AdminTvChannelCollection None { get; } = new(true, null);
    public static AdminTvChannelCollection One(string id) => new(false, id);
}

/// <summary>
/// The administrator's choices, as the controls hold them. <see cref="Search"/> is the search that was sent, not the one being typed.
/// The page opens on the channels that are on.
/// </summary>
public sealed record AdminTvChannelChoice
{
    public string Search { get; init; } = "";
    public AdminTvChannelState State { get; init; } = AdminTvChannelState.On;
    public AdminTvChannelOrigin Origin { get; init; } = AdminTvChannelOrigin.All;
    public string? Group { get; init; }
    public AdminTvChannelCollection Collection { get; init; } = AdminTvChannelCollection.All;

    /// <summary>The choices and the order of a page address, so that Back from a channel shows the same list. Unknown values are left out.</summary>
    public static (AdminTvChannelChoice Choice, AdminTvChannelSort Sort) FromRoute(AdminRouteRequest? request)
    {
        string? Value(string key) => request?.Get(key) is { } value && !string.IsNullOrWhiteSpace(value) ? value : null;
        var origin = Value("source") switch
        {
            null => AdminTvChannelOrigin.All,
            "scheduled" => AdminTvChannelOrigin.Virtual,
            "live" => AdminTvChannelOrigin.Live,
            var id => AdminTvChannelOrigin.Source(id),
        };
        var search = Value("q")?.Trim() ?? "";
        return (new AdminTvChannelChoice
        {
            Search = search.Length > AdminTvChannelFilter.MaxSearchLength ? search[..AdminTvChannelFilter.MaxSearchLength] : search,
            State = Value("show") switch
            {
                "all" => AdminTvChannelState.All,
                "off" => AdminTvChannelState.Off,
                "no-schedule" => AdminTvChannelState.NoRule,
                "source-off" => AdminTvChannelState.SourceOff,
                "shared" => AdminTvChannelState.Shared,
                _ => AdminTvChannelState.On,
            },
            Origin = origin,
            Group = origin == AdminTvChannelOrigin.Virtual ? null : Value("group"),
            Collection = Value("collection") switch
            {
                null => AdminTvChannelCollection.All,
                "none" => AdminTvChannelCollection.None,
                var id => AdminTvChannelCollection.One(id),
            },
        }, Value("sort") switch
        {
            "name" => AdminTvChannelSort.Name,
            "newest" => AdminTvChannelSort.Newest,
            "oldest" => AdminTvChannelSort.Oldest,
            _ => AdminTvChannelSort.Number,
        });
    }

    /// <summary><paramref name="request"/> with these choices as its query; what the page opens with anyway is left out.</summary>
    public AdminRouteRequest ToRoute(AdminRouteRequest request, AdminTvChannelSort sort) => request
        .WithQuery("q", Search)
        .WithQuery("show", State switch
        {
            AdminTvChannelState.All => "all",
            AdminTvChannelState.Off => "off",
            AdminTvChannelState.NoRule => "no-schedule",
            AdminTvChannelState.SourceOff => "source-off",
            AdminTvChannelState.Shared => "shared",
            _ => null,
        })
        .WithQuery("source", Origin.SourceId ?? (Origin == AdminTvChannelOrigin.All ? null : Origin.Kind))
        .WithQuery("group", Origin == AdminTvChannelOrigin.Virtual ? null : Group)
        .WithQuery("collection", Collection.IsNone ? "none" : Collection.Id)
        .WithQuery("sort", sort switch
        {
            AdminTvChannelSort.Name => "name",
            AdminTvChannelSort.Newest => "newest",
            AdminTvChannelSort.Oldest => "oldest",
            _ => null,
        });
}

/// <summary>
/// What the server is asked to keep (WebUI <c>channelFilter</c>): the same members narrow the list, name the channels of a switch or a delete
/// of everything, and find their ids. It never carries ids, so a request that acts on all of it cannot be widened by leaving them out.
/// </summary>
public sealed record AdminTvChannelFilter
{
    /// <summary>What the server reads of a search, in characters.</summary>
    public const int MaxSearchLength = 200;

    public string? Q { get; init; }
    public bool? Enabled { get; init; }
    public string? Kind { get; init; }
    public string? SourceId { get; init; }
    public string? SourceGroup { get; init; }
    public string? CollectionId { get; init; }
    public bool Uncollected { get; init; }
    public bool? HasRule { get; init; }
    public bool? SourceEnabled { get; init; }
    public bool Available { get; init; }
    public bool SharesNumber { get; init; }

    public static AdminTvChannelFilter From(AdminTvChannelChoice choice) => new()
    {
        Q = choice.Search.Trim() is { Length: > 0 } search ? search : null,
        // On, and of a source that is on: what viewers can be shown.
        Available = choice.State == AdminTvChannelState.On,
        Enabled = choice.State == AdminTvChannelState.Off ? false : null,
        // A live channel plays its source: only a virtual one can have nothing to play.
        HasRule = choice.State == AdminTvChannelState.NoRule ? false : null,
        SourceEnabled = choice.State == AdminTvChannelState.SourceOff ? false : null,
        SharesNumber = choice.State == AdminTvChannelState.Shared,
        Uncollected = choice.Collection.IsNone,
        CollectionId = choice.Collection.Id,
        Kind = choice.Origin == AdminTvChannelOrigin.Virtual || choice.Origin == AdminTvChannelOrigin.Live ? choice.Origin.Kind : null,
        SourceId = choice.Origin.SourceId,
        // A virtual channel is in no source's group.
        SourceGroup = choice.Origin == AdminTvChannelOrigin.Virtual || string.IsNullOrEmpty(choice.Group) ? null : choice.Group,
    };

    /// <summary>Only what the page opens with is asked for, and nothing else.</summary>
    public bool IsOpening => this == new AdminTvChannelFilter { Available = true };

    /// <summary>These channels once they are on, that share their number with another one that is on.</summary>
    public AdminTvChannelFilter SharingWhenOn() => this with { Enabled = null, Available = false, SharesNumber = true };

    /// <summary>The order as the server names it.</summary>
    public static string SortName(AdminTvChannelSort sort) => sort switch
    {
        AdminTvChannelSort.Name => "name",
        AdminTvChannelSort.Newest => "-created_at",
        AdminTvChannelSort.Oldest => "created_at",
        _ => "number",
    };

    /// <summary>The members as query values. Flags are the strings the list takes.</summary>
    internal IEnumerable<KeyValuePair<string, string>> ToQuery()
    {
        static string Flag(bool value) => value ? "true" : "false";
        if (!string.IsNullOrEmpty(Q)) yield return new("q", Q);
        if (Enabled is { } enabled) yield return new("enabled", Flag(enabled));
        if (Kind != null) yield return new("kind", Kind);
        if (SourceId != null) yield return new("source_id", SourceId);
        if (SourceGroup != null) yield return new("source_group", SourceGroup);
        if (CollectionId != null) yield return new("collection_id", CollectionId);
        if (Uncollected) yield return new("uncollected", "true");
        if (HasRule is { } hasRule) yield return new("has_rule", Flag(hasRule));
        if (SourceEnabled is { } sourceEnabled) yield return new("source_enabled", Flag(sourceEnabled));
        if (Available) yield return new("available", "true");
        if (SharesNumber) yield return new("shares_number", "true");
    }

    /// <summary>
    /// The members of a request that acts on all the filter keeps: <c>filter</c>, or <c>all</c> for every channel. Everything is asked for by
    /// name, never by an empty filter.
    /// </summary>
    internal JsonObject ToWhole()
    {
        var filter = new JsonObject();
        if (!string.IsNullOrEmpty(Q)) filter["q"] = Q;
        if (Enabled is { } enabled) filter["enabled"] = enabled;
        if (Kind != null) filter["kind"] = Kind;
        if (SourceId != null) filter["source_id"] = SourceId;
        if (SourceGroup != null) filter["source_group"] = SourceGroup;
        if (CollectionId != null) filter["collection_id"] = CollectionId;
        if (Uncollected) filter["uncollected"] = true;
        if (HasRule is { } hasRule) filter["has_rule"] = hasRule;
        if (SourceEnabled is { } sourceEnabled) filter["source_enabled"] = sourceEnabled;
        if (Available) filter["available"] = true;
        if (SharesNumber) filter["shares_number"] = true;
        return filter.Count > 0 ? new JsonObject { ["filter"] = filter } : new JsonObject { ["all"] = true };
    }
}
