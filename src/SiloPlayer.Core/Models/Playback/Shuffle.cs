using System.Text.Json.Serialization;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Core.Models.Playback;

public sealed record ShuffleScopeRequest(string Kind, string Id);

public sealed class ShuffleScope
{
    public string Kind { get; set; } = "";
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string? ParentTitle { get; set; }
}

public sealed class Shuffle
{
    public string Id { get; set; } = "";
    public ShuffleScope Scope { get; set; } = new();
    public MediaItem Current { get; set; } = new();
    public MediaItem Next { get; set; } = new();
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>What the shuffle draws from, such as "Breaking Bad · Season 2" (official ShufflePlayingNext). A
    /// season scope stores the provider's title, so it is named by the number its picks carry.</summary>
    [JsonIgnore] public string ScopeLabel
    {
        get
        {
            var title = Scope.Title;
            if (Scope.Kind == "season")
                title = (Current.SeasonNumber ?? Next.SeasonNumber) is { } number
                    ? SeasonLabels.DisplayName(number)
                    : AppStrings.Get("web.detail.seasons.seasonFallback", fallback: "Season");
            return string.IsNullOrWhiteSpace(Scope.ParentTitle) ? title : $"{Scope.ParentTitle} · {title}";
        }
    }
}
