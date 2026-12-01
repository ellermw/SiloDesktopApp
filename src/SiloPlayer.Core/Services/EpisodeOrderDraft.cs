using SiloPlayer.Core.Models.Catalog;

namespace SiloPlayer.Core.Services;

/// <summary>The episode order pickers use explicit providers, including for file naming.</summary>
public sealed record EpisodeOrderDraft(string Source, string OrderId, string Files, string Layout)
{
    public string StructureOf(string libraryProvider) => Source == "library" ? libraryProvider : Source;

    public EpisodeOrderDraft Normalized(string libraryProvider)
        => Files == "order" && (Source == "library" || OrderId.Length == 0)
            ? this with { Files = StructureOf(libraryProvider) }
            : this;

    public static EpisodeOrderDraft DraftOf(EpisodeOrderChoice choice, string libraryProvider)
    {
        var source = choice.Provider is "tvdb" or "tmdb" ? choice.Provider : "library";
        var structure = source == "library" ? libraryProvider : source;
        var files = choice.FileOrder is "order" or "tvdb" or "tmdb" ? choice.FileOrder : structure;
        var layout = choice.Layout is "absolute" or "custom" ? choice.Layout : "seasons";
        return new EpisodeOrderDraft(source, choice.OrderId, files, layout).Normalized(libraryProvider);
    }

    public EpisodeOrderChoice ChoiceOf(string libraryProvider)
    {
        var draft = Normalized(libraryProvider);
        var followsLibrary = draft.Source == "library";
        return new(followsLibrary ? "" : draft.Source, followsLibrary ? "" : draft.OrderId,
            draft.Files == draft.StructureOf(libraryProvider) ? "" : draft.Files, draft.Layout);
    }

    public static bool SameBase(EpisodeOrderChoice first, EpisodeOrderChoice second)
        => first.Provider == second.Provider && first.OrderId == second.OrderId && first.FileOrder == second.FileOrder;
}
