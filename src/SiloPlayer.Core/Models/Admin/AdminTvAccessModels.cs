using System.Text.Json.Serialization;

namespace SiloPlayer.Core.Models.Admin;

/// <summary>Whose Live allowances are read and written: an access group, an account or a profile of an account.</summary>
public sealed record AdminTvAccessSubjectRef
{
    private AdminTvAccessSubjectRef(string kind, string id, string? profileId) => (Kind, Id, ProfileId) = (kind, id, profileId);

    /// <summary><c>group</c>, <c>user</c> or <c>profile</c>.</summary>
    public string Kind { get; }
    /// <summary>The group's id, or the account's.</summary>
    public string Id { get; }
    public string? ProfileId { get; }

    public static AdminTvAccessSubjectRef Group(string groupId) => new("group", groupId, null);
    public static AdminTvAccessSubjectRef User(string userId) => new("user", userId, null);
    public static AdminTvAccessSubjectRef Profile(string userId, string profileId) => new("profile", userId, profileId);

    public string Path => "/api/v2/admin/tv/access/" + Kind switch
    {
        "group" => "groups/" + Segment(Id),
        "user" => "users/" + Segment(Id),
        _ => "users/" + Segment(Id) + "/profiles/" + Segment(ProfileId!),
    };

    private static string Segment(string id) => string.IsNullOrWhiteSpace(id) || id is "." or ".."
        ? throw new ArgumentException("Invalid resource identifier.")
        : Uri.EscapeDataString(id);
}

/// <summary>One thing an allowance reaches. Two targets are the same allowance when their <see cref="Key"/> is.</summary>
public sealed record AdminTvAccessTarget
{
    [JsonPropertyName("kind")] public string Kind { get; init; } = "";
    [JsonPropertyName("source_id")] public string? SourceId { get; init; }
    [JsonPropertyName("group")] public string? Group { get; init; }
    [JsonPropertyName("collection_id")] public string? CollectionId { get; init; }

    [JsonIgnore] public string Key => string.Join('\0', Kind, SourceId ?? "", Group ?? "", CollectionId ?? "");

    /// <summary>The members a write sends: only the ones this kind of target has.</summary>
    public Dictionary<string, object?> ToBody()
    {
        var body = new Dictionary<string, object?> { ["kind"] = Kind };
        if (SourceId != null) body["source_id"] = SourceId;
        if (Group != null) body["group"] = Group;
        if (CollectionId != null) body["collection_id"] = CollectionId;
        return body;
    }
}

public sealed record AdminTvAccessAllowance
{
    [JsonPropertyName("target")] public AdminTvAccessTarget Target { get; init; } = new();
    [JsonRequired, JsonPropertyName("channels")] public long Channels { get; init; }
    [JsonPropertyName("source_name")] public string? SourceName { get; init; }
    [JsonPropertyName("collection_name")] public string? CollectionName { get; init; }
    [JsonPropertyName("granted_at")] public string? GrantedAt { get; init; }
    [JsonPropertyName("granted_by_user_id")] public string? GrantedByUserId { get; init; }
}

public sealed record AdminTvAccessSubject
{
    [JsonPropertyName("kind")] public string Kind { get; init; } = "";
    [JsonPropertyName("name")] public string Name { get; init; } = "";
    [JsonPropertyName("user_name")] public string? UserName { get; init; }
    [JsonPropertyName("child")] public bool Child { get; init; }
}

public sealed record AdminTvAccessAllowances
{
    [JsonPropertyName("subject")] public AdminTvAccessSubject Subject { get; init; } = new();
    /// <summary><c>everyone</c> or <c>restricted</c>.</summary>
    [JsonPropertyName("mode")] public string Mode { get; init; } = "";
    [JsonPropertyName("allowances")] public IReadOnlyList<AdminTvAccessAllowance>? Allowances { get; init; }
}

/// <summary>One subject's allowances with the validator its next write sends.</summary>
public sealed record AdminTvAccessRead(AdminTvAccessAllowances Value, string? ETag);

public sealed record AdminTvAccessGrantRef
{
    [JsonPropertyName("subject")] public AdminTvAccessSubject Subject { get; init; } = new();
    [JsonPropertyName("target")] public AdminTvAccessTarget Target { get; init; } = new();
}

public sealed record AdminTvAccessRule
{
    [JsonPropertyName("rule")] public string Rule { get; init; } = "";
    [JsonPropertyName("result")] public string Result { get; init; } = "";
    [JsonPropertyName("reason")] public string? Reason { get; init; }
    [JsonPropertyName("via")] public IReadOnlyList<AdminTvAccessGrantRef>? Via { get; init; }
}

public sealed record AdminTvAccessExplainedChannel
{
    [JsonPropertyName("id")] public string Id { get; init; } = "";
    [JsonPropertyName("name")] public string Name { get; init; } = "";
    [JsonPropertyName("visible")] public bool Visible { get; init; }
    [JsonPropertyName("rules")] public IReadOnlyList<AdminTvAccessRule>? Rules { get; init; }
}

public sealed record AdminTvAccessExplainedUser
{
    [JsonPropertyName("administrator")] public bool Administrator { get; init; }
}

public sealed record AdminTvAccessExplanation
{
    [JsonPropertyName("user")] public AdminTvAccessExplainedUser? User { get; init; }
    [JsonPropertyName("allowed")] public bool Allowed { get; init; }
    [JsonPropertyName("channels")] public long Channels { get; init; }
    [JsonPropertyName("channel")] public AdminTvAccessExplainedChannel? Channel { get; init; }
    [JsonPropertyName("allowances")] public IReadOnlyList<AdminTvAccessGrantRef>? Allowances { get; init; }
}

/// <summary>What of the Live settings these cards need. <c>access_mode</c> is <c>everyone</c> or <c>restricted</c>.</summary>
public sealed record AdminTvAccessSettings
{
    [JsonPropertyName("enabled")] public bool Enabled { get; init; }
    [JsonPropertyName("live_enabled")] public bool LiveEnabled { get; init; }
    [JsonPropertyName("access_mode")] public string? AccessMode { get; init; }
}

/// <summary>One choice of a picker: a live source, a group of one, a collection or a channel.</summary>
public sealed record AdminTvAccessOption(string Id, string Label, string? Detail = null);

public sealed record AdminTvAccessOptionPage(IReadOnlyList<AdminTvAccessOption> Items, string? Next);
