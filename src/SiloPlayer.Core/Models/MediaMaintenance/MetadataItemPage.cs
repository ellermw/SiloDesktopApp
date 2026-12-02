namespace SiloPlayer.Core.Models.MediaMaintenance;

public sealed record MetadataItemQuery(int? LibraryId = null, string? Search = null, string? Type = null,
    bool Locked = false, bool MissingArtwork = false, int Limit = 50, string? Cursor = null);

public sealed class MetadataItemPage
{
    public List<MetadataItemRow> Items { get; init; } = [];
    public Api.BrowsePage Page { get; init; } = new();
}

public sealed class MetadataItemRow
{
    public string ContentId { get; init; } = "";
    public string Type { get; init; } = "";
    public string Title { get; init; } = "";
    public int? Year { get; init; }
    public string Status { get; init; } = "";
    public List<string> LibraryIds { get; init; } = [];
    public string? PosterUrl { get; init; }
    public int LockCount { get; init; }
    public bool MissingArtwork { get; init; }
}
