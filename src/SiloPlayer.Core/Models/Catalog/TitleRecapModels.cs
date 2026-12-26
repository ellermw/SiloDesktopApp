namespace SiloPlayer.Core.Models.Catalog;

// "Catch Me Up" on a title page (official #6930, #6941): the parts of the Watch Companion contract the page
// reads. They carry their own TitleRecap names; the player's Watch Companion keeps its own. Every member is
// optional, so a server that sends less still reads.

/// <summary><c>GET /api/v2/capabilities/watch-companion</c>.</summary>
public sealed class TitleRecapCapability
{
    public string? State { get; set; }
    public bool Recaps { get; set; }
}

/// <summary>A title-page read of <c>GET /api/v2/watch/{id}/companion</c>.</summary>
public sealed class TitleRecapRead
{
    public TitleRecapTarget? Target { get; set; }
    public TitleRecapSection? Previously { get; set; }
    public TitleRecapSection? LastSeason { get; set; }
    public TitleRecapSection? SoFar { get; set; }
}

/// <summary>What Play would start, and where the profile stopped in it.</summary>
public sealed class TitleRecapTarget
{
    public string ContentId { get; set; } = "";
    public string FileId { get; set; } = "";
    public double ResumeSeconds { get; set; }
    public bool CatchUpSuggested { get; set; }
}

public sealed class TitleRecapSection
{
    public string State { get; set; } = "";
    public string? Reason { get; set; }
    public string? Language { get; set; }
    public List<TitleRecapBullet>? Bullets { get; set; }
    public List<TitleRecapSentence>? Events { get; set; }
    public double? UpToSeconds { get; set; }
    public TitleRecapRange? Range { get; set; }
    public TitleRecapTranslation? Translation { get; set; }
}

public sealed class TitleRecapBullet
{
    public string Text { get; set; } = "";
    public TitleRecapEpisode? Episode { get; set; }
    public TitleRecapLine? Line { get; set; }
}

/// <summary>One sentence of a recap and the subtitle line it rests on, when it rests on one.</summary>
public sealed class TitleRecapSentence
{
    public string Text { get; set; } = "";
    public TitleRecapLine? Line { get; set; }
}

public sealed class TitleRecapEpisode
{
    public string Id { get; set; } = "";
    public int Season { get; set; }
    public int Number { get; set; }
    public string? Title { get; set; }
}

public sealed class TitleRecapLine
{
    public string Text { get; set; } = "";
    public double StartSeconds { get; set; }
}

public sealed class TitleRecapRange
{
    public int Season { get; set; }
    public int FirstEpisode { get; set; }
    public int LastEpisode { get; set; }
}

public sealed class TitleRecapTranslation
{
    public string State { get; set; } = "";
    public string? Language { get; set; }
}

/// <summary><c>GET /api/v2/watch/{id}/companion/earlier?recapped=true</c>.</summary>
public sealed class TitleRecapEarlier
{
    public List<TitleRecapEarlierItem>? Items { get; set; }
}

public sealed class TitleRecapEarlierItem
{
    public TitleRecapEpisode? Episode { get; set; }
    public List<TitleRecapSentence>? Events { get; set; }
    public string? Synopsis { get; set; }
    public TitleRecapTranslation? Translation { get; set; }
}

/// <summary>How the page names the episode Play starts: its label ("S03E15", or an air date) and title.</summary>
public sealed record TitleRecapPlayEpisode(string? Code, int? Season, int? Episode, string? Title);
