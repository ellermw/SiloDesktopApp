using System.Text.Json;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.Messaging;
using SiloPlayer.Messaging;
using SiloPlayer.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Navigation;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Models.Collections;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Helpers;
using SiloPlayer.Services;

namespace SiloPlayer.Views;

/// <summary>
/// Browse view for a collection (user-defined or library-discovered).
/// B40 + B41: before this, clicking a collection card opened the editor or
/// mutated LibraryPage in place. This page mirrors the webui
/// <c>/catalog?source=user_collection&amp;collection_id=X</c> route — a
/// standalone grid of items with a back button.
/// </summary>
public sealed partial class CollectionBrowsePage : Page, IKeptForBack
{
    private readonly CatalogApi _catalogApi;
    private readonly SiloApiClient _apiClient;
    private readonly CollectionsApi _collectionsApi;
    private readonly UICustomizationService _uiCustomizationService;
    private readonly SemaphoreSlim _sortPreferenceGate = new(1, 1);
    private int _sortPreferenceGeneration;
    private Task _sortPreferenceWrite = Task.CompletedTask;
    // "Default (sort)" is an action, never the selected value: the menu shows the sort that applies.
    private const string CollectionDefaultSort = "__collection_default";
    // The creator's sort, shown from the moment Default is chosen until the server's answer says what applies.
    private string? _returningToSort;

    /// <summary>Parameter passed via NavigationService.Navigate.</summary>
    public sealed class NavArgs
    {
        public string CollectionId { get; set; } = "";
        public string Title { get; set; } = "";
        public string? Subtitle { get; set; }
        /// <summary>true = user_collection, false = library_collection.</summary>
        public bool IsUserCollection { get; set; }
        /// <summary>Library ID for library_collection pins; null for user_collection.</summary>
        public int? LibraryId { get; set; }
    }

    private QueryDefinition _browseQuery = new();
    private NavArgs? _currentArgs;
    public int? CurrentLibraryId => _currentArgs?.LibraryId;
    private readonly ObservableCollection<MediaItem> _items = [];
    private CancellationTokenSource? _loadCts;
    private string? _sort;
    private string? _order;
    private string? _mediaScope;
    private bool _explicitSourceOrder;
    private int _total;
    private bool _hasMore;
    private bool _isLoadingMore;
    private bool _retainedRefreshPending;
    private string? _windowCursor;
    private int _nextOffset;
    private bool _suppressSortEvents = true;
    private double _catalogCardWidth = 178;
    private const int PageSize = 60;
    private readonly CatalogSortChoices.Choice[] _sortChoices;
    private IReadOnlySet<string> _shownRatingSources = new HashSet<string>();
    private bool _ratingSourcesKnown;
    private int _navigationGeneration;
    private bool _isNavigated;
    private bool _countKnown;
    private readonly KeptPageChanges _changes = new();
    private long _keptMutationRevision;
    private long _keptAccessRevision;
    private ItemDetailPrefetchCache ProgressSaves => App.Services.GetRequiredService<ItemDetailPrefetchCache>();
    // Kept for Back to the same collection under the same account, profile and access.
    private readonly KeptPageEntry _kept = new();
    private bool _keptForBackAttached;

    public CollectionBrowsePage()
    {
        _catalogApi = App.Services.GetRequiredService<CatalogApi>();
        _apiClient = App.Services.GetRequiredService<SiloApiClient>();
        _collectionsApi = App.Services.GetRequiredService<CollectionsApi>();
        _uiCustomizationService = App.Services.GetRequiredService<UICustomizationService>();
        this.InitializeComponent();
        CatalogToolbarChoices.Apply(MediaScopeCombo, SortCombo, OrderCombo);
        _sortChoices = CatalogSortChoices.Capture(SortCombo);
        RefreshSortChoices();
        PosterRepeater.ItemsSource = _items;
        LoadingPosterRepeater.ItemsSource = Enumerable.Range(0, 24).ToArray();
        SortCombo.SelectedIndex = 0;
        OrderCombo.IsEnabled = false;
        _suppressSortEvents = false;
        SizeChanged += CollectionBrowsePage_SizeChanged;
        AttachLocalization();
        // Back from a title shows the collection as it was left, within the frame's page cache.
        NavigationCacheMode = Microsoft.UI.Xaml.Navigation.NavigationCacheMode.Enabled;
        WeakReferenceMessenger.Default.Register<MediaSurfaceChanged>(this, (_, change) =>
        {
            var visit = _navigationGeneration;
            var context = change.Context ?? _catalogApi.CaptureContext();
            if (!_catalogApi.IsCurrentContext(context)) return;
            _changes.Record();
            if (change.Kind == MediaSurfaceChangeKind.ItemMetadataRefreshed)
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (_isNavigated && visit == _navigationGeneration && _catalogApi.IsCurrentContext(context))
                        _ = LoadFirstPageAsync(retainWindow: true);
                });
        });
        WeakReferenceMessenger.Default.Register<NotInterestedChange>(this, (_, change) =>
        {
            if (change.Marked.HasValue && _catalogApi.IsCurrentContext(change.Context)) _changes.Record();
        });
        WeakReferenceMessenger.Default.Register<PlaybackProgressUpdated>(this, (_, change) =>
        {
            var identity = change.Identity ?? _catalogApi.CaptureIdentityContext();
            if (_catalogApi.IsCurrentIdentityContext(identity)) _changes.RecordProgress(identity, change.Persisted);
        });
        WeakReferenceMessenger.Default.Register<MediaStateInvalidated>(this, (_, change) =>
        {
            // Raw delivery is synchronous and includes changes to rows outside the mounted window.
            if (!change.RefreshDetails && _catalogApi.IsCurrentContext(change.Context)) _changes.Record();
        });
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _isNavigated = true;
        var navigationGeneration = ++_navigationGeneration;
        _uiCustomizationService.Changed += UICustomization_Changed;
        if (!_keptForBackAttached) { _keptForBackAttached = true; KeptForBack.Attach(this); }
        if (e.Parameter is not NavArgs args) return;

        if (e.NavigationMode == NavigationMode.Back && HoldsEntry(args))
        {
            // Back shows the collection as it was left: same cards, same scroll offset, no reload.
            _currentArgs = args;
            ResumeKeptCollection(args, navigationGeneration);
            return;
        }

        _kept.Forget();
        _currentArgs = args;
        CollectionToolbar.Visibility = Visibility.Visible;
        CollectionHeaderScroll.ChangeView(null, 0, null, true);
        TitleText.Text = args.Title;

        // The ratings capability only decides which rating sorts are offered: the items read starts
        // at once with the last known sources, and the capability is applied when it arrives.
        _ratingSourcesKnown = false;
        _shownRatingSources = _catalogApi.CachedShownRatingSources;
        RefreshSortChoices();
        CollectionQueryFilters.Load(_browseQuery, _mediaScope, args.LibraryId);
        // Header, catalog and capabilities have independent owners; none blocks the first items read.
        _ = LoadHeaderAsync(args, navigationGeneration);
        var items = LoadFirstPageAsync();
        _ = ApplyShownRatingSourcesAsync(args, navigationGeneration);
        await items;
    }

    /// <inheritdoc/>
    public bool HoldsEntry(object? parameter)
    {
        var context = _apiClient.CaptureContext();
        return _kept.Holds(parameter, context) && parameter is NavArgs args
            && _keptAccessRevision == AccessRevision(args, context);
    }

    private long AccessRevision(NavArgs args, ApiRequestContext context) => args.IsUserCollection
        ? _collectionsApi.GetCollectionAccessRevision(args.CollectionId, context) : 0;

    private long MutationRevision() => _changes.Revision + ProgressSaves.ProgressSaveRevision;

    private void ResumeKeptCollection(NavArgs args, int navigationGeneration)
    {
        var context = _apiClient.CaptureContext();
        if (!CheckCollectionAccess(args, context, _keptAccessRevision)) return;
        // The header's actions belong to a visit: rebuild them from the kept header without a read.
        _headerCts?.Cancel(); _headerCts?.Dispose();
        var owner = _headerCts = new CancellationTokenSource();
        _hero = new HeroScope(args, navigationGeneration, context, owner);
        ApplyHeader(_header);
        // Paging resumes from the kept cursor under this visit.
        _loadCts?.Cancel(); _loadCts?.Dispose();
        _loadCts = new CancellationTokenSource();
        _isLoadingMore = false;
        LoadMoreRing.IsActive = false;
        LoadMoreRing.Visibility = Visibility.Collapsed;
        var refresh = _kept.NeedsRefresh(DateTime.UtcNow) || _keptMutationRevision != MutationRevision();
        if (refresh || !_headerLoaded) _ = LoadHeaderAsync(args, navigationGeneration, refresh: true);
        if (refresh) _ = LoadFirstPageAsync(retainWindow: true);
        _ = ApplyShownRatingSourcesAsync(args, navigationGeneration);
    }

    private async Task ApplyShownRatingSourcesAsync(NavArgs args, int navigationGeneration)
    {
        var context = _apiClient.CaptureContext();
        IReadOnlySet<string> shown;
        try { shown = await _catalogApi.GetShownRatingSourcesAsync(); }
        catch { return; } // An unsuccessful capability read is not proof a source is unavailable.
        if (!_isNavigated || navigationGeneration != _navigationGeneration || _currentArgs != args || !_apiClient.IsCurrentContext(context)) return;
        _ratingSourcesKnown = true;
        _shownRatingSources = shown;
        var rejected = IsUnavailableSort(_sort);
        if (rejected) UseSupportedSort();
        else RefreshSortChoices();
        if (rejected) await LoadFirstPageAsync(retainWindow: _kept.HasEntry);
    }

    private async Task LoadFirstPageAsync(bool retainWindow = false)
    {
        if (!_isNavigated || _currentArgs is not { } args) return;
        var context = _apiClient.CaptureContext();
        if (retainWindow && _kept.HasEntry && !CheckCollectionAccess(args, context, _keptAccessRevision)) return;
        var target = Math.Max(PageSize, _items.Count);
        var visit = _navigationGeneration;
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        var loadCts = new CancellationTokenSource();
        _loadCts = loadCts;
        var identity = _apiClient.CaptureIdentityContext();
        var accessRevision = AccessRevision(args, context);
        var revision = MutationRevision();
        var sort = _sort; var order = _order; var scope = _mediaScope;
        var query = JsonSerializer.Serialize(_browseQuery);
        _windowCursor = null;
        _nextOffset = 0;
        _isLoadingMore = true;
        _retainedRefreshPending = retainWindow;
        LoadMoreRing.IsActive = false;
        LoadMoreRing.Visibility = Visibility.Collapsed;
        if (!retainWindow)
        {
            _kept.Forget();
            _items.Clear();
            _total = 0;
            ShowLoading();
        }
        _hasMore = false;
        try
        {
            bool Current() => _isNavigated && visit == _navigationGeneration && loadCts == _loadCts
                && !loadCts.IsCancellationRequested && _apiClient.IsCurrentContext(context)
                && _currentArgs == args && _sort == sort && _order == order && _mediaScope == scope
                && query == JsonSerializer.Serialize(_browseQuery);
            // Without a sort of its own the read takes the saved one, so a save or reset goes first.
            if (_sort == null) await _sortPreferenceWrite.WaitAsync(loadCts.Token);
            async Task<CatalogResponse> ReadWindowAsync(int offset, int limit, string? snapshot)
            {
                if (!Current()) throw new OperationCanceledException();
                var window = await LoadPageAsync(offset, loadCts.Token, snapshot);
                if (!Current()) throw new OperationCanceledException();
                return window;
            }
            async Task WaitForWritesAsync(CancellationToken ct)
            {
                do
                {
                    revision = MutationRevision();
                    await _changes.WaitAsync(identity, ct);
                    await ProgressSaves.WaitForProgressSettlementAsync(ct);
                } while (revision != MutationRevision());
            }
            CatalogResponse response;
            do
            {
                response = retainWindow
                    ? await RetainedCatalogRead.ReadAsync(ReadWindowAsync, target, PageSize,
                        MutationRevision, loadCts.Token, WaitForWritesAsync)
                    : await ReadWindowAsync(0, PageSize, null);
                if (!Current()) return;
            } while (retainWindow && revision != MutationRevision());
            if (!CheckCollectionAccess(args, context, accessRevision)) return;
            if (sort == null && !_explicitSourceOrder && IsUnavailableSort(response.EffectiveSort?.Field))
            {
                UseSupportedSort();
                await LoadFirstPageAsync(retainWindow);
                return;
            }
            _retainedRefreshPending = false;
            _windowCursor = response.Snapshot;
            _nextOffset = response.Items.Count;
            ApplyServerEffectiveSort(response);
            MediaItemCollectionReconciler.Apply(_items, response.Items);
            _total = response.Total > 0 ? response.Total : _items.Count;
            _hasMore = response.Page != null ? response.HasMore : _items.Count < _total;
            _countKnown = true; UpdateCountDisplay();
            if (_items.Count == 0) ShowEmpty();
            else ShowContent();
            // What Back may show unchanged: this collection, read under this account, profile and access.
            _keptAccessRevision = accessRevision;
            _keptMutationRevision = revision;
            _kept.Keep(args, context, DateTime.UtcNow);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (_isNavigated && loadCts == _loadCts && !loadCts.IsCancellationRequested && _apiClient.IsCurrentContext(context))
            {
                if (CollectionUnavailable(ex)) ClearUnavailableCollection(ex);
                else if (!retainWindow) ShowError(CollectionText.Problem(ex));
                else
                {
                    ErrorText.Text = $"Could not refresh collection: {CollectionText.Problem(ex)}";
                    ErrorText.Visibility = Visibility.Visible;
                }
            }
        }
        finally { if (loadCts == _loadCts) _isLoadingMore = false; }
    }

    private Task<CatalogResponse> LoadPageAsync(int offset, CancellationToken ct, string? snapshot)
    {
        if (_currentArgs is not { } args)
            throw new InvalidOperationException("Collection navigation details are unavailable.");
        return _catalogApi.GetCatalogAsync(
            libraryId: null,
            sort: _sort,
            order: _order,
            type: _mediaScope,
            queryGroups: _browseQuery.Groups,
            queryGroupsMatch: _browseQuery.Match,
            source: args.IsUserCollection ? "user_collection" : "library_collection",
            collectionId: args.CollectionId,

            limit: PageSize,
            offset: offset,
            snapshot: snapshot,
            ct: ct);
    }

    private async Task LoadMoreAsync()
    {
        if (!_isNavigated || _isLoadingMore || !_sortPreferenceWrite.IsCompleted || _currentArgs is not { } args) return;
        // A failed retained reread retired its cursor. Paging demand must retry
        // that fresh window, never append to the still-mounted stale cards.
        if (_retainedRefreshPending) { await LoadFirstPageAsync(retainWindow: true); return; }
        if (!_hasMore || _loadCts is not { } owner || owner.IsCancellationRequested) return;
        var context = _apiClient.CaptureContext();
        if (!CheckCollectionAccess(args, context, _keptAccessRevision)) return;
        _isLoadingMore = true;
        LoadMoreRing.Visibility = Visibility.Visible;
        LoadMoreRing.IsActive = true;
        try
        {
            var response = await LoadPageAsync(_nextOffset, owner.Token, _windowCursor);
            if (!ReferenceEquals(_loadCts, owner) || owner.IsCancellationRequested || !_apiClient.IsCurrentContext(context)) return;
            if (!CheckCollectionAccess(args, context, _keptAccessRevision)) return;
            var knownIds = _items.Select(item => item.ContentId).ToHashSet(StringComparer.Ordinal);
            foreach (var item in response.Items)
                if (knownIds.Add(item.ContentId)) _items.Add(item);
            _nextOffset += response.Items.Count;
            if (response.Total > 0) _total = response.Total;
            _hasMore = response.Page != null ? response.HasMore : _items.Count < _total && response.Items.Count > 0;
            _countKnown = true; UpdateCountDisplay();
            ErrorText.Visibility = Visibility.Collapsed;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (_isNavigated && ReferenceEquals(_loadCts, owner) && !owner.IsCancellationRequested && _apiClient.IsCurrentContext(context))
            {
                if (CollectionUnavailable(ex)) ClearUnavailableCollection(ex);
                else if (_windowCursor != null && ex is ApiException cursorError
                    && (cursorError.ErrorCode == "invalid_cursor" || cursorError.ProblemType == "invalid_cursor"))
                {
                    _kept.MarkStale();
                    await LoadFirstPageAsync(retainWindow: true);
                }
                else
                {
                    ErrorText.Text = $"Could not load more items: {CollectionText.Problem(ex)}";
                    ErrorText.Visibility = Visibility.Visible;
                }
            }
        }
        finally
        {
            if (ReferenceEquals(_loadCts, owner))
            {
                _isLoadingMore = false;
                LoadMoreRing.IsActive = false;
                LoadMoreRing.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void UpdateCountDisplay()
    {
        var count = _total > 0 ? _total : _items.Count;
        CollectionShuffleButton.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        // The hero has no count of its own: the filter bar says "N titles" (the WebUI's collection count).
        LoadedCountText.Text = CollectionText.Titles(count);
        LoadedCountText.Visibility = _countKnown ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void ContentScroll_ViewChanged(object sender, ScrollViewerViewChangedEventArgs e)
    {
        if (ContentScroll.ScrollableHeight - ContentScroll.VerticalOffset < 900)
            await LoadMoreAsync();
    }

    private async void SortCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isNavigated || _suppressSortEvents || CollectionText.Relabeling || _currentArgs == null) return;
        if (SortCombo.SelectedItem is ComboBoxItem { Tag: CollectionDefaultSort }) { await ReturnToDefaultSortAsync(); return; }
        _returningToSort = null;
        _sort = SortCombo.SelectedItem is ComboBoxItem { Tag: string value } && !string.IsNullOrWhiteSpace(value)
            ? value
            : null;
        _explicitSourceOrder = _sort == null;
        _order = _sort == null ? null : DefaultSortOrder(_sort);
        UpdateOrderChoice();
        await SaveSortAndReloadAsync();
    }

    private async void OrderCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isNavigated || _suppressSortEvents || CollectionText.Relabeling || _sort == null || _currentArgs == null) return;
        _order = OrderCombo.SelectedItem is ComboBoxItem { Tag: string order } ? order : "desc";
        await SaveSortAndReloadAsync();
    }

    private void ApplyServerEffectiveSort(CatalogResponse response)
    {
        var returning = _returningToSort != null;
        _returningToSort = null;
        if (returning) RefreshSortChoices();
        if (_sort != null || _explicitSourceOrder || string.IsNullOrWhiteSpace(response.EffectiveSort?.Field)
            || !_sortChoices.Any(choice => choice.Value == response.EffectiveSort.Field)) return;

        _sort = response.EffectiveSort.Field;
        _order = response.EffectiveSort.Order is "asc" or "desc"
            ? response.EffectiveSort.Order
            : DefaultSortOrder(_sort);
        RefreshSortChoices();
    }

    private bool IsUnavailableSort(string? field) => _ratingSourcesKnown && field != null
        && !CatalogRatingSortPolicy.IsAvailable(field, _shownRatingSources);

    private void UseSupportedSort()
    {
        // Omitting sort would ask the server for the same unavailable saved preference.
        _sort = "title";
        _order = "asc";
        _explicitSourceOrder = false;
        _returningToSort = null;
        _kept.MarkStale();
        RefreshSortChoices();
    }

    private async Task ReturnToDefaultSortAsync()
    {
        if (_currentArgs is not { } args || _header.DefaultSortField is not { } field) return;
        var context = _apiClient.CaptureContext();
        var visit = _navigationGeneration;
        var owner = _loadCts;
        var saved = (Sort: _sort, Order: _order, SourceOrder: _explicitSourceOrder);
        _sort = _order = null;
        _explicitSourceOrder = false;
        _returningToSort = field;
        RefreshSortChoices();
        _kept.MarkStale();
        _retainedRefreshPending = true;
        owner?.Cancel();
        var generation = ++_sortPreferenceGeneration;
        var write = ClearCollectionSortAsync(args, context, visit, generation);
        _sortPreferenceWrite = write;
        var cleared = await write;
        if (!_isNavigated || visit != _navigationGeneration || _currentArgs != args || generation != _sortPreferenceGeneration
            || !_apiClient.IsCurrentContext(context)) return;
        if (!cleared)
        {
            // The saved sort still applies: show it again.
            (_sort, _order, _explicitSourceOrder) = saved;
            _returningToSort = null;
            RefreshSortChoices();
        }
        // A read begun meanwhile took no sort: it stands after a reset, but not beside a restored sort.
        if (!cleared || _loadCts == owner) await LoadFirstPageAsync();
    }

    private async Task<bool> ClearCollectionSortAsync(NavArgs args, ApiRequestContext context, int visit, int generation)
    {
        await _sortPreferenceGate.WaitAsync();
        try
        {
            if (generation != _sortPreferenceGeneration || !_apiClient.IsCurrentContext(context)) return false;
            await _collectionsApi.ClearCollectionSortPreferenceAsync(args.IsUserCollection ? "user" : "library", args.CollectionId);
            return true;
        }
        catch (Exception ex)
        {
            if (_isNavigated && visit == _navigationGeneration && _apiClient.IsCurrentContext(context))
                App.Services.GetRequiredService<ToastService>().Error(ex,
                    CollectionText.Get("web.collections.toast.resetSortFailed", "Couldn't switch to the default sort"));
            return false;
        }
        finally
        {
            _sortPreferenceGate.Release();
        }
    }

    private async Task SaveSortAndReloadAsync()
    {
        if (!_isNavigated || _currentArgs is not { } args) return;
        var context = _apiClient.CaptureContext();
        var visit = _navigationGeneration;
        var owner = _loadCts;
        _kept.MarkStale();
        _retainedRefreshPending = true;
        owner?.Cancel();
        var generation = ++_sortPreferenceGeneration;
        await (_sortPreferenceWrite = RememberCollectionSortAsync(args, context, visit, generation, _sort, _order));
        if (_isNavigated && visit == _navigationGeneration && _currentArgs == args && _loadCts == owner
            && generation == _sortPreferenceGeneration && _apiClient.IsCurrentContext(context))
            await LoadFirstPageAsync();
    }

    private async Task RememberCollectionSortAsync(NavArgs args, ApiRequestContext context, int visit, int generation, string? field, string? order)
    {
        await _sortPreferenceGate.WaitAsync();
        try
        {
            if (generation != _sortPreferenceGeneration || !_apiClient.IsCurrentContext(context)) return;
            await _collectionsApi.SetCollectionSortPreferenceAsync(
                args.IsUserCollection ? "user" : "library",
                args.CollectionId,
                field ?? "",
                field == null ? "" : (order ?? DefaultSortOrder(field)));
        }
        catch (Exception ex)
        {
            if (_isNavigated && visit == _navigationGeneration && _apiClient.IsCurrentContext(context))
                App.Services.GetRequiredService<ToastService>().Error(ex, $"Could not remember collection sort: {ex.Message}");
        }
        finally
        {
            _sortPreferenceGate.Release();
        }
    }

    private static string DefaultSortOrder(string field)
        => field is "title" or "content_rating" or "author" or "narrator" or "series" ? "asc" : "desc";

    private static void SelectComboTag(ComboBox combo, string? value)
    {
        foreach (var candidate in combo.Items.OfType<ComboBoxItem>())
        {
            if (string.Equals(candidate.Tag as string ?? "", value ?? "", StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedItem = candidate;
                return;
            }
        }
    }

    private void RefreshSortChoices()
    {
        var suppressed = _suppressSortEvents;
        _suppressSortEvents = true;
        try
        {
            CatalogSortChoices.Apply(SortCombo, SortChoices(), _shownRatingSources,
                null, _sort ?? _returningToSort ?? "", keepSavedEditorSort: !_ratingSourcesKnown, preserveItems: true);
            UpdateOrderChoice();
        }
        finally { _suppressSortEvents = suppressed; }
        LocalizeSortChoices();
    }

    /// <summary>The sort rows, led by "Default (sort)" when the collection's own default is one of the offered sorts.</summary>
    private IReadOnlyList<CatalogSortChoices.Choice> SortChoices()
    {
        var field = _header.DefaultSortField;
        if (string.IsNullOrEmpty(field) || !_sortChoices.Any(choice => choice.Value == field)
            || !CatalogRatingSortPolicy.IsAvailable(field, _shownRatingSources)) return _sortChoices;
        return [new(DefaultSortLabel(field), CollectionDefaultSort), .. _sortChoices];
    }

    private void UpdateOrderChoice()
    {
        var suppressed = _suppressSortEvents;
        _suppressSortEvents = true;
        OrderCombo.IsEnabled = _sort != null;
        SelectComboTag(OrderCombo, _order ?? (_returningToSort is { } pending
            ? _header.DefaultSortOrder is "asc" or "desc" ? _header.DefaultSortOrder : DefaultSortOrder(pending)
            : "desc"));
        _suppressSortEvents = suppressed;
    }

    private async void MediaScopeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSortEvents || CollectionText.Relabeling || _currentArgs == null) return;
        _mediaScope = MediaScopeCombo.SelectedItem is ComboBoxItem { Tag: string scope } && !string.IsNullOrWhiteSpace(scope)
            ? scope
            : null;
        SiloPlayer.Core.Services.QueryEditing.SetMediaScope(_browseQuery, _mediaScope);
        CollectionQueryFilters.Load(_browseQuery, _mediaScope, _currentArgs.LibraryId);
        UpdateActiveFilterBadge();
        RefreshSortChoices();
        await LoadFirstPageAsync();
    }

    private async void FiltersButton_Click(object sender, RoutedEventArgs e)
    {
        CollectionQueryFilters.ConfigureSort();
        var draft = QueryEditing.Clone(_browseQuery);
        draft.Sort = new() { Field = _sort ?? "added_at", Order = _order ?? "desc" };
        CollectionQueryFilters.Load(draft, _mediaScope, _currentArgs?.LibraryId);
        FiltersSheet.IsOpen = true;
        if (_currentArgs is not {} args) return;
        try
        {
            var filters = await _catalogApi.GetFiltersAsync(libraryId: args.LibraryId, source: args.IsUserCollection ? "user_collection" : "library_collection", collectionId: args.CollectionId, type: _mediaScope, ct: _loadCts?.Token ?? CancellationToken.None);
            if (_currentArgs == args && ReferenceEquals(CollectionQueryFilters.Query, draft))
                CollectionQueryFilters.UpdateOptions(filters);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { App.Services.GetRequiredService<ToastService>().Error(ex); }
    }

    private async void ApplyFilters_Click(object sender, RoutedEventArgs e)
    {
        if (!_isNavigated || _currentArgs == null || !CollectionQueryFilters.IsValid) return;
        _browseQuery = QueryEditing.Clone(CollectionQueryFilters.Query);
        FiltersSheet.IsOpen = false;
        UpdateActiveFilterBadge();
        if (_browseQuery.Sort is {} sort && (sort.Field != (_sort ?? "added_at") || sort.Order != (_order ?? "desc")))
        {
            _sort = sort.Field; _order = sort.Order; _explicitSourceOrder = false;
            if (IsUnavailableSort(_sort)) UseSupportedSort();
            else RefreshSortChoices();
            await SaveSortAndReloadAsync();
        }
        else await LoadFirstPageAsync();
    }

    private async void ClearFilters_Click(object sender, RoutedEventArgs e)
    {
        _browseQuery = new(); CollectionQueryFilters.Load(_browseQuery, _mediaScope, _currentArgs?.LibraryId);
        GenresBox.Text = "";
        YearMinBox.Text = "";
        YearMaxBox.Text = "";
        MinimumRatingBox.Text = "";
        ContentRatingBox.Text = "";
        OriginalLanguageBox.Text = "";
        StudioBox.Text = "";
        CountryBox.Text = "";
        FourKToggle.IsChecked = false;
        HdrToggle.IsChecked = false;
        DolbyVisionToggle.IsChecked = false;
        UpdateActiveFilterBadge();
        await LoadFirstPageAsync();
    }

    private void UpdateActiveFilterBadge()
    {
        ActiveFiltersPanel.Children.Clear();
        foreach (var badge in SiloPlayer.Core.Services.CatalogFilterBadges.Create(_browseQuery, _mediaScope))
        {
            var button = CatalogFilterBadgeView.Build(badge.Label, async () => { badge.Remove(); CollectionQueryFilters.Load(_browseQuery, _mediaScope, _currentArgs?.LibraryId); UpdateActiveFilterBadge(); await LoadFirstPageAsync(); });
            ActiveFiltersPanel.Children.Add(button);
        }
        var activeCount = SiloPlayer.Core.Services.CatalogFilterBadges.ActiveCount(_browseQuery, _mediaScope);
        ActiveFilterCountText.Text = CollectionText.Number(activeCount);
        ActiveFilterCountBadge.Visibility = activeCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        ActiveFiltersPanel.Visibility = ActiveFiltersPanel.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void CollectionBrowsePage_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var gutter = e.NewSize.Width < 640 ? 16 : e.NewSize.Width < 1024 ? 24 : 40;
        // Keep the toolbar and posters reachable even when the wrapped title is taller than the page.
        CollectionHeaderScroll.MaxHeight = e.NewSize.Height / 2;
        CollectionHeaderGrid.Margin = new Thickness(gutter, e.NewSize.Width < 640 ? 16 : 24, gutter, 16);
        CollectionToolbar.Margin = new Thickness(gutter, 0, gutter, 14);
        ContentScroll.Padding = new Thickness(gutter, 0, gutter, 24);
        LoadingSkeleton.Padding = new Thickness(gutter, 0, gutter, 24);
        UpdateCountDisplay();
        ReflowToolbar(e.NewSize.Width);
        UpdateHeroLayout(e.NewSize);
        UpdateCatalogGridLayout(e.NewSize.Width, gutter);
    }

    private void ReflowToolbar(double width)
    {
        var narrow = width < 560;
        var compact = width < 760;
        foreach (var control in new FrameworkElement[] { MediaScopeCombo, SortCombo, OrderCombo, FiltersButton, LoadedCountText })
        {
            Grid.SetRow(control, 0);
            Grid.SetColumnSpan(control, 1);
        }

        if (!compact)
        {
            Grid.SetColumn(MediaScopeCombo, 0);
            Grid.SetColumn(SortCombo, 1);
            Grid.SetColumn(OrderCombo, 2);
            Grid.SetColumn(FiltersButton, 3);
            Grid.SetColumn(LoadedCountText, 4);
            return;
        }

        MediaScopeCombo.MinWidth = 0;
        SortCombo.MinWidth = 0;
        Grid.SetColumn(MediaScopeCombo, 0);
        Grid.SetColumn(SortCombo, 1);
        Grid.SetColumn(OrderCombo, narrow ? 0 : 2);
        Grid.SetRow(OrderCombo, narrow ? 1 : 0);
        Grid.SetColumn(FiltersButton, narrow ? 1 : 0);
        Grid.SetRow(FiltersButton, 1);
        Grid.SetColumn(LoadedCountText, narrow ? 0 : 1);
        Grid.SetRow(LoadedCountText, narrow ? 2 : 1);
        Grid.SetColumnSpan(LoadedCountText, 4);
    }

    private void UpdateCatalogGridLayout(double viewportWidth, double gutter)
    {
        var contentWidth = Math.Max(320, Math.Min(1400, viewportWidth - (gutter * 2)));
        var columns = _uiCustomizationService.GetPosterColumnCount(SiloPlayer.Helpers.WebUiViewport.Width(this, viewportWidth));
        var gap = _uiCustomizationService.CardPresentation.PosterSize == "large" ? 16d : 12d;
        PosterGridLayout.MinColumnSpacing = PosterGridLayout.MinRowSpacing = gap;
        _catalogCardWidth = Math.Max(SiloPlayer.Services.UICustomizationService.MinimumGridCardWidth, (contentWidth - (gap * (columns - 1))) / columns);
        PosterGridLayout.MaximumRowsOrColumns = columns;
        PosterGridLayout.MinItemWidth = _catalogCardWidth;
        PosterGridLayout.MinItemHeight = (_catalogCardWidth * 1.5) + _uiCustomizationService.CardCaptionHeight;
        // The loading grid is the loaded one's shape, so nothing jumps when the titles arrive (upstream ItemGrid).
        if (LoadingPosterRepeater.Layout is UniformGridLayout skeletonLayout)
        {
            skeletonLayout.MinColumnSpacing = skeletonLayout.MinRowSpacing = gap;
            skeletonLayout.MaximumRowsOrColumns = columns;
            skeletonLayout.MinItemWidth = _catalogCardWidth;
            skeletonLayout.MinItemHeight = PosterGridLayout.MinItemHeight;
        }
        for (var index = 0; index < ((int[])LoadingPosterRepeater.ItemsSource).Length; index++)
            if (LoadingPosterRepeater.TryGetElement(index) is StackPanel skeleton) SizeSkeleton(skeleton);

        for (var index = 0; index < _items.Count; index++)
            if (PosterRepeater.TryGetElement(index) is SiloPlayer.Controls.PosterCard card)
                card.SetCatalogGridLayout(_catalogCardWidth);
    }

    private void LoadingPosterRepeater_ElementPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        if (args.Element is StackPanel skeleton) SizeSkeleton(skeleton);
    }

    private void SizeSkeleton(StackPanel skeleton)
    {
        if (_catalogCardWidth <= 0) return;
        skeleton.Width = _catalogCardWidth;
        var bars = skeleton.Children.OfType<Border>().ToArray();
        bars[0].Width = _catalogCardWidth;
        bars[0].Height = _catalogCardWidth * 1.5;
        bars[1].Width = _catalogCardWidth * .75;
    }

    private void PosterRepeater_ElementPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        if (args.Element is SiloPlayer.Controls.PosterCard card)
            card.SetCatalogGridLayout(_catalogCardWidth);
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        // A read cut short here, or an edit of this collection, rereads in place if Back returns.
        if (_isLoadingMore || _retainedRefreshPending || e.SourcePageType == typeof(CollectionEditorPage)) _kept.MarkStale();
        _shuffleLaunch?.Cancel();
        _headerCts?.Cancel(); _headerCts?.Dispose(); _headerCts = null;
        ClearHeroActions();
        HeroBackdrop.Clear();
        _isNavigated = false;
        ++_navigationGeneration;
        _uiCustomizationService.Changed -= UICustomization_Changed;
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = null;
        base.OnNavigatedFrom(e);
    }

    private void UICustomization_Changed(object? sender, EventArgs e)
        => DispatcherQueue.TryEnqueue(() =>
        {
            var width = Math.Max(320, ActualWidth);
            var gutter = width < 640 ? 16d : width < 1024 ? 24d : 40d;
            UpdateCatalogGridLayout(width, gutter);
        });

    private void BackButton_Click(object sender, RoutedEventArgs e)
    {
        var nav = App.Services.GetRequiredService<NavigationService>();
        if (nav.CanGoBack)
        {
            nav.GoBack();
        }
        else
        {
            nav.Navigate<CollectionsPage>();
        }
    }

    private void ShowLoading()
    {
        _countKnown = false; CollectionShuffleButton.Visibility = LoadedCountText.Visibility = Visibility.Collapsed;
        LoadingSkeleton.Visibility = Visibility.Visible;
        ContentScroll.Visibility = Visibility.Collapsed;
        EmptyState.Visibility = Visibility.Collapsed;
        ErrorText.Visibility = Visibility.Collapsed;
    }

    private void ShowContent()
    {
        LoadingSkeleton.Visibility = Visibility.Collapsed;
        ContentScroll.Visibility = Visibility.Visible;
        EmptyState.Visibility = Visibility.Collapsed;
        ErrorText.Visibility = Visibility.Collapsed;
    }

    private void ShowEmpty()
    {
        LoadingSkeleton.Visibility = Visibility.Collapsed;
        ContentScroll.Visibility = Visibility.Collapsed;
        EmptyState.Visibility = Visibility.Visible;
        ErrorText.Visibility = Visibility.Collapsed;
    }

    private static bool CollectionUnavailable(Exception ex) =>
        DetailFailurePolicy.Classify(ex) is DetailFailureKind.AccessDenied or DetailFailureKind.NotFound;

    private bool CheckCollectionAccess(NavArgs args, ApiRequestContext context, long revision)
    {
        if (AccessRevision(args, context) == revision) return true;
        ClearUnavailableCollection(new ApiException("access_changed", "Collection access changed. Reopen the collection to reload it.", 403));
        return false;
    }

    private void ClearUnavailableCollection(Exception ex)
    {
        _kept.Forget();
        _currentArgs = null;
        _loadCts?.Cancel();
        _headerCts?.Cancel();
        _shuffleLaunch?.Cancel();
        _headerLoaded = _retainedRefreshPending = _hasMore = false;
        _total = _nextOffset = 0;
        _windowCursor = null;
        ClearHeroActions();
        ApplyHeader(CollectionPageHeader.Empty);
        TitleText.Text = LoadedCountText.Text = "";
        FiltersSheet.IsOpen = false;
        CollectionToolbar.Visibility = Visibility.Collapsed;
        ShowError(CollectionText.Problem(ex));
        _items.Clear();
    }

    private void ShowError(string message)
    {
        _countKnown = false; CollectionShuffleButton.Visibility = LoadedCountText.Visibility = Visibility.Collapsed;
        LoadingSkeleton.Visibility = Visibility.Collapsed;
        ContentScroll.Visibility = Visibility.Collapsed;
        EmptyState.Visibility = Visibility.Collapsed;
        ErrorText.Text = $"Could not load collection: {message}";
        ErrorText.Visibility = Visibility.Visible;
    }
}
