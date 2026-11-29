using SiloPlayer.Core.Models.Home;

namespace SiloPlayer.Core.Models.Catalog;

public class RecommendationsResponse
{
    public List<RecommendationRow> Rows { get; set; } = [];
}

public class DiscoverResponse
{
    public List<DiscoverRow> Rows { get; set; } = [];
}

public class DiscoverRow
{
    public string Type { get; set; } = "";
    [System.Text.Json.Serialization.JsonPropertyName("title")]
    public string Label { get; set; } = "";
    /// <summary>Optional <c>home.section.*</c> key for the server-worded <see cref="Label"/>.</summary>
    public string? TitleKey { get; set; }
    public Dictionary<string, string>? TitleArgs { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("kind")]
    public string? SectionKind { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("key")]
    public string? SectionKey { get; set; }
    public List<MediaItem> Items { get; set; } = [];
}

public class RecommendationSectionResponse
{
    public string Kind { get; set; } = "";
    public string? Key { get; set; }
    public string Type { get; set; } = "";
    [System.Text.Json.Serialization.JsonPropertyName("title")]
    public string Label { get; set; } = "";
    /// <summary>Optional <c>home.section.*</c> key for the server-worded <see cref="Label"/>.</summary>
    public string? TitleKey { get; set; }
    public Dictionary<string, string>? TitleArgs { get; set; }
    public List<MediaItem> Items { get; set; } = [];
}

public class RecommendationRow
{
    public string Type { get; set; } = "";
    [System.Text.Json.Serialization.JsonPropertyName("title")]
    public string Label { get; set; } = "";
    /// <summary>Optional <c>home.section.*</c> key for the server-worded <see cref="Label"/>.</summary>
    public string? TitleKey { get; set; }
    public Dictionary<string, string>? TitleArgs { get; set; }
    public string? Kind { get; set; }
    public string? Key { get; set; }
    public List<RecommendationItem> Items { get; set; } = [];
}

public class RecommendationItem : MediaItem
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string MediaItemId { get => ContentId; set => ContentId = value; }
    public double Score { get; set; }
}

public class TasteProfileResponse
{
    public List<string> TopGenres { get; set; } = [];
    public List<string> FavoriteDirectors { get; set; } = [];
    public Dictionary<string, int> SignalCounts { get; set; } = [];
    public DateTimeOffset? UpdatedAt { get; set; }
}
