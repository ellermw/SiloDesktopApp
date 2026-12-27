using System.Text.Json;

namespace SiloPlayer.Core.Models.Admin;

/// <summary>What a draft rule would play (<c>AdminTVSchedulePreview</c>), or only its counts when that was all that was asked for.</summary>
public sealed record AdminTvSchedulePreview
{
    public bool CountOnly { get; init; }
    public long TitleCount { get; init; }
    /// <summary>Files, one per movie and episode, up to the 50,000 a channel schedules from.</summary>
    public long CandidateCount { get; init; }
    /// <summary>More files match than a channel schedules from.</summary>
    public bool Truncated { get; init; }
    /// <summary>With <see cref="Truncated"/>: every title the rule selects. The server may leave it out.</summary>
    public long? TotalTitleCount { get; init; }
    /// <summary>The files are so short that the schedule ends before its usual 14 days.</summary>
    public bool Capped { get; init; }
    public double RuntimeSeconds { get; init; }
    /// <summary>Absent when nothing repeats in the 14 days laid out.</summary>
    public double? FirstRepeatSeconds { get; init; }
    public string? FirstRepeatTitle { get; init; }
    public IReadOnlyList<AdminTvAirtimeShare> Airtime { get; init => field = value ?? []; } = [];
    public DateTimeOffset From { get; init; }
    public DateTimeOffset To { get; init; }
    public IReadOnlyList<AdminTvPreviewSlot> Slots { get; init => field = value ?? []; } = [];
}

/// <summary>A title's part of the airtime. The movies count together, as one entry without a title.</summary>
public sealed record AdminTvAirtimeShare
{
    public string? Title { get; init; }
    public double Share { get; init; }
}

/// <summary>One entry of the guide row a draft rule would give: a program, or a run of short ones.</summary>
public sealed record AdminTvPreviewSlot
{
    public const string Block = "block";

    public string Kind { get; init; } = "";
    public DateTimeOffset StartAt { get; init; }
    public DateTimeOffset EndAt { get; init; }
    public int ProgramCount { get; init; }
    public string? MediaItemId { get; init; }
    /// <summary><c>movie</c> or <c>episode</c>.</summary>
    public string? MediaType { get; init; }
    /// <summary>The series' for an episode.</summary>
    public string? Title { get; init; }
    public string? Subtitle { get; init; }
    public int? SeasonNumber { get; init; }
    public int? EpisodeNumber { get; init; }
    public int? Year { get; init; }
    public string? ContentRating { get; init; }
}

/// <summary>A library collection as something a channel can play from.</summary>
/// <param name="Type"><c>manual</c>, <c>smart</c>, or the list it is synced from.</param>
/// <param name="SourceMode">Of a TMDB collection: which kind of list it follows.</param>
/// <param name="Usable">The server takes it as a source, as far as its list entry tells.</param>
public sealed record AdminTvSourceCollection(string Id, string Title, string Type, string? SourceMode = null, bool Usable = true)
{
    // The rule fields and sorts that are different for each viewer; a channel plays the same for everyone.
    private static readonly HashSet<string> PerViewerFields = new(StringComparer.Ordinal) { "watched", "favorited", "in_watchlist", "in_progress", "last_watched" };
    private static readonly HashSet<string> PerViewerSorts = new(StringComparer.Ordinal) { "progress", "date_viewed", "plays" };

    public bool IsSmart => Type == "smart";
    /// <summary>It follows a list elsewhere, and only such a one is synced.</summary>
    public bool FollowsList => Type is "mdblist" or "tmdb";

    /// <summary>
    /// Whether a library collection can be a channel's source. The server refuses a Smart collection of anything but movies and series, and one whose
    /// rules or order differ by viewer. What the entry cannot tell is left to the server, which says why on save.
    /// </summary>
    public static bool IsUsable(string type, JsonElement? definition)
    {
        if (type != "smart" || definition is not { ValueKind: JsonValueKind.Object } query) return true;
        if (Text(query, "media_scope") is { Length: > 0 } scope && scope is not ("movie" or "series" or "video")) return false;
        foreach (var group in Items(query, "groups"))
            foreach (var rule in Items(group, "rules"))
                if (Text(rule, "field") is { } field && PerViewerFields.Contains(field)) return false;
        return !(query.TryGetProperty("sort", out var sort) && Text(sort, "field") is { } by && PerViewerSorts.Contains(by));
    }

    internal static string? Text(JsonElement value, string member) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(member, out var text) && text.ValueKind == JsonValueKind.String ? text.GetString() : null;

    private static IEnumerable<JsonElement> Items(JsonElement value, string member) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(member, out var items) && items.ValueKind == JsonValueKind.Array ? items.EnumerateArray() : [];
}

/// <summary>A library a channel can play from.</summary>
public sealed record AdminTvScheduleLibrary(int Id, string Name, string Type)
{
    /// <summary>Holds movies and nothing else.</summary>
    public bool IsMovies => Kind is "movie" or "movies";
    /// <summary>Holds what a channel plays. These are the spellings the server reads as a movie, TV or mixed library, compared trimmed and lowercased.</summary>
    public bool IsVideo => IsMovies || Kind is "series" or "tv" or "show" or "tvshows" or "mixed";
    private string Kind => Type.Trim().ToLowerInvariant();
}

/// <summary>A show the search found.</summary>
public sealed record AdminTvShowHit(string Id, string Title, int? Year);
