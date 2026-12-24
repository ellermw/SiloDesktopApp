using System.Text.Json;

namespace SiloPlayer.Core.Models.Catalog;

public sealed class UnavailableEpisodesCapability
{
    public string? State { get; set; }
    public bool? Allowed { get; set; }
    public bool IsAvailable => State == "available" && Allowed != false;
}

public sealed class CatalogSeasonRequestState
{
    public string? State { get; set; }
    public int? SeasonNumber { get; set; }
    public int? TmdbId { get; set; }
    public bool? RequestedByViewer { get; set; }
    public bool Following { get; set; }
    public JsonElement Request { get; set; }
}
