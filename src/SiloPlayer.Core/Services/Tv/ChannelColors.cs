namespace SiloPlayer.Core.Services.Tv;

/// <summary>
/// The eleven channel colors as the dark theme draws them (WebUI <c>app.css</c>, "TV channel colors"). The server stores a name
/// and only ever adds names: one this build does not know reads as none.
/// </summary>
public static class ChannelColors
{
    /// <param name="Tile">The tile's fill, under white text (0xRRGGBB).</param>
    /// <param name="Accent">The same hue as a mark on the page's own surface: a progress bar, a swatch.</param>
    /// <param name="Edged">The tile sits close to a dark page and gets an edge of its accent.</param>
    public readonly record struct Shade(uint Tile, uint Accent, bool Edged);

    // In the administrator's picker's order. Slate, the last, is the grey a placeholder avoids.
    private static readonly (string Name, Shade Shade)[] All =
    [
        ("red", new(0xDC2626, 0xF87171, false)),
        ("orange", new(0xC2410C, 0xFB923C, false)),
        ("amber", new(0xB45309, 0xFBBF24, false)),
        ("green", new(0x15803D, 0x4ADE80, false)),
        ("teal", new(0x0F766E, 0x2DD4BF, false)),
        ("cyan", new(0x0E7490, 0x22D3EE, false)),
        ("blue", new(0x2563EB, 0x60A5FA, false)),
        ("indigo", new(0x4F46E5, 0x818CF8, true)),
        ("purple", new(0x7E22CE, 0xC084FC, true)),
        ("pink", new(0xBE185D, 0xF472B6, false)),
        ("slate", new(0x475569, 0x94A3B8, true)),
    ];

    public static Shade? Of(string? color)
    {
        foreach (var (name, shade) in All)
            if (name == color) return shade;
        return null;
    }

    /// <summary>A color for a channel that was given none and has no logo to take one from: always the same one for a name.</summary>
    public static Shade Placeholder(string name)
    {
        uint hash = 0;
        foreach (var rune in name.EnumerateRunes()) hash = unchecked(hash * 31 + (uint)rune.Value);
        return All[hash % (uint)(All.Length - 1)].Shade;
    }

    /// <summary>The color a kind of program is marked with; null for a kind this build does not know.</summary>
    public static Shade? OfKind(string? kind) => Of(kind switch
    {
        "movie" => "purple",
        "series" => "blue",
        "sports" => "green",
        "news" => "amber",
        "kids" => "pink",
        "music" => "red",
        "documentary" => "teal",
        "shopping" => "slate",
        _ => null,
    });
}
