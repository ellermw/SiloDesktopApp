namespace SiloPlayer.Core.Models.Catalog;

/// <summary><c>listCatalogCustomTags</c> (official #5820).</summary>
public sealed class CatalogCustomTags
{
    public List<CatalogCustomTag>? Items { get; set; }
}

public sealed class CatalogCustomTag
{
    public string Tag { get; set; } = "";
    public int TitleCount { get; set; }
}
