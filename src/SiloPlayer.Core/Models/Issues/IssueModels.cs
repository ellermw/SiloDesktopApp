namespace SiloPlayer.Core.Models.Issues;

// Viewer issue reports (official #5579, contracts/api/v2/openapi.json at bc17dc056):
// profile-scoped /api/v2/issues. Field names follow the wire through the client's snake_case policy.

/// <summary><c>GET /api/v2/issues/status</c>: whether this viewer can report problems on this server now.</summary>
public sealed class IssueFeatureStatus
{
    public const string Available = "available";
    public const string Disabled = "disabled";
    public const string NotConfigured = "not_configured";
    public const string Unsupported = "unsupported";

    public bool Allowed { get; set; }
    /// <summary>Categories in the server's display order; one this client does not know reads as other.</summary>
    public List<string> Categories { get; set; } = [];
    public bool CommentsSupported { get; set; }
    public string Revision { get; set; } = "";
    public bool SharedWithTracker { get; set; }
    /// <summary>Official #5828: the categories that go to the tracker while <see cref="SharedWithTracker"/> is true; empty means every category. Absent on older servers.</summary>
    public List<string> TrackerCategories { get; set; } = [];
    /// <summary>Official #5828: comments on new issues also go to the tracker. Absent (false) on older servers.</summary>
    public bool CommentsSharedWithTracker { get; set; }
    public string State { get; set; } = "";

    /// <summary>WebUI <c>canReportIssues</c>: the feature is available and this viewer may use it.</summary>
    public bool CanReport => State == Available && Allowed;

    /// <summary>
    /// The status a server without the issues API stands for: reporting is off, not failing.
    /// </summary>
    public static IssueFeatureStatus NotSupportedByServer() => new() { State = Unsupported, Allowed = false };

    internal IssueFeatureStatus Copy()
    {
        var copy = (IssueFeatureStatus)MemberwiseClone();
        copy.Categories = [.. Categories];
        copy.TrackerCategories = [.. TrackerCategories];
        return copy;
    }

    internal bool SameAs(IssueFeatureStatus other) =>
        Allowed == other.Allowed && CommentsSupported == other.CommentsSupported && SharedWithTracker == other.SharedWithTracker && CommentsSharedWithTracker == other.CommentsSharedWithTracker &&
        State == other.State && Revision == other.Revision && Categories.SequenceEqual(other.Categories) && TrackerCategories.SequenceEqual(other.TrackerCategories);
}

/// <summary><c>IssueTargetRef</c>: what a new report is about.</summary>
public sealed class IssueTargetRef
{
    public string Kind { get; set; } = "";
    public string ContentId { get; set; } = "";
}

/// <summary><c>IssueClientObservations</c>: what the player saw when the viewer reported.</summary>
public sealed class IssueClientObservations
{
    /// <summary>−600000 to 600000.</summary>
    public long? SubtitleDelayMs { get; set; }
    public long? DroppedFrames { get; set; }
    /// <summary>At most 64 characters.</summary>
    public string? DecodeEngine { get; set; }
}

/// <summary><c>IssueReportCreateBody</c> for <c>POST /api/v2/issues</c>. Unset optional fields are left out of the body.</summary>
public sealed class IssueReportCreateBody
{
    /// <summary>A client UUID, reused for every retry of the same body so a retry after a lost answer is safe.</summary>
    public string SubmissionId { get; set; } = "";
    public IssueTargetRef Target { get; set; } = new();
    public string Category { get; set; } = "";
    /// <summary>At most 2000 characters; required for the other category.</summary>
    public string? Description { get; set; }
    /// <summary>Movie or episode only; left out means every version.</summary>
    public string? MediaFileId { get; set; }
    public long? PositionMs { get; set; }
    /// <summary>At most 128 characters; must be one of this viewer's sessions.</summary>
    public string? PlaybackSessionId { get; set; }
    public IssueClientObservations? ClientObservations { get; set; }
}

/// <summary><c>IssueTarget</c>: the title a report names, as the server kept it.</summary>
public sealed class IssueTarget
{
    public string Kind { get; set; } = "";
    public string ContentId { get; set; } = "";
    public string? SeriesId { get; set; }
    public long? SeasonNumber { get; set; }
    public long? EpisodeNumber { get; set; }
    // For a local report without a series title, the season is the title, not an additional detail.
    internal long? SeasonTitleNumber { get; init; }
    /// <summary>The movie or series title, or the season label in the current interface language.</summary>
    public string? Title
    {
        get => field ?? (SeasonTitleNumber is { } number ? Services.SeasonLabels.DisplayName(number) : null);
        set;
    }
    public string? EpisodeTitle { get; set; }
    public long? Year { get; set; }
}

/// <summary><c>IssueVersion</c>: one version of a title; a report without one is about all versions.</summary>
public sealed class IssueVersion
{
    public string FileId { get; set; } = "";
    /// <summary>English, as the server writes it, such as "Director's Cut · 2160p HDR · HEVC".</summary>
    public string Label { get; set; } = "";
    public bool Hdr { get; set; }
    public string? Resolution { get; set; }
    public string? VideoCodec { get; set; }
    public string? Edition { get; set; }
    public string? EditionKey { get; set; }
    public long? PartIndex { get; set; }
    public long? PartTotal { get; set; }
}

/// <summary><c>IssueActivityEntry</c>: one comment or status change on a report's timeline.</summary>
public sealed class IssueActivityEntry
{
    public string Id { get; set; } = "";
    /// <summary><c>comment</c> or <c>status</c>.</summary>
    public string Kind { get; set; } = "";
    /// <summary><c>you</c>, <c>admin</c> or <c>system</c>.</summary>
    public string Author { get; set; } = "";
    public string? AuthorName { get; set; }
    public string Body { get; set; } = "";
    public string? StatusFrom { get; set; }
    public string? StatusTo { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary><c>IssueReport</c>: one of the viewer's reports.</summary>
public sealed class IssueReport
{
    public const string Open = "open";
    public const string Resolved = "resolved";
    public const string Dismissed = "dismissed";

    public string Id { get; set; } = "";
    public string IssueId { get; set; } = "";
    /// <summary><c>open</c>, <c>resolved</c> or <c>dismissed</c>.</summary>
    public string Status { get; set; } = "";
    public string Category { get; set; } = "";
    /// <summary>
    /// A receipt: the viewer can no longer open the title, so target, version, description,
    /// note and activity are left out (the target's content id is empty).
    /// </summary>
    public bool Receipt { get; set; }
    public IssueTarget? Target { get; set; }
    /// <summary>Null means all versions.</summary>
    public IssueVersion? Version { get; set; }
    public string? Description { get; set; }
    public long? PositionMs { get; set; }
    public string? ResolutionNote { get; set; }
    public bool PlaybackAttached { get; set; }
    /// <summary>Official #5828: comments on this report also go to the server's outside issue tracker; say so where the viewer writes one. Absent (false) on older servers.</summary>
    public bool CommentsSharedWithTracker { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? ResolvedAt { get; set; }
    /// <summary>Single-report answers only: the newest 500 entries, oldest first.</summary>
    public List<IssueActivityEntry>? Activity { get; set; }
}

/// <summary>One page of the viewer's reports; <see cref="NextCursor"/> is set only while the server has more.</summary>
public sealed record IssueReportPage(IReadOnlyList<IssueReport> Items, string? NextCursor);
