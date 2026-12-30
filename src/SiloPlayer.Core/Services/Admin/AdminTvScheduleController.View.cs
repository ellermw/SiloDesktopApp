using SiloPlayer.Core.Localization;
using Draft = SiloPlayer.Core.Services.Admin.AdminTvScheduleDraft;
using Text = SiloPlayer.Core.Services.Admin.AdminTvScheduleText;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>The ways to play on offer: the two date orders are one, with a direction under it.</summary>
public enum AdminTvOrderChoice { ShuffleShows, Shuffle, Date, Added, Collection }

/// <summary>What "How it plays" shows: the ways on offer, and the settings of the chosen one.</summary>
public sealed record AdminTvOrderView
{
    public required AdminTvOrderChoice Chosen { get; init; }
    public required IReadOnlyList<AdminTvOrderChoice> Offered { get; init; }
    /// <summary>How often shows play and how many episodes a turn are asked, with what each choice does.</summary>
    public bool AsksTurns { get; init; }
    public string BalanceHelp { get; init; } = "";
    public string PerTurnHelp { get; init; } = "";
    /// <summary>Where a show starts is asked.</summary>
    public bool AsksStart { get; init; }
    /// <summary>Which way the dates run is asked.</summary>
    public bool AsksDirection { get; init; }
    /// <summary>The button that draws another order, or null where there is nothing to draw.</summary>
    public string? Reshuffle { get; init; }
    /// <summary>Beside it: that a new order waits to be saved, or whether the order changes by itself.</summary>
    public string ReshuffleStatus { get; init; } = "";
    /// <summary>What the server refused, or why the chosen order cannot be saved. For the collection's own order it stands at its card.</summary>
    public string? Refusal { get; init; }
    /// <summary>What each way does, said of what the channel holds.</summary>
    public required IReadOnlyDictionary<AdminTvOrderChoice, string> Help { get; init; }

    public bool HasSettings => AsksTurns || AsksStart || AsksDirection || Reshuffle != null;

    public static string NameOf(AdminTvOrderChoice choice) => Text.T(choice switch
    {
        AdminTvOrderChoice.ShuffleShows => "builder.how.shows",
        AdminTvOrderChoice.Shuffle => "builder.order.shuffle",
        AdminTvOrderChoice.Date => "builder.how.date",
        AdminTvOrderChoice.Added => "builder.order.added",
        _ => "builder.order.collectionOrder",
    });
}

public sealed partial class AdminTvScheduleController
{
    /// <summary>The refusal of a member or of anything inside it.</summary>
    private string? RefusalOf(string member) => _refusals.Where(refusal => refusal.Key.StartsWith(member, StringComparison.Ordinal)).Select(refusal => refusal.Value).FirstOrDefault();

    /// <summary>An existing channel's rule was emptied: such a rule is not stored, and the sources say what is missing.</summary>
    private bool IsEmptied => _channelId != null && Dirty && SelectsNothing;

    public string? SourcesRefusal => _refusals.GetValueOrDefault("sources.library_collection_ids") ?? _refusals.GetValueOrDefault("sources.series_ids")
        ?? _refusals.GetValueOrDefault("sources.match") ?? _refusals.GetValueOrDefault("sources") ?? (IsEmptied ? Text.T("builder.save.needsPick") : null);
    public string? RulesRefusal => RefusalOf("filter");
    public string? VersionsRefusal => RefusalOf("versions");
    public string? EpisodesRefusal => RefusalOf("episodes");

    // --- The rules -----------------------------------------------------------------------------------------------------------------

    /// <summary>What the rules do now: narrow what is picked, or choose from everything.</summary>
    public string RulesHelp => Text.T(Rule.HasSources
        ? Draft.FinishedGroups(Rule.Filter).Count > 0 ? "builder.what.filtersPicked" : "builder.what.filtersOptional"
        : Rule.SelectsNothing ? "builder.what.filtersNone" : "builder.what.filtersAll");

    /// <summary>How many lines are ignored until they are filled in, or null.</summary>
    public string? UnfinishedNote => Rule.UnfinishedRules is > 0 and var count
        ? Text.T("builder.plays.unfinished", ("count", count), ("count_text", Text.Plain(count))) : null;

    /// <summary>The sentence over the rules, with places for its controls.</summary>
    public IReadOnlyList<AdminTvSentencePart> Sentence => Text.Sentence(Rule.Filter.LibraryIds.Count,
        Rule.Filter.LibraryIds.Any(id => _allLibraries.Any(library => library.Id == id)), Rule.Filter.Groups.Count > 0);

    /// <summary>Movies by the rule's own words, or because the libraries it names hold nothing else.</summary>
    public bool PlaysMoviesOnly => Rule.Scope == "movie" || Rule.Filter.LibraryIds.Count > 0
        && Rule.Filter.LibraryIds.All(id => _allLibraries.FirstOrDefault(library => library.Id == id) is { IsMovies: true });

    // --- The episodes ---------------------------------------------------------------------------------------------------------------

    public bool ShowsEpisodes => !PlaysMoviesOnly || EpisodesRefusal != null;

    /// <summary>What is chosen of the episodes, for the closed part.</summary>
    public string EpisodesSummary
    {
        get
        {
            var facts = new List<string>();
            if (Rule.SkipsSpecials) facts.Add(Text.T("builder.episodes.noSpecials"));
            if (Rule.Words is { Count: > 0 } words) facts.Add(Text.T("builder.episodes.mentioning", ("words", AppStrings.JoinList([.. words]))));
            return facts.Count > 0 ? string.Join(Text.Separator, facts) : Text.T("builder.episodes.all");
        }
    }

    // --- How it plays -----------------------------------------------------------------------------------------------------------------

    /// <summary>The stored rule repeats one shuffle, and nothing was changed yet.</summary>
    private bool HasFixedOrder => _stored is { RepeatsOneOrder: true } && !_changes && !NeedsResave;

    public AdminTvOrderView Order
    {
        get
        {
            var (movies, fixedOrder) = (PlaysMoviesOnly, HasFixedOrder);
            // One picked show takes every turn itself: how often and how many say nothing.
            var oneShow = Rule.SeriesIds.Count == 1 && Rule.CollectionIds.Count == 0;
            var showsOnly = Rule.Scope == "series" || Rule.SeriesIds.Count > 0 && Rule.CollectionIds.Count == 0;
            // The shows the saved channel plays have a place already, wherever a show would start.
            var began = oneShow && _airing && _stored?.SeriesIds.Contains(Rule.SeriesIds[0]) == true;
            // Its start can be drawn again until it has aired.
            var startOpen = oneShow && Rule.StartsRandom && !began;
            var collectionOrder = Rule.AllowsCollectionOrder(Collections);
            var chosen = Rule.Ordering switch
            {
                Draft.OldestFirst or Draft.NewestFirst => AdminTvOrderChoice.Date,
                Draft.ShuffleShows => movies ? AdminTvOrderChoice.Shuffle : AdminTvOrderChoice.ShuffleShows,
                Draft.RecentlyAdded => AdminTvOrderChoice.Added,
                Draft.CollectionOrder => AdminTvOrderChoice.Collection,
                _ => AdminTvOrderChoice.Shuffle,
            };
            var offered = new List<AdminTvOrderChoice>();
            // With movies alone there are no shows to take turns.
            if (!movies) offered.Add(AdminTvOrderChoice.ShuffleShows);
            offered.AddRange([AdminTvOrderChoice.Shuffle, AdminTvOrderChoice.Date, AdminTvOrderChoice.Added]);
            // Chosen and no longer possible, it stays and says why.
            if (collectionOrder == true || Rule.Ordering == Draft.CollectionOrder) offered.Add(AdminTvOrderChoice.Collection);
            var turns = chosen == AdminTvOrderChoice.ShuffleShows;
            // One show that has begun plays on in order: there is nothing left to set. In episode order there is nothing to draw but where it starts.
            var draws = chosen == AdminTvOrderChoice.Shuffle || turns && !began && (!oneShow || startOpen);
            return new()
            {
                Chosen = chosen,
                Offered = offered,
                AsksTurns = turns && !oneShow,
                BalanceHelp = Text.T(Rule.ByLength ? "builder.how.balanceLengthHelp" : showsOnly ? "builder.how.balanceEqualShows" : "builder.how.balanceEqualHelp"),
                PerTurnHelp = Text.T(fixedOrder ? "builder.how.perTurnLater" : "builder.how.perTurnHelp"),
                AsksStart = turns && !began,
                AsksDirection = chosen == AdminTvOrderChoice.Date,
                Reshuffle = !draws ? null : Text.T(startOpen && turns ? "builder.how.redrawStart" : "builder.order.reshuffle"),
                ReshuffleStatus = !draws ? "" : Rule.Seed != null ? Text.T("builder.how.reshuffled")
                    : fixedOrder ? Text.T("builder.how.fixedOrder")
                    : startOpen && turns ? "" : Text.T("builder.how.freshOrder"),
                Refusal = _refusals.GetValueOrDefault("ordering") ?? _refusals.GetValueOrDefault("seed") ?? RefusalOf("rotation")
                    ?? (Rule.Ordering == Draft.CollectionOrder && collectionOrder == false ? Text.T("builder.how.collectionGone") : null),
                Help = Enum.GetValues<AdminTvOrderChoice>().ToDictionary(choice => choice, choice => Text.T(choice switch
                {
                    AdminTvOrderChoice.Shuffle => movies ? "builder.how.moviesOnlyHelp" : showsOnly ? "builder.how.episodesOnlyHelp" : "builder.how.everythingHelp",
                    AdminTvOrderChoice.ShuffleShows => oneShow ? "builder.how.oneShowHelp" : showsOnly ? "builder.how.showsOnlyHelp" : "builder.how.showsHelp",
                    AdminTvOrderChoice.Date => "builder.how.dateHelp",
                    AdminTvOrderChoice.Added => "builder.how.addedHelp",
                    _ => "builder.how.collectionHelp",
                })),
            };
        }
    }
}
