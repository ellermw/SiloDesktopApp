using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Admin;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>Whether the current server answers the issue settings endpoint.</summary>
public sealed class AdminIssueSettingsAvailability(AdminIssuesApi api, AdminMonitorAuthority authority)
{
    private readonly object _gate = new();
    private long _epoch;
    private long _revision;
    private bool? _supported;

    public event Action? Changed;

    public bool? Current
    {
        get { lock (_gate) return _epoch == authority.Epoch && authority.IsAvailable ? _supported : null; }
    }

    public async Task ProbeAsync(MonitorAuthorityLease owner)
    {
        if (Current != null) return;
        try { await ReadAsync(owner).ConfigureAwait(false); }
        catch (Exception) { } // The page presents errors on its own settings read.
    }

    internal async Task<AdminIssueSettings> ReadAsync(MonitorAuthorityLease owner)
    {
        long revision;
        lock (_gate) revision = ++_revision;
        try
        {
            var result = await api.GetSettingsAsync(owner).ConfigureAwait(false);
            Publish(owner, revision, true);
            return result;
        }
        catch (Exception error) when (owner.IsCurrent)
        {
            Publish(owner, revision, error is not ApiException { StatusCode: 404 or 501 });
            throw;
        }
    }

    private void Publish(MonitorAuthorityLease owner, long revision, bool available)
    {
        lock (_gate)
        {
            if (!owner.IsCurrent || revision != _revision || (_epoch == owner.Epoch && _supported == available)) return;
            _epoch = owner.Epoch;
            _supported = available;
        }
        Changed?.Invoke();
    }
}

public sealed record AdminIssueSettingsDraft(bool Enabled, string Destination)
{
    internal static AdminIssueSettingsDraft From(AdminIssueSettings settings) =>
        new(settings.Enabled, settings.ActiveTrackerConnectionId ?? "");
}

public sealed record AdminIssueSettingsState
{
    public MonitorAuthorityLease? Owner { get; init; }
    public AdminIssueSettings? Settings { get; init; }
    internal AdminIssueSettings? LatestSettings { get; init; }
    public AdminIssueSettingsDraft? Draft { get; init; }
    public IReadOnlyList<AdminIssueTrackerConnection> Trackers { get; init; } = [];
    public IReadOnlyList<AdminIssueTrackerKind> Kinds { get; init; } = [];
    public bool SettingsLoading { get; init; }
    public bool SettingsFailed { get; init; }
    public bool TrackersLoading { get; init; }
    public bool TrackersFailed { get; init; }
    public bool KindsLoading { get; init; }
    public bool KindsFailed { get; init; }
    public bool Unsupported { get; init; }
    public bool Saving { get; init; }
    public bool Testing { get; init; }
    public bool Deleting { get; init; }
    public bool Conflict { get; init; }
    public bool EnabledDirty => Settings != null && Draft!.Enabled != Settings.Enabled;
    public bool DestinationDirty => Settings != null && Draft!.Destination != (Settings.ActiveTrackerConnectionId ?? "");
    public int Changes => (EnabledDirty ? 1 : 0) + (DestinationDirty ? 1 : 0);
    public bool Busy => Saving || Testing || Deleting;
    public bool CanOpenTrackerEditor => Owner?.IsCurrent == true && !Busy && !Unsupported &&
        !SettingsLoading && !KindsLoading && !KindsFailed;
    public bool CanSave => Owner?.IsCurrent == true && !Busy && !SettingsLoading && !SettingsFailed && !Conflict && Changes > 0 &&
        Draft is { } draft && (!DestinationDirty || draft.Destination == "" || Trackers.Any(row => row.Id == draft.Destination));
}

public sealed record AdminIssueSettingsNotice(string Text, bool Error);

/// <summary>Page-owned issue settings and tracker actions under the current acting-admin lease.</summary>
public sealed class AdminIssueSettingsController : IDisposable
{
    private readonly AdminIssuesApi _api;
    private readonly AdminIssueSettingsAvailability _availability;
    private readonly AdminIssueCountStore _counts;
    private readonly AdminAuthorityLifetime _lifetime;
    private readonly object _gate = new();
    private AdminIssueSettingsState _state = new();
    private bool _disposed;

    public AdminIssueSettingsController(AdminIssuesApi api, AdminIssueSettingsAvailability availability, AdminIssueCountStore counts, AdminMonitorAuthority authority)
    {
        _api = api;
        _availability = availability;
        _counts = counts;
        _lifetime = new(authority);
        _lifetime.Retired += Clear;
    }

    public event Action? Changed;
    public event Action<AdminIssueSettingsNotice>? Notice;
    public AdminIssueSettingsState State { get { lock (_gate) return _state; } }

    public async Task OpenAsync()
    {
        MonitorAuthorityLease owner;
        try { owner = _lifetime.Open(); }
        catch (OperationCanceledException) { Clear(); return; }
        lock (_gate)
            _state = new() { Owner = owner, SettingsLoading = true, TrackersLoading = true, KindsLoading = true };
        Changed?.Invoke();
        await Task.WhenAll(ReadSettingsAsync(owner, adopt: true), ReadTrackersAsync(owner), ReadKindsAsync(owner)).ConfigureAwait(false);
    }

    public void SetEnabled(bool enabled) => Edit(draft => draft with { Enabled = enabled });
    public void SetDestination(string destination) => Edit(draft => draft with { Destination = destination });

    private void Edit(Func<AdminIssueSettingsDraft, AdminIssueSettingsDraft> change)
    {
        if (State.Owner is not { } owner) return;
        Update(owner, state => !state.Saving && state.Draft is { } draft ? state with { Draft = change(draft) } : state);
    }

    public void Discard()
    {
        if (State.Owner is not { } owner) return;
        Update(owner, state => !state.Saving && state.Settings is { } saved
            ? Adopt(state, state.LatestSettings ?? saved) with { SettingsFailed = state.SettingsFailed } : state);
    }

    public Task ReloadAsync()
    {
        if (!Begin(state => !state.Busy && !state.SettingsLoading,
            state => state with { SettingsLoading = true }, out var before)) return Task.CompletedTask;
        return ReadSettingsAsync(before.Owner!, adopt: true);
    }

    public Task RetryTrackersAsync()
    {
        if (!Begin(state => state.TrackersFailed && !state.Busy && !state.TrackersLoading,
            state => state with { TrackersLoading = true }, out var before)) return Task.CompletedTask;
        return ReadTrackersAsync(before.Owner!);
    }

    public Task RetryKindsAsync()
    {
        if (!Begin(state => state.KindsFailed && !state.Busy && !state.KindsLoading,
            state => state with { KindsLoading = true, KindsFailed = false }, out var before)) return Task.CompletedTask;
        return ReadKindsAsync(before.Owner!);
    }

    public async Task RefreshConnectionsAsync(MonitorAuthorityLease owner)
    {
        if (!Begin(state => ReferenceEquals(owner, state.Owner) && !state.Busy && !state.SettingsLoading,
            state => state with { SettingsLoading = true }, out _)) return;
        await Task.WhenAll(ReadTrackersAsync(owner), ReadSettingsAsync(owner, adopt: false)).ConfigureAwait(false);
    }

    public async Task SaveAsync()
    {
        if (!Begin(state => state.CanSave, state => state with { Saving = true }, out var before)) return;
        var owner = before.Owner!;
        try
        {
            var draft = before.Draft!;
            var saved = await _api.UpdateSettingsAsync(owner, before.Settings!.ETag, new(draft.Enabled, draft.Destination)).ConfigureAwait(false);
            if (!Update(owner, state => Adopt(state, saved))) return;
            Announce(owner, Text("settings.saved"));
            _ = RefreshCountsAsync(owner);
        }
        catch (Exception error)
        {
            if (AdminIssuesApi.IsEditConflict(error))
                Update(owner, state => state with { Conflict = true });
            else
                Announce(owner, Describe(error, "settings.saveFailed"), error: true);
        }
        finally { Update(owner, state => state with { Saving = false }); }
    }

    public async Task TestAsync(string id, MonitorAuthorityLease? expectedOwner = null)
    {
        if (!Begin(state => CanUseTracker(state, id, expectedOwner), state => state with { Testing = true }, out var before)) return;
        var owner = before.Owner!;
        try
        {
            var result = await _api.TestTrackerConnectionAsync(owner, id).ConfigureAwait(false);
            Announce(owner, result.Ok ? Text("trackers.toast.testPassed")
                : string.IsNullOrEmpty(result.Message) ? Text("trackers.toast.testFailed")
                : Text("trackers.toast.testFailedReason", new { reason = result.Message }), error: !result.Ok);
        }
        catch (Exception error) { Announce(owner, Describe(error, "trackers.toast.testFailed"), error: true); }
        finally
        {
            if (IsCurrent(owner)) await ReadTrackersAsync(owner).ConfigureAwait(false);
            Update(owner, state => state with { Testing = false });
        }
    }

    public async Task<bool> DeleteAsync(AdminIssueTrackerConnection reviewed, MonitorAuthorityLease expectedOwner)
    {
        if (!Begin(state => CanUseTracker(state, reviewed.Id, expectedOwner), state => state with { Deleting = true }, out var before)) return false;
        var owner = before.Owner!;
        var deleted = false;
        var gone = false;
        try
        {
            await _api.DeleteTrackerConnectionAsync(owner, reviewed.Id, reviewed.ETag).ConfigureAwait(false);
            deleted = IsCurrent(owner);
            gone = true;
            Announce(owner, Text("trackers.toast.deleted"));
        }
        catch (Exception error)
        {
            gone = error is ApiException { StatusCode: 404 };
            Announce(owner, Describe(error, "trackers.toast.deleteFailed"), error: true);
        }
        finally
        {
            if (IsCurrent(owner))
                await Task.WhenAll(ReadTrackersAsync(owner), ReadSettingsAsync(owner, adopt: false,
                    deletedTrackerId: gone ? reviewed.Id : null)).ConfigureAwait(false);
            Update(owner, state => state with
            {
                Deleting = false,
                Trackers = gone && state.TrackersFailed ? state.Trackers.Where(row => row.Id != reviewed.Id).ToArray() : state.Trackers,
            });
        }
        return deleted;
    }

    private async Task ReadSettingsAsync(MonitorAuthorityLease owner, bool adopt, string? deletedTrackerId = null)
    {
        try
        {
            var settings = await _availability.ReadAsync(owner).ConfigureAwait(false);
            Update(owner, state =>
            {
                var wasClean = state.Changes == 0;
                state = ClearDeletedDestination(state, deletedTrackerId);
                if (adopt || wasClean || state.Changes == 0)
                    return ClearDeletedDestination(Adopt(state, settings), deletedTrackerId);
                var refreshed = state with { LatestSettings = settings, SettingsLoading = false, SettingsFailed = false };
                if (deletedTrackerId == null || state.Conflict) return refreshed;

                // Rebase only if the server settings are unchanged or the delete cleared their destination.
                var previous = AdminIssueSettingsDraft.From(state.Settings!);
                var current = AdminIssueSettingsDraft.From(settings);
                if (previous.Enabled != current.Enabled || (previous.Destination != current.Destination &&
                    !(previous.Destination == deletedTrackerId && current.Destination == "")))
                    return refreshed with { Conflict = true };
                return refreshed with { Settings = settings };
            });
        }
        catch (ApiException error) when (error.StatusCode is 404 or 501)
        {
            Update(owner, state => state with { Unsupported = true, Settings = null, LatestSettings = null, Draft = null, SettingsLoading = false });
        }
        catch (Exception)
        {
            Update(owner, state => ClearDeletedDestination(state, deletedTrackerId) with { SettingsLoading = false, SettingsFailed = true });
        }
    }

    private static AdminIssueSettingsState ClearDeletedDestination(AdminIssueSettingsState state, string? deletedTrackerId) =>
        deletedTrackerId != null && state.Draft is { } draft && draft.Destination == deletedTrackerId
            ? state with { Draft = draft with { Destination = "" } } : state;

    private async Task ReadTrackersAsync(MonitorAuthorityLease owner)
    {
        try
        {
            var rows = await _api.ListTrackerConnectionsAsync(owner).ConfigureAwait(false);
            Update(owner, state => state with { Trackers = rows, TrackersLoading = false, TrackersFailed = false });
        }
        catch (Exception)
        {
            Update(owner, state => state with { TrackersLoading = false, TrackersFailed = true });
        }
    }

    private async Task ReadKindsAsync(MonitorAuthorityLease owner)
    {
        try
        {
            var kinds = await _api.ListAvailableTrackersAsync(owner).ConfigureAwait(false);
            Update(owner, state => state with { Kinds = kinds, KindsLoading = false, KindsFailed = false });
        }
        catch (Exception) { Update(owner, state => state with { KindsLoading = false, KindsFailed = true }); }
    }

    private async Task RefreshCountsAsync(MonitorAuthorityLease owner)
    {
        try { await _counts.RefreshAfterWriteAsync(owner).ConfigureAwait(false); }
        catch (Exception) { } // A counts read cannot change the result of an accepted settings save.
    }

    private static AdminIssueSettingsState Adopt(AdminIssueSettingsState state, AdminIssueSettings settings) => state with
    {
        Settings = settings, LatestSettings = settings, Draft = AdminIssueSettingsDraft.From(settings), SettingsLoading = false,
        SettingsFailed = false, Conflict = false, Unsupported = false,
    };

    private static bool CanUseTracker(AdminIssueSettingsState state, string id, MonitorAuthorityLease? expectedOwner) =>
        !state.Busy && !state.SettingsLoading && !state.Unsupported &&
        (expectedOwner == null || ReferenceEquals(expectedOwner, state.Owner)) && state.Trackers.Any(row => row.Id == id);

    private bool Begin(Func<AdminIssueSettingsState, bool> allowed, Func<AdminIssueSettingsState, AdminIssueSettingsState> change, out AdminIssueSettingsState before)
    {
        lock (_gate)
        {
            before = _state;
            if (_disposed || before.Owner?.IsCurrent != true || !allowed(before)) return false;
            _state = change(before);
        }
        Changed?.Invoke();
        return true;
    }

    private bool Update(MonitorAuthorityLease owner, Func<AdminIssueSettingsState, AdminIssueSettingsState> change)
    {
        lock (_gate)
        {
            if (!IsCurrentLocked(owner)) return false;
            var next = change(_state);
            if (ReferenceEquals(next, _state)) return true;
            _state = next;
        }
        Changed?.Invoke();
        return true;
    }

    private bool IsCurrentLocked(MonitorAuthorityLease owner) => !_disposed && ReferenceEquals(_state.Owner, owner) && owner.IsCurrent;
    private bool IsCurrent(MonitorAuthorityLease owner) { lock (_gate) return IsCurrentLocked(owner); }

    private void Announce(MonitorAuthorityLease owner, string text, bool error = false)
    {
        if (IsCurrent(owner)) Notice?.Invoke(new(text, error));
    }

    private static string Text(string key, object? values = null) => AdminIssuesText.T("web.admin.issues." + key, values);

    private static string Describe(Exception error, string fallback) => error switch
    {
        ApiException api => ApiProblemText.Display(api),
        InvalidOperationException invalid when invalid.Message == Text("errors.reloadFirst") => invalid.Message,
        _ => Text(fallback),
    };

    private void Clear()
    {
        lock (_gate) _state = new();
        Changed?.Invoke();
    }

    public void Dispose()
    {
        lock (_gate) { _disposed = true; _state = new(); }
        _lifetime.Dispose();
    }
}
