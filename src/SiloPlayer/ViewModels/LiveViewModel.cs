using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Tv;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Tv;

namespace SiloPlayer.ViewModels;

/// <summary>
/// The frame of the Live page for one profile (WebUI <c>pages/tv/LiveTV.tsx</c>): where the page is, what it is narrowed to,
/// how On Now is laid out, the counts and lists its controls show, and what the profile left it on. It reads no channels:
/// the view in the frame does.
/// <para>Used from the view's thread; <c>post</c> queues news from the reads to it (it never runs it in place), and
/// <see cref="Changed"/> is raised there.</para>
/// </summary>
public sealed class LiveViewModel : IDisposable
{
    private readonly TvReadCoordinator _reads;
    private readonly ApiIdentityContext _owner;
    private readonly LivePageSettings _settings;
    private readonly SettingsService _local;
    private readonly Action<Action> _post;
    private readonly string? _serverUrl;
    private string? _dockedChannelId;
    private TvRead<TvCount>.TvWatch? _channels, _favorites;
    private TvRead<TvCollectionList>.TvWatch? _collections;
    private TvRead<TvGroupList>.TvWatch? _groups;
    private CancellationTokenSource? _settingsRead;
    private int _posted;
    private bool _catchUpOnActivate;
    private bool _openingWithDockChoices;
    private bool _disposed;

    public LiveViewModel(TvReadCoordinator reads, LivePageSettings settings, SettingsService local, Action<Action> post,
        string? serverUrl, string? profileId, LivePageSettingsValues? known = null, string? dockedChannelId = null)
    {
        _reads = reads;
        _owner = reads.CaptureIdentityContext();
        _settings = settings;
        _local = local;
        _post = post;
        _serverUrl = serverUrl;
        _dockedChannelId = dockedChannelId;
        ProfileId = profileId;
        Settings = known;
        Choices = LiveGuidePreferences.Get(local.Load(), serverUrl, profileId);
        Browse = LiveBrowse.Everything.Restore(Choices);
        // As they were last: the page opens whole, and what changed since is put right in its place.
        (ChannelCount, FavoriteCount) = (Choices.ChannelCount, Choices.FavoriteCount);
    }

    /// <summary>Something the page draws changed. Raised once however many answers came together.</summary>
    public event Action? Changed;

    public string? ProfileId { get; }
    // Undo may outlive this model, but never the viewer it was made for.
    public bool IsCurrent() => _reads.CaptureIdentityContext() == _owner;
    public LiveBrowse Browse { get; private set; }
    public LiveGuideChoices Choices { get; private set; }

    /// <summary>The view an address asks for stands over the one the profile showed last.</summary>
    public LiveView View => Browse.View ?? Choices.View;

    /// <summary>How On Now lists the channels; null until a first visit's lineup is counted, as its size decides.</summary>
    public OnNowLayout? Layout => Choices.Layout
        ?? (ChannelCount is { } count ? LiveGuidePreferences.DefaultLayout(count) : _channels?.Read.State.Error != null ? LiveGuidePreferences.DefaultLayout(0) : null);

    public int? ChannelCount { get; private set; }
    public int? FavoriteCount { get; private set; }
    /// <summary>The favorites could not be counted: no shelf for them, not one never known.</summary>
    public bool FavoritesFailed => FavoriteCount == null && _favorites?.Read.State.Error != null;

    /// <summary>The collections offered, without those the profile hid; null until they are read.</summary>
    public TvCollectionList? Collections { get; private set; }
    public Exception? CollectionsError => Collections == null ? _collections?.Read.State.Error : null;
    /// <summary>The lineup's groups; null until they are read. A lineup can have none.</summary>
    public IReadOnlyList<TvGroup>? Groups { get; private set; }

    /// <summary>The profile's zone and last channel; null until they have been asked for once.</summary>
    public LivePageSettingsValues? Settings { get; private set; }
    public string Zone => Settings?.Zone ?? TvTimeZones.DeviceZone;
    /// <summary>The page stands beside a picture.</summary>
    public bool IsDocked => _dockedChannelId != null;
    /// <summary>The channel "Continue watching" offers: the one on the picture while docked, else the last one watched on this PC.</summary>
    public string? FollowedChannelId => _dockedChannelId ?? Settings?.LastChannelId;

    public TvCollection? ActiveCollection => Browse.CollectionId is { } id ? Collections?.Items.Find(collection => collection.Id == id) : null;

    /// <summary>What the picker's chip says is in use: the group as the list writes it, or the collection.</summary>
    public string? PickName => Browse.Group is { } group
        ? Groups?.FirstOrDefault(candidate => TvGroups.Same(candidate.Name, group))?.Name ?? group
        : ActiveCollection?.Name ?? (Collections == null && Browse.CollectionId != null && Browse.CollectionId == Choices.CollectionId ? Choices.CollectionName : null);

    /// <summary>There is something to pick from, or it is not known yet that there is nothing: the control keeps its place.</summary>
    public bool HasPicks => Groups?.Count > 0 || Collections?.Items.Count > 0
        || Groups == null && _groups?.Read.State.Error == null || Collections == null && _collections?.Read.State.Error == null;

    /// <summary>The lineup has groups to pick from, as far as it is known. An administrator can leave them out.</summary>
    public bool HasGroups => (Groups?.Count ?? Choices.GroupCount) != 0;

    /// <summary>The profile's own write to a collection is on its way: one at a time.</summary>
    public bool IsWritingCollection { get; private set; }

    /// <summary>Reads what the frame shows and keeps it fresh until <see cref="Deactivate"/>.</summary>
    public void Activate()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_channels != null) return;
        if (!_openingWithDockChoices) ReloadChoices();
        _openingWithDockChoices = false;
        _channels = _reads.Count(TvListFilter.Everything).Watch(Post);
        _favorites = _reads.Count(new() { FavoritesOnly = true }).Watch(Post);
        _collections = _reads.Collections().Watch(Post);
        _groups = _reads.Groups().Watch(Post);
        _ = _catchUpOnActivate ? CatchUpAfterReconnectAsync() : LoadSettingsAsync();
        _catchUpOnActivate = false;
        Update();
    }

    /// <summary>An unchanged lineup snapshot does not retry lists that failed while offline, or read the profile's settings.</summary>
    public Task CatchUpAfterReconnectAsync()
    {
        if (_disposed || !IsCurrent()) return Task.CompletedTask;
        if (_channels == null)
        {
            // A refresh deferred by expanded playback can arrive before the new dock's Loaded event.
            _catchUpOnActivate = _dockedChannelId != null;
            return Task.CompletedTask;
        }
        return Task.WhenAll(_channels.Read.RefreshIfNeededAsync(), _favorites!.Read.RefreshIfNeededAsync(),
            _collections!.Read.RefreshIfNeededAsync(), _groups!.Read.RefreshIfNeededAsync(), LoadSettingsAsync());
    }

    /// <summary>Stops watching. What is on its way finishes for the way back.</summary>
    public void Deactivate()
    {
        _settingsRead?.Cancel();
        _settingsRead = null;
        _channels?.Leave();
        _favorites?.Leave();
        _collections?.Leave();
        _groups?.Leave();
        (_channels, _favorites, _collections, _groups) = (null, null, null, null);
    }

    /// <summary>The picture beside the page is another channel's now.</summary>
    public void Dock(string channelId)
    {
        if (_dockedChannelId == channelId) return;
        _dockedChannelId = channelId;
        Changed?.Invoke();
    }

    /// <summary>Asks for the collections again after they could not be read.</summary>
    public void RetryCollections() => _ = _collections?.Read.RefreshAsync();

    /// <summary>
    /// Goes to an address. One that names a filter is taken whole and is not remembered: a link is not a choice. A plain one
    /// opens on what the profile left the page on.
    /// </summary>
    public void Open(LiveBrowse address, LiveGuideChoices? dockChoices = null, bool exact = false)
    {
        // A dock address stays exact (including All) after its one-time choices have been consumed.
        _openingWithDockChoices = dockChoices != null;
        if (dockChoices != null)
        {
            exact = true;
            Choices = dockChoices;
            (ChannelCount, FavoriteCount) = (Choices.ChannelCount, Choices.FavoriteCount);
        }
        // A retained browser can receive a new address before it is activated again.
        else ReloadChoices();
        // A retained page may not have watched the dock unhide this collection.
        if (exact) Collections = _reads.Collections().State.Data;
        Browse = exact ? address : address.Restore(Choices);
        if (Browse.CollectionId != null) _ = _collections?.Read.RefreshIfNeededAsync();
        DropGoneCollection();
        Changed?.Invoke();
    }

    public void SetSearch(string text)
    {
        var search = TvListFilter.CapSearch(text);
        if (Browse.Search == search) return;
        Browse = Browse with { Search = search, TargetChannelId = null, TargetAt = null };
        Changed?.Invoke();
    }

    public void ShowAll() => Choose(Browse.All());
    public void PickFavorites() => Choose(Browse.PickFavorites());
    public void PickCollection(string id) => Choose(Browse.PickCollection(id));
    public void PickGroup(string name) => Choose(Browse.PickGroup(name));
    /// <summary>"All channels" in the picker.</summary>
    public void DropPick() => Choose(Browse.DropPick());
    /// <summary>The cross on the picker's chip: the group goes and the favorites stay, or the collection goes.</summary>
    public void RemovePick() => Choose(Browse.Group != null ? Browse with { Group = null, TargetChannelId = null, TargetAt = null } : Browse.DropList());
    /// <summary>Shows every group again, whatever else the page is narrowed to.</summary>
    public void ShowEveryGroup() => Choose(Browse with { Group = null, TargetChannelId = null, TargetAt = null });
    /// <summary>The type of program is a passing choice and is not remembered.</summary>
    public void PickKind(string? kind) => Choose(Browse.PickKind(kind));

    public void PickLayout(OnNowLayout layout) => Remember(current => current with { Layout = layout });

    /// <summary>The viewer's own choice replaces what the address asked for.</summary>
    public void PickView(LiveView view)
    {
        if (Choices.View == view && Browse.View == null) return;
        Browse = Browse with { View = null, TargetChannelId = null, TargetAt = null };
        Save(current => current with { View = view });
        Changed?.Invoke();
    }

    /// <summary>The Full Guide at a program that was found for a later time. The view is the address's: it is not a choice of view.</summary>
    public void ShowInGuide(string channelId, DateTimeOffset at)
    {
        Browse = Browse.ShowInGuide(channelId, at);
        Changed?.Invoke();
    }

    /// <summary>The viewer went to another time in the guide: the address no longer says where it is.</summary>
    public void LeaveTarget()
    {
        if (Browse.TargetChannelId == null) return;
        Browse = Browse with { TargetChannelId = null, TargetAt = null };
        Changed?.Invoke();
    }

    /// <summary>How the Full Guide is drawn. Each is remembered for the profile on this PC.</summary>
    public void SetCompactRows(bool compact) => Remember(current => current with { CompactRows = compact });
    public void SetDetailsPanel(bool open) => Remember(current => current with { DetailsPanel = open });
    public void SetColorBy(GuideColorBy colorBy) => Remember(current => current with { ColorBy = colorBy });

    private void Remember(Func<LiveGuideChoices, LiveGuideChoices> change)
    {
        var before = Choices;
        Save(change);
        if (Choices != before) Changed?.Invoke();
    }

    /// <summary>
    /// Hides the collection the page is narrowed to. The filter goes first: a read for a collection that was just hidden answers
    /// "not found". When the write fails it comes back, unless the viewer picked another one meanwhile; then this throws.
    /// </summary>
    /// <returns>The collection that was hidden, or null when there was none to hide.</returns>
    public async Task<TvCollection?> HideActiveCollectionAsync()
    {
        if (!IsCurrent() || IsWritingCollection || ActiveCollection is not { } collection) return null;
        Choose(Browse.DropList());
        try { await SetCollectionHiddenAsync(collection.Id, true); }
        catch
        {
            if (!IsCurrent()) return null;
            if (!_disposed && !Browse.NamesFilter) Choose(Browse.PickCollection(collection.Id));
            throw;
        }
        return IsCurrent() ? collection : null;
    }

    /// <summary>Hides a collection from the profile's lists or shows it again. Throws when the server refuses.</summary>
    public async Task SetCollectionHiddenAsync(string id, bool hidden)
    {
        if (!IsCurrent()) throw new OperationCanceledException("Live viewer changed.");
        IsWritingCollection = true;
        Raise();
        try
        {
            await _reads.SetCollectionHiddenAsync(_owner, id, hidden);
            if (hidden && !_disposed && IsCurrent() && Browse.CollectionId == id) Choose(Browse.DropList());
        }
        finally
        {
            IsWritingCollection = false;
            if (IsCurrent()) Raise();
        }
    }

    public bool ZoneMatches(string? zone) => IsCurrent() && _settings.Known is { ZoneKnown: true, UnsupportedZone: null } known && known.ChosenZone == zone;

    /// <summary>Saves the zone for the profile on all its devices, or goes back to this PC's. Throws when it could not be saved.</summary>
    public async Task SaveZoneAsync(string? zone)
    {
        if (!IsCurrent()) throw new OperationCanceledException("Live viewer changed.");
        await _settings.SaveZoneAsync(zone);
        if (!IsCurrent()) return;
        Settings = _settings.Known;
        Raise();
    }

    private async Task LoadSettingsAsync()
    {
        _settingsRead?.Cancel();
        var read = _settingsRead = new CancellationTokenSource();
        try { await _settings.GetAsync(read.Token); }
        catch (OperationCanceledException) when (read.IsCancellationRequested) { return; }
        // Times stand in this PC's zone and nothing is offered to go back to.
        catch (Exception) { }
        _post(() =>
        {
            if (read.IsCancellationRequested || _disposed || !IsCurrent()) return;
            // A save may have completed even after the GET but before this callback.
            var next = _settings.Known ?? Settings ?? LivePageSettingsValues.None;
            if (next == Settings) return;
            Settings = next;
            Changed?.Invoke();
        });
    }

    private void Choose(LiveBrowse next)
    {
        if (next == Browse) return;
        var changedList = (next.CollectionId, next.Favorites, next.Group) != (Browse.CollectionId, Browse.Favorites, Browse.Group);
        Browse = next;
        if (changedList) Save(current => next.Keep(current) with
        {
            CollectionName = Collections?.Items.Find(collection => collection.Id == next.CollectionId)?.Name
                ?? (next.CollectionId == current.CollectionId ? current.CollectionName : null),
        });
        Raise();
    }

    /// <summary>The choices with what the page has read, for the next visit to open with.</summary>
    private LiveGuideChoices Noted(LiveGuideChoices choices) => choices with
    {
        ChannelCount = ChannelCount, FavoriteCount = FavoriteCount, GroupCount = Groups?.Count ?? choices.GroupCount,
        CollectionName = choices.CollectionId == null ? null
            : Collections?.Items.Find(collection => collection.Id == choices.CollectionId)?.Name ?? choices.CollectionName,
    };

    private void ReloadChoices()
    {
        if (string.IsNullOrWhiteSpace(ProfileId)) return;
        Choices = LiveGuidePreferences.Get(_local.Load(), _serverUrl, ProfileId);
        (ChannelCount, FavoriteCount) = (Choices.ChannelCount, Choices.FavoriteCount);
    }

    // The retained page and the player dock can both write this profile. Apply only this edit to its latest choices.
    private void Save(Func<LiveGuideChoices, LiveGuideChoices> change, bool keepCurrentChoices = false)
    {
        var settings = _local.Load();
        var saved = change(string.IsNullOrWhiteSpace(ProfileId) ? Choices : LiveGuidePreferences.Get(settings, _serverUrl, ProfileId));
        Choices = keepCurrentChoices ? change(Choices) : saved;
        if (!LiveGuidePreferences.Set(settings, _serverUrl, ProfileId, saved)) return;
        _ = _local.SaveInBackground(settings).ContinueWith(static write => LocalLog.AppendException("errors.txt", write.Exception!, "live_page_choices"),
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
    }

    private void Post()
    {
        if (Interlocked.Exchange(ref _posted, 1) != 0) return;
        _post(() =>
        {
            Interlocked.Exchange(ref _posted, 0);
            if (!_disposed) Update();
        });
    }

    private void Update()
    {
        if (_channels == null || !IsCurrent()) return;
        ChannelCount = _channels.Read.State.Data?.Total ?? ChannelCount;
        FavoriteCount = _favorites!.Read.State.Data?.Total ?? FavoriteCount;
        Collections = _collections!.Read.State.Data ?? Collections;
        Groups = _groups!.Read.State.Data?.Items ?? Groups;
        DropGoneCollection();
        // Incoming counts must not replace the current view or layout with the stored choices.
        if (Noted(Choices) != Choices) Save(Noted, keepCurrentChoices: true);
        Changed?.Invoke();
    }

    /// <summary>A collection the profile is no longer offered cannot filter anything, and is not brought back next time either.</summary>
    private void DropGoneCollection()
    {
        // Open can precede Activate. The retained display list may predate a selection made in the dock.
        if (Browse.CollectionId is not { } gone || _collections?.Read.FreshData is not { } currentList
            || currentList.Items.Find(collection => collection.Id == gone) != null) return;
        Browse = Browse.DropList();
        Save(current => current.CollectionId == gone ? current with { CollectionId = null, CollectionName = null } : current,
            keepCurrentChoices: true);
    }

    private void Raise() { if (!_disposed) Changed?.Invoke(); }

    public void Dispose()
    {
        if (_disposed) return;
        Deactivate();
        _disposed = true;
    }
}
