using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Admin;
using Draft = SiloPlayer.Core.Services.Admin.AdminTvScheduleDraft;
using Text = SiloPlayer.Core.Services.Admin.AdminTvScheduleText;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>A show or a library collection that was picked.</summary>
/// <param name="Note">What it is: "Show", the collection's type, or that it cannot be used any more.</param>
/// <param name="Seasons">The seasons that play, in words; null where there is nothing to choose.</param>
public sealed record AdminTvPickedSource(string Id, bool IsShow, string Name, string Note, string? Seasons);

/// <summary>A row of the search's list.</summary>
/// <param name="IsPicked">A show that is in already: marked, and not to be picked again.</param>
public sealed record AdminTvSourceHit(string Id, bool IsShow, string Name, string Note, bool IsPicked, bool CanPick);

/// <summary>The seasons of one picked show, as its menu lists them.</summary>
/// <param name="IsAll">Nothing is ticked: all of them play, new ones too.</param>
public sealed record AdminTvSeasonMenu(string Summary, bool IsAll, bool IsLoading, bool HasFailed, IReadOnlyList<AdminTvSeasonRow> Rows);

public sealed record AdminTvSeasonRow(int Number, string Name, bool IsChosen);

public sealed partial class AdminTvScheduleController
{
    /// <summary>How many shows and how many collections the search lists.</summary>
    public const int Listed = 6;
    /// <summary>The search finds a show by most of a word, not by its first letters.</summary>
    private const int WholeWord = 4;
    private const int TitlesAtOnce = 4;
    private static readonly TimeSpan SearchRest = TimeSpan.FromMilliseconds(250);

    private readonly Dictionary<string, string> _titles = new(StringComparer.Ordinal);
    private readonly HashSet<string> _titlesAsked = new(StringComparer.Ordinal);
    private readonly Queue<string> _titlesWaiting = new();
    private int _titlesReading;
    private readonly Dictionary<string, IReadOnlyList<int>> _seasons = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _seasonReads = new(StringComparer.Ordinal);
    private IReadOnlyList<AdminTvScheduleLibrary> _allLibraries = [];
    private HashSet<int>? _confirmedLibraries;
    private TaskCompletionSource? _readingLibraries;
    private int _libraryRead;
    private bool _collectionsReading;
    private CancellationTokenSource? _searching;
    private IReadOnlyList<AdminTvShowHit> _shows = [];
    private bool _searchFailed;

    // --- What it is made from ----------------------------------------------------------------------------------------------

    /// <summary>The library collections, or null while they are not known.</summary>
    public IReadOnlyList<AdminTvSourceCollection>? Collections { get; private set; }
    public bool CollectionsFailed { get; private set; }

    /// <summary>The libraries to offer: those that hold video, and any the rule already names.</summary>
    public IReadOnlyList<AdminTvScheduleLibrary> Libraries =>
        [.. _allLibraries.Where(library => library.IsVideo || Rule.Filter.LibraryIds.Contains(library.Id))];
    public IReadOnlyList<int> GoneLibraries => _confirmedLibraries is { } confirmed
        ? [.. Rule.Filter.LibraryIds.Where(id => !confirmed.Contains(id))]
        : [];
    public bool AllLibrariesGone => GoneLibraries is { Count: > 0 } gone && gone.Count == Rule.Filter.LibraryIds.Count;
    public bool LibrariesLoading => _readingLibraries != null;
    public Task? PendingLibraries => Rule.Filter.LibraryIds.Count > 0 && _confirmedLibraries == null ? _readingLibraries?.Task : null;
    public bool LibrariesFailed { get; private set; }

    public Task RetryLibrariesAsync() => LibrariesFailed ? ReadLibrariesAsync(again: true) : Task.CompletedTask;

    public Task RetryCollectionsAsync() => ReadCollectionsAsync(again: true);

    private async Task ReadCollectionsAsync(bool again)
    {
        if (_collectionsReading || _disposed) return;
        _collectionsReading = true;
        try
        {
            Collections = await _api.CollectionsAsync(_owner, again, _life.Token);
            if (_disposed) return;
            CollectionsFailed = false;
            // Whether the rule plays nothing until it is saved again is known now, and the preview shows what that save makes of it.
            AskPreview();
        }
        catch (Exception) when (!IsOver) { CollectionsFailed = true; }
        catch (Exception) { return; }
        finally { _collectionsReading = false; }
        Raise();
    }

    private async Task ReadLibrariesAsync(bool again)
    {
        if (IsOver || LibrariesLoading) return;
        var reading = _readingLibraries = new(TaskCreationOptions.RunContinuationsAsynchronously);
        LibrariesFailed = false;
        if (_started) Drawn?.Invoke();
        try
        {
            // A reload can finish while an older list is still in flight. Only the read
            // started for the current rule can decide whether its libraries are gone.
            int read;
            do
            {
                read = _libraryRead;
                try
                {
                    var libraries = await _api.LibrariesAsync(_owner, _life.Token, again);
                    if (IsOver) return;
                    if (read == _libraryRead)
                    {
                        _allLibraries = libraries;
                        _confirmedLibraries = again ? libraries.Select(library => library.Id).ToHashSet() : null;
                    }
                }
                catch (Exception) when (!IsOver)
                {
                    LibrariesFailed = read == _libraryRead;
                }
                again = true;
            }
            while (read != _libraryRead);
        }
        catch (Exception) when (IsOver) { return; }
        finally
        {
            _readingLibraries = null;
            reading.SetResult();
        }
        AskPreview();
        Raise();
    }

    private bool IsOver => _disposed || _life.IsCancellationRequested || !_owner.IsCurrent;

    /// <summary>Reads the names of the shows a stored rule holds, each once and a few at a time.</summary>
    private void ReadTitles()
    {
        if (!_started) return;
        foreach (var id in Rule.SeriesIds)
            if (!_titles.ContainsKey(id) && _titlesAsked.Add(id)) _titlesWaiting.Enqueue(id);
        while (_titlesReading < TitlesAtOnce && _titlesWaiting.Count > 0) _ = ReadTitleAsync(_titlesWaiting.Dequeue());
    }

    private async Task ReadTitleAsync(string id)
    {
        _titlesReading++;
        try
        {
            // One without a name, or gone, keeps its number.
            if (await _api.TitleAsync(_owner, id, _life.Token) is { Length: > 0 } title && !_disposed)
            {
                _titles[id] = title;
                Drawn?.Invoke();
            }
        }
        catch (Exception) { }
        finally { _titlesReading--; }
        if (!IsOver) ReadTitles();
    }

    // --- What is picked ------------------------------------------------------------------------------------------------------

    /// <summary>The shows, then the collections, each in the order it was picked.</summary>
    public IReadOnlyList<AdminTvPickedSource> Picked =>
    [
        .. Rule.SeriesIds.Select(id => new AdminTvPickedSource(id, true, ShowName(id), Text.T("builder.sources.show"),
            // Kept, and not shown, while the channel plays movies alone.
            Rule.Scope == "movie" ? null : SeasonSummary(id))),
        .. Rule.CollectionIds.Select(id => Collections?.FirstOrDefault(collection => collection.Id == id) is { } collection
            ? new AdminTvPickedSource(id, false, collection.Title, NoteOf(collection), null)
            : new AdminTvPickedSource(id, false, Text.T("rule.collection.unknown", ("id", id)), Text.T("rule.collection.label"), null)),
    ];

    /// <summary>
    /// "Include titles in any of these, all of these" is asked. No title is in two shows, so it says something only of a collection; shows alone that are
    /// still set to all of them play nothing, so it stays there to be changed.
    /// </summary>
    public bool AsksMatch => (Rule.CollectionIds.Count > 0 || Rule.MatchesAll) && Rule.CollectionIds.Count + Rule.SeriesIds.Count > 1;

    public bool ShowsFull => Rule.SeriesIds.Count >= Draft.MaxSeries;
    public bool CollectionsFull => Rule.CollectionIds.Count >= Draft.MaxCollections;

    public void Pick(AdminTvSourceHit hit)
    {
        if (!hit.CanPick || IsBusy) return;
        if (hit.IsShow)
        {
            if (ShowsFull || Rule.SeriesIds.Contains(hit.Id)) return;
            _titles[hit.Id] = hit.Name;
            ClearSearch();
            Edit(Rule with { SeriesIds = [.. Rule.SeriesIds, hit.Id] });
        }
        else
        {
            if (CollectionsFull || Rule.CollectionIds.Contains(hit.Id)) return;
            ClearSearch();
            Edit(Rule with { CollectionIds = [.. Rule.CollectionIds, hit.Id] });
        }
    }

    public void Remove(AdminTvPickedSource picked) => Edit(picked.IsShow
        ? Rule with { SeriesIds = [.. Rule.SeriesIds.Where(id => id != picked.Id)], Seasons = Rule.Seasons.Where(show => show.Key != picked.Id).ToDictionary() }
        : Rule with { CollectionIds = [.. Rule.CollectionIds.Where(id => id != picked.Id)] });

    private string ShowName(string id) => _titles.TryGetValue(id, out var title) ? title : Text.T("rule.series.unknown", ("id", id));

    private static string NoteOf(AdminTvSourceCollection collection) => collection.Usable ? TypeLabel(collection) : Text.T("builder.sources.unusable");

    /// <summary>"Manual", "Smart", or "Synced list · MDBList" (WebUI <c>collectionTypeLabel</c>).</summary>
    public static string TypeLabel(AdminTvSourceCollection collection)
    {
        static string Word(string name, string english) => AppStrings.Get("web.collections.types." + name, null, english);
        if (collection.Type == "manual") return Word("kindManual", "Manual");
        if (collection.IsSmart) return Word("kindSmart", "Smart");
        var synced = Word("kindSynced", "Synced list");
        var source = (collection.Type, collection.SourceMode) switch
        {
            ("mdblist", _) => Word("sourceMdblist", "MDBList"),
            ("tmdb", "tmdb_list") => Word("sourceTmdbList", "TMDB list"),
            ("tmdb", "tmdb_collection") => Word("sourceTmdbFranchise", "TMDB franchise"),
            ("tmdb", "tmdb_discover") => Word("sourceTmdbDiscover", "TMDB Discover"),
            ("tmdb", _) => Word("sourceTmdbChart", "TMDB chart"),
            _ => null,
        };
        return source == null ? synced : synced + Text.Separator + source;
    }

    // --- The search ------------------------------------------------------------------------------------------------------------

    /// <summary>The search as it is typed.</summary>
    public string Typed { get; private set; } = "";
    /// <summary>The words typed are not searched for yet.</summary>
    public bool IsSearching { get; private set; }

    public void SetSearch(string typed)
    {
        if (typed == Typed || _disposed) return;
        var before = Typed.Trim();
        Typed = typed;
        var words = typed.Trim();
        if (words != before)
        {
            Cancel(ref _searching);
            (_searchFailed, IsSearching) = (false, words.Length > 0 && !ShowsFull);
            // What the last search found stays until the next answer, so that the list keeps its height.
            if (words.Length == 0) _shows = [];
            if (IsSearching) _ = SearchAsync(words);
        }
        Drawn?.Invoke();
    }

    /// <summary>The box is emptied after a pick: it is the place to add the next one.</summary>
    private void ClearSearch() => SetSearch("");

    private async Task SearchAsync(string words)
    {
        using var search = CancellationTokenSource.CreateLinkedTokenSource(_life.Token);
        _searching = search;
        try
        {
            await Task.Delay(SearchRest, _time, search.Token);
            var found = await _api.ShowsAsync(_owner, words, search.Token);
            if (search.IsCancellationRequested) return;
            _shows = found;
        }
        catch (Exception) when (!search.IsCancellationRequested && _owner.IsCurrent) { (_searchFailed, _shows) = (true, []); }
        catch (Exception) { return; }
        finally { if (ReferenceEquals(_searching, search)) _searching = null; }
        IsSearching = false;
        Drawn?.Invoke();
    }

    private static void Cancel(ref CancellationTokenSource? source)
    {
        source?.Cancel();
        source = null;
    }

    /// <summary>
    /// What the search lists: shows the server found, then library collections by name, those that cannot be used last. Without words, the collections alone.
    /// </summary>
    public IReadOnlyList<AdminTvSourceHit> Hits
    {
        get
        {
            var words = Typed.Trim();
            var collections = (Collections ?? []).Where(collection => !Rule.CollectionIds.Contains(collection.Id)
                    && (words.Length == 0 || collection.Title.Contains(words, StringComparison.OrdinalIgnoreCase)))
                .OrderBy(collection => (collection.Usable ? 0 : 2) + (ListsFirst && !collection.FollowsList ? 1 : 0)).Take(Listed);
            return
            [
                .. _shows.Take(ShowsFull ? 0 : Listed).Select(show =>
                {
                    var picked = Rule.SeriesIds.Contains(show.Id);
                    var note = Text.T(picked ? "builder.sources.added" : "builder.sources.show");
                    // A year is not a count: the same digits in every language.
                    return new AdminTvSourceHit(show.Id, true, show.Title, show.Year is { } year ? note + Text.Separator + year.ToString(System.Globalization.CultureInfo.InvariantCulture) : note,
                        picked, !picked);
                }),
                .. collections.Select(collection => new AdminTvSourceHit(collection.Id, false, collection.Title, NoteOf(collection), false, collection.Usable && !CollectionsFull)),
            ];
        }
    }

    /// <summary>The line under the list: that it is being filled, or why it is empty.</summary>
    public string SearchStatus
    {
        get
        {
            if (ShowsFull) return Text.T("builder.sources.seriesFull", ("limit", Text.Plain(Draft.MaxSeries)));
            if (IsSearching || Collections == null && !CollectionsFailed) return Text.T("common.loading");
            if (_searchFailed) return Text.T("rule.series.searchFailed");
            return Hits.Count > 0 ? "" : Text.T(Typed.Trim().Length < WholeWord ? "builder.sources.typeToFind" : "builder.sources.noneFound");
        }
    }

    // --- The seasons of a show --------------------------------------------------------------------------------------------------

    private static string SeasonName(int season) => season == 0 ? Text.T("builder.sources.specials") : Text.T("builder.sources.season", ("number", Text.Plain(season)));

    private IReadOnlyList<int> ChosenSeasons(string id) => Rule.Seasons.TryGetValue(id, out var chosen) ? chosen : [];

    private string SeasonSummary(string id) => ChosenSeasons(id) switch
    {
        { Count: 0 } => Text.T("builder.sources.allSeasons"),
        { Count: 1 } one => SeasonName(one[0]),
        var several => Text.T("builder.sources.seasons", ("list", Draft.SeasonRanges(several))),
    };

    public AdminTvSeasonMenu SeasonsOf(string id)
    {
        var chosen = ChosenSeasons(id);
        var known = _seasons.GetValueOrDefault(id);
        // A season that was chosen and is gone from the library since is still listed, to be unticked.
        var rows = (known ?? []).Concat(chosen).Distinct().Order().Select(season => new AdminTvSeasonRow(season, SeasonName(season), chosen.Contains(season)));
        var asked = _seasonReads.TryGetValue(id, out var reading);
        return new(SeasonSummary(id), chosen.Count == 0, known == null && reading, known == null && asked && !reading, [.. rows]);
    }

    /// <summary>Reads the seasons of a show, when its menu opens and when it is asked for once more.</summary>
    public async Task ReadSeasonsAsync(string id)
    {
        if (_disposed || _seasonReads.GetValueOrDefault(id)) return;
        _seasonReads[id] = true;
        Drawn?.Invoke();
        try
        {
            var seasons = await _api.SeasonsAsync(_owner, id, _life.Token);
            if (IsOver) return;
            _seasons[id] = seasons;
        }
        catch (Exception) when (!IsOver) { }
        catch (Exception) { return; }
        finally { _seasonReads[id] = false; }
        Drawn?.Invoke();
    }

    public void SetSeason(string id, int season, bool plays)
    {
        var chosen = ChosenSeasons(id).Where(other => other != season);
        SetSeasons(id, [.. (plays ? chosen.Append(season) : chosen).Order()]);
    }

    /// <summary>Every season plays, new ones too.</summary>
    public void SetAllSeasons(string id) => SetSeasons(id, []);

    private void SetSeasons(string id, IReadOnlyList<int> seasons)
    {
        var all = Rule.Seasons.ToDictionary();
        // None chosen and never touched are the same.
        if (seasons.Count > 0) all[id] = seasons; else all.Remove(id);
        Edit(Rule with { Seasons = all });
    }
}
