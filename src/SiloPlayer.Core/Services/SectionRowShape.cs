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
/// What a Home or library row draws (official <c>sectionRowShape</c>, #6555): one rule for the loading placeholder and
/// for the loaded cards, so the placeholder has the card, the artwork shape and the caption of the row that replaces
/// it and nothing moves. Once a row's cards are known they decide; before that the server's own titles
/// (<c>title_key</c>) name some rows' items, and other progress rows are taken to hold video.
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

    /// <summary>
    /// An audiobook's cover is square wherever its card is drawn, among posters too (official
    /// <c>square={item.type === "audiobook"}</c> in <c>SectionItemCard</c> and <c>ItemCard</c>).
    /// </summary>
    public static bool HasSquareCover(string? itemType) => string.Equals(itemType, "audiobook", StringComparison.OrdinalIgnoreCase);

    public static SectionRowShape For(HomeSectionWithItems section)
    {
        ArgumentNullException.ThrowIfNull(section);
        return For(section.SectionType, section.TitleKey, section.Items);
    }

    public static SectionRowShape For(string? sectionType, string? titleKey, IReadOnlyCollection<MediaItem>? items = null)
    {
        var expected = ExpectedItemType(titleKey);
        bool HoldsOnly(params string[] types) => items is { Count: > 0 }
            ? items.All(item => types.Contains(item.Type))
            : expected != null && types.Contains(expected);
        var audiobooks = HoldsOnly("audiobook");
        return sectionType switch
        {
            "collection_posters" => new(SectionRowCard.Collection, SectionRowArtwork.Poster, 1),
            "continue_listening" => new(SectionRowCard.AudiobookSquare, SectionRowArtwork.Square, 0),
            // Continue Watching stays wide whenever it holds any video (official #2362). Only a row made up entirely
            // of books draws covers: square audiobooks, upright ebooks.
            "continue_watching" when HoldsOnly("audiobook", "ebook")
                => new(SectionRowCard.ContinuePoster, audiobooks ? SectionRowArtwork.Square : SectionRowArtwork.Poster, 2),
            // An episode's caption is its series, its episode line and its time left or "Next Episode".
            "continue_watching" or "next_up" => new(SectionRowCard.Landscape, SectionRowArtwork.Wide, 3),
            _ => new(SectionRowCard.Poster, audiobooks ? SectionRowArtwork.Square : SectionRowArtwork.Poster, 0),
        };
    }

    /// <summary>
    /// A row of audiobooks draws its square covers one poster size down (official <c>squarePosterSize</c>). The
    /// audiobook square card has a fixed size of its own.
    /// </summary>
    public string PosterSize(string? profileSize) => Artwork == SectionRowArtwork.Square && Card != SectionRowCard.AudiobookSquare
        ? profileSize == "large" ? "standard" : "compact"
        : profileSize ?? "standard";

    /// <summary>The artwork's height for a card of the given width.</summary>
    public double ArtworkHeight(double cardWidth) => Artwork switch
    {
        SectionRowArtwork.Square => cardWidth,
        SectionRowArtwork.Wide => cardWidth * 9d / 16d,
        _ => cardWidth * 1.5d,
    };
}
