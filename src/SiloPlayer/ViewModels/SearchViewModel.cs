using System.Collections.ObjectModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Models.Requests;
using SiloPlayer.Core.Models.Collections;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.Core.Localization;

namespace SiloPlayer.ViewModels;

public partial class SearchViewModel : ObservableObject
{
    private readonly CatalogApi _catalogApi;
    private readonly PeopleApi _peopleApi;
    private readonly RequestsApi _requestsApi;
    private readonly SettingsApi _settingsApi;
    private readonly ItemDetailPrefetchCache? _detailPrefetchCache;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayCompanionSearch;
    private PendingCatalogWrites _pendingProgressSaves = new();
    private ApiIdentityContext? _progressSaveIdentity;
    private long _cardMutationRevision;

    public void RecordCatalogMutation(Task? persisted = null)
    {
        _cardMutationRevision++;
        if (persisted != null)
        {
            var identity = _catalogApi.CaptureIdentityContext();
            if (_progressSaveIdentity != identity)
            {
                _pendingProgressSaves = new PendingCatalogWrites();
                _progressSaveIdentity = identity;
            }
            _pendingProgressSaves.Track(persisted);
        }
    }

    private long CatalogMutationRevision => _cardMutationRevision + (_detailPrefetchCache?.ProgressSaveRevision ?? 0);

    private async Task WaitForCatalogWritesAsync(CancellationToken ct)
    {
        if (_progressSaveIdentity == _catalogApi.CaptureIdentityContext())
            await _pendingProgressSaves.WaitAsync(ct);
        if (_detailPrefetchCache != null) await _detailPrefetchCache.WaitForProgressSettlementAsync(ct);
    }
    private long _outsideStatusRevision;
    public RequestDiscoveryOwner? OutsideDiscoveryOwner { get; private set; }
    public bool OutsideDiscoveryAllowed => _requestsApi.DiscoveryAllowed;
    public Task RefreshRetainedOutsideAsync()
    {
        if (!OutsideDiscoveryAllowed) { RetireOutsideDiscovery(); return Task.CompletedTask; }
        // Discovery can still be current when leaving cancelled a page change. Failures wait for Retry.
        if (OutsideDiscoveryOwner is { } owner && _requestsApi.IsCurrentDiscoveryOwner(owner)
            && (IsOutsideLoading || OutsideError != null ||
                (OutsideRequestedPage == OutsidePage && _outsideStatusRevision == _requestsApi.StatusRevision))) return Task.CompletedTask;
        return SetOutsidePageAsync(OutsideRequestedPage);
    }
    public void RetireOutsideDiscovery()
    {
        if (OutsideDiscoveryAllowed) return;
        Interlocked.Exchange(ref _outsideCts, null)?.Cancel();
        OutsideDiscoveryOwner = null;
        OutsideLibraryResults.Clear(); OutsideTotalPages = OutsideTotalResults = 0;
        OutsideWatchlistTitlesSupported = false; IsOutsideLoading = false;
        SetLocalizedMessage(nameof(OutsideError), () => null, value => OutsideError = value);
    }
    private CancellationTokenSource? _searchCts;
    internal TimeProvider CompanionSearchClock { get; init; } = TimeProvider.System;
    private bool _peopleSearchPending;
    private bool _outsideSearchStarted;
    private CancellationTokenSource? _filtersCts;
    private string? _snapshot;
    // Rows the server has returned for the shown result set, and the cards already on screen from them.
    private readonly CatalogWindowContinuation _continuation = new();
    private long _catalogRereadGeneration;
    private string? _lastAppliedSearchKey;
    private (string? Key, long Language) _catalogRead;
    private string? _loadedFiltersKey;
    private ApiRequestContext? _loadedFiltersContext;
    private int _loadedFiltersGeneration = -1;
    private bool _hasMore;
    private CancellationTokenSource? _outsideCts;
    private long _queryGeneration;
    internal long QueryGeneration => _queryGeneration;
    [ObservableProperty] private int _outsidePage = 1;
    public int OutsideRequestedPage { get; private set; } = 1;
    [ObservableProperty] private int _outsideTotalPages;
    [ObservableProperty] private int _outsideTotalResults;
    /// <summary>Titles worth requesting on the first request-search page: the overview's "Not in your library" row and the tab count.</summary>
    [ObservableProperty] private int _outsideFirstPageCount;
    /// <summary>Discovery has answered for this search (a result, none, or a failure), so "nothing found" can be said.</summary>
    [ObservableProperty] private bool _outsideSettled;
    [ObservableProperty] private bool _isOutsideLoading;
    /// <summary>The request search runs for this scope and viewer; an audiobook scope or a viewer without discovery has none.</summary>
    public bool RequestsEnabled => OutsideDiscoveryAllowed && RequestSearchType() != null;
    /// <summary>A query shorter than two characters never searches TMDB, so it never waits for it.</summary>
    private bool RequestSearchRuns => RequestsEnabled && Query.Trim().Length > 1;
    /// <summary>Discovery has not answered yet: a linked request view stays put and "nothing found" is not said.</summary>
    public bool RequestsDeciding => RequestSearchRuns && !OutsideSettled && OutsideError == null;
    /// <summary>Whether there is anything to request: titles on the first page, or later pages.</summary>
    public bool HasRequestResults => RequestsEnabled && (SearchResultsPresentation.HasRequestResults(OutsideFirstPageCount, OutsideTotalPages)
        || (OutsideRequestedPage > 1 && OutsideError != null));
    /// <summary>
    /// The search itself failed, so there are no library titles to show. A failed load-more or reread only sets
    /// <see cref="ErrorMessage"/> and keeps the titles already on screen.
    /// </summary>
    [ObservableProperty] private bool _searchFailed;
    /// <summary>The library search answered for the search shown: not loading, not failed.</summary>
    public bool LibraryResultsKnown => !IsLoading && !SearchFailed && _lastAppliedSearchKey != null
        && string.Equals(_lastAppliedSearchKey, BuildSearchKey(Query.Trim()), StringComparison.Ordinal);
    public bool LibraryHasMore => _hasMore;
    public int LibraryRowsRead => _continuation.RowsRead;
    /// <summary>The first read of people has not finished, so it may still turn up the answer.</summary>
    public bool IsPeopleSearching => _peopleSearchPending || IsPeopleLoading;
    partial void OnSortFieldChanged(string value) => OnPropertyChanged(nameof(SortsByRelevance));
    [ObservableProperty] private string? _outsideError;
    [ObservableProperty] private bool _outsideWatchlistTitlesSupported;
    private CancellationTokenSource _externalActionsCts = new();
    private readonly HashSet<(string Kind, string Type, int Id)> _externalPending = [];
    public async Task RequestOutsideTitleAsync(RequestMediaResult item)
    {
        var key = ("request", item.MediaType, item.TmdbId);
        if (!_requestsApi.SubmissionAllowed || !OutsideLibraryResults.Contains(item) || !item.Request.Requestable || !_externalPending.Add(key)) return;
        var token = _externalActionsCts.Token; var generation = _queryGeneration; var context = _settingsApi.CaptureContext();
        try
        {
            var created = await _requestsApi.CreateAsync(new() { MediaType = item.MediaType, TmdbId = item.TmdbId, Title = item.Title,
                Year = item.Year, Overview = item.Overview, PosterPath = item.PosterPath, BackdropPath = item.BackdropPath }, token);
            if (token.IsCancellationRequested || generation != _queryGeneration || !_settingsApi.IsCurrentContext(context)) return;
            item.Request = new() { Status = string.IsNullOrWhiteSpace(created.Status) ? "pending" : created.Status, Requestable = false, RequestId = created.Id };
        }
        finally { if (generation == _queryGeneration) _externalPending.Remove(key); }
    }
    public async Task ToggleOutsideWatchlistAsync(RequestMediaResult item)
    {
        var key = ("watchlist", item.MediaType, item.TmdbId);
        if (!_requestsApi.DiscoveryAllowed || !OutsideLibraryResults.Contains(item) || !OutsideWatchlistTitlesSupported || !_externalPending.Add(key)) return;
        var token = _externalActionsCts.Token; var generation = _queryGeneration; var context = _settingsApi.CaptureContext();
        var wasSaved = item.InWatchlist == true;
        try
        {
            if (wasSaved) await _requestsApi.RemoveWatchlistTitleAsync(item.MediaType, item.TmdbId, token);
            else await _requestsApi.AddWatchlistTitleAsync(item.MediaType, item.TmdbId, token);
            if (!token.IsCancellationRequested && generation == _queryGeneration && _settingsApi.IsCurrentContext(context)) item.InWatchlist = !wasSaved;
        }
        finally { if (generation == _queryGeneration) _externalPending.Remove(key); }
    }
    [ObservableProperty] private string? _peopleError;
    [ObservableProperty] private bool _isPeopleLoading;
    private CancellationTokenSource? _peopleRetryCts;
    public async Task RetryPeopleAsync()
    {
        if (IsPeopleLoading || string.IsNullOrWhiteSpace(Query)) return;
        var query = Query.Trim(); var generation = _queryGeneration;
        var key = BuildSearchKey(query); var owner = new CancellationTokenSource();
        Interlocked.Exchange(ref _peopleRetryCts, owner)?.Cancel();
        IsPeopleLoading = true; SetLocalizedMessage(nameof(PeopleError), () => null, value => PeopleError = value);
        try
        {
            var people = await SearchPeopleAsync(query, owner.Token);
            if (_peopleRetryCts == owner && !owner.IsCancellationRequested && generation == _queryGeneration && key == BuildSearchKey(Query.Trim())) ReplacePeopleResults(people);
        }
        catch (OperationCanceledException) when (owner.IsCancellationRequested) { }
        catch (Exception) { if (_peopleRetryCts == owner && generation == _queryGeneration && key == BuildSearchKey(Query.Trim())) SetLocalizedMessage(nameof(PeopleError), () => AppStrings.Get("web.catalog.page.peopleFailed", fallback: "Could not load people results."), value => PeopleError = value); }
        finally { if (_peopleRetryCts == owner) { _peopleRetryCts = null; IsPeopleLoading = false; } owner.Dispose(); }
    }

    public SearchViewModel(CatalogApi catalogApi, PeopleApi peopleApi, RequestsApi requestsApi, SettingsApi settingsApi,
        ItemDetailPrefetchCache? detailPrefetchCache = null)
        : this(catalogApi, peopleApi, requestsApi, settingsApi, detailPrefetchCache, Task.Delay)
    {
    }

    internal SearchViewModel(CatalogApi catalogApi, PeopleApi peopleApi, RequestsApi requestsApi, SettingsApi settingsApi,
        ItemDetailPrefetchCache? detailPrefetchCache, Func<TimeSpan, CancellationToken, Task> delayCompanionSearch)
    {
        _catalogApi = catalogApi;
        _peopleApi = peopleApi;
        _requestsApi = requestsApi;
        _settingsApi = settingsApi;
        _detailPrefetchCache = detailPrefetchCache;
        _delayCompanionSearch = delayCompanionSearch;
        BoxSets = new BoxSetSearchState(catalogApi);
        WeakReferenceMessenger.Default.Register<NotInterestedChange>(this, (_, change) =>
        {
            if (!_catalogApi.IsCurrentContext(change.Context) || !change.Marked.HasValue) return;
            RecordCatalogMutation();
            foreach (var item in Results.Where(item => item.ContentId == change.ItemId)) MediaItemStateUpdater.SetNotInterested(item, change.Marked.Value);
        });
    }

    public BulkObservableCollection<MediaItem> Results { get; } = [];
    public ObservableCollection<Person> PeopleResults { get; } = [];
    public ObservableCollection<RequestMediaResult> OutsideLibraryResults { get; } = [];
    public BoxSetSearchState BoxSets { get; }
    private bool _boxSetSearchActive;
    [ObservableProperty] private int? _libraryId;
    partial void OnQueryChanged(string value)
    {
        BoxSets.Retire();
        if (string.IsNullOrWhiteSpace(value)) _lastAppliedSearchKey = null;
        // Navigation can interrupt the typing delay before SearchAsync clears the previous error.
        if (ErrorMessage != null) SetLocalizedMessage(nameof(ErrorMessage), () => null, message => ErrorMessage = message);
        SearchFailed = false;
    }
    partial void OnLibraryIdChanged(int? value) => BoxSets.Retire();
    partial void OnMediaTypeChanged(string? value) => BoxSets.Retire();

    public void BeginSearchVisit() => _boxSetSearchActive = true;
    private string? BoxSetMediaScope => string.IsNullOrWhiteSpace(AdvancedQuery.MediaScope) ? MediaType : AdvancedQuery.MediaScope;
    public Task RefreshBoxSetSearchAsync(bool refresh = true)
    {
        if (!_boxSetSearchActive) return Task.CompletedTask;
        var query = Query.Trim(); var library = LibraryId; var type = BoxSetMediaScope;
        return BoxSets.SearchAsync(query, library, type is null or "video" or "movie",
            () => _boxSetSearchActive && Query.Trim() == query && LibraryId == library && BoxSetMediaScope == type, refresh);
    }

    [ObservableProperty]
    private string _query = "";

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private bool _isLoadingMore;

    [ObservableProperty]
    private string? _errorMessage;

    [ObservableProperty]
    private int _totalCount;

    [ObservableProperty]
    private string _mediaScope = "video";

    [ObservableProperty]
    private string? _mediaType;

    // Official #4450: a text search ranks by relevance until the viewer picks another sort.
    [ObservableProperty] private string _sortField = SearchResultsPresentation.RelevanceSort;
    [ObservableProperty] private string _sortOrder = "desc";
    /// <summary>The viewer picked Relevance (it then sends sort=-relevance); the default sends no sort at all.</summary>
    [ObservableProperty] private bool _relevanceChosen;
    public bool SortsByRelevance => SearchResultsPresentation.SortsByRelevance(SortField);
    [ObservableProperty] private string? _genre;
    [ObservableProperty] private string? _contentRating;
    [ObservableProperty] private string? _resolution;
    [ObservableProperty] private string? _country;

    public CatalogFiltersResponse? AvailableFilters { get; private set; }
    public QueryDefinition AdvancedQuery { get; } = new();

    public async Task LoadFiltersAsync(string? mediaType = null)
    {
        var normalizedType = mediaType?.Trim() ?? "";
        var filtersKey = normalizedType;
        var context = _catalogApi.CaptureContext();
        var generation = _catalogApi.FilterCacheGeneration;
        if (AvailableFilters != null && _loadedFiltersContext == context && _loadedFiltersGeneration == generation
            && string.Equals(_loadedFiltersKey, filtersKey, StringComparison.Ordinal))
            return;

        var owner = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _filtersCts, owner);
        if (previous != null)
        {
            previous.Cancel();
            previous.Dispose();
        }

        var timer = Stopwatch.StartNew();
        try
        {
            var filters = await _catalogApi.GetFiltersAsync(
                source: "query",
                type: normalizedType,
                ct: owner.Token);
            if (!ReferenceEquals(_filtersCts, owner) || owner.IsCancellationRequested
                || _catalogApi.CaptureContext() != context || _catalogApi.FilterCacheGeneration != generation)
                return;

            AvailableFilters = filters;
            _loadedFiltersKey = filtersKey;
            _loadedFiltersContext = context;
            _loadedFiltersGeneration = generation;
            OnPropertyChanged(nameof(AvailableFilters));
            LocalLog.AppendLine(
                "search_timing.txt",
                $"filters_complete | elapsed_ms={timer.ElapsedMilliseconds} | type={normalizedType}");
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_filtersCts, owner))
            {
                AvailableFilters = new CatalogFiltersResponse();
                _loadedFiltersKey = null;
                OnPropertyChanged(nameof(AvailableFilters));
            }
            LocalLog.AppendLine(
                "search_timing.txt",
                $"filters_failed | elapsed_ms={timer.ElapsedMilliseconds} | type={ex.GetType().Name} | message={ex.Message}");
        }
        finally
        {
            Interlocked.CompareExchange(ref _filtersCts, null, owner);
            owner.Dispose();
        }
    }

    // The scope the viewer chose for searches; a search opened for one kind of title narrows only itself.
    private string _preferredScope = "video";

    public async Task LoadMediaScopeAsync()
    {
        try
        {
            var value = (await _settingsApi.GetSettingAsync("search.media_scope")).Value;
            MediaScope = value is "all" or "video" or "audiobook" ? value : "video";
            MediaType = MediaScope == "all" ? null : MediaScope;
        }
        catch { MediaScope = "video"; MediaType = "video"; }
        _preferredScope = MediaScope;
    }

    public SearchFilterState CaptureFilters() => new(MediaScope, MediaType, SortField, SortOrder, RelevanceChosen,
        Genre, ContentRating, Resolution, Country, QueryEditing.Clone(new QueryDefinition
        {
            Match = AdvancedQuery.Match, MediaScope = AdvancedQuery.MediaScope,
            // Omit unfinished editor values before cloning turns them into stored JSON values.
            Groups = QueryEditing.PopulatedGroups(AdvancedQuery)
        }));

    /// <summary>Puts a search's own filters back. It never searches: the caller owns the query.</summary>
    public void ApplyFilters(SearchFilterState filters)
    {
        MediaScope = filters.MediaScope; MediaType = filters.MediaType;
        SortField = filters.SortField; SortOrder = filters.SortOrder; RelevanceChosen = filters.RelevanceChosen;
        Genre = filters.Genre; ContentRating = filters.ContentRating; Resolution = filters.Resolution; Country = filters.Country;
        var query = QueryEditing.Clone(filters.Query);
        AdvancedQuery.Groups.Clear(); AdvancedQuery.Groups.AddRange(query.Groups);
        AdvancedQuery.Match = query.Match; AdvancedQuery.MediaScope = query.MediaScope;
    }

    /// <summary>A new search starts from the viewer's own scope, best match first, with no filters (official bare search address).</summary>
    public void ResetFilters() => ApplyFilters(new(_preferredScope, _preferredScope == "all" ? null : _preferredScope,
        SearchResultsPresentation.RelevanceSort, "desc", false, null, null, null, null, new QueryDefinition()));

    public async Task SetMediaScopeAsync(string scope)
    {
        MediaScope = scope is "all" or "video" or "audiobook" ? scope : "video";
        MediaType = MediaScope == "all" ? null : MediaScope;
        QueryEditing.SetMediaScope(AdvancedQuery, MediaType);
        _ = SaveMediaScopePreferenceAsync(MediaScope);
        if (!string.IsNullOrWhiteSpace(Query)) await SearchAsync();
    }

    /// <param name="remember">False when a link opened the search for one kind of title: that is not the viewer's own choice of scope.</param>
    public async Task SetMediaTypeAsync(string? type, bool remember = true)
    {
        var normalized = type is "video" or "movie" or "series" or "episode" or "audiobook" or "ebook" or "manga"
            ? type
            : null;
        MediaType = normalized;
        QueryEditing.SetMediaScope(AdvancedQuery, normalized);
        MediaScope = type switch
        {
            "video" => "video",
            "all" => "all",
            "movie" or "series" or "episode" => "video",
            "audiobook" => "audiobook",
            "ebook" or "manga" => "all",
            _ => "all"
        };
        if (remember) _ = SaveMediaScopePreferenceAsync(MediaScope);
        if (!string.IsNullOrWhiteSpace(Query)) await SearchAsync();
    }

    private async Task SaveMediaScopePreferenceAsync(string mediaScope)
    {
        _preferredScope = mediaScope;
        try { await _settingsApi.PutSettingAsync("search.media_scope", mediaScope); } catch { }
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task SearchAsync(bool? liveTyping = null)
    {
        _boxSetSearchActive = true;
        var querySnapshot = Query.Trim();
        var searchKey = BuildSearchKey(querySnapshot);
        // Preserve both the window cursor and the outstanding optional reads
        // when the same visible search is submitted again.
        if (string.Equals(_lastAppliedSearchKey, searchKey, StringComparison.Ordinal) &&
            _catalogRead.Language == _catalogApi.LocalizedReadGeneration &&
            (Results.Count > 0 || PeopleResults.Count > 0 || OutsideLibraryResults.Count > 0) &&
            ErrorMessage == null && !IsLoading && !IsLoadingMore)
        { _ = RefreshBoxSetSearchAsync(false); ResumeCancelledCompanionReads(); return; }
        CancelPendingSearch();
        _boxSetSearchActive = true;
        var searchCts = new CancellationTokenSource();
        _searchCts = searchCts;
        var ct = searchCts.Token;
        _snapshot = null;
        _continuation.Reset();
        _hasMore = false;
        _outsideSearchStarted = false;

        if (string.IsNullOrWhiteSpace(Query))
        {
            Results.Clear();
            PeopleResults.Clear();
            OutsideLibraryResults.Clear();
            TotalCount = 0;
            _lastAppliedSearchKey = null;
            OutsidePage = 1; OutsideTotalPages = 0; OutsideTotalResults = 0; OutsideFirstPageCount = 0; OutsideSettled = false;
            return;
        }

        CancelPendingFilters();
        IsLoading = true;
        SetLocalizedMessage(nameof(ErrorMessage), () => null, value => ErrorMessage = value);
        SearchFailed = false;
        var shouldResetVisibleResults = !string.Equals(_lastAppliedSearchKey, searchKey, StringComparison.Ordinal);
        _lastAppliedSearchKey = null;
        if (shouldResetVisibleResults)
        {
            Results.Clear();
            PeopleResults.Clear();
            OutsideLibraryResults.Clear();
            OutsidePage = 1; OutsideTotalPages = 0; OutsideTotalResults = 0; OutsideFirstPageCount = 0; OutsideSettled = false; OutsideRequestedPage = 1; SetLocalizedMessage(nameof(OutsideError), () => null, value => OutsideError = value);
            TotalCount = 0;
        }

        var language = _catalogApi.LocalizedReadGeneration;
        _catalogRead = (searchKey, language);
        // SearchPage has already waited 100 ms. Defer optional reads until
        // the query survives another 200 ms, without delaying local results.
        var companionDelay = liveTyping == true ? _delayCompanionSearch(TimeSpan.FromMilliseconds(200), ct) : Task.CompletedTask;
        try
        {
            // Local catalog results own the primary search surface. Optional
            // request-provider discovery must never hold those results behind
            // a slow plugin or network timeout.
            var catalogTask = FetchCatalogPageAsync(0, null, ct, querySnapshot);
            _peopleSearchPending = true; OnPropertyChanged(nameof(IsPeopleSearching));
            _ = SearchCompanionsAsync(querySnapshot, searchCts, ct, companionDelay);

            var primaryTimer = Stopwatch.StartNew();
            var response = await catalogTask;
            if (!IsCurrentSearchOwner(searchCts, querySnapshot) || language != _catalogApi.LocalizedReadGeneration) return;
            LocalLog.AppendLine(
                "search_timing.txt",
                $"catalog_complete | elapsed_ms={primaryTimer.ElapsedMilliseconds} | query_length={querySnapshot.Length} | scope={MediaScope} | type={MediaType ?? "all"} | sort={SortField} | request_sort={GetRequestSortField() ?? "server_default"} | count={response.Items.Count} | has_more={response.HasMore}");

            // Use server results directly — server handles text search
            ReplaceMediaResults(response.Items);
            _continuation.Begin(response.Items);
            TotalCount = response.Total > 0 ? response.Total : response.Items.Count;
            _snapshot = response.Snapshot;
            _hasMore = response.HasMore || (response.Items.Count == 60 && (response.Total <= 0 || response.Items.Count < response.Total));
            _lastAppliedSearchKey = searchKey;

            // Match the WebUI's secondary discovery cadence without allowing
            // provider/plugin work to compete with the local catalog request.
            // Local results are already visible before this task begins.
            _ = StartOutsideSearchAfterDelayAsync(querySnapshot, searchCts, companionDelay);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || language != _catalogApi.LocalizedReadGeneration)
        {
            // A replaced search or retired metadata read can be resumed without an error.
        }
        catch (Exception ex)
        {
            if (!IsCurrentSearchOwner(searchCts, querySnapshot) || language != _catalogApi.LocalizedReadGeneration) return;
            SetLocalizedMessage(nameof(ErrorMessage), () => $"Search failed: {(ex is SiloPlayer.Core.Api.ApiException problem ? SiloPlayer.Core.Localization.ApiProblemText.Display(problem) : ex.Message)}", value => ErrorMessage = value);
            SearchFailed = true;
            LocalLog.AppendLine(
                "search_timing.txt",
                $"catalog_failed | query_length={querySnapshot.Length} | type={ex.GetType().Name} | message={ex.Message}");
            // Official #4450: a failed library search shows no titles, so the request
            // results are still the answer; discovery does not wait on the library.
            _ = StartOutsideSearchAfterDelayAsync(querySnapshot, searchCts, companionDelay);
        }
        finally
        {
            if (IsCurrentSearchOwner(searchCts, querySnapshot))
            {
                if (language != _catalogApi.LocalizedReadGeneration) _lastAppliedSearchKey = null;
                IsLoading = false;
            }
        }
    }

    private bool NeedsLocalizedSearchRefresh =>
        _boxSetSearchActive && _catalogRead.Language != _catalogApi.LocalizedReadGeneration
        && _catalogRead.Key == BuildSearchKey(Query.Trim());

    public Task RefreshLocalizedSearchAsync() => NeedsLocalizedSearchRefresh
        ? RefreshCatalogMetadataAsync() : Task.CompletedTask;

    /// <summary>Rereads the mounted query window without resetting scroll or optional discovery.</summary>
    public async Task<bool> RefreshCatalogMetadataAsync()
    {
        // Invalidate same-query reuse even when the retained read fails.
        _lastAppliedSearchKey = null;
        RecordCatalogMutation();
        if (!_boxSetSearchActive || string.IsNullOrWhiteSpace(Query)) return false;
        // A retained search may have started load-more without a token to cancel.
        _catalogRereadGeneration++;
        var query = Query.Trim();
        var key = BuildSearchKey(query);
        var context = _catalogApi.CaptureContext();
        var language = _catalogApi.LocalizedReadGeneration;
        _catalogRead = (key, language);
        // Repeated rows can make the retained window larger than the visible list.
        var target = Math.Max(60, Math.Max(Results.Count, _continuation.RowsRead));
        var owner = new CancellationTokenSource();
        var previous = _searchCts;
        _searchCts = owner;
        previous?.Cancel(); previous?.Dispose();
        var ct = owner.Token;
        bool Current() => IsCurrentSearchOwner(owner, query) && _boxSetSearchActive
            && _catalogApi.IsCurrentContext(context) && language == _catalogApi.LocalizedReadGeneration
            && key == BuildSearchKey(Query.Trim());
        IsLoading = true;
        IsLoadingMore = false;
        _hasMore = false; // A failed reread must not append using the retired snapshot.
        _snapshot = null;
        _continuation.Reset();
        // The replaced owner also owned the initial people read. Restart only
        // unfinished companion work; retain already published optional results.
        if (_peopleSearchPending)
            _ = PublishPeopleAsync(query, owner);
        try
        {
            async Task<CatalogResponse> ReadWindowAsync(int offset, int limit, string? snapshot)
            {
                if (!Current()) throw new OperationCanceledException();
                var response = await FetchCatalogPageAsync(offset, snapshot, ct, query);
                if (!Current()) throw new OperationCanceledException();
                return response;
            }
            var response = await RetainedCatalogRead.ReadAsync(ReadWindowAsync, target, 60,
                () => CatalogMutationRevision, ct, WaitForCatalogWritesAsync);
            if (!Current()) return false;
            var cards = response.Items.DistinctBy(item => item.ContentId, StringComparer.Ordinal).ToList();
            MediaItemCollectionReconciler.Apply(Results, cards);
            _continuation.Begin(response.Items);
            TotalCount = response.Total > 0 ? response.Total : Results.Count;
            _snapshot = response.Snapshot;
            _hasMore = response.Page?.HasMore
                ?? (response.HasMore || (response.Items.Count > 0 && _continuation.RowsRead < response.Total));
            _lastAppliedSearchKey = key;
            SetLocalizedMessage(nameof(ErrorMessage), () => null, value => ErrorMessage = value);
            SearchFailed = false;
            StartOutsideSearchIfNeeded();
            return true;
        }
        catch (OperationCanceledException) when (!Current()) { }
        catch (Exception ex)
        {
            if (Current())
            {
                SetLocalizedMessage(nameof(ErrorMessage), () => $"Could not refresh search results: {(ex is ApiException problem ? SiloPlayer.Core.Localization.ApiProblemText.Display(problem) : ex.Message)}", value => ErrorMessage = value);
                // With no titles on screen there is nothing to keep: the reread was the search.
                if (Results.Count == 0) SearchFailed = true;
            }
        }
        finally { if (ReferenceEquals(_searchCts, owner)) IsLoading = false; }
        return false;
    }

    private async Task SearchCompanionsAsync(string query, CancellationTokenSource owner, CancellationToken ct, Task delay)
    {
        try { await delay; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        if (!IsCurrentSearchOwner(owner, query)) return;
        _ = PublishPeopleAsync(query, owner);
        _ = RefreshBoxSetSearchAsync(false);
    }

    private async Task StartOutsideSearchAfterDelayAsync(string query, CancellationTokenSource owner, Task delay)
    {
        try { await delay; }
        catch (OperationCanceledException) when (owner.IsCancellationRequested) { return; }
        if (IsCurrentSearchOwner(owner, query)) StartOutsideSearchIfNeeded();
    }

    private void StartOutsideSearchIfNeeded()
    {
        if (_outsideSearchStarted) return;
        if (RequestSearchType() == null) { OutsideSettled = true; return; }
        _outsideSearchStarted = true;
        _ = SetOutsidePageAsync(1);
    }

    public void CancelPendingSearch(bool retainingResults = false)
    {
        _boxSetSearchActive = false;
        BoxSets.Suspend();
        var previousActions = _externalActionsCts; _externalActionsCts = new(); previousActions.Cancel(); previousActions.Dispose(); _externalPending.Clear();
        if (!retainingResults || OutsideDiscoveryOwner is not { } current || !_requestsApi.IsCurrentDiscoveryOwner(current))
            OutsideWatchlistTitlesSupported = false;
        if (retainingResults && IsPeopleLoading) _peopleSearchPending = true;
        Interlocked.Exchange(ref _peopleRetryCts, null)?.Cancel();
        IsPeopleLoading = false;
        if (!retainingResults) SetLocalizedMessage(nameof(PeopleError), () => null, value => PeopleError = value);
        _queryGeneration++;
        Interlocked.Exchange(ref _outsideCts, null)?.Cancel();
        IsOutsideLoading = false;
        var cts = _searchCts;
        _searchCts = null;
        if (cts != null)
        {
            cts.Cancel();
            cts.Dispose();
        }

        IsLoading = false;
        IsLoadingMore = false;
        CancelPendingFilters();
    }

    /// <summary>
    /// Picks a retained search back up on Back. Leaving the page cancelled its reads, so one that had not answered
    /// would otherwise never answer.
    /// </summary>
    public Task ResumeRetainedSearchAsync()
    {
        if (string.IsNullOrWhiteSpace(Query)) return Task.CompletedTask;
        if (NeedsLocalizedSearchRefresh) return RefreshCatalogMetadataAsync();
        // The library never answered: the whole search runs again. A search that failed keeps its error and Retry.
        if (!IsLoading && !LibraryResultsKnown && ErrorMessage == null) return SearchAsync();
        ResumeCancelledCompanionReads();
        return Task.CompletedTask;
    }

    /// <summary>
    /// The people and discovery reads are cancelled with the search when the page is left. A retained search whose
    /// library answer still stands reads again whichever of them had not answered.
    /// </summary>
    private void ResumeCancelledCompanionReads()
    {
        if (string.IsNullOrWhiteSpace(Query)) return;
        var wasSuspended = _searchCts == null;
        if (_peopleSearchPending && wasSuspended)
        {
            var owner = new CancellationTokenSource();
            _searchCts = owner;
            var query = Query.Trim();
            _ = PublishPeopleAsync(query, owner);
        }
        if (!_outsideSearchStarted && LibraryResultsKnown && wasSuspended) StartOutsideSearchIfNeeded();
        else if (_outsideSearchStarted && RequestsDeciding && !IsOutsideLoading) _ = SetOutsidePageAsync(OutsideRequestedPage);
    }

    private void CancelPendingFilters()
    {
        var cts = Interlocked.Exchange(ref _filtersCts, null);
        if (cts == null)
            return;

        cts.Cancel();
        cts.Dispose();
    }

    public async Task LoadMoreAsync()
    {
        if (IsLoading || IsLoadingMore || !_hasMore || string.IsNullOrWhiteSpace(Query)) return;
        var ct = _searchCts?.Token ?? CancellationToken.None;
        var querySnapshot = Query.Trim();
        var generation = _queryGeneration;
        var rereadGeneration = _catalogRereadGeneration;
        var language = _catalogApi.LocalizedReadGeneration;
        bool OwnsLoad() => generation == _queryGeneration && rereadGeneration == _catalogRereadGeneration;
        IsLoadingMore = true;
        // A new attempt starts clean, so a window that loads leaves no notice of the one that failed.
        SetLocalizedMessage(nameof(ErrorMessage), () => null, value => ErrorMessage = value);
        try
        {
            // The server counts rows, not cards: a row it repeats is still a row it has returned.
            var response = await FetchCatalogPageAsync(_continuation.RowsRead, _snapshot, ct);
            if (ct.IsCancellationRequested || !OwnsLoad() || !IsCurrentSearchQuery(querySnapshot)
                || language != _catalogApi.LocalizedReadGeneration) return;
            Results.AddRange(_continuation.Accept(response.Items));
            if (response.Total > 0) TotalCount = response.Total;
            _snapshot ??= response.Snapshot;
            _hasMore = CatalogWindowContinuation.HasMore(response, _continuation.RowsRead);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || language != _catalogApi.LocalizedReadGeneration)
        {
        }
        catch (Exception ex)
        {
            if (!OwnsLoad() || ct.IsCancellationRequested || language != _catalogApi.LocalizedReadGeneration) return;
            SetLocalizedMessage(nameof(ErrorMessage), () => $"Could not load more search results: {(ex is SiloPlayer.Core.Api.ApiException problem ? SiloPlayer.Core.Localization.ApiProblemText.Display(problem) : ex.Message)}", value => ErrorMessage = value);
        }
        finally
        {
            if (OwnsLoad()) IsLoadingMore = false;
        }
    }

    private bool IsCurrentSearchQuery(string querySnapshot)
        => string.Equals(Query.Trim(), querySnapshot, StringComparison.Ordinal);

    private bool IsCurrentSearchOwner(CancellationTokenSource owner, string querySnapshot)
        => !owner.IsCancellationRequested &&
           ReferenceEquals(_searchCts, owner) &&
           IsCurrentSearchQuery(querySnapshot);

    private string BuildSearchKey(string query)
        => string.Join(
            "\u001F",
            query,
            MediaScope,
            MediaType ?? "",
            LibraryId?.ToString() ?? "",
            _catalogApi.CaptureContext().ToString(),
            SortField,
            SortOrder,
            RelevanceChosen ? "relevance-chosen" : "",
            Genre ?? "",
            ContentRating ?? "",
            Resolution ?? "",
            Country ?? "",
            System.Text.Json.JsonSerializer.Serialize(AdvancedQuery));

    private void ReplaceMediaResults(IReadOnlyList<MediaItem> items)
    {
        items = items.DistinctBy(item => item.ContentId, StringComparer.Ordinal).ToList();
        if (Results.Count == items.Count &&
            Results.Select(item => item.ContentId).SequenceEqual(items.Select(item => item.ContentId)))
        {
            MediaItemCollectionReconciler.Apply(Results, items);
            return;
        }

        Results.Clear();
        Results.AddRange(items);
    }

    private void ReplacePeopleResults(IReadOnlyList<Person> people)
    {
        if (PeopleResults.Count == people.Count &&
            PeopleResults.Select(person => person.Id).SequenceEqual(people.Select(person => person.Id)))
        {
            return;
        }

        PeopleResults.Clear();
        foreach (var person in people)
            PeopleResults.Add(person);
    }

    private Task<CatalogResponse> FetchCatalogPageAsync(
        int offset,
        string? snapshot,
        CancellationToken ct,
        string? query = null)
    {
        var requestSort = GetRequestSortField();
        return _catalogApi.GetCatalogAsync(
            LibraryId,
            // Official #4450: a text search sends no sort by default (the server ranks
            // by relevance), Relevance sends sort=-relevance, and any sort the viewer
            // picked is sent, Date Added included.
            sort: requestSort,
            order: GetRequestSortOrder(),
            genre: Genre,
            contentRating: ContentRating,
            resolution: Resolution,
            country: Country,
            q: query ?? Query,
            type: MediaType,
            limit: 60,
            offset: offset,
            includeTotal: false,
            snapshot: snapshot,
            source: "query",
            queryGroups: AdvancedQuery.Groups.Count > 0 ? QueryEditing.PopulatedGroups(AdvancedQuery) : null,
            queryGroupsMatch: AdvancedQuery.Match,
            ct: ct);
    }

    private string? GetRequestSortField() => SearchResultsPresentation.RequestSort(SortField, RelevanceChosen, SortOrder).Sort;
    private string? GetRequestSortOrder() => SearchResultsPresentation.RequestSort(SortField, RelevanceChosen, SortOrder).Order;

    private string? RequestSearchType() => MediaType switch
    { "movie" => "movie", "series" or "episode" => "series", null or "video" => MediaScope is "all" or "video" ? "all" : null, _ => null };

    private async Task PublishPeopleAsync(string query, CancellationTokenSource owner)
    {
        var context = _catalogApi.CaptureContext();
        var language = _catalogApi.LocalizedReadGeneration;
        bool Current() => IsCurrentSearchOwner(owner, query) && _catalogApi.IsCurrentContext(context)
            && language == _catalogApi.LocalizedReadGeneration;
        try { var people = await SearchPeopleAsync(query, owner.Token); if (Current()) { ReplacePeopleResults(people); SetLocalizedMessage(nameof(PeopleError), () => null, value => PeopleError = value); } }
        catch (OperationCanceledException) when (!Current()) { }
        catch (Exception) { if (Current()) SetLocalizedMessage(nameof(PeopleError), () => AppStrings.Get("web.catalog.page.peopleFailed", fallback: "Could not load people results."), value => PeopleError = value); }
        finally
        {
            if (IsCurrentSearchOwner(owner, query))
            {
                // A localized catalog refresh also restarts unfinished people reads.
                _peopleSearchPending = language != _catalogApi.LocalizedReadGeneration;
                OnPropertyChanged(nameof(IsPeopleSearching));
            }
        }
    }

    public async Task SetOutsidePageAsync(int page)
    {
        var type = RequestSearchType();
        if (type == null || string.IsNullOrWhiteSpace(Query)) return;
        // A query shorter than two characters never searches TMDB (official useRequestSearch).
        if (Query.Trim().Length < 2) { OutsideSettled = true; return; }
        // A restored page owns discovery even when the typing delay has not expired.
        _outsideSearchStarted = true;
        var owner = new CancellationTokenSource();
        Interlocked.Exchange(ref _outsideCts, owner)?.Cancel();
        var query = Query.Trim(); var key = BuildSearchKey(query); var generation = _queryGeneration;
        var discoveryOwner = _requestsApi.CaptureDiscoveryOwner();
        var statusRevision = _requestsApi.StatusRevision;
        var selectedPage = Math.Clamp(page, 1, OutsideTotalPages > 0 ? OutsideTotalPages : 500);
        var refreshingPage = OutsideSettled && OutsideError == null && selectedPage == OutsidePage
            && OutsideDiscoveryOwner == discoveryOwner && _outsideStatusRevision != statusRevision;
        OutsideRequestedPage = selectedPage;
        IsOutsideLoading = true; SetLocalizedMessage(nameof(OutsideError), () => null, value => OutsideError = value);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(owner.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(6));
        try
        {
            var status = await _requestsApi.GetStatusAsync(timeout.Token);
            if (_requestsApi.CaptureDiscoveryOwner() != discoveryOwner) return;
            var response = status.RequestsEnabled && _requestsApi.DiscoveryAllowed ? await _requestsApi.SearchAsync(type, query, selectedPage, timeout.Token) : new RequestMediaPage();
            if (_outsideCts != owner || owner.IsCancellationRequested || generation != _queryGeneration || key != BuildSearchKey(Query.Trim())) return;
            if (_requestsApi.CaptureDiscoveryOwner() != discoveryOwner) return;
            OutsideDiscoveryOwner = discoveryOwner;
            _outsideStatusRevision = statusRevision;
            OutsideWatchlistTitlesSupported = _requestsApi.DiscoveryAllowed && status.WatchlistTitlesSupported;
            var outside = SearchResultsPresentation.RequestSuggestions(response.Results, SearchResultsPresentation.RequestPageLimit);
            OutsidePage = selectedPage; OutsideTotalPages = SearchResultsPresentation.TmdbPageCount(response.TotalPages); OutsideTotalResults = response.TotalResults;
            if (selectedPage == 1) OutsideFirstPageCount = outside.Count;
            OutsideLibraryResults.Clear();
            foreach (var item in outside)
                OutsideLibraryResults.Add(item);
            OutsideSettled = true;
        }
        catch (OperationCanceledException) when (owner.IsCancellationRequested) { }
        catch (Exception)
        {
            if (_outsideCts == owner && generation == _queryGeneration)
            {
                // A failed freshness check keeps the published page and its old revision for the next Back.
                if (refreshingPage && _requestsApi.IsCurrentDiscoveryOwner(discoveryOwner)) return;
                // Official: a failed first read hides the section; a failed later page keeps it with Retry and Back to page 1.
                SetLocalizedMessage(nameof(OutsideError), () => AppStrings.Get("web.requests.toAdd.pageFailed", new Dictionary<string, object?> { ["page"] = selectedPage }, fallback: $"Couldn’t load page {selectedPage}."), value => OutsideError = value);
                OutsideSettled = true;
            }
        }
        finally { if (_outsideCts == owner) { _outsideCts = null; IsOutsideLoading = false; } owner.Dispose(); }
    }

    private Task<List<Person>> SearchPeopleAsync(string query, CancellationToken ct)
        => _peopleApi.SearchScopedAsync(query, MediaScope == "all" ? null : MediaType ?? MediaScope, 20, ct);
}
