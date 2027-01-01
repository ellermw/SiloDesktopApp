using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Core.Services.Admin;

public sealed record AdminIntegrationSettingsState
{
    public MonitorAuthorityLease? Owner { get; init; }
    public bool Loading { get; init; }
    public bool Loaded { get; init; }
    public bool Saving { get; init; }
    public bool Conflict { get; init; }
    public bool OutcomeUnknown { get; init; }
    public bool RestartRequired { get; init; }
    public string? Error { get; init; }
    public AdminFailureKind? Failure { get; init; }
    public IReadOnlyDictionary<string, string> Values { get; init; } = new Dictionary<string, string>();
    public IReadOnlyDictionary<string, string> PersistedValues { get; init; } = new Dictionary<string, string>();
    public IReadOnlyCollection<string> DirtyKeys { get; init; } = [];
    public IReadOnlyCollection<string> ManagedByEnvironment { get; init; } = [];
    /// <summary>The keys the server's environment sets, with the variable that sets each; drives the field notes. Empty when the status could not be read (the fields then stay locked through <see cref="ManagedByEnvironment"/> without a note).</summary>
    public AdminEnvManagedSettings EnvManaged { get; init; } = AdminEnvManagedSettings.None;
    /// <summary>Whether a status read has answered since the page opened. A later failed read keeps that answer; with none, every field stays locked.</summary>
    public bool StatusKnown { get; init; }
    public LoggingRestartKeys RestartKeys { get; init; } = new();
}

/// <summary>Small, authority-scoped controller shared by the three integration leaves.</summary>
public sealed class AdminIntegrationSettingsController : IDisposable
{
    private readonly IReadOnlyList<string> _keys;
    private readonly AdminServerSettingsApi _api;
    private readonly AdminServerSettingsStore _store;
    private readonly AdminIntegrationsApi _integrations;
    private readonly AdminAuthorityLifetime _lifetime;
    private readonly object _gate = new();
    private AdminSettingsForm? _form;
    private AdminIntegrationSettingsState _state = new();
    private bool _disposed;
    /// <summary>Whether the staged Jellyfin Web switch-off is the one that rides with a staged API switch-off (not a switch-off the admin chose on the web player's own switch).</summary>
    private bool _webOffRidesWithApi;

    public AdminIntegrationSettingsController(IEnumerable<string> keys, AdminServerSettingsApi api, AdminServerSettingsStore store, AdminMonitorAuthority authority, AdminIntegrationsApi integrations)
    {
        _keys = keys.Distinct(StringComparer.Ordinal).ToArray();
        if (_keys.Count == 0 || _keys.Any(key => !AdminIntegrationsSettings.AllKeys.Contains(key))) throw new ArgumentException("Invalid integration setting keys.", nameof(keys));
        _api = api; _store = store; _integrations = integrations; _lifetime = new(authority); _lifetime.Retired += Clear;
    }

    public event Action? Changed;
    public event Action<IReadOnlyCollection<string>>? Saved;
    public AdminIntegrationSettingsState State { get { lock (_gate) return _state; } }
    public MonitorAuthorityLease CaptureAction() => _lifetime.CaptureAction();

    public async Task OpenAsync()
    {
        MonitorAuthorityLease owner;
        try { _lifetime.Resume(); owner = _lifetime.Open(); } catch (OperationCanceledException) { Clear(); return; }
        _store.Invalidate();
        lock (_gate) { _form?.Discard(); _form = null; _webOffRidesWithApi = false; _state = new() { Owner = owner, Loading = true }; }
        Changed?.Invoke(); await LoadAsync(owner, false, false).ConfigureAwait(false);
    }

    public Task ReloadAsync(bool preserveDraft) => ReloadCoreAsync(preserveDraft, null);

    public Task ReloadAfterChatGptAsync(AdminChatGptSettingsTransition transition) => ReloadCoreAsync(true, transition);

    private static bool IsUnderstoryKey(string key) => key == AdminIntegrationsSettings.Understory || AdminIntegrationsSettings.UnderstoryModelKeys.Contains(key);

    private async Task ReloadCoreAsync(bool preserveDraft, AdminChatGptSettingsTransition? transition)
    {
        MonitorAuthorityLease action;
        try { action = _lifetime.CaptureAction(); } catch (OperationCanceledException) { return; }
        using (action)
        {
            lock (_gate) { if (_state.Loading || _state.Saving) return; }
            _store.Invalidate(); Update(action, () => _state = _state with { Loading = true, Error = null });
            await LoadAsync(action, true, preserveDraft, transition).ConfigureAwait(false);
        }
    }

    private async Task LoadAsync(MonitorAuthorityLease owner, bool reload, bool preserveDraft, AdminChatGptSettingsTransition? transition = null)
    {
        var effective = _store.GetEffectiveAsync(owner); var sensitive = _store.ReadPageStatusAsync(owner, effective, preserveDraft && State.Conflict); var restart = _store.GetRestartKeysAsync(owner);
        try
        {
            var snapshot = await effective.ConfigureAwait(false);
            AdminSettingsSensitiveStatus? status = null;
            try { status = await sensitive.ConfigureAwait(false); }
            catch (OperationCanceledException) when (!owner.IsCurrent) { return; }
            catch { }
            LoggingRestartKeys restartKeys;
            try { restartKeys = await restart.ConfigureAwait(false); } catch { restartKeys = new(); }
            Update(owner, () =>
            {
                // Only the account operation's own change may advance a draft without explicit review.
                // It can also change the model and reasoning, so never rebase edits to those fields.
                if (transition is { } change && _form != null && _state.DirtyKeys.Count > 0 && _form.ETag != snapshot.ETag &&
                    (_form.ETag != change.BeforeETag || snapshot.ETag != change.AfterETag ||
                     _state.DirtyKeys.Any(key => key is "ai.chat_model" or "ai.reasoning_effort" or AdminIntegrationsSettings.UnderstoryModel or AdminIntegrationsSettings.UnderstoryReasoning)))
                {
                    _state = _state with { Loading = false, Conflict = true, Error = AdminSettingsForm.ConflictMessage };
                    return;
                }
                if (reload && _form != null && transition != null)
                    _form.Reload(snapshot.Values, snapshot.ETag, preserveDraft);
                else if (reload && _form != null) _form.ReloadPage(snapshot.Values, snapshot.ETag, preserveDraft, status, _state.Conflict);
                else _form = new(_keys, [], snapshot.Values, snapshot.ETag);
                _form.ApplyConfigured(status?.Configured);
                if (_form.DirtyKeys.Count == 0) _webOffRidesWithApi = false;
                string? notice = null;
                if (!AdminIntegrationsSettings.UnderstoryShown(snapshot.Values))
                {
                    foreach (var key in _form.DirtyKeys.Where(IsUnderstoryKey))
                    {
                        _form.Reset(key);
                        notice = "Understory changes were discarded because this server no longer offers those settings.";
                    }
                }
                // A key the environment sets now loses its draft, and is never sent.
                // A failed read after an earlier answer keeps that list (the official form does); with no answer yet every field stays locked.
                var environment = AdminEnvManagedSettings.Resolve(status, _state.EnvManaged);
                var statusKnown = status != null || _state.StatusKnown;
                var dropped = _form.ApplyEnvironment(environment);
                // Switching the Jellyfin API off also stages the web player off (the official page does the same). When the environment
                // takes the API switch over, that dependent draft goes with it (CompatibilityProxiesSettings.tsx "webOffAlone").
                if (dropped.Contains("jellyfin_compat.enabled", StringComparer.Ordinal) && _form.DirtyKeys.Contains("jellyfin_compat.web_enabled") && _form.Get("jellyfin_compat.web_enabled") == "false")
                { _form.Reset("jellyfin_compat.web_enabled"); _webOffRidesWithApi = false; }
                _state = _state with { Loading = false, Loaded = true, Conflict = false, OutcomeUnknown = false, Error = notice, Failure = null,
                    ManagedByEnvironment = statusKnown ? environment.Keys.Where(_keys.Contains).ToArray() : _keys.ToArray(), EnvManaged = environment, StatusKnown = statusKnown, RestartKeys = restartKeys };
            });
        }
        catch (OperationCanceledException) when (!owner.IsCurrent) { }
        catch (Exception error) { Update(owner, () => _state = _state with { Loading = false, Error = "Could not load settings. Try again.", Failure = AdminFailures.Classify(error, owner) }); }
    }

    public void Set(string key, string value)
    {
        var owner = _lifetime.Owner; if (owner == null) return;
        Update(owner, () =>
        {
            if (_form == null || _state.Loading || AdminIntegrationsSettings.ReadOnlyKeys.Contains(key) || _state.ManagedByEnvironment.Contains(key)) return;
            // A server that sent no value for the same-address key does not know it: there is no switch to change and nothing to write.
            if (key == AdminIntegrationsSettings.AddressStreamGrant && _form.GetPersisted(key).Length == 0) return;
            // The same goes for Understory's settings, told by its switch.
            if (IsUnderstoryKey(key) && !AdminIntegrationsSettings.UnderstoryShown(_state.PersistedValues)) return;
            _form.Set(key, key == AdminIntegrationsSettings.UnderstoryModel ? value.Trim() : value);
            // A switch-off chosen on the web player's own switch is the admin's, whatever the API switch does afterwards.
            if (key == "jellyfin_compat.web_enabled") _webOffRidesWithApi = false;
        });
    }
    /// <summary>
    /// The Jellyfin API switch. Switching it off also stages the web player off (the official page does the same), but only when the
    /// environment does not hold the API switch itself: a managed switch is not the admin's to change, so nothing is staged for it or
    /// for the player that depends on it (official <c>webOffAlone</c> runs continuously and would take the staged value back).
    /// The web player's switch-off that rides with the API switch-off stays only while an API switch-off is staged: flipping the switch back, or switching off
    /// an API that is already off (nothing is then staged), takes it back (official CompatibilityProxiesSettings.tsx after #4696).
    /// Staging the API off always stages the web player off with it, as official <c>setJellyfinAPIEnabled</c> does, also over a web player draft of "true". Flipping back then
    /// returns the web player to its saved value (official <c>webOffAlone</c> resets whatever draft it holds): the earlier "true" draft is not restored. Only a web player
    /// switch-off the admin already staged themselves is left as theirs (official has no such draft: its web player switch writes at once).
    /// </summary>
    public void SetCompatibilityApi(bool enabled)
    {
        const string api = "jellyfin_compat.enabled", web = "jellyfin_compat.web_enabled";
        var owner = _lifetime.Owner; if (owner == null) return;
        Update(owner, () =>
        {
            if (_form == null || _state.Loading || _state.ManagedByEnvironment.Contains(api) || !_keys.Contains(api)) return;
            _form.Set(api, enabled ? "true" : "false");
            var apiOffStaged = _form.DirtyKeys.Contains(api) && _form.Get(api) == "false";
            var webEditable = _keys.Contains(web) && !_state.ManagedByEnvironment.Contains(web);
            if (!enabled && webEditable)
            {
                // Official setJellyfinAPIEnabled("false") always sets the web player off, over any draft it holds; its continuous webOffAlone then takes that back
                // unless an API switch-off is staged. Net: staged -> web off rides with it; not staged -> the web player is back at its saved value.
                if (apiOffStaged)
                {
                    var ownOff = !_webOffRidesWithApi && _form.DirtyKeys.Contains(web) && _form.Get(web) == "false";
                    if (!ownOff) { _form.Set(web, "false"); _webOffRidesWithApi = true; }
                }
                else { _form.Reset(web); _webOffRidesWithApi = false; }
            }
            else if (_webOffRidesWithApi)
            {
                _webOffRidesWithApi = false;
                if (_form.DirtyKeys.Contains(web) && _form.Get(web) == "false") _form.Reset(web);
            }
        });
    }
    public void SelectTextProvider(string? providerId)
    {
        const string mode = "ai.auth_mode", provider = "ai.text_provider_id";
        var owner = _lifetime.Owner;
        if (owner == null) return;
        Update(owner, () =>
        {
            if (_form == null || !_keys.Contains(provider) || _state.Loading) return;
            var requestedMode = providerId == null ? "chatgpt" : "api_key";
            var currentMode = _form.Get(mode) is { Length: > 0 } current ? current : "api_key";
            var modeChanged = currentMode != requestedMode;
            var providerChanged = providerId != null && _form.Get(provider) != providerId;
            if ((!modeChanged && !providerChanged) || (modeChanged && _state.ManagedByEnvironment.Contains(mode)) ||
                (providerChanged && _state.ManagedByEnvironment.Contains(provider))) return;
            if (!_state.ManagedByEnvironment.Contains(mode)) _form.Set(mode, requestedMode);
            if (!_state.ManagedByEnvironment.Contains(provider))
            {
                if (providerId == null) _form.Reset(provider);
                else _form.Set(provider, providerId);
            }
            if (!AdminIntegrationsSettings.UnderstoryShown(_state.PersistedValues)) return;
            // Understory's model was picked at the saved provider and another one may not serve it: it is cleared, and comes back with the saved provider.
            var savedMode = _form.GetPersisted(mode) is { Length: > 0 } stored ? stored : "api_key";
            var saved = savedMode == requestedMode && (providerId == null || _form.GetPersisted(provider) == providerId);
            foreach (var key in AdminIntegrationsSettings.UnderstoryModelKeys.Where(key => _keys.Contains(key) && !_state.ManagedByEnvironment.Contains(key)))
            {
                if (saved) _form.Reset(key);
                else if (_form.Get(key) != "") _form.Set(key, "");
            }
        });
    }

    public void Discard()
    {
        var owner = _lifetime.Owner; if (owner != null) Update(owner, () => { if (!_state.Saving) { _form?.Discard(); _webOffRidesWithApi = false; } });
    }

    public Task SaveAsync() => SaveFieldsAsync(_keys);

    public async Task SaveFieldsAsync(IReadOnlyCollection<string> keys)
    {
        if (keys.Any(key => !_keys.Contains(key))) throw new ArgumentException("Invalid integration field.", nameof(keys));
        MonitorAuthorityLease action;
        try { action = _lifetime.CaptureAction(); } catch (OperationCanceledException) { return; }
        using (action)
        {
            lock (_gate)
            {
                if (!_lifetime.IsCurrent(action) || _form == null || _state.Loading || _state.Saving || _state.Conflict || _state.OutcomeUnknown) return;
                if (!_state.DirtyKeys.Intersect(keys).Except(_state.ManagedByEnvironment).Any()) return;
                _state = _state with { Saving = true, Error = null, Failure = null };
            }
            Changed?.Invoke();
            var saved = new List<string>();
            var groups = new[] { keys.Where(AdminIntegrationsSettings.CompatibilityPatchKeys.Contains).ToArray(), keys.Where(key => !AdminIntegrationsSettings.CompatibilityPatchKeys.Contains(key)).ToArray() };
            foreach (var group in groups.Where(group => group.Length > 0))
            {
                AdminSettingsSaveIntent intent;
                lock (_gate)
                {
                    if (!_lifetime.IsCurrent(action) || _form == null) return;
                    var excluded = _state.ManagedByEnvironment.Concat(_keys.Except(group));
                    if (!AdminIntegrationsSettings.UnderstoryShown(_state.PersistedValues)) excluded = excluded.Concat(_keys.Where(IsUnderstoryKey));
                    intent = _form.CaptureSave(excluded);
                    if (intent.Values.Count == 0) { _form.EndSave(intent); continue; }
                }
                try
                {
                    AdminSettingsSaveResult result;
                    if (AdminIntegrationsSettings.CompatibilityPatchKeys.Contains(group[0]))
                    {
                        var baseline = State.PersistedValues;
                        await _integrations.PatchCompatibilityAsync(action, intent.Values, intent.ETag).ConfigureAwait(false);
                        try
                        {
                            var snapshot = await _api.GetEffectiveAsync(action, _keys, []).ConfigureAwait(false);
                            if (_keys.Except(intent.Values.Keys).Except(AdminIntegrationsSettings.ReadOnlyKeys).Any(key => snapshot.Values.GetValueOrDefault(key, "") != baseline.GetValueOrDefault(key, ""))) throw new AdminSettingsConflictException();
                            result = new(snapshot.Values, snapshot.ETag, false);
                        }
                        catch (OperationCanceledException) when (!action.IsCurrent) { throw; }
                        catch (AdminSettingsConflictException) { throw; }
                        catch { throw new AdminIntegrationsOutcomeUnknownException(); }
                    }
                    else result = await _api.PutAsync(action, intent.Values, intent.ETag, _keys, []).ConfigureAwait(false);
                    var completed = intent.Values.Keys.ToArray();
                    Update(action, () => { _form!.Acknowledge(intent, result.Values, result.ETag, result.RestartRequired); _state = _state with { RestartRequired = _state.RestartRequired || result.RestartRequired }; });
                    saved.AddRange(completed);
                    if (_lifetime.IsCurrent(action)) _store.Invalidate();
                }
                catch (OperationCanceledException) when (!action.IsCurrent) { return; }
                catch (AdminSettingsConflictException) { FailSave(action, intent, conflict: true); break; }
                catch (Exception error) when (error is AdminSettingsOutcomeUnknownException or AdminIntegrationsOutcomeUnknownException) { FailSave(action, intent, unknown: true); break; }
                catch (Exception error) { FailSave(action, intent, error: error); break; }
            }
            Update(action, () => _state = _state with { Saving = false });
            if (saved.Count > 0 && _lifetime.IsCurrent(action) && Saved is { } handlers)
                foreach (Action<IReadOnlyCollection<string>> handler in handlers.GetInvocationList()) try { handler(saved); } catch { }
        }
    }

    private void FailSave(MonitorAuthorityLease action, AdminSettingsSaveIntent intent, bool conflict = false, bool unknown = false, Exception? error = null) => Update(action, () =>
    {
        _form?.EndSave(intent);
        _state = _state with { Saving = false, Conflict = conflict, OutcomeUnknown = unknown,
            Error = conflict ? AdminSettingsForm.ConflictMessage : unknown ? "The save outcome is unknown. Reload and review before saving again." : "Failed to update settings.",
            Failure = error == null ? null : AdminFailures.Classify(error, action) };
    });

    private void Update(MonitorAuthorityLease owner, Action mutation)
    {
        lock (_gate)
        {
            if (_disposed || !_lifetime.IsCurrent(owner)) return;
            mutation();
            if (!owner.IsCurrent) { _form?.Discard(); _form = null; _state = new(); }
            else if (_form != null) _state = _state with
            {
                Values = new System.Collections.ObjectModel.ReadOnlyDictionary<string, string>(_keys.ToDictionary(key => key, _form.Get, StringComparer.Ordinal)),
                PersistedValues = new System.Collections.ObjectModel.ReadOnlyDictionary<string, string>(_keys.ToDictionary(key => key, _form.GetPersisted, StringComparer.Ordinal)),
                DirtyKeys = _form.DirtyKeys.ToArray()
            };
        }
        Changed?.Invoke();
    }
    public void Suspend() { _lifetime.Retire(); Clear(); }
    private void Clear() { lock (_gate) { _form?.Discard(); _form = null; _state = new(); } Changed?.Invoke(); }
    public void Dispose() { lock (_gate) { if (_disposed) return; _disposed = true; } _lifetime.Dispose(); Clear(); Changed = null; Saved = null; }
}
