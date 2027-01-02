using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Core.Services.Admin;

public sealed record AdminPlaybackSettingsState
{
    public MonitorAuthorityLease? Owner { get; init; }
    public bool Loading { get; init; }
    public bool Loaded { get; init; }
    public bool Saving { get; init; }
    public bool Conflict { get; init; }
    public bool OutcomeUnknown { get; init; }
    public bool SubtitleConflict { get; init; }
    public bool? SubtitleFallbackSupported { get; init; }
    public bool SubtitleFallbackNeedsReview { get; init; }
    public bool NeedsReview => Conflict || OutcomeUnknown || SubtitleConflict || SubtitleFallbackNeedsReview;
    public bool RestartRequired { get; init; }
    public string? Error { get; init; }
    public IReadOnlyDictionary<string, string> Values { get; init; } = new Dictionary<string, string>();
    public IReadOnlyDictionary<string, string> PersistedValues { get; init; } = new Dictionary<string, string>();
    public IReadOnlyCollection<string> DirtyKeys { get; init; } = [];
    public IReadOnlyCollection<string> ManagedByEnv { get; init; } = [];
    /// <summary>The same keys with the variable that sets each; drives the row notes.</summary>
    public AdminEnvManagedSettings EnvManaged { get; init; } = AdminEnvManagedSettings.None;
    public LoggingRestartKeys RestartKeys { get; init; } = new();
    public IReadOnlyDictionary<string, string> Errors { get; init; } = new Dictionary<string, string>();
    public override string ToString() => nameof(AdminPlaybackSettingsState);
}

/// <summary>Page-owned 38-key playback or separate five-key routing draft, sharing the existing strong-ETag store.</summary>
public sealed class AdminPlaybackSettingsController : IDisposable
{
    private readonly AdminServerSettingsApi _api;
    private readonly SettingsApi? _settings;
    private long _subtitleSupportSequence;
    private readonly AdminServerSettingsStore _store;
    private readonly AdminAuthorityLifetime _lifetime;
    private readonly object _gate = new();
    private AdminSettingsForm? _form;
    private AdminPlaybackSettingsState _state = new();
    private bool _disposed;
    // Capability-driven row visibility the page learns after the settings load. null is unknown (nothing read yet, or only failed reads): the rows render hidden, but no draft is dropped for it.
    // A failed read never overwrites what an earlier read established (official keeps the last good capabilities when a refetch fails).
    private bool? _supportsTrickplay, _detectionKinds;
    // Whether the last settings snapshot reported both the Continue Watching unit and its minutes.
    private bool _resumeUnitReported;
    public IReadOnlyList<string> Keys { get; }
    public AdminPlaybackSettingsController(AdminServerSettingsApi api, AdminServerSettingsStore store, AdminMonitorAuthority authority, bool routing)
        : this(api, store, authority, routing, null) { }

    public AdminPlaybackSettingsController(AdminServerSettingsApi api, AdminServerSettingsStore store, AdminMonitorAuthority authority, bool routing, SettingsApi? settings)
    {
        _settings = settings;
        _api = api; _store = store; _lifetime = new(authority); _lifetime.Retired += Clear;
        Keys = routing ? AdminPlaybackSettingsRules.RoutingKeys : AdminPlaybackSettingsRules.Keys;
    }
    public event Action? Changed;
    public AdminPlaybackSettingsState State { get { lock (_gate) return _state; } }
    public async Task OpenAsync()
    {
        MonitorAuthorityLease owner; try { _lifetime.Resume(); owner = _lifetime.Open(); } catch (OperationCanceledException) { Clear(); return; }
        lock (_gate) { _form?.Discard(); _form = null; _supportsTrickplay = _detectionKinds = null; _state = new() { Owner = owner, Loading = true }; }
        Changed?.Invoke(); _store.Invalidate(); await Load(owner, false).ConfigureAwait(false);
    }
    public async Task ReloadAsync(bool preserveDraft)
    {
        MonitorAuthorityLease owner; try { owner = _lifetime.CaptureAction(); } catch (OperationCanceledException) { return; }
        using (owner)
        {
            lock (_gate) { if (_state.Saving || _state.Loading) return; _state = _state with { Loading = true }; }
            Changed?.Invoke(); _store.Invalidate(); await Load(owner, preserveDraft).ConfigureAwait(false);
        }
    }
    private async Task Load(MonitorAuthorityLease owner, bool preserveDraft)
    {
        var effective = _store.GetEffectiveAsync(owner); var restart = _store.GetRestartKeysAsync(owner); var status = _store.ReadPageStatusAsync(owner, effective, preserveDraft && State.Conflict);
        LoggingRestartKeys restartKeys = new(); AdminSettingsSensitiveStatus? sensitive = null;
        try { restartKeys = await restart.ConfigureAwait(false); } catch { }
        try { sensitive = await status.ConfigureAwait(false); } catch { }
        try
        {
            var snapshot = await effective.ConfigureAwait(false);
            MonitorAuthorityLease? supportOwner = null;
            long sequence = 0;
            Update(owner, () =>
            {
                const string key = NewProfileSubtitles.Key;
                var environment = AdminEnvManagedSettings.Resolve(sensitive, _state.EnvManaged);
                string? draft = null;
                var subtitleConflict = false;
                // Merge before advancing the form's ETag so a failed merge cannot authorize a stale write.
                if (preserveDraft && _form != null && _form.DirtyKeys.Contains(key) && !environment.IsManaged(key) &&
                    snapshot.Values.GetValueOrDefault(key) is { Length: > 0 } latest)
                {
                    (draft, subtitleConflict) = NewProfileSubtitles.Rebase(_form.GetPersisted(key), _form.Get(key), latest);
                    subtitleConflict = draft != latest && (subtitleConflict || _state.SubtitleConflict);
                }
                if (_form == null) _form = new(Keys, [], snapshot.Values, snapshot.ETag);
                else if (!_form.ReloadPage(snapshot.Values, snapshot.ETag, preserveDraft, sensitive, _state.Conflict, draft != null ? key : null))
                {
                    draft = null;
                    subtitleConflict = false;
                }
                _form.ApplyConfigured(sensitive?.Configured);
                _form.ApplyEnvironment(environment);
                // A reload can replace a supporting server with an older node. Never send a hidden draft.
                if (draft != null) _form.Set(key, draft);
                else if (_form.DirtyKeys.Contains(key)) _form.Reset(key);
                if (Keys.Contains(AdminPlaybackSettingsRules.MinResumeUnitKey))
                {
                    _resumeUnitReported = AdminPlaybackSettingsRules.ResumeUnitReported(snapshot.Values);
                    // The same for the Continue Watching unit and minutes: without both, neither is staged or sent.
                    if (!_resumeUnitReported)
                    {
                        _form.Reset(AdminPlaybackSettingsRules.MinResumeUnitKey);
                        _form.Reset(AdminPlaybackSettingsRules.MinResumeMinutesKey);
                    }
                    // A reload can change the unit under a retained number. The row shows one number, so the other one's draft goes.
                    else _form.Reset(_form.Get(AdminPlaybackSettingsRules.MinResumeUnitKey) == AdminPlaybackSettingsRules.MinResumeUnitMinutes
                        ? AdminPlaybackSettingsRules.MinResumePercentKey : AdminPlaybackSettingsRules.MinResumeMinutesKey);
                }
                _state = _state with { Loading = false, Loaded = true, Conflict = false, OutcomeUnknown = false, SubtitleConflict = subtitleConflict, SubtitleFallbackSupported = null, Error = null, ManagedByEnv = environment.Keys, EnvManaged = environment, RestartKeys = restartKeys };
                // A fresh snapshot may come from a different node, even under the same owner.
                sequence = ++_subtitleSupportSequence;
                if (Keys.Contains(key) && _form.GetPersisted(key).Length > 0) supportOwner = _state.Owner;
            });
            if (supportOwner != null) _ = ReadSubtitleSupportAsync(supportOwner, sequence);
        }
        catch (OperationCanceledException) when (!owner.IsCurrent) { }
        catch { Update(owner, () => _state = _state with { Loading = false, Error = "Could not load settings. Reload before editing." }); }
    }
    public Task RefreshSubtitleSupportAsync()
    {
        MonitorAuthorityLease owner;
        long sequence;
        lock (_gate)
        {
            if (_disposed || _state.Loading || _state.Owner is not { IsCurrent: true } current ||
                string.IsNullOrEmpty(_state.PersistedValues.GetValueOrDefault(NewProfileSubtitles.Key))) return Task.CompletedTask;
            owner = current;
            sequence = ++_subtitleSupportSequence;
        }
        return ReadSubtitleSupportAsync(owner, sequence);
    }

    private async Task ReadSubtitleSupportAsync(MonitorAuthorityLease owner, long sequence)
    {
        if (_settings == null || !owner.IsCurrent) return;
        SettingsContractCapabilities caps;
        try { caps = await _settings.GetContractCapabilitiesAsync(owner.Token).ConfigureAwait(false); }
        catch (Exception) { return; } // A failed refresh does not revoke the last good read for this snapshot.
        if (caps == null) return;
        Update(owner, () =>
        {
            if (sequence != _subtitleSupportSequence || !ReferenceEquals(owner, _state.Owner)) return;
            _state = _state with { SubtitleFallbackSupported = caps is { ApiVersion: 1, Revision: >= 40, SupportsBatchedEffective: true } };
        });
    }

    public void Set(string key, string value)
    {
        if (!Keys.Contains(key)) throw new ArgumentException("This setting belongs to another page.");
        if (_lifetime.Owner is not { } owner) return;
        Update(owner, () =>
        {
            if (_form == null || !_state.Loaded || _state.Loading || _state.Saving || _state.ManagedByEnv.Contains(key)) return;
            if (key == NewProfileSubtitles.Key && (_state.SubtitleConflict || string.IsNullOrEmpty(_form.GetPersisted(key)))) return;
            if (key is AdminPlaybackSettingsRules.MinResumeUnitKey or AdminPlaybackSettingsRules.MinResumeMinutesKey && !_resumeUnitReported) return;
            _form.Set(key, value);
        });
    }
    /// <summary>
    /// Changes the Continue Watching unit. An unsaved number typed under the unit being hidden is dropped first, so Save never
    /// sends a value the admin can no longer see.
    /// </summary>
    public void SetResumeUnit(string unit)
    {
        var values = State.Values;
        if (!AdminPlaybackSettingsRules.ResumeUnitOffered(values) || values[AdminPlaybackSettingsRules.MinResumeUnitKey] == unit) return;
        var hidden = AdminPlaybackSettingsRules.ResumeValueKey(values);
        Set(hidden, State.PersistedValues.GetValueOrDefault(hidden, ""));
        Set(AdminPlaybackSettingsRules.MinResumeUnitKey, unit);
    }

    /// <summary>
    /// Tells the draft which capability-gated rows can be shown, so a draft for a row the server's capabilities remove is never saved. A value is what a successful read said;
    /// null is a read that failed (or has not happened): the last known value stays, and with none known no draft is dropped.
    /// </summary>
    public void SetVisibilityContext(bool? supportsTrickplay, bool? detectionKinds)
    {
        if (_lifetime.Owner is not { } owner) return;
        Update(owner, () => { _supportsTrickplay = supportsTrickplay ?? _supportsTrickplay; _detectionKinds = detectionKinds ?? _detectionKinds; });
    }
    public void ApplyPreset(string preset) { foreach (var (key, value) in AdminPlaybackSettingsRules.Preset(preset)) Set(key, value); }
    public void ResolveSubtitleConflict(bool keepDraft)
    {
        if (_lifetime.Owner is not { } owner) return;
        Update(owner, () =>
        {
            if (_form == null || !_state.SubtitleConflict || _state.Loading || _state.Saving) return;
            if (!keepDraft) _form.Reset(NewProfileSubtitles.Key);
            _state = _state with { SubtitleConflict = false };
        });
    }
    public void Discard()
    {
        if (_lifetime.Owner is { } owner) Update(owner, () =>
        {
            if (_state.Saving) return;
            _form?.Discard();
            _state = _state with { SubtitleConflict = false };
        });
    }
    public async Task SaveAsync()
    {
        MonitorAuthorityLease owner; try { owner = _lifetime.CaptureAction(); } catch (OperationCanceledException) { return; }
        using (owner)
        {
            AdminSettingsSaveIntent intent;
            lock (_gate)
            {
                if (_disposed || !_lifetime.IsCurrent(owner) || _form == null || !_state.Loaded || _state.Saving || _state.Loading || _state.NeedsReview || _state.Errors.Count > 0) return;
                intent = _form.CaptureSave(_state.ManagedByEnv); if (intent.Values.Count == 0) { _form.EndSave(intent); return; }
                _state = _state with { Saving = true, Error = null };
            }
            Changed?.Invoke();
            try
            {
                var result = await _api.PutAsync(owner, intent.Values, intent.ETag, Keys, []).ConfigureAwait(false);
                Update(owner, () => { _form!.Acknowledge(intent, result.Values, result.ETag, result.RestartRequired); _state = _state with { Saving = false }; });
                if (_lifetime.IsCurrent(owner)) _store.Invalidate();
            }
            catch (OperationCanceledException) when (!owner.IsCurrent) { }
            catch (AdminSettingsConflictException) { Update(owner, () => { _form?.EndSave(intent); _state = _state with { Saving = false, Conflict = true, Error = AdminSettingsForm.ConflictMessage }; }); }
            catch (AdminSettingsOutcomeUnknownException) { Update(owner, () => { _form?.EndSave(intent); _state = _state with { Saving = false, OutcomeUnknown = true, Error = "The save outcome is unknown. Reload and review before saving again." }; }); }
            catch { Update(owner, () => { _form?.EndSave(intent); _state = _state with { Saving = false, Error = "The server refused these settings. Review permissions and values." }; }); }
        }
    }
    private void Update(MonitorAuthorityLease owner, Action change)
    {
        lock (_gate)
        {
            if (_disposed || !_lifetime.IsCurrent(owner)) return; change();
            if (_form != null)
            {
                // Without both of its keys the unit reads blank, so every rule sees a server with the percentage field alone.
                string Read(string key) => key == AdminPlaybackSettingsRules.MinResumeUnitKey && !_resumeUnitReported ? "" : _form.Get(key);
                // A row a switch or mode hides stays in view while it holds an edit (AdminPlaybackSettingsRules.Visible), so its draft is the admin's and is sent.
                // A row the server's capabilities remove cannot be shown at all: its draft returns to the saved value and is never sent.
                if (!_state.Saving)
                {
                    var current = new System.Collections.ObjectModel.ReadOnlyDictionary<string, string>(Keys.ToDictionary(key => key, Read));
                    foreach (var key in AdminPlaybackSettingsRules.HiddenDirtyKeys(current, _form.DirtyKeys, _supportsTrickplay, _detectionKinds)) _form.Reset(key);
                }
                var values = new System.Collections.ObjectModel.ReadOnlyDictionary<string, string>(Keys.ToDictionary(key => key, Read));
                var dirty = Array.AsReadOnly(_form.DirtyKeys.ToArray());
                const string subtitles = NewProfileSubtitles.Key;
                var reviewFallback = _state.SubtitleFallbackSupported != true && dirty.Contains(subtitles) &&
                    NewProfileSubtitles.HasFallbackEdit(_form.GetPersisted(subtitles), values[subtitles]);
                _state = _state with { Values = values, PersistedValues = new System.Collections.ObjectModel.ReadOnlyDictionary<string, string>(Keys.ToDictionary(key => key, _form.GetPersisted)), DirtyKeys = dirty, SubtitleFallbackNeedsReview = reviewFallback, RestartRequired = _form.RestartRequired, Errors = AdminPlaybackSettingsRules.Validate(values, dirty) };
            }
        }
        Changed?.Invoke();
    }
    public void Suspend() { _lifetime.Retire(); Clear(); }
    private void Clear() { lock (_gate) { _form?.Discard(); _form = null; _state = new(); } Changed?.Invoke(); }
    public void Dispose() { lock (_gate) _disposed = true; _lifetime.Dispose(); Clear(); Changed = null; }
}
