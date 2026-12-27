using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Services;
using SiloPlayer.Messaging;

namespace SiloPlayer.ViewModels;

public partial class RecommendationsViewModel : ObservableObject
{
    private readonly CatalogApi _catalogApi;
    private readonly RecommendationsApi _recommendationsApi;
    private DateTime _lastLoadedAt = DateTime.MinValue;
    private bool _loadInProgress;
    private bool _reloadRequested;
    private bool _hasLoaded;
    private bool _discoverPending;
    private long _languageGeneration;
    private CancellationTokenSource? _currentRead;
    private bool _supportsDiscover;
    private DiscoverScope? _scope;
    private bool _active = true;
    private long _loadGeneration;
    private ApiRequestContext? _loadedContext;
    private static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(5);

    public RecommendationsViewModel(CatalogApi catalogApi, RecommendationsApi recommendationsApi)
    {
        _catalogApi = catalogApi;
        _recommendationsApi = recommendationsApi;
        WeakReferenceMessenger.Default.Register<MediaSurfaceChanged>(this, (_, change) =>
        {
            if (change.Kind != MediaSurfaceChangeKind.ItemMetadataRefreshed
                || change.Context is { } context && !_catalogApi.IsCurrentContext(context)) return;
            InvalidateRecommendations();
        });
        WeakReferenceMessenger.Default.Register<RecommendationsInvalidated>(this, (_, change) =>
        {
            if (_recommendationsApi.CaptureIdentityContext() == change.Owner)
                InvalidateRecommendations();
        });
        WeakReferenceMessenger.Default.Register<NotInterestedChange>(this, (_, change) =>
        {
            if (!_catalogApi.IsCurrentContext(change.Context)) return;
            _lastLoadedAt = DateTime.MinValue;
            ++_loadGeneration;
            foreach (var row in Rows)
                for (var index = row.Items.Count - 1; index >= 0; index--)
                    if (row.Items[index].ContentId == change.ItemId && change.Marked.HasValue)
                    {
                        MediaItemStateUpdater.SetNotInterested(row.Items[index], change.Marked.Value);
                        if (change.Marked.Value) row.Items.RemoveAt(index);
                    }
            if (_loadInProgress) _reloadRequested = _active;
            else if (_active && _hasLoaded) _ = LoadAsync();
        });
    }

    private void InvalidateRecommendations()
    {
        _lastLoadedAt = DateTime.MinValue;
        ++_loadGeneration;
        if (_loadInProgress) _reloadRequested = _active;
        // The first attempt captures a context even if discover and its fallback both fail.
        else if (_active && _loadedContext.HasValue) _ = LoadAsync();
    }

    public void BeginVisit()
    {
        _active = true;
        RetireChangedOwner();
        if (_loadInProgress)
        {
            _reloadRequested = true;
            if (Rows.Count == 0) IsLoading = true;
        }
    }

    public void Suspend()
    {
        _active = false;
        // A cancelled refresh has no final response to confirm the displayed rows.
        if (_discoverPending) ClearRows();
        ++_loadGeneration;
        _reloadRequested = false;
        _currentRead?.Cancel();
    }

    internal bool RetireChangedOwner() =>
        RetireChangedOwner(_catalogApi.CaptureContext(), _recommendationsApi.LanguageGeneration);

    private bool RetireChangedOwner(ApiRequestContext context, long languageGeneration)
    {
        if (!_loadedContext.HasValue || (_loadedContext == context && _languageGeneration == languageGeneration)) return false;
        ++_loadGeneration;
        _loadedContext = null;
        _supportsDiscover = false;
        ClearRows();
        TasteProfile = null;
        SetLocalizedMessage(nameof(ErrorMessage), () => null, value => ErrorMessage = value);
        if (_loadInProgress)
        {
            _reloadRequested = _active;
            IsLoading = _active;
            _currentRead?.Cancel();
        }
        return true;
    }

    private void ClearRows()
    {
        _scope = null;
        _lastLoadedAt = DateTime.MinValue;
        _hasLoaded = false;
        SetLocalizedMessage(nameof(RefreshError), () => null, value => RefreshError = value);
        Rows.Clear();
    }

    // Rows displayed on the page (web: rows from /recommendations/discover)
    public ObservableCollection<RecommendationRowDisplay> Rows { get; } = [];
    internal bool OwnsPresentedRows => _loadedContext is { } context && _catalogApi.IsCurrentContext(context)
        && _languageGeneration == _recommendationsApi.LanguageGeneration;

    // Taste profile shown in header (web: TasteProfileCard)
    [ObservableProperty]
    private TasteProfileResponse? _tasteProfile;

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private bool _isTasteProfileLoading;

    [ObservableProperty]
    private string? _errorMessage;

    [ObservableProperty]
    private string? _refreshError;

    private bool CanRetry() => !_loadInProgress;

    [RelayCommand(CanExecute = nameof(CanRetry))]
    private async Task LoadAsync()
    {
        if (!_active) return;
        var context = _catalogApi.CaptureContext();
        var languageGeneration = _recommendationsApi.LanguageGeneration;
        RetireChangedOwner(context, languageGeneration);
        if (_loadInProgress) return;
        if (_loadedContext == context && Rows.Count > 0 && DateTime.UtcNow - _lastLoadedAt < CacheDuration) return;
        _loadedContext = context;
        _languageGeneration = languageGeneration;
        using var read = new CancellationTokenSource();
        _currentRead = read;
        var generation = ++_loadGeneration;

        _loadInProgress = true;
        _discoverPending = true;
        LoadCommand.NotifyCanExecuteChanged();
        DiscoverScope? observed = null;
        var isInitialLoad = Rows.Count == 0;
        IsLoading = isInitialLoad;
        IsTasteProfileLoading = TasteProfile == null;
        if (isInitialLoad)
            SetLocalizedMessage(nameof(ErrorMessage), () => null, value => ErrorMessage = value);

        try
        {
            // The WebUI treats taste profile and discover rows as independent
            // queries. Publish the small header card as soon as it is ready;
            // it must not wait behind the much larger discover response.
            var profileTask = LoadAndPublishTasteProfileAsync(context, generation, read.Token);
            var rows = await GetDiscoverRowsAsync(context, scope => observed = scope, read.Token);
            _discoverPending = false;
            if (read.IsCancellationRequested || !_catalogApi.IsCurrentContext(context) ||
                languageGeneration != _recommendationsApi.LanguageGeneration) return;
            if (generation != _loadGeneration)
            {
                // An unscoped success keeps the mounted rows but cannot confirm a later failure.
                if (observed == null) _scope = null;
                else if (_scope != null && !observed.Matches(_scope)) ClearRows();
                return;
            }
            ReconcileRows(rows);
            _scope = observed;
            SetLocalizedMessage(nameof(RefreshError), () => null, value => RefreshError = value);
            _hasLoaded = true;

            SetLocalizedMessage(nameof(ErrorMessage), () => null, value => ErrorMessage = value);
            _lastLoadedAt = DateTime.UtcNow;
            IsLoading = false;

            await profileTask;
        }
        catch (Exception ex)
        {
            if (read.IsCancellationRequested || !_catalogApi.IsCurrentContext(context) ||
                languageGeneration != _recommendationsApi.LanguageGeneration) return;
            var retain = Rows.Any(row => row.Items.Count > 0) && observed?.Confirms(_scope, ex) == true;
            if (!retain) ClearRows();
            if (generation != _loadGeneration) return;
            _lastLoadedAt = DateTime.MinValue;
            if (retain)
            {
                SetLocalizedMessage(nameof(RefreshError), () => SiloPlayer.Core.Localization.AppStrings.Get(
                    "web.library.recommended.refreshFailed", fallback: "Couldn't refresh recommendations."), value => RefreshError = value);
            }
            else
            {
                SetLocalizedMessage(nameof(ErrorMessage), () => SiloPlayer.Core.Localization.AppStrings.Get(
                    "web.recommendations.loadFailed", fallback: "Failed to load recommendations."), value => ErrorMessage = value);
            }
        }
        finally
        {
            _discoverPending = false;
            _currentRead = null;
            RetireChangedOwner();
            _loadInProgress = false;
            LoadCommand.NotifyCanExecuteChanged();
            IsLoading = _active && _reloadRequested && Rows.Count == 0;
            IsTasteProfileLoading = false;
            if (_reloadRequested) { _reloadRequested = false; if (_active) _ = LoadAsync(); }
        }
    }

    private async Task LoadAndPublishTasteProfileAsync(ApiRequestContext context, long generation, CancellationToken ct)
    {
        try
        {
            var profile = await GetTasteProfileAsync(ct);
            if (_catalogApi.IsCurrentContext(context) && generation == _loadGeneration &&
                _languageGeneration == _recommendationsApi.LanguageGeneration) TasteProfile = profile;
        }
        finally
        {
            if (generation == _loadGeneration) IsTasteProfileLoading = false;
        }
    }

    private void ReconcileRows(IReadOnlyList<RecommendationRowDisplay> incoming)
    {
        static string Key(RecommendationRowDisplay row) => row.Type + "\n" + row.SectionKind + "\n" + (string.IsNullOrEmpty(row.SectionKey) ? row.Label : row.SectionKey);
        // Legacy rows can share a label. Match each occurrence to a distinct mounted row, in order.
        var available = Rows.GroupBy(Key).ToDictionary(group => group.Key, group => new Queue<RecommendationRowDisplay>(group));
        var desired = new List<RecommendationRowDisplay>();
        foreach (var next in incoming)
        {
            if (!available.TryGetValue(Key(next), out var matches) || !matches.TryDequeue(out var mounted)) desired.Add(next);
            else
            {
                mounted.Label = next.Label;
                mounted.TitleKey = next.TitleKey;
                mounted.TitleArgs = SiloPlayer.Core.Localization.SectionTitles.CopyArguments(next.TitleArgs);
                MediaItemCollectionReconciler.Apply(mounted.Items, next.Items.ToArray());
                desired.Add(mounted);
            }
        }
        foreach (var stale in Rows.Where(row => !desired.Contains(row)).ToArray()) Rows.Remove(stale);
        for (var index = 0; index < desired.Count; index++)
        {
            var existing = Rows.IndexOf(desired[index]);
            if (existing < 0) Rows.Insert(index, desired[index]);
            else if (existing != index) Rows.Move(existing, index);
        }
        OnPropertyChanged(nameof(Rows));
    }

    private async Task<TasteProfileResponse?> GetTasteProfileAsync(CancellationToken ct)
    {
        try
        {
            return await _recommendationsApi.GetTasteProfileAsync(ct);
        }
        catch
        {
            // Non-fatal: section is just hidden if no profile is available.
            return TasteProfile;
        }
    }

    private async Task<IReadOnlyList<RecommendationRowDisplay>> GetDiscoverRowsAsync(
        ApiRequestContext context, Action<DiscoverScope?> observe, CancellationToken ct)
    {
        try
        {
            var response = await _recommendationsApi.GetDiscoverAsync(context, observe, ct);
            if (_loadedContext == context) _supportsDiscover = true;
            using var timing = LibraryPerformanceTrace.Measure("for-you-project-response");
            var rows = new List<RecommendationRowDisplay>();

            foreach (var row in response.Rows)
            {
                var displayRow = new RecommendationRowDisplay
                {
                    Label = row.Label,
                    TitleKey = row.TitleKey,
                    TitleArgs = SiloPlayer.Core.Localization.SectionTitles.CopyArguments(row.TitleArgs),
                    Type = row.Type,
                    SectionKind = row.SectionKind,
                    SectionKey = row.SectionKey
                };

                foreach (var item in row.Items.Where(item => item.UserState?.NotInterested != true))
                    displayRow.Items.Add(item);

                if (displayRow.Items.Count > 0)
                    rows.Add(displayRow);
            }

            return rows;
        }
        catch (ApiException ex) when (!_supportsDiscover && ex.StatusCode is 404 or 405 or 501)
        {
            // Only older servers missing /discover use the title-by-title fallback.
            observe(null);
            return await GetLegacyForYouRowsAsync(context, ct);
        }
    }

    private async Task<IReadOnlyList<RecommendationRowDisplay>> GetLegacyForYouRowsAsync(ApiRequestContext context, CancellationToken ct)
    {
        var owner = _catalogApi.CaptureIdentityContext();
        var response = await _recommendationsApi.GetForYouRowsAsync(context, ct);
        var rows = new List<RecommendationRowDisplay>();
        Exception? detailFailure = null;

        foreach (var row in response.Rows)
        {
            var displayRow = new RecommendationRowDisplay
            {
                Label = row.Label,
                TitleKey = row.TitleKey,
                TitleArgs = SiloPlayer.Core.Localization.SectionTitles.CopyArguments(row.TitleArgs),
                Type = row.Type
            };

            var tasks = row.Items.Select(async recItem =>
            {
                try
                {
                    if (!_catalogApi.IsCurrentContext(context)) return null;
                    var detail = await _catalogApi.GetItemDetailAsync(owner, recItem.MediaItemId, ct);
                    var dateMode = SiloPlayer.Core.Services.EpisodeLabels.UsesAirDate(detail.EpisodeLabels);
                    return new MediaItem
                    {
                        ContentId = detail.ContentId,
                        Type = detail.Type,
                        Title = detail.Title,
                        EpisodeLabels = detail.EpisodeLabels,
                        AirDate = detail.AirDate,
                        SeriesId = dateMode ? detail.SeriesId : null,
                        SeriesTitle = dateMode ? detail.SeriesTitle : null,
                        SeasonNumber = dateMode ? detail.SeasonNumber : null,
                        EpisodeNumber = dateMode ? detail.EpisodeNumber : null,
                        Year = detail.Year,
                        Genres = detail.Genres,
                        Overview = detail.Overview,
                        PosterUrl = detail.PosterUrl,
                        PosterThumbhash = detail.PosterThumbhash,
                        BackdropUrl = detail.BackdropUrl,
                        BackdropThumbhash = detail.BackdropThumbhash,
                        LogoUrl = detail.LogoUrl,
                        CustomOverlays = detail.CustomOverlays,
                        UserState = detail.UserState != null ? new UserState { Played = detail.UserState.Played,
                            IsFavorite = detail.UserState.IsFavorite, InWatchlist = detail.UserState.InWatchlist,
                            NotInterested = detail.UserState.NotInterested } : detail.UserData != null ? new UserState { Played = detail.UserData.Played } : null
                    };
                }
                catch (ApiException ex) when (ex.StatusCode == 404)
                {
                    // The title may no longer be in the catalog.
                    return null;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && OwnsPresentedRows)
                {
                    // A detail timeout cancels that request, not the entire read.
                    Interlocked.CompareExchange(ref detailFailure, ex, null);
                    return null;
                }
            }).ToList();

            var items = await Task.WhenAll(tasks);
            foreach (var item in items)
            {
                if (item != null && item.UserState?.NotInterested != true)
                    displayRow.Items.Add(item);
            }

            if (displayRow.Items.Count > 0)
                rows.Add(displayRow);
        }

        ct.ThrowIfCancellationRequested();
        if (rows.Count == 0 && detailFailure != null)
            throw new InvalidOperationException("Could not load recommended item details.", detailFailure);
        return rows;
    }
}

public class RecommendationRowDisplay
{
    public string Label { get; set; } = "";
    public string? TitleKey { get; set; }
    public Dictionary<string, string>? TitleArgs { get; set; }
    public string Type { get; set; } = "";
    public string? SectionKind { get; set; }
    public string? SectionKey { get; set; }
    public ObservableCollection<MediaItem> Items { get; } = [];
}
