using SiloPlayer.Core.Models.Home;

namespace SiloPlayer.Core.Services;

/// <summary>The card a Home row draws.</summary>
public enum SectionRowCard
{
    Poster,
    AudiobookSquare,
    ContinuePoster,
    Landscape,
    Collection,
}

/// <summary>The shape of a row's artwork: upright 2:3, square or 16:9.</summary>
public enum SectionRowArtwork
{
    Poster,
    Square,
    Wide,
}

/// <summary>
/// What a Home row draws, decided from the layout alone so its loading placeholder has the card, the artwork shape
/// and the caption of the row that replaces it and nothing moves (official <c>sectionRowShape</c>, #6555). The cards
/// are the ones <c>SectionRow</c> draws; the server's own titles (<c>title_key</c>) name some rows' items, and other
/// progress rows are taken to hold episodes.
/// </summary>
/// <param name="CaptionLines">
/// Text lines under the artwork of a card whose caption sizes to its text (the progress cards and collection cards).
/// Poster and audiobook square cards have a fixed height of their own, so it is 0 for them.
/// </param>
public readonly record struct SectionRowShape(SectionRowCard Card, SectionRowArtwork Artwork, int CaptionLines)
{
    private static readonly Dictionary<string, string> ItemTypeByTitleKey = new(StringComparer.Ordinal)
    {
        ["home.section.continueListening"] = "audiobook",
        ["home.section.continueReading"] = "ebook",
        ["home.section.recentlyAddedAudiobooks"] = "audiobook",
        ["home.section.recentlyAddedTv"] = "episode",
        ["home.section.recentlyReleasedAudiobooks"] = "audiobook",
        ["home.section.recentlyReleasedEpisodes"] = "episode",
        ["home.section.recentlyReleasedEpisodesIn"] = "episode",
    };

    /// <summary>The item type the server's own title names, or null for any other title.</summary>
    public static string? ExpectedItemType(string? titleKey)
        => titleKey != null && ItemTypeByTitleKey.TryGetValue(titleKey, out var type) ? type : null;

    public static SectionRowShape For(HomeSectionWithItems section)
    {
        ArgumentNullException.ThrowIfNull(section);
        return For(section.SectionType, section.TitleKey);
    }

    public static SectionRowShape For(string? sectionType, string? titleKey)
    {
        var expected = ExpectedItemType(titleKey);
        return sectionType switch
        {
            "collection_posters" => new(SectionRowCard.Collection, SectionRowArtwork.Poster, 1),
            "continue_listening" => new(SectionRowCard.AudiobookSquare, SectionRowArtwork.Square, 0),
            // A Continue Watching row of books draws covers: square audiobooks, upright ebooks.
            "continue_watching" when expected == "audiobook" => new(SectionRowCard.ContinuePoster, SectionRowArtwork.Square, 2),
            "continue_watching" when expected == "ebook" => new(SectionRowCard.ContinuePoster, SectionRowArtwork.Poster, 2),
            // An episode's caption is its series, its episode line and its time left or "Next Episode".
            "continue_watching" or "next_up" => new(SectionRowCard.Landscape, SectionRowArtwork.Wide, 3),
            _ => new(SectionRowCard.Poster, SectionRowArtwork.Poster, 0),
        };
    }

    /// <summary>The artwork's height for a card of the given width.</summary>
    public double ArtworkHeight(double cardWidth) => Artwork switch
    {
        SectionRowArtwork.Square => cardWidth,
        SectionRowArtwork.Wide => cardWidth * 9d / 16d,
        _ => cardWidth * 1.5d,
    };
}
