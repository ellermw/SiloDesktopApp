namespace SiloPlayer.Core.Models.Images;

/// <summary>The part of GET /api/v2/images/capabilities the width selection reads. Every member is optional: an older server has fewer.</summary>
public sealed class ImageCapabilities
{
    public string? State { get; set; }
    public bool Allowed { get; set; }
    /// <summary>Slot ("poster", "backdrop", "logo", "still", "photo") to the query parameter that takes its width.</summary>
    public Dictionary<string, string>? SlotWidthParams { get; set; }
    /// <summary>Image type to the widths its named sizes have.</summary>
    public Dictionary<string, ImageSizeWidths>? Widths { get; set; }
}

public sealed class ImageSizeWidths
{
    public int Small { get; set; }
    public int Medium { get; set; }
    public int Large { get; set; }
}

/// <summary>What one server said about slot widths. Kept across starts so the first screen is sized without waiting for the read.</summary>
public sealed class ArtworkLadders
{
    public Dictionary<string, string> SlotWidthParams { get; set; } = [];
    public Dictionary<string, ImageSizeWidths> Widths { get; set; } = [];
}
