using System.Collections.ObjectModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Models.Collections;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Models.Auth;

namespace SiloPlayer.ViewModels;

public partial class CollectionEditorViewModel : ObservableObject
{
    // Display messages: explicit catalog keys with the English text as fallback, and a request's Problem Details text.
    // Callers branch only on state and error codes, never on this text.
    private static string LocalText(string key, string english) => SiloPlayer.Core.Localization.AppStrings.Get(key, null, english);
    private static string LocalProblem(Exception exception)
        => exception is ApiException api ? SiloPlayer.Core.Localization.ApiProblemText.Display(api) : exception.Message;

    [ObservableProperty] private bool _isLoadUnavailable;
    [ObservableProperty] private bool _isNotFound;
    private readonly CollectionsApi _collectionsApi;
    private readonly CatalogApi _catalogApi;
    private readonly SettingsApi _settingsApi;
    private readonly SiloPlayer.Core.Services.AuthService _authService;
    private readonly HashSet<string> _originalManualItemIds = new(StringComparer.Ordinal);
    private bool _reviewManualItems;
    private bool _itemReorderSupported;
    private int _editorLoadGeneration;
    private readonly CancellationTokenSource _editorLifetime = new();
    internal CancellationToken EditorLifetime => _editorLifetime.Token;
    internal void RetireEditor()
    {
        _editorLifetime.Cancel();
        InvalidateEditorLoads();
    }
    public void InvalidateEditorLoads() { ++_editorLoadGeneration; CancelPreview(); }
    [ObservableProperty] private bool _isManualMutationPending;
    [ObservableProperty] private bool _canReorderManualItems;
    private string _initialDefaultSortValue = "";
    private Dictionary<string, object> _storedSortConfig = [];
    private bool _clearSmartDefaultSort;
    public void ClearSmartDefaultSort()
    {
        _clearSmartDefaultSort = true;
        DefaultSortValue = "";
    }
    private string? _initialSyncSchedule;
    public CollectionCapabilitiesResponse? Capabilities { get; private set; }
    public Collection? LoadedCollection { get; private set; }
    [ObservableProperty] private int? _syncSkippedTitles;
    [ObservableProperty] private bool _isSyncing;
    [ObservableProperty] private bool _removePosterOnSave;

    public CollectionEditorViewModel(
        CollectionsApi collectionsApi,
        CatalogApi catalogApi,
        SettingsApi settingsApi,
        SiloPlayer.Core.Services.AuthService authService)
    {
        _collectionsApi = collectionsApi;
        _catalogApi = catalogApi;
        _settingsApi = settingsApi;
        _authService = authService;
    }

    [ObservableProperty]
    private bool _isEditing;

    [ObservableProperty]
    private string? _collectionId;

    [ObservableProperty]
    private string _name = "";

    [ObservableProperty]
    private string? _description;

    [ObservableProperty]
    private string _collectionType = "smart";

    [ObservableProperty]
    private bool _isShared;

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private bool _isSaving;

    [ObservableProperty]
    private bool _isReadOnly;

    [ObservableProperty]
    private bool _isPreviewing;

    [ObservableProperty]
    private string? _errorMessage;

    [ObservableProperty]
    private int _previewTotal;

    [ObservableProperty]
    private string? _searchQuery;
    private int _itemSearchGeneration;
    private CancellationTokenSource? _itemSearchCancellation;
    [ObservableProperty] private CollectionItem? _lastRemovedItem;
    private int _lastRemovedPosition;

    [ObservableProperty]
    private string? _sourceUrl;
    [ObservableProperty]
    private MDBListFeedOrder _mdbListOrder = MDBListFeedOrder.Rank;
    private string _storedMdbListLink = "";
    private string _initialMdbListLink = "";
    private string _previousMdbListLink = "";
    private MDBListFeedOrder _initialMdbListOrder = MDBListFeedOrder.Rank;
    private bool _loadingExisting;
    public string SourceKind { get; private set; } = "";
    public bool HasEditableSourceUrl => SourceKind is "mdblist" or "tmdb_list";
    public bool CanEditSavedSyncSchedule => IsImportedCollection && Capabilities?.SyncScheduleEditable == true;

    partial void OnSourceUrlChanged(string? value)
    {
        if (_loadingExisting || !IsEditing || SourceKind != "mdblist") return;
        var next = value ?? "";
        MdbListOrder = MDBListOrder.AfterLinkChange(_previousMdbListLink, next, MdbListOrder, _storedMdbListLink);
        _previousMdbListLink = next;
    }

    [ObservableProperty]
    private string? _maxItemsText;

    [ObservableProperty]
    private string? _syncSchedule;

    [ObservableProperty]
    private bool _includeInServerCollections;

    [ObservableProperty]
    private string? _posterSourceUrl;

    [ObservableProperty]
    private string? _currentPosterUrl;

    [ObservableProperty]
    private bool _currentPosterIsCollage;

    public byte[]? PosterFileBytes { get; private set; }
    public string? PosterFileName { get; private set; }
    public string PosterContentType { get; private set; } = "image/jpeg";

    public void SetPosterFile(string fileName, byte[] bytes, string? contentType)
    {
        if (bytes.Length > CollectionArtworkLimits.MaximumBytes)
            throw new ArgumentException(CollectionArtworkLimits.OversizeMessage, nameof(bytes));
        RemovePosterOnSave = false;
        PosterFileName = fileName;
        PosterFileBytes = bytes;
        PosterContentType = string.IsNullOrWhiteSpace(contentType) ? "application/octet-stream" : contentType;
        PosterSourceUrl = "";
        OnPropertyChanged(nameof(PosterFileBytes));
        OnPropertyChanged(nameof(PosterFileName));
    }

    public void ClearPosterFile()
    {
        PosterFileBytes = null; PosterFileName = null;
        OnPropertyChanged(nameof(PosterFileBytes)); OnPropertyChanged(nameof(PosterFileName));
    }

    [ObservableProperty]
    private string _watchFilter = "all";

    [ObservableProperty]
    private string _mediaFilter = "all";

    [ObservableProperty]
    private string _defaultSortValue = "";

    [ObservableProperty]
    private string? _lastSyncSummary;

    [ObservableProperty]
    private string _sourcePresetSummary = "Source-managed collection";
    [ObservableProperty] private string? _sourceLastNote;

    [ObservableProperty]
    private string _sourceProviderLabel = "SOURCE";

    [ObservableProperty]
    private string _sourceItemCountText = "0";

    /// <summary>The count behind <see cref="SourceItemCountText"/>, for plural display text.</summary>
    public long SourceItemCount { get; private set; }

    [ObservableProperty]
    private string _createdDisplayText = "Unknown";

    public ObservableCollection<Library> AvailableLibraries { get; } = [];
    public ObservableCollection<Profile> AvailableProfiles { get; } = [];
    public ObservableCollection<int> SelectedLibraryIds { get; } = [];
    public ObservableCollection<string> AllowedProfileIds { get; } = [];

    // Smart collection rules
    public ObservableCollection<QueryRule> Rules { get; } = [];
    public QueryDefinition RuleDefinition { get; private set; } = new();
    private string _initialWatchFilter = "all", _initialMediaFilter = "all";

    // Manual collection items
    public ObservableCollection<CollectionItem> ManualItems { get; } = [];

    // Preview results for smart collections
    public ObservableCollection<CollectionPreviewItem> PreviewItems { get; } = [];

    // Search results for adding manual items
    public ObservableCollection<MediaItem> SearchResults { get; } = [];
    [ObservableProperty] private bool _isSearchingItems;
    [ObservableProperty] private string? _itemSearchError;

    /// <summary>
    /// Raised when the collection is saved successfully so the page can navigate back.
    /// </summary>
    public event Action? Saved;
    public event Action? Deleted;

    [RelayCommand]
    private async Task LoadReferenceDataAsync()
    {
        var generation = ++_editorLoadGeneration;
        var context = _catalogApi.CaptureContext();
        IsLoading = true; ErrorMessage = null; IsLoadUnavailable = false;
        try
        {
            var librariesTask = _catalogApi.GetLibrariesAsync();
            var profilesTask = _settingsApi.GetProfilesAsync();
            var capabilitiesTask = _collectionsApi.GetCollectionCapabilitiesAsync();
            await Task.WhenAll(librariesTask, profilesTask, capabilitiesTask);
            if (generation != _editorLoadGeneration || !_catalogApi.IsCurrentContext(context)) return;
            Capabilities = capabilitiesTask.Result;
            AvailableLibraries.Clear();
            foreach (var library in librariesTask.Result) AvailableLibraries.Add(library);
            AvailableProfiles.Clear();
            foreach (var profile in profilesTask.Result.Profiles) AvailableProfiles.Add(profile);
        }
        catch (Exception ex) { if (generation == _editorLoadGeneration && _catalogApi.IsCurrentContext(context)) { IsLoadUnavailable = true; ErrorMessage = $"Failed to load collection options: {LocalProblem(ex)}"; } }
        finally { if (generation == _editorLoadGeneration) IsLoading = false; }
    }

    [RelayCommand]
    private async Task LoadExistingAsync(string collectionId)
    {
        var generation = ++_editorLoadGeneration;
        var context = _catalogApi.CaptureContext();
        IsLoading = true;
        ErrorMessage = null; IsLoadUnavailable = false; IsNotFound = false;
        Task<Collection>? collectionTask = null;

        try
        {
            // Load the editor contract in parallel, matching the WebUI's
            // collections/libraries/profiles queries.
            var collectionsTask = collectionTask = _collectionsApi.GetCollectionAsync(collectionId);
            var librariesTask = _catalogApi.GetLibrariesAsync();
            var profilesTask = _settingsApi.GetProfilesAsync();
            var capabilitiesTask = _collectionsApi.GetCollectionCapabilitiesAsync();
            await Task.WhenAll(collectionsTask, librariesTask, profilesTask, capabilitiesTask);
            if (generation != _editorLoadGeneration || !_catalogApi.IsCurrentContext(context)) return;

            _itemReorderSupported = capabilitiesTask.Result.ItemReorder;
            Capabilities = capabilitiesTask.Result;
            CanReorderManualItems = false;
            var collection = collectionsTask.Result;
            if (collection == null)
            {
                IsNotFound = true; ErrorMessage = "Collection not found.";
                return;
            }

            IsEditing = true;
            LoadedCollection = collection;
            SyncSkippedTitles = null;
            IsReadOnly = !SiloPlayer.Core.Services.PersonalCollectionOwnership.IsOwn(collection, _authService.SelectedProfileId);
            CollectionId = collection.Id;
            Name = collection.Name;
            Description = collection.Description;
            CollectionType = collection.CollectionType;
            SourceKind = CollectionType == "tmdb" ? ReadSourceConfigValue(collection.SourceConfig, "mode") switch
            {
                "tmdb_list" => "tmdb_list", "tmdb_discover" => "tmdb_discover", _ => "tmdb"
            } : CollectionType;
            IsShared = collection.IsShared;
            _loadingExisting = true;
            try
            {
                if (SourceKind == "mdblist")
                {
                    var followed = MDBListOrder.FollowedLink(ReadSourceConfigValue(collection.SourceConfig, "url"), collection.SourceUrl);
                    _storedMdbListLink = followed.Trim();
                    _initialMdbListOrder = MDBListOrder.Of(followed);
                    MdbListOrder = _initialMdbListOrder;
                    var displayLink = MDBListOrder.WithOrder(followed, MDBListFeedOrder.Rank);
                    _initialMdbListLink = displayLink;
                    _previousMdbListLink = displayLink;
                    SourceUrl = displayLink;
                }
                else
                {
                    _storedMdbListLink = "";
                    _initialMdbListLink = "";
                    _previousMdbListLink = "";
                    _initialMdbListOrder = MDBListFeedOrder.Rank;
                    MdbListOrder = MDBListFeedOrder.Rank;
                    SourceUrl = collection.SourceUrl;
                }
            }
            finally { _loadingExisting = false; }
            MaxItemsText = ReadSourceConfigValue(collection.SourceConfig, "max_items")
                ?? ReadSourceConfigValue(collection.SourceConfig, "limit");
            SyncSchedule = FormatSyncSchedule(collection.SyncCadence ?? collection.SyncSchedule);
            _initialSyncSchedule = SyncSchedule;
            RemovePosterOnSave = false;
            IncludeInServerCollections = collection.IncludeInServerCollections;
            PosterSourceUrl = "";
            ClearPosterFile();
            CurrentPosterUrl = collection.PosterUrl;
            CurrentPosterIsCollage = collection.PosterIsCollage;
            LastSyncSummary = BuildLastSyncSummary(collection);
            SourceProviderLabel = SourceKind switch { "tmdb_list" => "TMDB List", "tmdb" => "TMDB", "mdblist" => "MDBList", _ => SourceKind };
            SourceLastNote = collection.LastSyncMessage;
            SourcePresetSummary = BuildSourcePresetSummary(collection);
            SourceItemCount = collection.ItemCount; SourceItemCountText = collection.ItemCount.ToString("N0");
            CreatedDisplayText = FormatCreatedAt(collection.CreatedAt);

            AvailableLibraries.Clear();
            foreach (var library in librariesTask.Result) AvailableLibraries.Add(library);
            AvailableProfiles.Clear();
            foreach (var profile in profilesTask.Result.Profiles) AvailableProfiles.Add(profile);
            SelectedLibraryIds.Clear();
            foreach (var id in collection.CollectionType == "smart" ? collection.QueryDefinition?.LibraryIds ?? [] : ReadSourceConfigIntList(collection.SourceConfig, "library_ids"))
                SelectedLibraryIds.Add(id);
            AllowedProfileIds.Clear();
            foreach (var id in collection.AllowedProfileIds) AllowedProfileIds.Add(id);
            ReadDisplayFilters(collection.DisplayQueryDefinition);
            _initialWatchFilter = WatchFilter; _initialMediaFilter = MediaFilter;
            DefaultSortValue = ReadCollectionSortValue(collection.SortConfig);
            _storedSortConfig = collection.SortConfig == null ? [] : new(collection.SortConfig);
            _clearSmartDefaultSort = false;
            _initialDefaultSortValue = DefaultSortValue;

            // Load rules from query definition
            RuleDefinition = SiloPlayer.Core.Services.QueryEditing.Clone(collection.QueryDefinition);
            Rules.Clear();
            foreach (var rule in RuleDefinition.Groups.FirstOrDefault()?.Rules ?? []) Rules.Add(rule);

            // Load manual items
            if (collection.CollectionType == "manual")
            {
                var itemsResponse = await _collectionsApi.GetCollectionItemsAsync(collectionId);
                if (generation != _editorLoadGeneration || !_catalogApi.IsCurrentContext(context)) return;
                ManualItems.Clear();
                _originalManualItemIds.Clear();
                _reviewManualItems = false;
                foreach (var item in itemsResponse.Items)
                {
                    ManualItems.Add(item);
                    _originalManualItemIds.Add(item.MediaItemId);
                }
                CanReorderManualItems = !IsReadOnly && _itemReorderSupported && await _collectionsApi.IsCompleteItemOrderAsync(collectionId, ManualItems.Select(item => item.MediaItemId).ToList());
            }
        }
        catch (Exception ex)
        {
            if (generation != _editorLoadGeneration || !_catalogApi.IsCurrentContext(context)) return;
            IsNotFound = collectionTask?.Exception?.Flatten().InnerExceptions.OfType<ApiException>().Any(error => error.StatusCode == 404) == true;
            IsLoadUnavailable = !IsNotFound;
            ErrorMessage = IsNotFound ? "Collection not found." : $"Failed to load collection: {LocalProblem(ex)}";
        }
        finally
        {
            if (generation == _editorLoadGeneration) IsLoading = false;
        }
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        if (IsReadOnly || IsSaving || EditorLifetime.IsCancellationRequested) return;
        var session = _authService.SessionGeneration;
        var owner = CurrentPerson();
        string? CurrentPerson() => HistoryOwner.Person(_authService.ConfiguredServerUrl, _authService.CurrentUser, _authService.SelectedProfileId);
        // A response can arrive after sign-out but before the UI processes the mandatory departure.
        // A read-cache refresh, on the other hand, must not lose a successfully created ID.
        CancellationToken SaveToken()
        {
            EditorLifetime.ThrowIfCancellationRequested();
            if (_authService.SessionGeneration != session || owner != CurrentPerson()) throw new OperationCanceledException();
            return EditorLifetime;
        }
        if (string.IsNullOrWhiteSpace(Name))
        {
            ErrorMessage = "Collection name is required.";
            return;
        }
        // New Smart collections need a rule. Existing collections must still allow
        // metadata edits; any server-side update validation is reported below.
        if (SmartNeedsRuleForSave)
        {
            ErrorMessage = LocalText("web.collections.copy.addAtLeastOneRule", SmartRuleNeededMessage);
            return;
        }

        IsSaving = true;
        ErrorMessage = null;
        var failed = 0;

        try
        {
            if (IsEditing && !string.IsNullOrEmpty(CollectionId))
            {
                var request = new UpdateCollectionRequest
                {
                    Name = Name.Trim(),
                    Description = Description?.Trim() ?? "",
                    IsShared = IsShared,
                    IncludeInServerCollections = IncludeInServerCollections,
                    AllowedProfileIds = [.. AllowedProfileIds],
                    PosterSourceUrl = string.IsNullOrWhiteSpace(PosterSourceUrl) ? null : PosterSourceUrl.Trim()
                };

                if (CollectionType == "smart")
                {
                    // Metadata-only edits must not sanitize the stored query, including
                    // legacy definitions with no complete rule.
                    request.QueryDefinition = LoadedCollection is { } loaded
                        && JsonSerializer.Serialize(RuleDefinition) == JsonSerializer.Serialize(QueryEditing.Clone(loaded.QueryDefinition))
                            ? loaded.QueryDefinition : BuildQueryDefinition();
                    if (_clearSmartDefaultSort && Capabilities?.CollectionDefaultSort == true &&
                        (_storedSortConfig.ContainsKey("field") || _storedSortConfig.ContainsKey("order")))
                        request.SortConfig = _storedSortConfig.Where(pair => pair.Key is not ("field" or "order")).ToDictionary(pair => pair.Key, pair => pair.Value);
                }
                if (CollectionType == "manual" && (WatchFilter != _initialWatchFilter || MediaFilter != _initialMediaFilter))
                    request.DisplayQueryDefinition = BuildDisplayQueryDefinition();

                if (IsImportedCollection)
                {
                    if (!string.IsNullOrWhiteSpace(MaxItemsText) && (!int.TryParse(MaxItemsText, out var itemLimit) || itemLimit < 1))
                    {
                        ErrorMessage = "Title limit must be a positive whole number.";
                        return;
                    }

                    if (SourceKind == "tmdb_list" && !SiloPlayer.Core.Services.CollectionImportPolicy.IsTMDBListUrl(SourceUrl))
                    { ErrorMessage = LocalText("web.collections.tmdbListUrl.invalid", "Enter a public TMDB list URL or numeric list ID."); return; }
                    if (SourceKind == "mdblist" && !SiloPlayer.Core.Services.CollectionImportPolicy.IsMDBListUrl(SourceUrl))
                    { ErrorMessage = LocalText("web.collections.copy.mdblistLinkInvalid", "Enter a valid MDBList list link."); return; }
                    if (HasEditableSourceUrl)
                    {
                        if (SourceKind == "mdblist")
                        {
                            var linkChanged = !string.Equals(_initialMdbListLink, SourceUrl ?? "", StringComparison.Ordinal);
                            if (linkChanged || MdbListOrder != _initialMdbListOrder)
                                request.SourceUrl = MDBListOrder.SentSavedLink(SourceUrl, MdbListOrder, _initialMdbListLink, _initialMdbListOrder, _storedMdbListLink);
                        }
                        else
                        {
                            request.SourceUrl = SourceUrl?.Trim();
                        }
                    }
                    if (CanEditSavedSyncSchedule && SyncSchedule != _initialSyncSchedule && SyncSchedule is "" or "daily" or "weekly" or "monthly")
                        request.SyncSchedule = SyncSchedule;

                    request.MaxItems = int.TryParse(MaxItemsText, out var maxItems) && maxItems > 0 ? maxItems : 0;
                    request.LibraryIds = [.. SelectedLibraryIds];
                    request.IncludeInServerCollections = IncludeInServerCollections;
                    if (WatchFilter != _initialWatchFilter || MediaFilter != _initialMediaFilter)
                        request.DisplayQueryDefinition = BuildDisplayQueryDefinition();
                    if (Capabilities?.CollectionDefaultSort == true && !string.Equals(DefaultSortValue, _initialDefaultSortValue, StringComparison.Ordinal))
                        request.SortConfig = CaptureSortConfig();
                }

                if (PosterFileBytes is { Length: > 0 } poster && !string.IsNullOrWhiteSpace(PosterFileName))
                    await _collectionsApi.UpdateCollectionAsync(CollectionId, request, PosterFileName, poster, PosterContentType, SaveToken());
                else
                    await _collectionsApi.UpdateCollectionAsync(CollectionId, request, SaveToken());

                if (CollectionType == "manual")
                    failed = await SaveManualItemsAsync(CollectionId, SaveToken);
            }
            else
            {
                var request = new CreateCollectionRequest
                {
                    Name = Name.Trim(),
                    Description = string.IsNullOrWhiteSpace(Description) ? null : Description.Trim(),
                    CollectionType = CollectionType,
                    IsShared = IsShared,
                    IncludeInServerCollections = IncludeInServerCollections,
                    DisplayQueryDefinition = CollectionType == "manual" ? BuildDisplayQueryDefinition() : null,
                    AllowedProfileIds = [.. AllowedProfileIds],
                    PosterSourceUrl = string.IsNullOrWhiteSpace(PosterSourceUrl) ? null : PosterSourceUrl.Trim()
                };

                if (CollectionType == "smart")
                {
                    request.QueryDefinition = BuildQueryDefinition();
                }

                // Retain the resource identity before optional metadata/artwork
                // writes. A failed follow-up must resume editing this resource.
                var description = request.Description;
                var sourcePoster = request.PosterSourceUrl;
                request.Description = null; request.PosterSourceUrl = null;
                var created = await _collectionsApi.CreateCollectionAsync(request, SaveToken());
                SaveToken();

                // Creation is already durable at this point. Switch to edit mode before
                // any follow-up item request so a retry cannot create a second collection.
                CollectionId = created.Id;
                IsEditing = true;
                CanReorderManualItems = false;
                _itemReorderSupported = Capabilities?.ItemReorder == true;
                _originalManualItemIds.Clear();
                if (description != null || !string.IsNullOrWhiteSpace(sourcePoster))
                    await _collectionsApi.UpdateCollectionAsync(created.Id, new() { Description = description, PosterSourceUrl = sourcePoster }, SaveToken());
                if (PosterFileBytes is { Length: > 0 } poster && !string.IsNullOrWhiteSpace(PosterFileName))
                    await _collectionsApi.UpdateCollectionAsync(created.Id, new(), PosterFileName, poster, PosterContentType, SaveToken());

                // For manual collections, add items after creation
                if (CollectionType == "manual" && ManualItems.Count > 0)
                {
                    var staged = ManualItems.Select(item => item.MediaItemId).ToArray();
                    // The new collection is empty. Both PATCH and successive PUTs establish staged order.
                    try
                    {
                        failed = await WriteManualItemsAsync(created.Id, staged, SaveToken, 0);
                    }
                    catch
                    {
                        // Stop at the uncertain write. Its entire unconfirmed suffix stays staged.
                        SaveToken();
                        failed = staged.Length - _originalManualItemIds.Count;
                    }
                    _reviewManualItems = failed > 0;
                }
            }

            if (RemovePosterOnSave && PosterFileBytes is not { Length: > 0 } && string.IsNullOrWhiteSpace(PosterSourceUrl) && CollectionId is { } savedId)
            {
                await _collectionsApi.DeleteCollectionImageAsync(savedId, SaveToken());
                RemovePosterOnSave = false;
            }
            SaveToken();
            PosterFileBytes = null;
            PosterFileName = null;
            if (failed > 0)
                ErrorMessage = $"{failed} item(s) could not be added to the collection. Retry to add the remaining items.";
            else
                Saved?.Invoke();
        }
        catch (OperationCanceledException) when (EditorLifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            ErrorMessage = $"Failed to save collection: {LocalProblem(ex)}";
        }
        finally
        {
            IsSaving = false;
        }
    }

    private static string ReadCollectionSortValue(Dictionary<string, object>? config)
    {
        if (config == null || !config.TryGetValue("field", out var fieldValue)) return "";
        var field = JsonValueText(fieldValue).Trim();
        if (field.Length == 0) return "";
        var order = config.TryGetValue("order", out var orderValue)
            ? JsonValueText(orderValue).Trim().ToLowerInvariant()
            : "";
        if (order is not ("asc" or "desc"))
            order = field is "title" or "content_rating" or "author" or "narrator" or "series" ? "asc" : "desc";
        return $"{field}:{order}";
    }

    private static Dictionary<string, object> BuildCollectionSortConfig(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return [];
        var parts = value.Split(':', 2);
        if (parts.Length == 0 || string.IsNullOrWhiteSpace(parts[0])) return [];
        var order = parts.Length > 1 && parts[1] is "asc" or "desc"
            ? parts[1]
            : parts[0] is "title" or "content_rating" or "author" or "narrator" or "series" ? "asc" : "desc";
        return new Dictionary<string, object>
        {
            ["field"] = parts[0],
            ["order"] = order,
        };
    }
    public Dictionary<string, object> CaptureSortConfig()
    {
        var result = _storedSortConfig.Where(pair => pair.Key is not ("field" or "order")).ToDictionary(pair => pair.Key, pair => pair.Value);
        foreach (var pair in BuildCollectionSortConfig(DefaultSortValue)) result[pair.Key] = pair.Value;
        return result;
    }

    private static string JsonValueText(object? value)
        => value is JsonElement element
            ? element.ValueKind == JsonValueKind.String ? element.GetString() ?? "" : element.ToString()
            : value?.ToString() ?? "";

    /// <summary>How many members one batched request may change; 0 where the server takes one title at a time.</summary>
    private int MembersPerRequest => Capabilities is { ItemsBatch: true, MaxItemsPerPatch: > 0 } capabilities
        ? Math.Min(capabilities.MaxItemsPerPatch, 500) : 0;

    private async Task<int> SaveManualItemsAsync(string collectionId, Func<CancellationToken> saveToken)
    {
        var currentIds = ManualItems
            .Select(item => item.MediaItemId)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .ToList();
        int? nextPosition = null;
        string[]? expectedOrder = null;
        if (_reviewManualItems)
        {
            // A lost response can mean either a committed write or no change. Never replay a
            // confirmed add, or treat an unrelated concurrent addition as a requested removal.
            var members = await _collectionsApi.GetCollectionItemsAsync(collectionId, saveToken());
            saveToken();
            var actual = members.Items.OrderBy(item => item.Position).Select(item => item.MediaItemId).ToArray();
            var desired = currentIds.ToHashSet(StringComparer.Ordinal);
            if (actual.Any(id => !desired.Contains(id) && !_originalManualItemIds.Contains(id)))
                throw new InvalidOperationException("Collection members changed elsewhere. Reload before saving.");
            _originalManualItemIds.Clear();
            _originalManualItemIds.UnionWith(actual);
            expectedOrder = actual.Where(desired.Contains).Concat(currentIds.Where(id => !_originalManualItemIds.Contains(id))).ToArray();
            nextPosition = members.Items.Count == 0 ? 0 : members.Items.Max(item => item.Position) + 1;
        }

        _reviewManualItems = true;
        var failed = await WriteManualItemsAsync(collectionId, currentIds, saveToken, nextPosition);
        if (failed > 0) return failed;
        // A previously rejected title can now have been appended behind later successes. Only
        // repair that gap if the server confirms the entire predicted order and its revision.
        if (expectedOrder != null && !expectedOrder.SequenceEqual(currentIds) && Capabilities?.ItemReorder == true)
        {
            if (!await _collectionsApi.IsCompleteItemOrderAsync(collectionId, expectedOrder, saveToken()))
                throw new InvalidOperationException("Collection order changed. Reload before saving.");
            await _collectionsApi.ReorderCollectionItemsAsync(collectionId, currentIds, saveToken());
        }
        _reviewManualItems = false;
        return 0;
    }

    private async Task<int> WriteManualItemsAsync(string collectionId, IReadOnlyList<string> currentIds,
        Func<CancellationToken> saveToken, int? nextPosition)
    {
        var currentSet = currentIds.ToHashSet(StringComparer.Ordinal);

        if (MembersPerRequest is var limit and > 0)
        {
            var changes = _originalManualItemIds.Where(id => !currentSet.Contains(id)).Select(id => (Id: id, Remove: true))
                .Concat(currentIds.Where(id => !_originalManualItemIds.Contains(id)).Select(id => (Id: id, Remove: false)))
                .ToList();
            try
            {
                foreach (var batch in changes.Chunk(limit))
                {
                    var add = batch.Where(change => !change.Remove).Select(change => change.Id).ToArray();
                    var remove = batch.Where(change => change.Remove).Select(change => change.Id).ToArray();
                    await _collectionsApi.PatchCollectionItemsAsync(collectionId, add, remove, saveToken());
                    _originalManualItemIds.ExceptWith(remove);
                    _originalManualItemIds.UnionWith(add);
                    nextPosition += add.Length;
                }
            }
            // That request wrote nothing; what is still different goes one title at a time below.
            catch (ApiException ex) when (ex.StatusCode == 404) { }
        }

        foreach (var removed in _originalManualItemIds.Where(id => !currentSet.Contains(id)).ToList())
        {
            await _collectionsApi.RemoveCollectionItemAsync(collectionId, removed, saveToken());
            _originalManualItemIds.Remove(removed);
        }

        var pending = currentIds.Where(id => !_originalManualItemIds.Contains(id)).ToList();
        if (pending.Count == 0) return 0;
        if (nextPosition == null)
        {
            // One read of the members for the whole save, not one before every add.
            var members = await _collectionsApi.GetCollectionItemsAsync(collectionId, saveToken());
            nextPosition = members.Items.Count == 0 ? 0 : members.Items.Max(member => member.Position) + 1;
        }
        var position = nextPosition.Value;
        var failed = 0;
        foreach (var added in pending)
        {
            try
            {
                await _collectionsApi.AddCollectionItemAtAsync(collectionId, added, position++, saveToken());
                _originalManualItemIds.Add(added);
            }
            catch (ApiException ex) when (ex.StatusCode is 400 or 404 or 422) { failed++; }
        }
        return failed;
    }

    [RelayCommand]
    private async Task SyncNowAsync()
    {
        if (IsReadOnly || IsSaving || string.IsNullOrWhiteSpace(CollectionId) || !IsImportedCollection) return;
        var id = CollectionId; var generation = _editorLoadGeneration; var context = _catalogApi.CaptureContext();
        IsSaving = true;
        IsSyncing = true;
        ErrorMessage = null;
        try
        {
            var result = await _collectionsApi.SyncCollectionAsync(id);
            if (generation != _editorLoadGeneration || CollectionId != id || !_catalogApi.IsCurrentContext(context)) return;
            if (CollectionHeroActions.SyncFailure(result) is { } failure)
            {
                // A run that finished as failed is recorded like one that threw: the collection keeps its
                // members, so the run's matched count is not its item count. Read the saved state back.
                ErrorMessage = failure;
                await RefreshRecordedSyncStateAsync(id, generation, context);
                return;
            }
            if (LoadedCollection is { } collection)
            {
                collection.ItemCount = result.ItemsMatched;
                collection.LastSyncStatus = result.Status;
                collection.LastSyncMessage = result.Message;
                collection.LastSyncAt = result.CompletedAt;
                SourceItemCount = result.ItemsMatched; SourceItemCountText = result.ItemsMatched.ToString("N0");
                SyncSkippedTitles = result.ItemsUnmatched;
                OnPropertyChanged(nameof(LoadedCollection));
            }
            LastSyncSummary = string.IsNullOrWhiteSpace(result.Message)
                ? $"Sync {result.Status}"
                : result.Message;
        }
        catch (Exception ex)
        {
            if (generation == _editorLoadGeneration && _catalogApi.IsCurrentContext(context))
            {
                SyncSkippedTitles = null;
                ErrorMessage = $"{LocalText("web.collections.list.syncFailed", "Sync failed")}: {LocalProblem(ex)}";
                // The server records a failed run (status, reason, kept members) on the collection,
                // so read it back for the saved status instead of leaving the previous one showing.
                await RefreshRecordedSyncStateAsync(id, generation, context);
            }
        }
        finally { IsSyncing = false; IsSaving = false; }
    }

    // Updates only the recorded sync state of the collection on screen. Unsaved edits stay, and a
    // read that returns after the editor moved to another collection, load or account is dropped.
    private async Task RefreshRecordedSyncStateAsync(string id, int generation, ApiRequestContext context)
    {
        try
        {
            var latest = await _collectionsApi.GetCollectionAsync(id);
            if (latest == null || generation != _editorLoadGeneration || CollectionId != id
                || !_catalogApi.IsCurrentContext(context)
                || LoadedCollection is not { } collection || collection.Id != latest.Id) return;
            collection.ItemCount = latest.ItemCount;
            collection.LastSyncStatus = latest.LastSyncStatus;
            collection.LastSyncMessage = latest.LastSyncMessage;
            collection.LastSyncAt = latest.LastSyncAt;
            collection.NextSyncAt = latest.NextSyncAt;
            SourceItemCount = latest.ItemCount; SourceItemCountText = latest.ItemCount.ToString("N0");
            SourceLastNote = latest.LastSyncMessage;
            LastSyncSummary = BuildLastSyncSummary(latest);
            OnPropertyChanged(nameof(LoadedCollection));
        }
        catch
        {
            // The failure above is already shown; the recorded state refreshes on the next load.
        }
    }

    [RelayCommand]
    private async Task DeleteAsync()
    {
        if (EditorLifetime.IsCancellationRequested || IsReadOnly || string.IsNullOrWhiteSpace(CollectionId)) return;
        var context = _catalogApi.CaptureContext();
        IsSaving = true;
        ErrorMessage = null;
        try
        {
            await _collectionsApi.DeleteCollectionAsync(CollectionId, EditorLifetime);
            if (!EditorLifetime.IsCancellationRequested && _catalogApi.IsCurrentContext(context)) Deleted?.Invoke();
        }
        catch (Exception ex) { ErrorMessage = $"Failed to delete collection: {LocalProblem(ex)}"; }
        finally { IsSaving = false; }
    }

    [RelayCommand]
    private Task RemovePosterAsync()
    {
        if (IsReadOnly || IsSaving) return Task.CompletedTask;
        ErrorMessage = null;
        RemovePosterOnSave = true;
        CurrentPosterUrl = null; PosterSourceUrl = ""; ClearPosterFile();
        return Task.CompletedTask;
    }

    [RelayCommand]
    private async Task PreviewAsync()
    {
        await RefreshPreviewAsync();
    }

    [RelayCommand]
    private void AddRule()
    {
        if (RuleDefinition.Groups.Count == 0) RuleDefinition.Groups.Add(new());
        var rule = new QueryRule
        {
            Field = "genre",
            Op = "is",
            Value = ""
        };
        RuleDefinition.Groups[0].Rules.Add(rule); Rules.Add(rule);
    }

    [RelayCommand]
    private void RemoveRule(QueryRule rule)
    {
        Rules.Remove(rule);
        foreach (var group in RuleDefinition.Groups) group.Rules.Remove(rule);
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task SearchItemsAsync(string? query)
    {
        CancelItemSearch();
        var generation = _itemSearchGeneration;
        SearchResults.Clear();
        if (string.IsNullOrWhiteSpace(query)) return;
        var cancellation = _itemSearchCancellation = new();
        var context = _catalogApi.CaptureContext();
        IsSearchingItems = true;

        try
        {
            // Use the catalog search with the query parameter
            var response = await _catalogApi.GetCatalogAsync(
                libraryId: 0, q: query.Trim(), limit: 12, ct: cancellation.Token);
            if (cancellation.IsCancellationRequested || generation != _itemSearchGeneration || context != _catalogApi.CaptureContext()) return;
            foreach (var item in response.Items)
                SearchResults.Add(item);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch
        { if (generation == _itemSearchGeneration && context == _catalogApi.CaptureContext()) ItemSearchError = LocalText("web.collections.manual.searchFailed", "The search didn't work."); }
        finally
        { if (generation == _itemSearchGeneration) IsSearchingItems = false; }
    }
    public void CancelItemSearch()
    {
        ++_itemSearchGeneration;
        _itemSearchCancellation?.Cancel(); _itemSearchCancellation?.Dispose(); _itemSearchCancellation = null;
        IsSearchingItems = false; ItemSearchError = null;
    }

    [RelayCommand]
    private async Task AddManualItemAsync(MediaItem item)
    {
        if (IsReadOnly || IsManualMutationPending || ManualItems.Any(m => m.MediaItemId == item.ContentId || m.ContentId == item.ContentId)) return;
        IsManualMutationPending = true; ErrorMessage = null;
        try
        {
            // Loaded items carry their server positions, so the next one is known
            // without re-reading the whole collection for every add.
            var position = ManualItems.Count == 0 ? 0 : ManualItems.Max(existing => existing.Position) + 1;
            if (IsEditing && !string.IsNullOrWhiteSpace(CollectionId)) await _collectionsApi.AddCollectionItemAtAsync(CollectionId, item.ContentId, position);
            ManualItems.Add(new CollectionItem { MediaItemId = item.ContentId, ContentId = item.ContentId, Title = item.Title, EpisodeNumber = item.EpisodeNumber, Year = item.Year, Type = item.Type, PosterUrl = item.PosterUrl, Position = position });
            if (IsEditing) _originalManualItemIds.Add(item.ContentId);
            await RefreshManualOrderEligibilityAsync();
        }
        catch (Exception ex) { ErrorMessage = $"Could not add item: {LocalProblem(ex)}"; }
        finally { IsManualMutationPending = false; }
    }

    [RelayCommand]
    private async Task RemoveManualItemAsync(CollectionItem item)
    {
        if (IsReadOnly || IsManualMutationPending) return;
        IsManualMutationPending = true; ErrorMessage = null;
        try
        {
            if (IsEditing && !string.IsNullOrWhiteSpace(CollectionId)) await _collectionsApi.RemoveCollectionItemAsync(CollectionId, item.MediaItemId);
            _lastRemovedPosition = ManualItems.IndexOf(item); LastRemovedItem = item;
            ManualItems.Remove(item); _originalManualItemIds.Remove(item.MediaItemId);
            await RefreshManualOrderEligibilityAsync();
        }
        catch (Exception ex) { ErrorMessage = $"Could not remove item: {LocalProblem(ex)}"; }
        finally { IsManualMutationPending = false; }
    }

    [RelayCommand]
    private async Task UndoRemoveManualItemAsync()
    {
        if (LastRemovedItem is not { } item || IsReadOnly || IsManualMutationPending || ManualItems.Any(entry => entry.MediaItemId == item.MediaItemId)) return;
        IsManualMutationPending = true; ErrorMessage = null;
        try
        {
            if (IsEditing && CollectionId is { } id) await _collectionsApi.RestoreCollectionItemAsync(id, item.MediaItemId, item.Position);
            ManualItems.Insert(Math.Clamp(_lastRemovedPosition, 0, ManualItems.Count), item);
            if (IsEditing) _originalManualItemIds.Add(item.MediaItemId);
            LastRemovedItem = null;
            await RefreshManualOrderEligibilityAsync();
        }
        catch (Exception ex) { ErrorMessage = $"Could not restore item: {LocalProblem(ex)}"; }
        finally { IsManualMutationPending = false; }
    }

    private async Task RefreshManualOrderEligibilityAsync()
    {
        CanReorderManualItems = false;
        if (!IsEditing && CollectionId == null && !IsReadOnly && CollectionType == "manual")
        {
            CanReorderManualItems = ManualItems.Count > 1;
            return;
        }
        if (IsEditing && !IsReadOnly && !_reviewManualItems && _itemReorderSupported && CollectionId != null)
            CanReorderManualItems = await _collectionsApi.IsCompleteItemOrderAsync(CollectionId, ManualItems.Select(item => item.MediaItemId).ToList());
    }

    public async Task MoveManualItemAsync(int oldIndex, int newIndex)
    {
        if (IsReadOnly || IsSaving || _reviewManualItems || IsManualMutationPending || !CanReorderManualItems || oldIndex < 0 || newIndex < 0 || oldIndex >= ManualItems.Count || newIndex >= ManualItems.Count || oldIndex == newIndex) return;
        if (!IsEditing && CollectionId == null && CollectionType == "manual")
        {
            ManualItems.Move(oldIndex, newIndex);
            return;
        }
        if (CollectionId == null) return;
        IsManualMutationPending = true; ErrorMessage = null;
        var ordered = ManualItems.Select(item => item.MediaItemId).ToList();
        var id = ordered[oldIndex]; ordered.RemoveAt(oldIndex); ordered.Insert(newIndex, id);
        try { await _collectionsApi.ReorderCollectionItemsAsync(CollectionId, ordered); ManualItems.Move(oldIndex, newIndex); await RefreshManualOrderEligibilityAsync(); }
        catch (Exception ex) { CanReorderManualItems = false; ErrorMessage = $"Could not reorder items. Reload the collection and try again: {LocalProblem(ex)}"; }
        finally { IsManualMutationPending = false; }
    }

    [RelayCommand] private Task MoveItemUpAsync(CollectionItem item) => MoveManualItemAsync(ManualItems.IndexOf(item), ManualItems.IndexOf(item) - 1);
    [RelayCommand] private Task MoveItemDownAsync(CollectionItem item) => MoveManualItemAsync(ManualItems.IndexOf(item), ManualItems.IndexOf(item) + 1);

    public const string SmartRuleNeededMessage = "Add at least one rule.";

    /// <summary>A Smart collection waits for a rule with a field, an operator and a value.</summary>
    public bool SmartNeedsRule => CollectionType == "smart"
        && !SiloPlayer.Core.Services.QueryEditing.HasCompleteRule(RuleDefinition);

    public bool SmartNeedsRuleForSave => !IsEditing && SmartNeedsRule;

    private QueryDefinition BuildQueryDefinition()
    {
        var query = SiloPlayer.Core.Services.QueryEditing.Clone(RuleDefinition);
        // Populated from the draft, then detached: the clone's values are all JsonElements,
        // so its blank drafts could no longer be told from stored values.
        query.Groups = SiloPlayer.Core.Services.QueryEditing.Clone(new QueryDefinition { Groups = SiloPlayer.Core.Services.QueryEditing.PopulatedGroups(RuleDefinition) }).Groups;
        if (query.MediaScope == "all") query.MediaScope = null;
        return query;
    }

    private DisplayQueryDefinition BuildDisplayQueryDefinition()
    {
        var rules = new List<QueryRule>();
        if (WatchFilter == "watched") rules.Add(new QueryRule { Field = "watched", Op = "is", Value = true });
        else if (WatchFilter == "unwatched") rules.Add(new QueryRule { Field = "watched", Op = "is", Value = false });
        if (MediaFilter == "movie") rules.Add(new QueryRule { Field = "type", Op = "is", Value = "movie" });
        else if (MediaFilter == "series") rules.Add(new QueryRule { Field = "type", Op = "is", Value = "series" });
        return new DisplayQueryDefinition
        {
            Match = "all",
            Groups = rules.Count == 0 ? [] : [new QueryGroup { Match = "all", Rules = rules }]
        };
    }
    public DisplayQueryDefinition CaptureDisplayQuery() => BuildDisplayQueryDefinition();

    private void ReadDisplayFilters(DisplayQueryDefinition? definition)
    {
        WatchFilter = "all";
        MediaFilter = "all";
        foreach (var rule in definition?.Groups.SelectMany(group => group.Rules) ?? [])
        {
            if (rule.Field == "watched" && rule.Op == "is" && TryReadBool(rule.Value, out var watched))
                WatchFilter = watched ? "watched" : "unwatched";
            else if (rule.Field == "type" && rule.Op == "is")
            {
                var value = ReadObjectString(rule.Value);
                if (value is "movie" or "series") MediaFilter = value;
            }
        }
    }

    public bool IsImportedCollection
        => CollectionType is "mdblist" or "tmdb" or "tmdb_list";

    private static string? ReadSourceConfigValue(Dictionary<string, object>? sourceConfig, string key)
    {
        if (sourceConfig == null || !sourceConfig.TryGetValue(key, out var value) || value == null)
            return null;

        if (value is JsonElement element)
        {
            return element.ValueKind switch
            {
                JsonValueKind.Number => element.TryGetInt32(out var intValue) ? intValue.ToString() : element.ToString(),
                JsonValueKind.String => element.GetString(),
                JsonValueKind.True => bool.TrueString,
                JsonValueKind.False => bool.FalseString,
                _ => element.ToString()
            };
        }

        return value.ToString();
    }

    private static List<int> ReadSourceConfigIntList(Dictionary<string, object>? sourceConfig, string key)
    {
        if (sourceConfig == null || !sourceConfig.TryGetValue(key, out var raw) || raw == null) return [];
        if (raw is JsonElement { ValueKind: JsonValueKind.Array } array)
            return array.EnumerateArray().Select(value => value.ValueKind switch
            {
                JsonValueKind.Number when value.TryGetInt32(out var number) => number,
                JsonValueKind.String when int.TryParse(value.GetString(), out var id) => id,
                _ => 0,
            }).Where(id => id > 0).Distinct().ToList();
        if (raw is IEnumerable<object> values)
            return values.Select(value => int.TryParse(value?.ToString(), out var id) ? id : 0).Where(id => id > 0).ToList();
        return [];
    }

    private static bool TryReadBool(object? value, out bool result)
    {
        if (value is bool boolean) { result = boolean; return true; }
        if (value is JsonElement { ValueKind: JsonValueKind.True }) { result = true; return true; }
        if (value is JsonElement { ValueKind: JsonValueKind.False }) { result = false; return true; }
        return bool.TryParse(value?.ToString(), out result);
    }

    private static string? ReadObjectString(object? value)
        => value is JsonElement { ValueKind: JsonValueKind.String } element ? element.GetString() : value?.ToString();

    private static string BuildLastSyncSummary(Collection collection)
    {
        if (string.IsNullOrWhiteSpace(collection.LastSyncAt)) return "Not yet synced";
        var status = string.IsNullOrWhiteSpace(collection.LastSyncStatus) ? "Last synced" : collection.LastSyncStatus;
        return string.IsNullOrWhiteSpace(collection.LastSyncMessage)
            ? $"{status} · {collection.LastSyncAt}"
            : $"{status} · {collection.LastSyncMessage}";
    }

    private static string BuildSourcePresetSummary(Collection collection)
    {
        var preset = ReadSourceConfigValue(collection.SourceConfig, "preset");
        var mediaType = ReadSourceConfigValue(collection.SourceConfig, "media_type");
        var timeWindow = ReadSourceConfigValue(collection.SourceConfig, "time_window");
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(preset))
            parts.Add(System.Globalization.CultureInfo.InvariantCulture.TextInfo.ToTitleCase(preset.Replace('_', ' ')));
        if (!string.IsNullOrWhiteSpace(mediaType))
            parts.Add(mediaType switch { "all" => "Movies + TV", "movie" => "Movies", "tv" or "series" => "TV", _ => mediaType });
        if (!string.IsNullOrWhiteSpace(timeWindow))
            parts.Add(timeWindow switch { "day" => "this day", "week" => "this week", _ => timeWindow });
        return parts.Count > 0 ? string.Join(" · ", parts) : collection.CollectionType switch { "tmdb" => "TMDB", "mdblist" => "MDBList", _ => collection.Name };
    }

    private static string FormatCreatedAt(string? value)
        => DateTimeOffset.TryParse(value, out var created)
            ? SiloPlayer.Helpers.DateTimeDisplay.FormatDate(created.ToLocalTime())
            : "—";

    private static string FormatSyncSchedule(string? schedule)
    {
        if (string.IsNullOrWhiteSpace(schedule))
            return "";

        return schedule.Trim() switch
        {
            "daily" => "daily",
            "weekly" => "weekly",
            "monthly" => "monthly",
            "none" => "",
            _ => "custom"
        };
    }
}
