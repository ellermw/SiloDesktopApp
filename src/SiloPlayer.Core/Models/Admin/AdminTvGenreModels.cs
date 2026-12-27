namespace SiloPlayer.Core.Models.Admin;

// Read models of "One channel per genre" (official Silo Server cd3a4e46d, contracts/api/v2/openapi.json). Only the members the dialog
// uses are declared; a member a server leaves out stays at its default.

/// <summary>A virtual channel, as far as a genre is matched against it.</summary>
public sealed record AdminTvGenreChannel
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string? Number { get; init; }
}

/// <summary>What one draft of a bulk creation became, or on a dry run would become.</summary>
public sealed record AdminTvGenreBulkItem
{
    public string? Number { get; init; }
    /// <summary>Movies and series the rule selects now; only on a dry run of a draft with a rule.</summary>
    public long? TitleCount { get; init; }
    public long? MovieCount { get; init; }
    public long? SeriesCount { get; init; }
    /// <summary>What building the new channel's schedule found.</summary>
    public IReadOnlyList<string>? Warnings { get; init; }
}
