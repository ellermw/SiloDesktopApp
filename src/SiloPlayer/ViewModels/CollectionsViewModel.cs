using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Models.Auth;
using SiloPlayer.Core.Models.Collections;
using SiloPlayer.Core.Services;

namespace SiloPlayer.ViewModels;

public partial class CollectionsViewModel : ObservableObject
{
    // Display messages: explicit catalog keys with the English text as fallback, and a request's Problem Details text.
    // Callers branch only on state and error codes, never on this text.
    private static string LocalText(string key, string english) => SiloPlayer.Core.Localization.AppStrings.Get(key, null, english);
    private static string LocalProblem(Exception exception)
        => exception is ApiException api ? SiloPlayer.Core.Localization.ApiProblemText.Display(api) : exception.Message;

    private readonly CollectionsApi _collectionsApi;
    private readonly CatalogApi _catalogApi;
    private CollectionsLoad? _activeLoad;
    private long _loadGeneration;
    private long _loadLanguage = -1;
    private ApiRequestContext? _displayContext;
    private DateTimeOffset _serverLoadedAt;
    private long _serverLoadedLanguage;
    private long _serverLoadedWriteGeneration;
    private long _capabilitiesLanguage;
    private static readonly TimeSpan ServerCollectionsFreshness = TimeSpan.FromSeconds(60);
    private Task<CollectionsApi.PersonalOrderSnapshot>? _dragSnapshot;
    [ObservableProperty] private bool _isCollectionMutationPending;
    private readonly AuthApi? _authApi;
    private readonly SiloApiClient? _requestClient;
    public ObservableCollection<Profile> Profiles { get; } = [];
    public CollectionCapabilitiesResponse? Capabilities { get; private set; }

    private sealed class CollectionsLoad(ApiRequestContext? context, long language)
    {
        public ApiRequestContext? Context { get; } = context;
        public long Language { get; set; } = language;
        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool? ReloadPersonalOnly { get; set; }
        public TaskCompletionSource? ReloadCompletion { get; set; }
    }

    public CollectionsViewModel(CollectionsApi collectionsApi, CatalogApi catalogApi, AuthApi? authApi = null, SiloApiClient? requestClient = null)
    {
        _collectionsApi = collectionsApi;
        _catalogApi = catalogApi;
        _authApi = authApi; _requestClient = requestClient;
    }

    public ObservableCollection<Collection> Collections { get; } = [];

    public ObservableCollection<CollectionGroup> Groups { get; } = [];

    public ObservableCollection<ServerCollectionsLibrary> ServerLibraries { get; } = [];
    private readonly Dictionary<int, List<ServerCollectionSummary>> _serverRest = [];
    private readonly HashSet<int> _requestedServerLibraries = [];
    private readonly Dictionary<int, string> _serverCollectionErrors = [];
    private readonly HashSet<int> _loadingServerLibraries = [];
    private CancellationTokenSource _serverCollectionOwner = new();
    public int ServerCollectionRevision { get; private set; }
    public sealed record ServerCollectionCard(ServerCollectionSummary Collection, ServerCollectionsLibrary? Library);

    public IReadOnlyList<ServerCollectionCard> GetServerCollectionCards(int? libraryId = null)
    {
        if (_requestClient != null && _displayContext != _requestClient.CaptureContext()) return [];
        var libraries = ServerLibraries.Where(l => libraryId == null || l.LibraryId == libraryId).ToArray();
        var pages = libraries.Select(l => (Library: l, Rows: l.Collections))
            .Concat(libraries.Select(l => (Library: l, Rows: _serverRest.GetValueOrDefault(l.LibraryId) ?? []))).ToArray();
        var counts = pages.SelectMany(p => p.Rows.Select(c => (c.Id, p.Library.LibraryId))).Distinct()
            .GroupBy(c => c.Id).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return pages.SelectMany(p => p.Rows.Where(c => seen.Add(c.Id)).Select(c => new ServerCollectionCard(c, libraryId == null && counts[c.Id] > 1 ? null : p.Library))).ToArray();
    }
    public bool IsServerLibraryLoading(int libraryId) => _loadingServerLibraries.Contains(libraryId);
    public string? ServerLibraryError(int libraryId) => _serverCollectionErrors.GetValueOrDefault(libraryId);
    public bool HasServerLibraryRest(int libraryId) => _serverRest.ContainsKey(libraryId);
    public IReadOnlyDictionary<int, IReadOnlyCollection<string>> ServerLibraryRestIds
        => _serverRest.ToDictionary(rest => rest.Key, rest => (IReadOnlyCollection<string>)rest.Value.Select(c => c.Id).ToArray());
    public bool HasCurrentServerCollections => _requestClient == null || _displayContext == _requestClient.CaptureContext();
    public bool IsLoadingServerLibraryRest => _loadingServerLibraries.Count > 0;
    public ServerCollectionsLibrary? NextServerLibrary => ServerLibraries.FirstOrDefault(l => l.TotalCount > l.Collections.Count && !_requestedServerLibraries.Contains(l.LibraryId));
    private void ServerCollectionsChanged() { ServerCollectionRevision++; OnPropertyChanged(nameof(ServerCollectionRevision)); }
    // A refresh's re-reads of loaded rests are its own. The wall retiring one would leave that library's old cards
    // with nothing left to read it again, so until the refresh ends only a newer load retires them.
    public void CancelServerCollectionLoads() { if (!IsRefreshingServerCollections) RetireServerCollectionLoads(); }
    private void RetireServerCollectionLoads()
    {
        _serverCollectionOwner.Cancel(); _serverCollectionOwner.Dispose(); _serverCollectionOwner = new();
        foreach (var libraryId in _loadingServerLibraries)
            if (!_serverRest.ContainsKey(libraryId)) _requestedServerLibraries.Remove(libraryId);
        _loadingServerLibraries.Clear();
    }
    public async Task LoadServerLibraryAsync(int libraryId, CancellationToken ct = default, Func<bool>? isCurrent = null)
    {
        // A refresh re-reads every loaded rest itself. A read admitted meanwhile would hold the gate below and drop one of them.
        if (!IsRefreshingServerCollections) await ReadServerLibraryAsync(libraryId, ct, isCurrent);
    }
    private async Task ReadServerLibraryAsync(int libraryId, CancellationToken ct = default, Func<bool>? isCurrent = null)
    {
        if (!HasCurrentServerCollections || isCurrent?.Invoke() == false) return;
        if (IsLoadingServerLibraryRest) return;
        var library = ServerLibraries.FirstOrDefault(l => l.LibraryId == libraryId);
        if (library == null || library.TotalCount <= library.Collections.Count) return;
        var owner = _serverCollectionOwner; var context = _requestClient?.CaptureContext(); var generation = _loadGeneration;
        var language = _catalogApi.LocalizedReadGeneration;
        bool Current() => owner == _serverCollectionOwner && !owner.IsCancellationRequested && generation == _loadGeneration && isCurrent?.Invoke() != false &&
            (context == null || _requestClient!.IsCurrentContext(context.Value));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(owner.Token, ct);
        _requestedServerLibraries.Add(libraryId); _loadingServerLibraries.Add(libraryId); _serverCollectionErrors.Remove(libraryId); ServerCollectionsChanged();
        try
        {
            var response = await _catalogApi.GetLibraryCollectionsAsync(libraryId, linked.Token);
            linked.Token.ThrowIfCancellationRequested(); if (!Current()) return;
            var first = library.Collections.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
            _serverRest[libraryId] = response.Collections.Select(c => new ServerCollectionSummary { Id = c.Id, Title = c.Title, PosterUrl = c.PosterUrl,
                PosterThumbhash = c.PosterThumbhash, ItemCount = c.ItemCount, Featured = c.Featured })
                .Concat(response.Groups.SelectMany(group => group.Collections).Concat(response.Ungrouped?.Collections ?? [])
                    .Select(c => new ServerCollectionSummary { Id = c.Id, Title = c.Title, PosterUrl = c.PosterUrl,
                        PosterThumbhash = c.PosterThumbhash, ItemCount = c.ItemCount, Featured = c.Featured }))
                .Where(c => !first.Contains(c.Id)).DistinctBy(c => c.Id).ToList();
        }
        // Only this read's own cancellation or a metadata-language change leaves the library to be admitted again.
        // Any other cancellation, such as a request timeout, is a failure: the library reports it below.
        catch (OperationCanceledException) when (linked.IsCancellationRequested || language != _catalogApi.LocalizedReadGeneration)
        {
            if (Current() && !_serverRest.ContainsKey(libraryId)) _requestedServerLibraries.Remove(libraryId);
        }
        catch (Exception)
        {
            if (Current()) _serverCollectionErrors[libraryId] = $"Couldn't load all {library.LibraryName} collections. Previously loaded cards are still shown.";
        }
        finally
        {
            // A profile or access change retires the result, not the busy state; only a replaced owner has already cleared it.
            if (owner == _serverCollectionOwner && _loadingServerLibraries.Remove(libraryId)) ServerCollectionsChanged();
        }
    }

    public ObservableCollection<CollectionTemplateCategory> TemplateGroups { get; } = [];

    public ObservableCollection<Library> Libraries { get; } = [];

    public ObservableCollection<MDBListListSummary> MdblistResults { get; } = [];

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private bool _isLoadingServerCollections;

    // Set for the whole server read and the re-reads of loaded rests that follow it. A refresh leaves
    // IsLoadingServerCollections false, so this is what holds the wall's own library reads back.
    [ObservableProperty]
    private bool _isRefreshingServerCollections;

    [ObservableProperty]
    private bool _isEmpty;

    // A view may only say "no collections" once the read behind it actually succeeded for the current
    // account/profile: a slow or failed request is not "none". They survive a refresh that fails.
    [ObservableProperty]
    private bool _personalLoaded;

    [ObservableProperty]
    private bool _profilesLoaded;

    [ObservableProperty]
    private bool _isLoadingProfiles;

    [ObservableProperty]
    private bool _serverLoaded;

    [ObservableProperty]
    private string? _errorMessage;

    [ObservableProperty]
    private string? _serverCollectionsErrorMessage;

    [ObservableProperty]
    private bool _isLoadingTemplateFlow;

    [ObservableProperty]
    private bool _isSearchingMdblist;

    [ObservableProperty]
    private bool _isImportingTemplate;

    [ObservableProperty]
    private bool _isMDBListConfigured = true;

    [ObservableProperty]
    private string? _templateErrorMessage;

    [ObservableProperty]
    private string? _lastImportMessage;

    public Task RefreshLocalizedCollectionsAsync() => _loadLanguage == _catalogApi.LocalizedReadGeneration
        ? Task.CompletedTask : LoadCollectionsCommand.ExecuteAsync(null);

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task LoadCollectionsAsync() => LoadCollectionsCoreAsync(personalOnly: false);

    public Task LoadCollectionsOnVisitAsync()
    {
        // A visit can reuse the server wall unless a collection write could have changed it.
        var personalOnly = HasCurrentServerCollections && ServerLoaded && ServerCollectionsErrorMessage == null
            && _serverLoadedLanguage == _catalogApi.LocalizedReadGeneration
            && _serverLoadedWriteGeneration == _collectionsApi.ServerCollectionsWriteGeneration
            && DateTimeOffset.UtcNow - _serverLoadedAt < ServerCollectionsFreshness;
        return LoadCollectionsCoreAsync(personalOnly);
    }

    private Task LoadCollectionsCoreAsync(bool personalOnly)
    {
        var context = _requestClient?.CaptureContext();
        var language = _catalogApi.LocalizedReadGeneration;
        var running = _activeLoad;
        if (running != null && running.Context == context && running.Language == language)
        {
            running.ReloadPersonalOnly = (running.ReloadPersonalOnly ?? true) && personalOnly;
            running.ReloadCompletion ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
            return running.ReloadCompletion.Task;
        }

        var replacement = new CollectionsLoad(context, language);
        if (running != null && running.Context == context)
        {
            // The replacement starts after every queued reload request. Let those callers
            // await its result even if an obsolete transport read is still settling.
            replacement.ReloadCompletion = running.ReloadCompletion;
            running.ReloadCompletion = null;
        }

        personalOnly &= _loadLanguage == language;
        _activeLoad = replacement;
        _loadLanguage = language;
        _ = RunCollectionsLoadsAsync(replacement, personalOnly);
        return replacement.Completion.Task;
    }

    private async Task RunCollectionsLoadsAsync(CollectionsLoad load, bool personalOnly)
    {
        var context = load.Context;
        try
        {
            do
            {
                load.ReloadPersonalOnly = null;
                await LoadCollectionsPassAsync(personalOnly, context, load.Language);
                if (!ReferenceEquals(_activeLoad, load) || load.ReloadPersonalOnly is not { } repeat ||
                    (context.HasValue && !_requestClient!.IsCurrentContext(context.Value))) break;

                var language = _catalogApi.LocalizedReadGeneration;
                personalOnly = repeat && load.Language == language;
                _loadLanguage = load.Language = language;
            }
            while (true);
            load.Completion.TrySetResult();
            load.ReloadCompletion?.TrySetResult();
        }
        catch (Exception ex)
        {
            load.Completion.TrySetException(ex);
            load.ReloadCompletion?.TrySetException(ex);
        }
        finally
        {
            if (ReferenceEquals(_activeLoad, load)) _activeLoad = null;
        }
    }

    private async Task LoadCollectionsPassAsync(bool personalOnly, ApiRequestContext? context, long language)
    {
        personalOnly &= _displayContext == context;
        var generation = personalOnly ? _loadGeneration : ++_loadGeneration;
        if (!personalOnly) RetireServerCollectionLoads();
        bool Current() => generation == _loadGeneration && (context == null || _requestClient!.IsCurrentContext(context.Value));
        bool CurrentRead() => Current() && language == _catalogApi.LocalizedReadGeneration;
        if (_displayContext != context)
        {
            Collections.Clear(); Groups.Clear(); ServerLibraries.Clear(); Profiles.Clear();
            PersonalLoaded = ProfilesLoaded = ServerLoaded = false;
            Capabilities = null; OnPropertyChanged(nameof(Capabilities));
            _serverRest.Clear(); _requestedServerLibraries.Clear(); _serverCollectionErrors.Clear();
            _displayContext = context;
        }
        // Preserve the previous page while refreshing. Skeletons are useful
        // only for the first visit; hiding populated collections on every
        // navigation makes the route look as though it was torn down.
        IsLoading = !PersonalLoaded;
        ErrorMessage = null;
        if (!personalOnly)
        {
            IsLoadingServerCollections = !ServerLoaded;
            IsRefreshingServerCollections = true;
            ServerCollectionsErrorMessage = null;
        }
        var referenceTask = personalOnly ? Task.CompletedTask : LoadViewerReferencesAsync(language, Current, CurrentRead);
        // Both reads start together and settle independently: the server's cards do not wait for the
        // profile's own, and neither one's failure hides the other.
        async Task PersonalAsync()
        {
            try
            {
                var response = await _collectionsApi.GetCollectionsAsync();
                if (CurrentRead())
                {
                    Collections.Clear();
                    foreach (var c in response.Collections) Collections.Add(c);
                    Groups.Clear();
                    foreach (var group in response.Groups.OrderBy(group => group.SortOrder)) Groups.Add(group);
                    IsEmpty = Collections.Count == 0;
                    PersonalLoaded = true;
                }
            }
            catch (OperationCanceledException) when (!CurrentRead()) { }
            catch (Exception ex)
            {
                if (CurrentRead()) ErrorMessage = $"Failed to load collections: {LocalProblem(ex)}";
            }
            finally
            {
                if (Current()) IsLoading = false;
            }
        }

        async Task ServerAsync()
        {
            try
            {
                // A write during this read must not make its older response fresh again.
                var writeGeneration = _collectionsApi.ServerCollectionsWriteGeneration;
                var serverResponse = await _collectionsApi.GetServerCollectionsAsync();
                if (CurrentRead())
                {
                    ServerLibraries.Clear();
                    foreach (var library in serverResponse.Libraries) ServerLibraries.Add(library);
                    ServerLoaded = true;
                    var requested = _requestedServerLibraries.ToArray();
                    foreach (var libraryId in _serverRest.Keys.Where(id => !ServerLibraries.Any(l => l.LibraryId == id)).ToArray()) _serverRest.Remove(libraryId);
                    // A library whose total now fits its teaser has no rest: what an earlier read left for it is stale.
                    foreach (var library in ServerLibraries.Where(l => l.TotalCount <= l.Collections.Count))
                    { _serverRest.Remove(library.LibraryId); _requestedServerLibraries.Remove(library.LibraryId); _serverCollectionErrors.Remove(library.LibraryId); }
                    foreach (var libraryId in requested) { if (!CurrentRead()) break; await ReadServerLibraryAsync(libraryId); }
                    if (CurrentRead())
                    {
                        _serverLoadedAt = DateTimeOffset.UtcNow;
                        _serverLoadedLanguage = language;
                        _serverLoadedWriteGeneration = writeGeneration;
                        ServerCollectionsChanged();
                    }
                }
            }
            catch (OperationCanceledException) when (!CurrentRead()) { }
            catch (Exception ex)
            {
                // Report this independent failure without hiding the personal cards.
                if (CurrentRead()) ServerCollectionsErrorMessage = $"Couldn't load server collections: {LocalProblem(ex)}";
            }
            finally
            {
                if (Current()) IsLoadingServerCollections = false;
                // The re-reads are over, or this read failed: the wall may admit a library's rest again.
                if (generation == _loadGeneration) IsRefreshingServerCollections = false;
            }
        }

        try { await Task.WhenAll(PersonalAsync(), personalOnly ? Task.CompletedTask : ServerAsync(), referenceTask); }
        finally
        {
            if (generation == _loadGeneration)
            {
                if (!personalOnly) IsLoadingServerCollections = false;
                IsLoading = false;
            }
        }
    }

    private async Task LoadViewerReferencesAsync(long language, Func<bool> current, Func<bool> currentRead)
    {
        async Task ProfilesAsync()
        {
            // Without a profiles client no read is pending, so the page never waits for names it cannot get.
            if (ProfilesLoaded) return;
            if (_authApi == null) { ProfilesLoaded = true; return; }
            IsLoadingProfiles = !ProfilesLoaded;
            try { var response = await _authApi.GetProfilesAsync(); if (!current()) return; Profiles.Clear(); foreach (var profile in response.Profiles) Profiles.Add(profile); ProfilesLoaded = true; }
            catch { /* Optional profile names must not hide the collection list. */ }
            finally { if (current()) IsLoadingProfiles = false; }
        }
        async Task CapabilitiesAsync()
        {
            if (Capabilities != null && _capabilitiesLanguage == language) return;
            try
            {
                var response = await _collectionsApi.GetCollectionCapabilitiesAsync();
                if (!currentRead()) return;
                Capabilities = response;
                _capabilitiesLanguage = language;
                OnPropertyChanged(nameof(Capabilities));
            }
            catch { if (currentRead()) { Capabilities = null; OnPropertyChanged(nameof(Capabilities)); } }
        }
        await Task.WhenAll(ProfilesAsync(), CapabilitiesAsync());
    }

    public async Task<bool> CreateGroupAsync(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        try
        {
            await _collectionsApi.CreateCollectionGroupAsync(name.Trim(), Slugify(name));
            await LoadCollectionsCoreAsync(personalOnly: true);
            return true;
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Failed to add group: {LocalProblem(ex)}";
            return false;
        }
    }

    public async Task<bool> RenameGroupAsync(CollectionGroup group, string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        try
        {
            await _collectionsApi.UpdateCollectionGroupAsync(group.Id, name.Trim());
            await LoadCollectionsCoreAsync(personalOnly: true);
            return true;
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Failed to rename group: {LocalProblem(ex)}";
            return false;
        }
    }

    public async Task<bool> DeleteGroupAsync(CollectionGroup group)
    {
        try
        {
            await _collectionsApi.DeleteCollectionGroupAsync(group.Id);
            await LoadCollectionsCoreAsync(personalOnly: true);
            return true;
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Failed to delete group: {LocalProblem(ex)}";
            return false;
        }
    }

    public async Task<bool> MoveCollectionToGroupAsync(Collection collection, string? groupId)
    {
        try
        {
            await _collectionsApi.MoveCollectionToGroupAsync(collection.Id, groupId);
            await LoadCollectionsCoreAsync(personalOnly: true);
            return true;
        }
        catch (Exception ex)
        {
            ErrorMessage = $"{LocalText("web.collections.copy.moveFailed", "Failed to move collection")}: {LocalProblem(ex)}";
            return false;
        }
    }

    public async Task<bool> MoveCollectionAsync(Collection collection, int offset)
    {
        var scope = Collections
            .Where(item => string.Equals(item.GroupId, collection.GroupId, StringComparison.Ordinal))
            .OrderBy(item => item.SortOrder)
            .ToList();
        var index = scope.FindIndex(item => item.Id == collection.Id);
        var target = index + offset;
        if (index < 0 || target < 0 || target >= scope.Count) return false;

        (scope[index], scope[target]) = (scope[target], scope[index]);
        try
        {
            await _collectionsApi.ReorderCollectionsAsync(scope.Select(item => item.Id).ToList(), collection.GroupId);
            await LoadCollectionsCoreAsync(personalOnly: true);
            return true;
        }
        catch (Exception ex)
        {
            ErrorMessage = $"{LocalText("web.collections.toast.reorderFailed", "Failed to reorder collections")}: {LocalProblem(ex)}";
            return false;
        }
    }

    public async Task<bool> DropCollectionAsync(string sourceId, string? targetId, string? targetGroupId)
    {
        if (IsCollectionMutationPending || Capabilities?.ItemReorder != true || _requestClient == null) return false;
        var scope = Collections.Where(item => PersonalCollectionOwnership.IsOwn(item, _requestClient.ProfileId)).ToList();
        var source = scope.FirstOrDefault(item => item.Id == sourceId);
        if (source == null) return false;
        var oldIndex = scope.FindIndex(item => item.Id == sourceId);
        var newIndex = targetId == null
            ? scope.Count - 1
            : scope.FindIndex(item => item.Id == targetId);
        if (oldIndex < 0 || newIndex < 0 || oldIndex == newIndex) return false;

        scope.RemoveAt(oldIndex);
        scope.Insert(Math.Min(newIndex, scope.Count), source);
        IsCollectionMutationPending = true;
        try
        {
            var snapshot = _dragSnapshot == null ? await _collectionsApi.PreparePersonalOrderAsync(Collections.Where(item => PersonalCollectionOwnership.IsOwn(item, _requestClient.ProfileId)).Select(item => item.Id).ToArray()) : await _dragSnapshot;
            await _collectionsApi.ReorderPersonalCollectionsAsync(snapshot, scope.Select(item => item.Id).ToList());
            await LoadCollectionsCoreAsync(personalOnly: true);
            return true;
        }
        catch (Exception ex)
        {
            ErrorMessage = $"{LocalText("web.collections.toast.reorderFailed", "Failed to reorder collections")}: {LocalProblem(ex)}";
            return false;
        }
        finally { _dragSnapshot = null; IsCollectionMutationPending = false; }
    }

    public Task BeginCollectionDragAsync()
    {
        if (Capabilities?.ItemReorder != true || _requestClient == null) return Task.CompletedTask;
        _dragSnapshot = _collectionsApi.PreparePersonalOrderAsync(Collections.Where(item => PersonalCollectionOwnership.IsOwn(item, _requestClient.ProfileId)).Select(item => item.Id).ToArray());
        // A canceled drag has no drop consumer. Observe its failed snapshot.
        return ObserveAsync(_dragSnapshot);
        static async Task ObserveAsync(Task snapshot) { try { await snapshot; } catch { } }
    }
    public void CancelCollectionDrag() => _dragSnapshot = null;

    public async Task<bool> SetSharedAsync(Collection collection, bool shared)
    {
        if (IsCollectionMutationPending || _requestClient == null || !PersonalCollectionOwnership.IsOwn(collection, _requestClient.ProfileId)) return false;
        IsCollectionMutationPending = true; ErrorMessage = null;
        try
        {
            var updated = await _collectionsApi.UpdateCollectionAsync(collection.Id, new() { IsShared = shared });
            UpsertCollection(updated); return true;
        }
        catch (Exception ex) { ErrorMessage = $"{LocalText("web.collections.toast.sharingFailed", "Could not change sharing")}: {LocalProblem(ex)}"; return false; }
        finally { IsCollectionMutationPending = false; }
    }

    public async Task<bool> DropGroupAsync(string sourceId, string targetId)
    {
        var ordered = Groups.OrderBy(item => item.SortOrder).ToList();
        var oldIndex = ordered.FindIndex(item => item.Id == sourceId);
        var newIndex = ordered.FindIndex(item => item.Id == targetId);
        if (oldIndex < 0 || newIndex < 0 || oldIndex == newIndex) return false;

        var source = ordered[oldIndex];
        ordered.RemoveAt(oldIndex);
        ordered.Insert(Math.Min(newIndex, ordered.Count), source);
        try
        {
            await _collectionsApi.ReorderCollectionGroupsAsync(ordered.Select(item => item.Id).ToList());
            await LoadCollectionsCoreAsync(personalOnly: true);
            return true;
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Failed to reorder collection groups: {LocalProblem(ex)}";
            return false;
        }
    }

    private static string Slugify(string name)
    {
        var chars = name.Trim().ToLowerInvariant()
            .Select(ch => char.IsLetterOrDigit(ch) ? ch : '-')
            .ToArray();
        return string.Join('-', new string(chars).Split('-', StringSplitOptions.RemoveEmptyEntries));
    }

    [RelayCommand]
    private async Task DeleteCollectionAsync(string id)
    {
        try
        {
            await _collectionsApi.DeleteCollectionAsync(id);
            // An included personal collection can also be cached in several server libraries,
            // in either the teaser or a loaded remainder. Remove those copies before the wall rebuilds.
            var affectedLibraries = new HashSet<int>();
            foreach (var (libraryId, rest) in _serverRest)
                if (rest.RemoveAll(collection => collection.Id == id) > 0) affectedLibraries.Add(libraryId);
            foreach (var library in ServerLibraries)
            {
                if (library.Collections.RemoveAll(collection => collection.Id == id) > 0) affectedLibraries.Add(library.LibraryId);
                if (affectedLibraries.Contains(library.LibraryId)) library.TotalCount = Math.Max(0, library.TotalCount - 1);
            }
            var item = Collections.FirstOrDefault(c => c.Id == id);
            if (item != null)
                Collections.Remove(item);
            IsEmpty = Collections.Count == 0;
            ErrorMessage = null;
            ServerCollectionsChanged();
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Failed to delete collection: {LocalProblem(ex)}";
        }
    }

    [RelayCommand]
    private async Task SyncCollectionAsync(string id)
    {
        if (IsCollectionMutationPending || (_requestClient != null && !Collections.Any(item => item.Id == id && PersonalCollectionOwnership.IsOwn(item, _requestClient.ProfileId)))) return;
        IsCollectionMutationPending = true;
        try
        {
            var result = await _collectionsApi.SyncCollectionAsync(id);
            var response = await _collectionsApi.GetCollectionsAsync();
            var updated = response.Collections.FirstOrDefault(c => c.Id == id);
            var existing = Collections.FirstOrDefault(c => c.Id == id);
            if (updated != null && existing != null)
            {
                var index = Collections.IndexOf(existing);
                Collections[index] = updated;
            }

            ErrorMessage = CollectionHeroActions.SyncFailure(result);
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Failed to sync collection: {LocalProblem(ex)}";
        }
        finally { IsCollectionMutationPending = false; }
    }

    public async Task LoadTemplateFlowAsync()
    {
        if (IsLoadingTemplateFlow) return;

        IsLoadingTemplateFlow = true;
        TemplateErrorMessage = null;
        LastImportMessage = null;

        try
        {
            var catalogTask = _collectionsApi.GetCollectionTemplatesAsync();
            var librariesTask = _catalogApi.GetLibrariesAsync();
            var capabilitiesTask = _collectionsApi.GetCollectionCapabilitiesAsync();

            await Task.WhenAll(catalogTask, librariesTask, capabilitiesTask);

            TemplateGroups.Clear();
            foreach (var group in catalogTask.Result.Categories)
            {
                var supported = group.Templates.Where(template => CollectionImportPolicy.CanCreateTemplate(capabilitiesTask.Result, template)).ToList();
                if (supported.Count > 0) TemplateGroups.Add(new() { Category = group.Category, Label = group.Label, Templates = supported });
            }

            Libraries.Clear();
            foreach (var library in librariesTask.Result)
                Libraries.Add(library);
        }
        catch (Exception ex)
        {
            TemplateErrorMessage = $"Failed to load collection templates: {LocalProblem(ex)}";
        }
        finally
        {
            IsLoadingTemplateFlow = false;
        }
    }

    private int _mdblistSearchGeneration;

    public async Task SearchMDBListAsync(string query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return;

        var generation = ++_mdblistSearchGeneration;
        IsSearchingMdblist = true;
        TemplateErrorMessage = null;

        try
        {
            var response = await _collectionsApi.SearchMDBListAsync(query.Trim());
            if (generation != _mdblistSearchGeneration) return;
            IsMDBListConfigured = response.Configured;
            MdblistResults.Clear();
            foreach (var list in response.Lists)
                MdblistResults.Add(list);
        }
        catch (Exception ex)
        {
            if (generation == _mdblistSearchGeneration) TemplateErrorMessage = $"MDBList search failed: {LocalProblem(ex)}";
        }
        finally
        {
            if (generation == _mdblistSearchGeneration) IsSearchingMdblist = false;
        }
    }

    public async Task LoadTopMDBListAsync()
    {
        var generation = ++_mdblistSearchGeneration;
        IsSearchingMdblist = true;
        TemplateErrorMessage = null;

        try
        {
            var response = await _collectionsApi.GetTopMDBListAsync();
            if (generation != _mdblistSearchGeneration) return;
            IsMDBListConfigured = response.Configured;
            MdblistResults.Clear();
            foreach (var list in response.Lists)
                MdblistResults.Add(list);
        }
        catch (Exception ex)
        {
            if (generation == _mdblistSearchGeneration) TemplateErrorMessage = $"MDBList top lists failed: {LocalProblem(ex)}";
        }
        finally
        {
            if (generation == _mdblistSearchGeneration) IsSearchingMdblist = false;
        }
    }

    public async Task<Collection?> ImportTemplateAsync(TemplateImportDraft draft, CancellationToken ct = default)
    {
        if (draft.Template == null)
        {
            TemplateErrorMessage = LocalText("web.collections.scope.pickAListFirst", "Choose a collection template first.");
            return null;
        }

        if (string.IsNullOrWhiteSpace(draft.Title))
        {
            TemplateErrorMessage = LocalText("web.collections.copy.nameItThenCreate", "Collection title is required.");
            return null;
        }

        IsImportingTemplate = true;
        TemplateErrorMessage = null;
        LastImportMessage = null;

        try
        {
            var template = draft.Template;
            var capabilities = await _collectionsApi.GetCollectionCapabilitiesAsync(ct);
            ct.ThrowIfCancellationRequested();
            if (!CollectionImportPolicy.CanCreateTemplate(capabilities, template))
            {
                TemplateErrorMessage = "This source is no longer available for new collections. Return to templates to choose a supported source. Existing collections can still sync.";
                return null;
            }
            var request = CreateBaseImportRequest<ImportUserCollectionRequest>(draft);
            ImportUserCollectionResponse response;

            switch (template.Source)
            {
                case "tmdb_list":
                    var listUrl = draft.TMDBListUrl?.Trim() ?? template.TmdbList?.Url;
                    if (!CollectionImportPolicy.IsTMDBListUrl(listUrl)) { TemplateErrorMessage = LocalText("web.collections.tmdbListUrl.invalid", "Enter a public TMDB list URL or numeric list ID."); return null; }
                    response = await _collectionsApi.ImportUserTMDBListCollectionAsync(new()
                    {
                        Title = request.Title, Description = request.Description, Limit = request.Limit, SyncSchedule = request.SyncSchedule,
                        IsShared = request.IsShared, LibraryIds = request.LibraryIds, PosterUrl = request.PosterUrl,
                        DisplayQueryDefinition = request.DisplayQueryDefinition, SortConfig = request.SortConfig, Url = listUrl!
                    }, ct);
                    break;
                case "mdblist":
                    var mdblistUrl = !string.IsNullOrWhiteSpace(draft.MDBListUrl)
                        ? draft.MDBListUrl.Trim()
                        : template.Mdblist?.Url;

                    if (!CollectionImportPolicy.IsMDBListUrl(mdblistUrl))
                    {
                        TemplateErrorMessage = LocalText("web.collections.copy.mdblistLinkInvalid", "Enter an MDBList list link, for example https://mdblist.com/lists/name/list.");
                        return null;
                    }

                    response = await _collectionsApi.ImportUserMDBListCollectionAsync(new ImportUserMDBListCollectionRequest
                    {
                        Title = request.Title,
                        Description = request.Description,
                        Limit = request.Limit,
                        SyncSchedule = request.SyncSchedule,
                        IsShared = request.IsShared,
                        LibraryIds = request.LibraryIds,
                        PosterUrl = request.PosterUrl,
                        DisplayQueryDefinition = request.DisplayQueryDefinition,
                        SortConfig = request.SortConfig,
                        Url = MDBListOrder.WithOrder(CollectionImportPolicy.CleanMDBListLink(mdblistUrl), draft.MdbListOrder)
                    }, ct);
                    break;

                case "tmdb":
                    if (template.Tmdb == null)
                    {
                        TemplateErrorMessage = "TMDB template metadata is missing.";
                        return null;
                    }

                    response = await _collectionsApi.ImportUserTMDBCollectionAsync(new ImportUserTMDBCollectionRequest
                    {
                        Title = request.Title,
                        Description = request.Description,
                        Limit = request.Limit,
                        SyncSchedule = request.SyncSchedule,
                        IsShared = request.IsShared,
                        LibraryIds = request.LibraryIds,
                        PosterUrl = request.PosterUrl,
                        DisplayQueryDefinition = request.DisplayQueryDefinition,
                        SortConfig = request.SortConfig,
                        Preset = template.Tmdb.Preset,
                        MediaType = template.Tmdb.MediaType,
                        TimeWindow = template.Tmdb.TimeWindow
                    }, ct);
                    break;

                default:
                    TemplateErrorMessage = $"Unsupported template source: {template.Source}.";
                    return null;
            }

            UpsertCollection(response.Collection);
            IsEmpty = Collections.Count == 0;
            LastImportMessage = response.Sync == null
                ? "Collection created."
                : $"Collection created. Sync {response.Sync.Status}.";
            return response.Collection;
        }
        catch (Exception ex)
        {
            TemplateErrorMessage = $"Failed to import collection: {LocalProblem(ex)}";
            return null;
        }
        finally
        {
            IsImportingTemplate = false;
        }
    }

    private static T CreateBaseImportRequest<T>(TemplateImportDraft draft)
        where T : ImportUserCollectionRequest, new()
    {
        return new T
        {
            Title = draft.Title.Trim(),
            Description = string.IsNullOrWhiteSpace(draft.Description) ? null : draft.Description.Trim(),
            Limit = draft.MaxItems > 0 ? draft.MaxItems : null,
            SyncSchedule = string.Equals(draft.SyncSchedule, "none", StringComparison.OrdinalIgnoreCase)
                ? null
                : draft.SyncSchedule,
            IsShared = draft.IsShared,
            LibraryIds = draft.LibraryIds.Count == 0 ? null : [.. draft.LibraryIds],
            PosterUrl = string.IsNullOrWhiteSpace(draft.PosterUrl) ? null : draft.PosterUrl.Trim(),
            DisplayQueryDefinition = draft.DisplayQueryDefinition,
            SortConfig = draft.SortConfig,
        };
    }

    private void UpsertCollection(Collection collection)
    {
        if (string.IsNullOrWhiteSpace(collection.Id))
            return;

        var existing = Collections.FirstOrDefault(c => c.Id == collection.Id);
        if (existing == null)
        {
            Collections.Insert(0, collection);
            return;
        }

        var index = Collections.IndexOf(existing);
        Collections[index] = collection;
    }
}

public sealed class TemplateImportDraft
{
    public CollectionTemplate? Template { get; set; }
    public string Title { get; set; } = "";
    public string? Description { get; set; }
    public int? MaxItems { get; set; }
    public string? SyncSchedule { get; set; }
    public bool IsShared { get; set; }
    public List<int> LibraryIds { get; set; } = [];
    public string? MDBListUrl { get; set; }
    public MDBListFeedOrder MdbListOrder { get; set; } = MDBListFeedOrder.Rank;
    public string? TMDBListUrl { get; set; }
    public string? PosterUrl { get; set; }
    public DisplayQueryDefinition? DisplayQueryDefinition { get; set; }
    public Dictionary<string, object>? SortConfig { get; set; }
}
