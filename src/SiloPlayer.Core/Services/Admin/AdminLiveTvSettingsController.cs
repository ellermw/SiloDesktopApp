using System.Globalization;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Admin;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>
/// The staged changes of Live › Settings. A null member is not edited. <see cref="RewindEdited"/> with a null
/// <see cref="RewindMinutes"/> turns rewind off; an empty or invalid text stays distinct from off.
/// </summary>
public sealed record AdminLiveTvSettingsEdits
{
    public const int DefaultRewindMinutes = 30;
    public const int MaxRewindMinutes = 60;

    public bool? Enabled { get; init; }
    public bool? LiveEnabled { get; init; }
    public bool? ShowSourceGroups { get; init; }
    public string? AccessMode { get; init; }
    public string? TieBreak { get; init; }
    public bool RewindEdited { get; init; }
    public string? RewindMinutes { get; init; }

    public int Count => (Enabled != null ? 1 : 0) + (LiveEnabled != null ? 1 : 0) + (ShowSourceGroups != null ? 1 : 0)
        + (AccessMode != null ? 1 : 0) + (TieBreak != null ? 1 : 0) + (RewindEdited ? 1 : 0);

    public bool InvalidMinutes => RewindEdited && RewindMinutes != null && ParseMinutes(RewindMinutes) == null;

    /// <summary>A whole number from 1 to 60, or null.</summary>
    public static int? ParseMinutes(string text) =>
        double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
        && value == Math.Floor(value) && value >= 1 && value <= MaxRewindMinutes ? (int)value : null;

    /// <summary>The official <c>draftOn</c>: a field set back to its stored value is no longer an edit.</summary>
    public AdminLiveTvSettingsEdits Against(AdminLiveTvSettings saved)
    {
        var edits = this with
        {
            Enabled = Enabled == saved.Enabled ? null : Enabled,
            LiveEnabled = LiveEnabled == saved.LiveEnabled ? null : LiveEnabled,
            ShowSourceGroups = ShowSourceGroups == (saved.ShowSourceGroups ?? true) ? null : ShowSourceGroups,
            TieBreak = TieBreak == (saved.LiveTieBreak ?? AdminLiveTvSettings.FewestViewers) ? null : TieBreak,
            AccessMode = AccessMode == (saved.AccessMode ?? AdminLiveTvSettings.Everyone) ? null : AccessMode,
        };
        if (edits.RewindEdited && (edits.RewindMinutes == null
                ? saved.TimeshiftWindowSeconds == 0
                : ParseMinutes(edits.RewindMinutes) is { } minutes && minutes * 60 == saved.TimeshiftWindowSeconds))
            edits = edits with { RewindEdited = false, RewindMinutes = null };
        return edits;
    }

    /// <summary>Only the changed members, with rewind minutes as seconds.</summary>
    public Dictionary<string, object?> ToPatch()
    {
        var patch = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (Enabled is { } enabled) patch["enabled"] = enabled;
        if (LiveEnabled is { } live) patch["live_enabled"] = live;
        if (ShowSourceGroups is { } groups) patch["show_source_groups"] = groups;
        if (AccessMode != null) patch["access_mode"] = AccessMode;
        if (TieBreak != null) patch["live_tie_break"] = TieBreak;
        if (RewindEdited) patch["timeshift_window_seconds"] = RewindMinutes == null ? 0 : (ParseMinutes(RewindMinutes) ?? throw new InvalidOperationException("Invalid rewind duration.")) * 60;
        return patch;
    }
}

public enum AdminLiveTvCountState { Counting, Failed, Ready }

/// <summary>What restricting Live would do, read when the question is asked.</summary>
public sealed record AdminLiveTvRestrictCounts(AdminLiveTvCountState State, int Total = 0, int Accounts = 0, int Administrators = 0)
{
    public int Lost => Total - Accounts - Administrators;
    public IReadOnlyList<string> EnabledAccounts { get; init; } = [];
}

public sealed record AdminLiveTvSettingsState
{
    public MonitorAuthorityLease? Owner { get; init; }
    /// <summary>The newest settings read.</summary>
    public AdminLiveTvSettingsRead? Latest { get; init; }
    /// <summary>The record the staged edits were made against; a background read must not move the validator under them.</summary>
    public AdminLiveTvSettingsRead? Base { get; init; }
    public AdminLiveTvSettingsEdits Edits { get; init; } = new();
    public bool LoadFailed { get; init; }
    public bool Unsupported { get; init; }
    internal bool UnsupportedPending { get; init; }
    public bool Saving { get; init; }
    /// <summary>The "updated elsewhere" line: the edits were put on the newer settings.</summary>
    public bool Reloaded { get; init; }
    public string? ReloadError { get; init; }
    public string? Error { get; init; }
    public AdminLiveTvRestrictCounts? Counts { get; init; }
    /// <summary>The administrator's default buffer; null until it is read.</summary>
    public int? BufferSeconds { get; init; }
    public string? BufferETag { get; init; }
    public bool BufferLoading { get; init; }
    public bool BufferLoadFailed { get; init; }
    public bool BufferSaving { get; init; }
    public bool Busy => Saving || BufferSaving;
    public AdminLiveTvStreams? Streams { get; init; }
    public IReadOnlyList<AdminLiveTvSource>? Sources { get; init; }

    public AdminLiveTvSettingsRead? Shown => Base ?? Latest;
    public bool Loading => Latest == null && !LoadFailed && !Unsupported;
    /// <summary>Live channels are on by the stored settings; only then is what plays now read.</summary>
    public bool LiveOn => Latest?.Settings is { Enabled: true, LiveEnabled: true };
    public int Changes => Edits.Count;
    public bool Timeshifting => Edits.RewindEdited ? Edits.RewindMinutes != null : Shown?.Settings.TimeshiftWindowSeconds > 0;
    public bool RewindSwitchDirty => Shown != null && Timeshifting != Shown.Settings.TimeshiftWindowSeconds > 0;
    public string MinutesText => Edits.RewindMinutes
        ?? (((Shown?.Settings.TimeshiftWindowSeconds ?? 0) + 59) / 60).ToString(CultureInfo.InvariantCulture);
    public bool CanSave => Owner?.IsCurrent == true && !Saving && ReloadError == null && !Edits.InvalidMinutes && Changes > 0 && Base != null;
    /// <summary>Choosing Restricted asks first.</summary>
    public bool NeedsConfirmation => Edits.AccessMode == AdminLiveTvSettings.Restricted;
}

public sealed record AdminLiveTvSettingsNotice(string Text, bool Error);

/// <summary>The last settings read of this authority, so a page opened again draws at once (the official query cache).</summary>
public sealed class AdminLiveTvSettingsCache(TimeProvider? time = null)
{
    private static readonly TimeSpan KeepFor = TimeSpan.FromMinutes(5);
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly object _gate = new();
    private long _epoch;
    private long _at;
    private AdminLiveTvSettingsRead? _read;

    public AdminLiveTvSettingsRead? Get(long epoch)
    {
        lock (_gate) return _read != null && _epoch == epoch && _time.GetElapsedTime(_at) < KeepFor ? _read : null;
    }

    public void Set(long epoch, AdminLiveTvSettingsRead read)
    {
        lock (_gate) (_epoch, _read, _at) = (epoch, read, _time.GetTimestamp());
    }
}

/// <summary>Page-owned reads and writes of Live › Settings under the current acting-admin lease.</summary>
public sealed class AdminLiveTvSettingsController : IDisposable
{
    public const string BufferKey = "defaults.tv.live_buffer_seconds";
    private static readonly string[] BufferKeys = [BufferKey];
    /// <summary>The official refetch intervals: settings while Live is not fully on, the preview lists, and a retry after a failure.</summary>
    public static readonly TimeSpan SettingsEvery = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan PreviewEvery = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan RetryEvery = TimeSpan.FromSeconds(60);

    private readonly AdminLiveTvSettingsApi _api;
    private readonly AdminServerSettingsApi _settings;
    private readonly AdminLiveTvSettingsCache _cache;
    private readonly TimeProvider _time;
    private readonly Action? _viewerChanged;
    private readonly Action? _lineupChanged;
    private readonly Action? _sourcesChanged;
    private readonly AdminTvAvailability? _availability;
    private readonly AdminLiveViewersStore? _liveViewers;
    private readonly AdminAuthorityLifetime _lifetime;
    private readonly object _gate = new();
    private AdminLiveTvSettingsState _state = new();
    private bool _disposed;
    private long _generation;
    private long _countRead;
    private long? _settingsReadAt;
    private long? _previewReadAt;
    private TimeSpan _previewWait = PreviewEvery;
    private bool _previewStopped;
    private Task? _settingsFlight;
    private Task? _previewFlight;

    /// <param name="viewerChanged">The viewer's own Live answer is stale after a change of access, rewind or the default buffer.</param>
    public AdminLiveTvSettingsController(AdminLiveTvSettingsApi api, AdminServerSettingsApi settings, AdminLiveTvSettingsCache cache,
        AdminMonitorAuthority authority, Action? viewerChanged = null, TimeProvider? time = null,
        Action? lineupChanged = null, AdminTvAvailability? availability = null, Action? sourcesChanged = null,
        AdminLiveViewersStore? liveViewers = null)
    {
        _api = api;
        _settings = settings;
        _cache = cache;
        _viewerChanged = viewerChanged;
        _lineupChanged = lineupChanged;
        _sourcesChanged = sourcesChanged;
        _availability = availability;
        _liveViewers = liveViewers;
        _time = time ?? TimeProvider.System;
        _lifetime = new(authority);
        _lifetime.Retired += Clear;
    }

    public event Action? Changed;
    public event Action<AdminLiveTvSettingsNotice>? Notice;
    public AdminLiveTvSettingsState State { get { lock (_gate) return _state; } }

    public async Task OpenAsync()
    {
        MonitorAuthorityLease owner;
        try { owner = _lifetime.Open(); }
        catch (OperationCanceledException) { Clear(); return; }
        var cached = _cache.Get(owner.Epoch);
        lock (_gate) _state = new() { Owner = owner, Latest = cached };
        Changed?.Invoke();
        await Task.WhenAll(ReadBufferAsync(owner), LoadAsync(owner)).ConfigureAwait(false);
    }

    // What plays now is read only once the settings say that live channels are on.
    private async Task LoadAsync(MonitorAuthorityLease owner)
    {
        await ReadSettingsAsync(owner).ConfigureAwait(false);
        await ReadPreviewAsync(owner).ConfigureAwait(false);
    }

    /// <summary>Called while the page is shown. Reads what is due at the official intervals; nothing is read while it is not.</summary>
    public Task TickAsync()
    {
        var state = State;
        if (state.Owner is not { IsCurrent: true } owner || state.Unsupported) return Task.CompletedTask;
        if (state.LiveOn) return ReadPreviewAsync(owner, onlyIfDue: true);
        return _settingsReadAt is not { } at || _time.GetElapsedTime(at) >= SettingsEvery
            ? ReadSettingsAsync(owner) : Task.CompletedTask;
    }

    /// <summary>The "Try again" of a first load that failed.</summary>
    public Task RetryLoadAsync()
    {
        if (!Begin(state => state.LoadFailed, state => state with { LoadFailed = false }, out var before)) return Task.CompletedTask;
        var owner = before.Owner!;
        return Task.WhenAll(LoadAsync(owner), before.BufferSeconds == null ? ReadBufferAsync(owner) : Task.CompletedTask);
    }

    public void SetEnabled(bool value) => Stage(edits => edits with { Enabled = value });
    public void SetLiveEnabled(bool value) => Stage(edits => edits with { LiveEnabled = value });
    public void SetShowSourceGroups(bool value) => Stage(edits => edits with { ShowSourceGroups = value });
    public void SetAccessMode(string value) => Stage(edits => edits with { AccessMode = value });
    public void SetTieBreak(string value) => Stage(edits => edits with { TieBreak = value });
    public void SetMinutes(string text) => Stage(edits => edits with { RewindEdited = true, RewindMinutes = text });

    /// <summary>Turning rewind on from off stages 30 minutes; turning it on again over a stored value drops the edit.</summary>
    public void SetTimeshift(bool on)
    {
        var saved = State.Shown?.Settings.TimeshiftWindowSeconds ?? 0;
        Stage(edits => on
            ? edits with
            {
                RewindEdited = saved == 0,
                RewindMinutes = saved == 0 ? AdminLiveTvSettingsEdits.DefaultRewindMinutes.ToString(CultureInfo.InvariantCulture) : null,
            }
            : edits with { RewindEdited = true, RewindMinutes = null });
    }

    private void Stage(Func<AdminLiveTvSettingsEdits, AdminLiveTvSettingsEdits> change)
    {
        if (State.Owner is not { } owner) return;
        Update(owner, state =>
        {
            if (state.Saving || state.Shown is not { } shown) return state;
            var edits = change(state.Edits).Against(shown.Settings);
            return edits.Count == 0 ? Discarded(state) : state with { Base = shown, Edits = edits, Error = null };
        });
    }

    public void Discard()
    {
        if (State.Owner is not { } owner) return;
        Update(owner, state => state.Saving ? state : Discarded(state));
    }

    private static AdminLiveTvSettingsState Discarded(AdminLiveTvSettingsState state) => state with
    {
        Base = null, Edits = new(), Reloaded = false, ReloadError = null, Error = null,
    };

    /// <summary>Reads the allowance counts for the question. They change apart from the settings, so only the newest read may fill it.</summary>
    public async Task ReadCountsAsync()
    {
        var before = State;
        if (before.Owner is not { IsCurrent: true } owner) return;
        var request = Interlocked.Increment(ref _countRead);
        Update(owner, state => state with { Counts = new(AdminLiveTvCountState.Counting) });
        AdminLiveTvRestrictCounts counts;
        var settings = _api.ReadAsync(owner);
        try
        {
            var accounts = _api.EnabledAccountSnapshotAsync(owner);
            await Task.WhenAll(settings, accounts).ConfigureAwait(false);
            var enabled = accounts.Result;
            // These independent reads can straddle an account change. Only confirm a possible snapshot.
            counts = settings.Result.Settings.RestrictedAccess is { Accounts: >= 0 } access
                && access.Administrators >= enabled.Administrators
                && access.Administrators <= enabled.Administrators + enabled.UnknownRoles
                && access.Accounts <= enabled.Names.Count - access.Administrators
                ? new(AdminLiveTvCountState.Ready, enabled.Names.Count, access.Accounts, access.Administrators) { EnabledAccounts = enabled.Names }
                : new(AdminLiveTvCountState.Failed);
        }
        catch (Exception) { counts = new(AdminLiveTvCountState.Failed); }
        Update(owner, state =>
        {
            if (request != Interlocked.Read(ref _countRead)) return state;
            // A later successful settings GET also proves the route exists, without rebasing the draft.
            if (before.UnsupportedPending && settings.IsCompletedSuccessfully) state = state with { UnsupportedPending = false };
            return state with { Counts = counts };
        });
    }

    public async Task SaveAsync()
    {
        if (!Begin(state => state.CanSave, state => state with { Saving = true, Error = null, Reloaded = false }, out var before)) return;
        var owner = before.Owner!;
        var edits = before.Edits;
        try
        {
            var saved = await _api.PatchAsync(owner, before.Base!.ETag, edits.ToPatch()).ConfigureAwait(false);
            if (!Adopt(owner, before.Base.Settings, saved, state => Discarded(state))) return;
            if (edits.Enabled != null)
                Announce(owner, AdminLiveTvSettingsText.T(saved.Settings.Enabled ? "settings.turnedOn" : "settings.turnedOff",
                    ("label", AdminLiveTvSettingsText.Label)));
            if (edits.AccessMode != null)
                Announce(owner, AdminLiveTvSettingsText.T(saved.Settings.AccessMode == AdminLiveTvSettings.Restricted
                    ? "access.settings.restricted" : "access.settings.everyone", ("label", AdminLiveTvSettingsText.Label)));
            if (edits.Enabled == null && edits.AccessMode == null)
                Announce(owner, AdminLiveTvSettingsText.T("settings.saved", ("label", AdminLiveTvSettingsText.Label)));
            // The save is over: the form and the way out do not wait for what plays now.
            _ = ReadPreviewAsync(owner);
        }
        catch (ApiException error) when (error.StatusCode == 412)
        {
            await ReconcileCoreAsync(owner).ConfigureAwait(false);
        }
        catch (AdminSettingsOutcomeUnknownException error)
        {
            Update(owner, state => state with { Error = error.Message });
            await ReconcileCoreAsync(owner).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            Update(owner, state => state with { Error = ApiProblemText.Failure(error, AdminLiveTvSettingsText.T("settings.saveFailed")) });
        }
        finally { Update(owner, state => state with { Saving = false }); }
    }

    /// <summary>"Try again" after the read that follows a conflict failed.</summary>
    public async Task ReconcileAsync()
    {
        if (!Begin(state => !state.Saving && state.ReloadError != null && state.Base != null, state => state with { Saving = true }, out var before)) return;
        var owner = before.Owner!;
        try { await ReconcileCoreAsync(owner).ConfigureAwait(false); }
        finally { Update(owner, state => state with { Saving = false }); }
    }

    // The staged edits survive a conflict. Untouched fields follow the new record.
    private async Task ReconcileCoreAsync(MonitorAuthorityLease owner)
    {
        Update(owner, state => state with { ReloadError = null });
        try
        {
            var latest = await _api.ReadAsync(owner).ConfigureAwait(false);
            var previous = State.Base?.Settings ?? latest.Settings;
            Adopt(owner, previous, latest, state =>
            {
                var edits = state.Edits.Against(latest.Settings);
                return edits.Count == 0 ? Discarded(state) : state with { Base = latest, Edits = edits, Reloaded = true };
            });
        }
        catch (Exception error)
        {
            Update(owner, state => state with
            {
                UnsupportedPending = state.UnsupportedPending || error is ApiException { StatusCode: 404 or 405 or 501 },
                ReloadError = ApiProblemText.Failure(error, AdminLiveTvSettingsText.T("access.settings.reloadFailed")),
            });
        }
    }

    private bool Adopt(MonitorAuthorityLease owner, AdminLiveTvSettings previous, AdminLiveTvSettingsRead next,
        Func<AdminLiveTvSettingsState, AdminLiveTvSettingsState> then)
    {
        // A background read started before this answer cannot replace its validator.
        if (!Update(owner, state =>
        {
            ++_generation;
            _settingsReadAt = _time.GetTimestamp();
            return then(WithLatestLocked(owner, state, next));
        }) || !owner.IsCurrent) return false;
        var now = next.Settings;
        if (previous.Enabled != now.Enabled || previous.LiveEnabled != now.LiveEnabled)
        {
            _liveViewers?.SettingsAdopted(owner, now.Enabled && now.LiveEnabled);
            _sourcesChanged?.Invoke();
        }
        if ((previous.ShowSourceGroups ?? true) != (now.ShowSourceGroups ?? true)) _lineupChanged?.Invoke();
        if (previous.AccessMode != now.AccessMode || previous.Enabled != now.Enabled || previous.LiveEnabled != now.LiveEnabled
            || previous.TimeshiftWindowSeconds != now.TimeshiftWindowSeconds)
            _viewerChanged?.Invoke();
        return true;
    }

    private AdminLiveTvSettingsState WithLatestLocked(MonitorAuthorityLease owner, AdminLiveTvSettingsState state, AdminLiveTvSettingsRead read)
    {
        _cache.Set(owner.Epoch, read);
        var next = state with { Latest = read, LoadFailed = false, Unsupported = false, UnsupportedPending = false };
        return next.LiveOn ? next : next with { Streams = null };
    }

    private Task ReadSettingsAsync(MonitorAuthorityLease owner)
    {
        TaskCompletionSource flight;
        long generation;
        lock (_gate)
        {
            if (!IsCurrentLocked(owner)) return Task.CompletedTask;
            if (_settingsFlight is { IsCompleted: false } running) return running;
            generation = _generation;
            flight = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _settingsFlight = flight.Task;
        }
        _ = RunAsync();
        return flight.Task;

        async Task RunAsync()
        {
            AdminLiveTvSettingsRead? read = null;
            var unsupported = false;
            try { read = await _api.ReadAsync(owner).ConfigureAwait(false); }
            catch (Exception error) { unsupported = error is ApiException { StatusCode: 404 or 405 or 501 }; }
            try
            {
                Update(owner, state =>
                {
                    if (generation != _generation) return state;
                    _settingsReadAt = _time.GetTimestamp();
                    if (read != null) return WithLatestLocked(owner, state, read);
                    if (!unsupported) return state.Latest == null ? state with { LoadFailed = true } : state;
                    return state with { UnsupportedPending = true, Error = AdminLiveTvSettingsText.T("access.settings.reloadFailed") };
                });
            }
            finally { flight.TrySetResult(); }
        }
    }

    // What ties now. Nothing is read, and nobody is watching, while live channels are off.
    private Task ReadPreviewAsync(MonitorAuthorityLease owner, bool onlyIfDue = false)
    {
        TaskCompletionSource flight;
        lock (_gate)
        {
            if (!IsCurrentLocked(owner) || !_state.LiveOn) return Task.CompletedTask;
            if (onlyIfDue && (_previewStopped || _previewReadAt is { } at && _time.GetElapsedTime(at) < _previewWait))
                return Task.CompletedTask;
            if (_previewFlight is { IsCompleted: false } running) return running;
            flight = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _previewFlight = flight.Task;
            _previewReadAt = _time.GetTimestamp();
        }
        _ = RunAsync();
        return flight.Task;

        async Task RunAsync()
        {
            var sources = _api.SourcesAsync(owner);
            var streams = _api.StreamsAsync(owner);
            var failed = false;
            var missing = false;
            try
            {
                var list = await sources.ConfigureAwait(false);
                Update(owner, state => ReferenceEquals(_previewFlight, flight.Task) ? state with { Sources = list } : state);
            }
            catch (Exception error) { Note(error); }
            try
            {
                var now = await streams.ConfigureAwait(false);
                Update(owner, state => ReferenceEquals(_previewFlight, flight.Task) ? state with { Streams = now } : state);
            }
            catch (Exception error) { Note(error); }
            lock (_gate)
            {
                if (IsCurrentLocked(owner) && ReferenceEquals(_previewFlight, flight.Task))
                {
                    // A build without live channels is not asked again.
                    _previewStopped = missing;
                    _previewWait = failed ? RetryEvery : PreviewEvery;
                    _previewReadAt = _time.GetTimestamp();
                }
            }
            flight.TrySetResult();

            void Note(Exception error)
            {
                failed = true;
                missing |= error is ApiException { StatusCode: 404 or 405 or 501 };
            }
        }
    }

    public Task RetryBufferAsync() => State is { Owner: { } owner, BufferLoadFailed: true, BufferSaving: false }
        ? ReadBufferAsync(owner) : Task.CompletedTask;

    private async Task ReadBufferAsync(MonitorAuthorityLease owner)
    {
        if (!Begin(state => ReferenceEquals(state.Owner, owner) && !state.BufferLoading,
            state => state with { BufferLoading = true, BufferLoadFailed = false }, out _)) return;
        try
        {
            var read = await _settings.GetEffectiveAsync(owner, BufferKeys, []).ConfigureAwait(false);
            Update(owner, state => state with { BufferSeconds = BufferValue(read.Values), BufferETag = read.ETag, BufferLoading = false });
        }
        catch (Exception)
        {
            Update(owner, state => state with { BufferLoading = false, BufferLoadFailed = true });
        }
    }

    /// <summary>The stored default, or the contract's Automatic when none is set or the stored text is not a number.</summary>
    internal static int BufferValue(IReadOnlyDictionary<string, string> values) =>
        values.TryGetValue(BufferKey, out var text) && int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds)
        && seconds >= 0 ? seconds : 0;

    /// <summary>A general server setting: saved as soon as it changes, apart from the save bar.</summary>
    public async Task SetBufferAsync(int seconds)
    {
        if (!Begin(state => !state.BufferSaving && !state.BufferLoading && state.BufferETag != null && state.BufferSeconds != seconds,
            state => state with { BufferSaving = true, BufferLoadFailed = false }, out var before)) return;
        var owner = before.Owner!;
        try
        {
            var saved = await _settings.PutAsync(owner, new Dictionary<string, string> { [BufferKey] = seconds.ToString(CultureInfo.InvariantCulture) },
                before.BufferETag!, BufferKeys, []).ConfigureAwait(false);
            if (!Update(owner, state => state with
            {
                BufferSeconds = saved.Values.ContainsKey(BufferKey) ? BufferValue(saved.Values) : seconds, BufferETag = saved.ETag,
            })) return;
            Announce(owner, AdminLiveTvSettingsText.T("web.home.preferences.adminSaved"));
            _viewerChanged?.Invoke();
        }
        catch (Exception error)
        {
            Announce(owner, error is AdminSettingsConflictException or AdminSettingsOutcomeUnknownException
                ? error.Message : AdminLiveTvSettingsText.T("web.admin.settings.hooks.settings.updateOneFailed"), error: true);
            await ReadBufferAsync(owner).ConfigureAwait(false);
        }
        finally { Update(owner, state => state with { BufferSaving = false }); }
    }

    private bool Begin(Func<AdminLiveTvSettingsState, bool> allowed, Func<AdminLiveTvSettingsState, AdminLiveTvSettingsState> change,
        out AdminLiveTvSettingsState before)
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

    private bool Update(MonitorAuthorityLease owner, Func<AdminLiveTvSettingsState, AdminLiveTvSettingsState> change)
    {
        bool reportUnsupported;
        lock (_gate)
        {
            if (!IsCurrentLocked(owner)) return false;
            var next = change(_state);
            if (ReferenceEquals(next, _state)) return true;
            // A shell redirect must not discard a cached draft or interrupt either write.
            reportUnsupported = next.UnsupportedPending && !next.Busy && next.Changes == 0;
            if (reportUnsupported)
                next = next with { UnsupportedPending = false, Unsupported = true, Latest = null, Streams = null, Error = null };
            if (_state.LiveOn && !next.LiveOn)
            {
                // Retire the flight itself: even a quick re-enable must start a fresh preview.
                _previewFlight = null;
                _previewReadAt = null;
                _previewStopped = false;
            }
            _state = next;
        }
        Changed?.Invoke();
        if (reportUnsupported) _availability?.ReportUnsupported(owner);
        return true;
    }

    private bool IsCurrentLocked(MonitorAuthorityLease owner) => !_disposed && ReferenceEquals(_state.Owner, owner) && owner.IsCurrent;

    private void Announce(MonitorAuthorityLease owner, string text, bool error = false)
    {
        bool current;
        lock (_gate) current = IsCurrentLocked(owner);
        if (current) Notice?.Invoke(new(text, error));
    }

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
