using SiloPlayer.Core.Localization;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Notifications;

namespace SiloPlayer.ViewModels;

public partial class NotificationsViewModel : ObservableObject
{
    private readonly NotificationsApi _notificationsApi;

    public NotificationsViewModel(NotificationsApi notificationsApi)
    {
        _notificationsApi = notificationsApi;
        Notifications.CollectionChanged += (_, _) => { if (!_updatingInbox) OnPropertyChanged(nameof(InboxSections)); };
    }

    public ObservableCollection<AppNotification> Notifications { get; } = [];
    public IReadOnlyList<NotificationInboxSection> InboxSections => NotificationInboxGroups.Group(Notifications);
    private readonly HashSet<string> _selectedInboxKeys = new(StringComparer.Ordinal);
    private long _inboxSelectionRun;
    private bool _updatingInbox;
    private CancellationTokenSource? _mutationLifetime;
    private ApiRequestContext? _bulkMuteContext;
    public IReadOnlySet<string> SelectedInboxKeys => _selectedInboxKeys;
    public NotificationInboxEntry[] SelectedInboxEntries => InboxSections.SelectMany(section => section.Entries).Where(entry => _selectedInboxKeys.Contains(entry.Key)).ToArray();
    public bool CanBulkMuteSeries => _bulkMuteContext is { } context && _notificationsApi.IsCurrentContext(context);
    public ApiRequestContext? InboxContext => _inboxContext;
    [ObservableProperty] private bool _isSelectingInbox;
    [ObservableProperty] private bool _isMarkingSelectedRead;
    [ObservableProperty] private bool _isMutingSelectedSeries;
    [ObservableProperty] private string? _selectionErrorMessage;

    public void SetBulkMuteCapability(ApiRequestContext context, bool available)
    {
        _bulkMuteContext = available && _notificationsApi.IsCurrentContext(context) ? context : null;
        OnPropertyChanged(nameof(CanBulkMuteSeries));
    }

    public void SetInboxSelecting(bool selecting)
    {
        IsSelectingInbox = selecting;
        if (!selecting) ClearInboxSelection();
    }

    public void ClearInboxSelection()
    {
        ++_inboxSelectionRun; _selectedInboxKeys.Clear(); OnPropertyChanged(nameof(SelectedInboxKeys));
    }

    public void ToggleInboxSelection(string key)
    {
        if (!IsSelectingInbox) return;
        if (!_selectedInboxKeys.Remove(key)) _selectedInboxKeys.Add(key);
        OnPropertyChanged(nameof(SelectedInboxKeys));
    }

    public async Task MarkInboxReadAsync(IEnumerable<AppNotification> notifications)
    {
        if (IsMarkingSelectedRead || IsMarkingAllRead || !IsCurrentContext || _inboxContext is not { } context) return;
        var ids = notifications.Where(row => row.IsUnread).Select(row => row.Id).Distinct(StringComparer.Ordinal).ToArray();
        if (ids.Length == 0) return;
        _loadCts?.Cancel(); _loadCts?.Dispose(); _loadCts = null;
        ++_loadGeneration; _loadInProgress = false; IsLoading = IsLoadingMore = false;
        _mutationLifetime ??= new(); var owner = _mutationLifetime; var ct = owner.Token;
        IsMarkingSelectedRead = true; SelectionErrorMessage = null;
        foreach (var id in ids) ApplyRead(id);
        ClearInboxSelection();
        bool Current() => !ct.IsCancellationRequested && ReferenceEquals(owner, _mutationLifetime) && _notificationsApi.IsCurrentContext(context);
        try { await _notificationsApi.MarkManyReadAsync(context, ids, ct); }
        catch (OperationCanceledException) when (!Current()) { }
        catch { if (Current()) SelectionErrorMessage = ShellText(nameof(SelectionErrorMessage), () => AppStrings.Get("web.notifications.queries.markReadFailed", fallback: "Failed to mark notifications read")); }
        finally
        {
            if (Current()) await ReloadAsync();
            if (ReferenceEquals(owner, _mutationLifetime)) IsMarkingSelectedRead = false;
        }
    }

    public async Task<NotificationSeriesMuteReceipt?> SetInboxSeriesMutedAsync(IEnumerable<string> seriesIds, bool muted, ApiRequestContext context)
    {
        var ids = seriesIds.Distinct(StringComparer.Ordinal).ToArray();
        if (!CanBulkMuteSeries || IsMutingSelectedSeries || ids.Length == 0 || !_notificationsApi.IsCurrentContext(context)) return null;
        _mutationLifetime ??= new(); var owner = _mutationLifetime; var ct = owner.Token;
        var run = _inboxSelectionRun;
        var done = SelectedInboxEntries.Where(entry => entry.SeriesId != null && ids.Contains(entry.SeriesId, StringComparer.Ordinal)).Select(entry => entry.Key).ToArray();
        IsMutingSelectedSeries = true; SelectionErrorMessage = null;
        bool Current() => !ct.IsCancellationRequested && ReferenceEquals(owner, _mutationLifetime) && _notificationsApi.IsCurrentContext(context);
        try
        {
            var results = await _notificationsApi.SetManySeriesMutedAsync(context, ids, muted, ct);
            if (!Current()) return null;
            if (run == _inboxSelectionRun) _selectedInboxKeys.ExceptWith(done);
            OnPropertyChanged(nameof(SelectedInboxKeys));
            return new(results);
        }
        catch (OperationCanceledException) when (!Current()) { return null; }
        catch
        {
            if (Current()) SelectionErrorMessage = ShellText(nameof(SelectionErrorMessage), () => AppStrings.Get(muted ? "web.notifications.queries.muteManyFailed" : "web.notifications.queries.unmuteManyFailed", fallback: muted ? "Couldn’t mute the selected series" : "Couldn’t unmute the selected series"));
            return null;
        }
        finally { if (ReferenceEquals(owner, _mutationLifetime)) IsMutingSelectedSeries = false; }
    }

    public void ApplyCreated(AppNotification notification)
    {
        if (string.IsNullOrWhiteSpace(notification.Id) || Notifications.Any(row => row.Id == notification.Id)) return;
        if (StatusFilter == "all" || notification.IsUnread) Notifications.Insert(0, notification);
        if (notification.IsUnread) UnreadCount++;
        IsEmpty = Notifications.Count == 0;
        _lastLoadedAt = DateTime.MinValue;
    }

    public void ApplyRead(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || !_readNotificationIds.Add(id)) return;
        var row = Notifications.FirstOrDefault(entry => entry.Id == id);
        if (row != null && !row.IsUnread) return;
        UnreadCount = Math.Max(0, UnreadCount - 1);
        if (row != null)
        {
            var index = Notifications.IndexOf(row);
            row.ReadAt = DateTimeOffset.UtcNow.ToString("O");
            Notifications.RemoveAt(index);
            if (StatusFilter == "all") Notifications.Insert(index, row);
        }
        IsEmpty = Notifications.Count == 0;
        _lastLoadedAt = DateTime.MinValue;
    }

    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private bool _isLoadingMore;
    [ObservableProperty] private string? _errorMessage;
    [ObservableProperty] private string? _preferencesErrorMessage;
    [ObservableProperty] private bool _hasLoadedPreferences;
    [ObservableProperty] private bool _isLoadingPreferences;
    [ObservableProperty] private string _statusMessage = "";
    [ObservableProperty] private int _unreadCount;
    [ObservableProperty] private NotificationPreferences _preferences = new();
    [ObservableProperty] private string _statusFilter = "all";
    [ObservableProperty] private bool _hasMore;
    [ObservableProperty] private bool _isEmpty;
    [ObservableProperty] private bool _isMarkingAllRead;
    public bool CanMarkAllRead => IsCurrentContext && !IsLoading && !IsMarkingAllRead && !IsMarkingSelectedRead && string.IsNullOrWhiteSpace(ErrorMessage) && _notificationsApi.CanMarkAllRead;
    public Task ReloadAsync() { _lastLoadedAt = DateTime.MinValue; return LoadPageAsync(reset: true); }
    public Task LoadPreferencesForSeriesAsync()
    {
        if (!IsCurrentContext)
        {
            CancelPendingLoad(); _inboxContext = _notificationsApi.RequestContext;
            Notifications.Clear(); UnreadCount = 0; HasMore = false; IsEmpty = true;
            HasLoadedPreferences = false; Preferences = new();
        }
        _loadCts ??= new();
        return LoadOptionalAsync(_loadGeneration, _loadCts.Token);
    }
    private string? _nextCursor;
    private readonly HashSet<string> _pageCursors = new(StringComparer.Ordinal);
    private readonly HashSet<string> _readNotificationIds = new(StringComparer.Ordinal);
    private ApiRequestContext? _inboxContext;
    private bool IsCurrentContext => _inboxContext == _notificationsApi.RequestContext;
    private DateTime _lastLoadedAt = DateTime.MinValue;
    private string? _lastLoadedFilter;
    private CancellationTokenSource? _loadCts;
    private long _loadGeneration;
    private bool _loadInProgress;
    private long _preferencesSaveVersion;
    private static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(2);

    [RelayCommand]
    private async Task LoadAsync()
        => await LoadPageAsync(reset: true);

    [RelayCommand]
    private async Task LoadMoreAsync()
        => await LoadPageAsync(reset: false);

    [RelayCommand]
    private async Task SetFilterAsync(string? filter)
    {
        var normalized = filter == "unread" ? "unread" : "all";
        if (StatusFilter == normalized && Notifications.Count > 0) return;
        ClearInboxSelection();
        StatusFilter = normalized;
        await LoadPageAsync(reset: true);
    }

    private async Task LoadPageAsync(bool reset)
    {
        if (!IsCurrentContext)
        {
            var wasLoaded = _inboxContext != null;
            CancelPendingLoad();
            Interlocked.Increment(ref _preferencesSaveVersion);
            _inboxContext = _notificationsApi.RequestContext;
            Notifications.Clear(); UnreadCount = 0; HasMore = false; IsEmpty = true;
            Preferences = new(); HasLoadedPreferences = false; PreferencesErrorMessage = null;
            _lastLoadedAt = DateTime.MinValue; _lastLoadedFilter = null;
            if (wasLoaded) StatusFilter = "all";
            reset = true;
        }
        if (!reset && (_loadInProgress || !HasMore || !string.IsNullOrWhiteSpace(ErrorMessage))) return;
        if (reset && Notifications.Count > 0 && _lastLoadedFilter == StatusFilter
            && DateTime.UtcNow - _lastLoadedAt < CacheDuration)
            return;

        CancellationTokenSource owner;
        if (reset)
        {
            _loadCts?.Cancel();
            _loadCts?.Dispose();
            owner = new CancellationTokenSource();
            _loadCts = owner;
        }
        else
        {
            owner = _loadCts ??= new CancellationTokenSource();
        }
        var generation = reset ? Interlocked.Increment(ref _loadGeneration) : Volatile.Read(ref _loadGeneration);
        var ct = owner.Token;
        _loadInProgress = true;
        IsLoadingMore = !reset;
        // Keep a populated same-filter inbox mounted during a stale refresh.
        // First visits and explicit filter swaps still get the WebUI skeleton.
        IsLoading = Notifications.Count == 0 || _lastLoadedFilter != StatusFilter;
        ErrorMessage = null;
        StatusMessage = ShellText(nameof(StatusMessage), () => "Loading notifications...");

        try
        {
            if (reset) { _nextCursor = null; _pageCursors.Clear(); }
            // These requests are independent in the WebUI. The inbox is the
            // only page-critical request; an older server or a temporary
            // preferences/count failure must not replace a valid notification
            // list with the full-page error state.
            var inboxTask = _notificationsApi.GetNotificationsAsync(StatusFilter, _nextCursor, limit: 25, ct);
            if (reset) _ = LoadOptionalAsync(generation, ct);
            var inbox = await inboxTask;
            ct.ThrowIfCancellationRequested();
            if (generation != Volatile.Read(ref _loadGeneration) || !IsCurrentContext) return;

            if (!string.IsNullOrWhiteSpace(inbox.NextCursor) && !_pageCursors.Add(inbox.NextCursor))
            {
                HasMore = false;
                throw new InvalidDataException("Notification cursor repeated. Reload notifications.");
            }

            _updatingInbox = true;
            try
            {
                if (reset) Notifications.Clear();
                foreach (var notification in inbox.Notifications)
                {
                    if (Notifications.Any(existing => existing.Id == notification.Id)) continue;
                    // Keep delayed read events deduplicated across reloads, but allow retries of failed writes.
                    if (notification.IsUnread) _readNotificationIds.Remove(notification.Id);
                    Notifications.Add(notification);
                }
            }
            finally { _updatingInbox = false; OnPropertyChanged(nameof(InboxSections)); }

            _nextCursor = inbox.NextCursor;
            HasMore = !string.IsNullOrWhiteSpace(_nextCursor);
            IsEmpty = Notifications.Count == 0;
            StatusMessage = "";
            if (reset)
            {
                _lastLoadedAt = DateTime.UtcNow;
                _lastLoadedFilter = StatusFilter;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || !IsCurrentContext)
        {
        }
        catch (Exception ex)
        {
            if (generation != Volatile.Read(ref _loadGeneration) || !IsCurrentContext) return;
            ErrorMessage = ShellText(nameof(ErrorMessage), () => $"Failed to load notifications: {ShellProblem(ex, ex.Message)}");
            StatusMessage = "";
        }
        finally
        {
            if (generation == Volatile.Read(ref _loadGeneration))
            {
                IsLoading = false;
                _loadInProgress = false;
                IsLoadingMore = false;
            }
        }
    }

    private Task LoadOptionalAsync(long generation, CancellationToken ct)
        => Task.WhenAll(LoadUnreadAsync(generation, ct), LoadPreferencesAsync(generation, ct));

    private async Task LoadUnreadAsync(long generation, CancellationToken ct)
    {
        try
        {
            var count = await TryLoadUnreadCountAsync(ct);
            if (!ct.IsCancellationRequested && generation == Volatile.Read(ref _loadGeneration) && IsCurrentContext && count.HasValue)
                UnreadCount = count.Value;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || !IsCurrentContext) { }
    }

    private async Task LoadPreferencesAsync(long generation, CancellationToken ct)
    {
        IsLoadingPreferences = true;
        try
        {
            var preferencesResult = await TryLoadPreferencesAsync(ct);
            if (ct.IsCancellationRequested || generation != Volatile.Read(ref _loadGeneration) || !IsCurrentContext) return;
            if (preferencesResult.Value != null)
            {
                Preferences = preferencesResult.Value;
                PreferencesErrorMessage = null;
                HasLoadedPreferences = true;
            }
            else PreferencesErrorMessage = preferencesResult.Error;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || !IsCurrentContext) { }
        finally { if (generation == Volatile.Read(ref _loadGeneration)) IsLoadingPreferences = false; }
    }

    public void CancelPendingLoad()
    {
        _readNotificationIds.Clear();
        _mutationLifetime?.Cancel(); _mutationLifetime?.Dispose(); _mutationLifetime = null;
        SelectionErrorMessage = null;
        IsMarkingSelectedRead = IsMutingSelectedSeries = false; SetInboxSelecting(false);
        Interlocked.Increment(ref _loadGeneration);
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = null;
        _loadInProgress = false;
        IsLoading = false;
        IsLoadingMore = false;
        IsLoadingPreferences = false;
    }

    private async Task<int?> TryLoadUnreadCountAsync(CancellationToken ct = default)
    {
        try { return await _notificationsApi.GetUnreadCountAsync(ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return null; }
    }

    private async Task<(NotificationPreferences? Value, string? Error)> TryLoadPreferencesAsync(CancellationToken ct = default)
    {
        try { return (await _notificationsApi.GetPreferencesAsync(ct), null); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { return (null, $"Couldn't load preferences: {ex.Message}"); }
    }

    [RelayCommand]
    private async Task RetryPreferencesAsync()
    {
        var context = _inboxContext;
        if (!IsCurrentContext) return;
        var result = await TryLoadPreferencesAsync();
        if (context != _notificationsApi.RequestContext) return;
        if (result.Value != null)
        {
            Preferences = result.Value;
            PreferencesErrorMessage = null;
            HasLoadedPreferences = true;
        }
        else
        {
            PreferencesErrorMessage = result.Error;
        }
    }

    [RelayCommand]
    private async Task MarkReadAsync(AppNotification? notification)
    {
        if (notification == null || !notification.IsUnread || !IsCurrentContext) return;
        var context = _inboxContext;

        try
        {
            var index = Notifications.IndexOf(notification);
            _readNotificationIds.Add(notification.Id);
            notification.ReadAt = DateTimeOffset.UtcNow.ToString("O");
            UnreadCount = Math.Max(0, UnreadCount - 1);
            if (StatusFilter == "unread") Notifications.Remove(notification);
            else if (index >= 0)
            {
                Notifications.RemoveAt(index);
                Notifications.Insert(index, notification);
            }
            IsEmpty = Notifications.Count == 0;
            await _notificationsApi.MarkReadAsync(context!.Value, notification.Id);
        }
        catch (Exception ex)
        {
            // Reconcile optimistic read/count state but retain the mutation failure.
            if (context != _notificationsApi.RequestContext) return;
            _lastLoadedAt = DateTime.MinValue;
            await LoadPageAsync(reset: true);
            ErrorMessage = ShellText(nameof(ErrorMessage), () => $"{AppStrings.Get("web.notifications.queries.markReadFailed", fallback: "Failed to mark notification read")}: {ShellProblem(ex, ex.Message)}");
        }
    }

    [RelayCommand]
    private async Task MarkAllReadAsync()
    {
        if (!CanMarkAllRead) return;
        var context = _inboxContext;
        IsMarkingAllRead = true;
        try
        {
            await _notificationsApi.MarkAllReadAsync();
            if (context != _notificationsApi.RequestContext) return;
            // V2 marks only through the observed cutoff. New arrivals remain unread.
            _lastLoadedAt = DateTime.MinValue;
            await LoadPageAsync(reset: true);
        }
        catch (Exception ex)
        {
            if (context != _notificationsApi.RequestContext) return;
            ErrorMessage = ShellText(nameof(ErrorMessage), () => $"{AppStrings.Get("web.notifications.queries.markAllReadFailed", fallback: "Failed to mark notifications read")}: {ShellProblem(ex, ex.Message)}");
            _lastLoadedAt = DateTime.MinValue;
        }
        finally { IsMarkingAllRead = false; }
    }

    [RelayCommand]
    private async Task SavePreferencesAsync()
    {
        if (!IsCurrentContext) return;
        var version = Interlocked.Increment(ref _preferencesSaveVersion);
        var context = _inboxContext;
        var requested = ClonePreferences(Preferences);
        try
        {
            PreferencesErrorMessage = null;
            var saved = await _notificationsApi.UpdatePreferencesAsync(requested);
            if (version == Volatile.Read(ref _preferencesSaveVersion) && context == _notificationsApi.RequestContext)
            {
                Preferences = saved;
                StatusMessage = ShellText(nameof(StatusMessage), () => "Notification preferences saved.");
            }
        }
        catch (Exception ex)
        {
            if (version != Volatile.Read(ref _preferencesSaveVersion) || context != _notificationsApi.RequestContext) return;

            PreferencesErrorMessage = ShellText(nameof(PreferencesErrorMessage), () => $"{AppStrings.Get("web.notifications.queries.savePreferencesFailed", fallback: "Failed to save notification preferences")}: {ShellProblem(ex, ex.Message)}");
            try
            {
                // A previous overlapping mutation may already have reached the
                // server. Re-read the authoritative value rather than guessing
                // which optimistic switch state should be rolled back.
                var authoritative = await _notificationsApi.GetPreferencesAsync();
                if (version == Volatile.Read(ref _preferencesSaveVersion) && context == _notificationsApi.RequestContext)
                    Preferences = authoritative;
            }
            catch
            {
                // Keep the current controls visible and retain the actionable
                // failure message. A later page refresh will retry the query.
            }
        }
    }

    private static NotificationPreferences ClonePreferences(NotificationPreferences source) => new()
    {
        ProfileId = source.ProfileId,
        Enabled = source.Enabled,
        NotifyNextUp = source.NotifyNextUp,
    };
}

public partial class NotificationsViewModel
{
    private readonly Dictionary<string, (Func<string> Render, string Last)> _shellText = [];

    private string ShellText(string property, Func<string> render)
    {
        var text = render();
        _shellText[property] = (render, text);
        return text;
    }

    private static string ShellProblem(Exception exception, string english)
        => exception is ApiException problem ? ApiProblemText.Display(problem, english) : english;

    public void RefreshLocalizedText()
    {
        foreach (var (property, text) in _shellText.ToArray())
        {
            switch (property)
            {
                case nameof(ErrorMessage) when ErrorMessage == text.Last: ErrorMessage = ShellText(property, text.Render); break;
                case nameof(PreferencesErrorMessage) when PreferencesErrorMessage == text.Last: PreferencesErrorMessage = ShellText(property, text.Render); break;
                case nameof(StatusMessage) when StatusMessage == text.Last: StatusMessage = ShellText(property, text.Render); break;
                case nameof(SelectionErrorMessage) when SelectionErrorMessage == text.Last: SelectionErrorMessage = ShellText(property, text.Render); break;
                default: _shellText.Remove(property); break;
            }
        }
    }
}
