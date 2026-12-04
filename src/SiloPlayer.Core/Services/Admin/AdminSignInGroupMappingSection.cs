using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;

namespace SiloPlayer.Core.Services.Admin;

public enum AdminGroupMappingPhase { None, Loading, Failed, Ready }

/// <summary>What the section's last save said (official <c>FeedbackLine</c>).</summary>
public sealed record AdminGroupMappingFeedback(bool Ok, string Text);

/// <summary>
/// Settings → Sign-in → "Access groups from provider groups": the state of one provider's rules, the draft being edited, and the section's own reads and writes
/// (official <c>ProviderGroupMappingSection</c> with <c>groupMapping.ts</c>, Silo Server a55887d31). It saves on its own buttons, not the page's save bar, and
/// reads the server only when the plugin administration capabilities say <c>group_mapping: true</c>: an older server gets no section, no error and no request to the
/// new routes. Every request holds the page's lease, so leaving the page cancels what is in flight, and nothing here polls.
/// </summary>
public sealed class AdminSignInGroupMappingSection(AdminSignInApi api, Func<MonitorAuthorityLease?> currentOwner, Action notify)
{
    private readonly object _gate = new();
    private bool _available, _saving;
    private AdminGroupMappingPhase _phase;
    private AdminSignInProvider? _provider;
    private AdminGroupMappingRead? _read;
    private IReadOnlyList<AdminSignInAccessGroup> _groups = [];
    private AdminGroupMappingDraft? _saved, _edit;
    private string? _baseEtag;
    private AdminGroupMappingFeedback? _feedback;
    private int _structure, _focusFeedback;
    // Unlike Structure, this does not change on a read of the same provider while a save is in flight.
    private int _providerGeneration;

    public bool Available { get { lock (_gate) return _available; } }
    public AdminGroupMappingPhase Phase { get { lock (_gate) return _phase; } }
    /// <summary>The provider the rules belong to: the one that is on, or the only primary one installed.</summary>
    public AdminSignInProvider? Provider { get { lock (_gate) return _provider; } }
    public AdminGroupMapping? Mapping { get { lock (_gate) return _read?.Mapping; } }
    public IReadOnlyList<AdminSignInAccessGroup> Groups { get { lock (_gate) return _groups; } }
    /// <summary>What the page shows: the edit when there is one, else what the server holds.</summary>
    public AdminGroupMappingDraft? Draft { get { lock (_gate) return _edit ?? _saved; } }
    public AdminGroupMappingDraft? Saved { get { lock (_gate) return _saved; } }
    public bool Saving { get { lock (_gate) return _saving; } }
    public AdminGroupMappingFeedback? Feedback { get { lock (_gate) return _feedback; } }
    /// <summary>Changes whenever the rows have to be drawn again (a read, a rule added, removed or moved, a discard, a save); typing in a box does not change it.</summary>
    public int Structure { get { lock (_gate) return _structure; } }
    /// <summary>Counts failed saves, so the page can move focus to the sentence that replaced the buttons' result.</summary>
    public int FocusFeedback { get { lock (_gate) return _focusFeedback; } }
    /// <summary>The ETag of the read the draft started from (a save never pairs an old draft with a newer read's tag); the current read's while nothing is edited.</summary>
    public string? SaveTag { get { lock (_gate) return _baseEtag ?? _read?.ETag; } }

    public bool Dirty { get { lock (_gate) return _edit != null && _saved != null && !AdminSignInGroupMappingRules.SameDraft(_edit, _saved); } }
    public bool Incomplete { get { lock (_gate) return TryDraft(out var draft) && AdminSignInGroupMappingRules.Incomplete(draft); } }
    public bool CanSave { get { lock (_gate) return !_saving && _read != null && TryDraft(out var draft) && _saved != null && !AdminSignInGroupMappingRules.SameDraft(draft, _saved) && !AdminSignInGroupMappingRules.Incomplete(draft); } }
    public bool CanDiscard { get { lock (_gate) return !_saving && _edit != null && _saved != null && !AdminSignInGroupMappingRules.SameDraft(_edit, _saved); } }
    /// <summary>Saving would turn the rules off, which moves accounts at once: the page asks first.</summary>
    public bool NeedsTurnOffConfirmation { get { lock (_gate) return _read != null && TryDraft(out var draft) && AdminSignInGroupMappingRules.TurningOff(_read.Mapping, draft); } }

    private bool TryDraft(out AdminGroupMappingDraft draft) { draft = (_edit ?? _saved)!; return draft != null; }

    /// <summary>Forgets everything: a new page, a retired lease, or a provider that is no longer the one the rules belong to.</summary>
    public void Reset()
    {
        lock (_gate) { Clear(); _available = false; _structure++; }
    }
    private void Clear()
    {
        _providerGeneration++;
        _phase = AdminGroupMappingPhase.None; _provider = null; _read = null; _groups = []; _saved = _edit = null; _baseEtag = null; _feedback = null; _saving = false;
    }

    /// <summary>
    /// Reads whether the server offers the group rules and, if it does and there is a provider they belong to, the rules. Nothing is requested from the group-rule routes
    /// when it does not; a failed read of the capability document is the same as a server without the feature.
    /// </summary>
    public async Task OpenAsync(MonitorAuthorityLease owner, IReadOnlyList<AdminSignInProvider> providers)
    {
        Reset();
        if (AdminSignInGroupMappingRules.MappedProvider(providers) is not { } provider) { notify(); return; }
        var offered = await api.GroupMappingAvailableAsync(owner).ConfigureAwait(false);
        if (!Live(owner)) return;
        lock (_gate) { _available = offered; if (!offered) { _structure++; } }
        if (offered) await LoadAsync(owner, provider, firstRead: true).ConfigureAwait(false);
        else notify();
    }

    /// <summary>
    /// After a provider was turned on or off, or its setup saved (official: that refreshes the admin users data the rules live under). A different provider starts afresh;
    /// the same one is read again and an edit in progress stays, with the tag of the read it started from.
    /// </summary>
    public async Task RefreshAsync(MonitorAuthorityLease owner, IReadOnlyList<AdminSignInProvider> providers)
    {
        bool available; string? current;
        lock (_gate) { available = _available; current = _provider?.Id; }
        if (!available) return;
        var provider = AdminSignInGroupMappingRules.MappedProvider(providers);
        if (provider == null) { lock (_gate) { Clear(); _structure++; } notify(); return; }
        await LoadAsync(owner, provider, firstRead: current != provider.Id).ConfigureAwait(false);
    }

    private bool Live(MonitorAuthorityLease owner) => owner.IsCurrent && ReferenceEquals(currentOwner(), owner);

    private async Task LoadAsync(MonitorAuthorityLease owner, AdminSignInProvider provider, bool firstRead)
    {
        if (firstRead) lock (_gate) { Clear(); _provider = provider; _phase = AdminGroupMappingPhase.Loading; _structure++; }
        else lock (_gate) _provider = provider;
        notify();
        try
        {
            var mapping = api.GroupMappingAsync(owner, provider.Id, owner.Token);
            // The pickers list the access groups; a failed read of them leaves the pickers empty, as it does on the official page.
            var groups = ReadGroupsAsync(owner);
            await Task.WhenAll(mapping, groups).ConfigureAwait(false);
            var read = mapping.Result;
            if (!Live(owner)) return;
            lock (_gate)
            {
                _read = read; if (groups.Result is { } list) _groups = list;
                _saved = AdminSignInGroupMappingRules.DraftOf(read.Mapping); _phase = AdminGroupMappingPhase.Ready; _structure++;
            }
        }
        catch (OperationCanceledException) when (!owner.IsCurrent) { return; }
        catch (Exception) when (Live(owner))
        {
            // A read that fails while the rules are shown leaves what is shown; one that fails before any rules were read says so.
            lock (_gate) { if (_read == null) { _phase = AdminGroupMappingPhase.Failed; _structure++; } }
        }
        notify();
    }

    private async Task<IReadOnlyList<AdminSignInAccessGroup>?> ReadGroupsAsync(MonitorAuthorityLease owner)
    {
        try { return await api.AccessGroupsAsync(owner, owner.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!owner.IsCurrent) { throw; }
        catch (Exception) { return null; }
    }

    // ── Editing: every change clears the last result and starts the draft from the read being shown ──
    private bool Edit(Func<AdminGroupMappingDraft, bool> change, bool structural)
    {
        lock (_gate)
        {
            if (_saving || _read == null || _saved == null || _phase != AdminGroupMappingPhase.Ready || currentOwner() is not { IsCurrent: true }) return false;
            var next = AdminSignInGroupMappingRules.Copy(_edit ?? _saved);
            if (!change(next)) return false;
            _feedback = null;
            if (_edit == null) _baseEtag = _read.ETag;
            _edit = next; if (structural) _structure++;
        }
        notify();
        return true;
    }

    public bool SetEnabled(bool enabled) => Edit(draft =>
    {
        if (CurrentMapping() is not { } mapping || AdminSignInGroupMappingRules.EnabledSwitchLocked(mapping, draft)) return false;
        draft.Enabled = enabled; return true;
    }, false);
    public bool SetFallback(string id) => Edit(draft => { draft.Fallback = id; return true; }, false);
    public bool UseNewSource() => Edit(draft => { if (CurrentMapping() is not { } mapping) return false; draft.Source = mapping.CurrentSource; return true; }, true);
    /// <summary>The provider group of one rule, exactly as typed: it is compared byte for byte, so nothing is trimmed or re-cased here. The name last seen for it no longer applies.</summary>
    public bool SetRuleProviderGroup(int index, string text) => Edit(draft =>
    {
        if (index < 0 || index >= draft.Rules.Count) return false;
        draft.Rules[index].ProviderGroupId = text; draft.Rules[index].ProviderGroupName = ""; return true;
    }, false);
    public bool SetRuleAccessGroup(int index, string id) => Edit(draft =>
    {
        if (index < 0 || index >= draft.Rules.Count) return false;
        draft.Rules[index].AccessGroupId = id; return true;
    }, false);
    public bool MoveRule(int index, int by) => Edit(draft =>
    {
        if (index < 0 || index >= draft.Rules.Count) return false;
        var rule = draft.Rules[index]; draft.Rules.RemoveAt(index);
        draft.Rules.Insert(Math.Clamp(index + by, 0, draft.Rules.Count), rule); return true;
    }, true);
    public bool RemoveRule(int index) => Edit(draft =>
    {
        if (index < 0 || index >= draft.Rules.Count) return false;
        draft.Rules.RemoveAt(index); return true;
    }, true);
    public bool AddRule() => Edit(draft => { draft.Rules.Add(AdminSignInGroupMappingRules.NewRule()); return true; }, true);

    private AdminGroupMapping? CurrentMapping() { lock (_gate) return _read?.Mapping; }

    public void Discard()
    {
        lock (_gate)
        {
            if (_saving) return;
            _edit = null; _baseEtag = null; _feedback = null; _structure++;
        }
        notify();
    }

    /// <summary>
    /// Saves the draft once with the tag of the read it started from. Turning the rules off answers only after the accounts they placed are in the fallback group, so the
    /// section stays busy until then. A refused or lost save is not repeated; the rules are read again so Discard starts from what the server holds.
    /// </summary>
    public async Task SaveAsync()
    {
        MonitorAuthorityLease owner; AdminGroupMapping mapping; AdminGroupMappingDraft draft; string tag; AdminSignInProvider provider; Dictionary<string, object?> body;
        int providerGeneration;
        lock (_gate)
        {
            if (currentOwner() is not { IsCurrent: true } current || _saving || _read == null || _provider == null || !TryDraft(out draft!) || _saved == null ||
                AdminSignInGroupMappingRules.SameDraft(draft, _saved) || AdminSignInGroupMappingRules.Incomplete(draft)) return;
            owner = current; mapping = _read.Mapping; provider = _provider; tag = _baseEtag ?? _read.ETag;
            providerGeneration = _providerGeneration;
            body = AdminSignInGroupMappingRules.Body(mapping, draft); _saving = true; _feedback = null;
        }
        notify();
        AdminGroupMappingRead saved;
        try { saved = await api.SaveGroupMappingAsync(owner, provider.Id, tag, body).ConfigureAwait(false); }
        catch (Exception error)
        {
            lock (_gate)
            {
                if (!ProviderContextMatches(owner, provider.Id, providerGeneration)) return;
                _saving = false; _feedback = new(false, AdminSignInGroupMappingRules.ErrorText(error, AdminText.T("web.admin.settings.signIn.groupMapping.saveFailed"))); _focusFeedback++; _structure++;
            }
            notify();
            // Another save may have won; Discard then starts from the fresh read.
            await ReloadAsync(owner, provider.Id, keepDraft: true, expectedProviderGeneration: providerGeneration).ConfigureAwait(false);
            return;
        }
        lock (_gate)
        {
            if (!ProviderContextMatches(owner, provider.Id, providerGeneration)) return;
            _saving = false; _edit = null; _baseEtag = null; _saved = AdminSignInGroupMappingRules.DraftOf(saved.Mapping);
            _read = new(saved.Mapping, saved.ETag ?? ""); _feedback = new(true, AdminText.T("web.admin.settings.signIn.groupMapping.saved")); _structure++;
        }
        notify();
        // Official: the saved answer is shown, then the rules are read again (a save moves accounts, so their counts change).
        await ReloadAsync(owner, provider.Id, keepDraft: true, expectedProviderGeneration: providerGeneration).ConfigureAwait(false);
    }

    // Called under _gate. Clear already releases the old editor's saving state on a switch or reset.
    private bool ProviderContextMatches(MonitorAuthorityLease owner, string installationId, int? generation = null) =>
        Live(owner) && _provider?.Id == installationId && (generation == null || _providerGeneration == generation);

    /// <summary>Reads the rules again, keeping an edit in progress (and the tag of the read it started from). A read that fails leaves what is shown.</summary>
    private async Task ReloadAsync(MonitorAuthorityLease owner, string installationId, bool keepDraft, int? expectedStructure = null, int? expectedProviderGeneration = null)
    {
        try
        {
            var read = await api.GroupMappingAsync(owner, installationId, owner.Token).ConfigureAwait(false);
            lock (_gate)
            {
                if (!ProviderContextMatches(owner, installationId, expectedProviderGeneration) || (expectedStructure is int structure && _structure != structure)) return;
                _read = read; _saved = AdminSignInGroupMappingRules.DraftOf(read.Mapping);
                if (!keepDraft) { _edit = null; _baseEtag = null; }
                _structure++;
            }
            notify();
        }
        catch (OperationCanceledException) when (!owner.IsCurrent) { }
        catch (Exception) when (Live(owner)) { }
    }

    /// <summary>The account hand-over session, bound to the lease, installation and section generation it opened on.</summary>
    public AdminGroupMappingAccountList? CreateAccountList()
    {
        lock (_gate)
        {
            if (currentOwner() is not { IsCurrent: true } owner || _provider?.Id is not { } id || _read == null) return null;
            var structure = _structure;
            bool IsCurrent() { lock (_gate) return AccountContextMatches(owner, id, structure); }
            return new(owner.Token, _groups, IsCurrent,
                (cursor, ct) => api.GroupMappingAccountsAsync(owner, id, cursor, ct),
                userIds => AdoptAsync(owner, id, structure, userIds));
        }
    }

    // Called under _gate. The generation also rules out a dialog from before a switch away and back.
    private bool AccountContextMatches(MonitorAuthorityLease owner, string installationId, int structure) =>
        Live(owner) && _provider?.Id == installationId && _structure == structure;

    private async Task<string?> AdoptAsync(MonitorAuthorityLease owner, string installationId, int structure, IReadOnlyList<string> userIds)
    {
        try
        {
            Task<long> request;
            lock (_gate)
            {
                if (!AccountContextMatches(owner, installationId, structure)) return AdminText.T("web.admin.settings.signIn.groupMapping.adoptStale");
                request = api.AdoptGroupMappingAccountsAsync(owner, installationId, userIds);
            }
            await request.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!owner.IsCurrent) { return null; }
        catch (Exception error) { return AdminSignInGroupMappingRules.ErrorText(error, AdminText.T("web.admin.settings.signIn.groupMapping.adoptFailed")); }
        lock (_gate) { if (!AccountContextMatches(owner, installationId, structure)) return null; }
        await ReloadAsync(owner, installationId, keepDraft: true, expectedStructure: structure).ConfigureAwait(false);
        return null;
    }
}

/// <summary>
/// The linked accounts an administrator keeps, read a page of 50 at a time. A cursor the server repeats is a broken list, accounts already read are not listed twice, and the
/// list stops growing at <see cref="AdminSignInGroupMappingRules.MaxListedAccounts"/>: handing accounts over takes them out of this list, so the rest are reachable afterwards.
/// </summary>
public sealed class AdminGroupMappingAccountList
{
    private readonly Func<bool> _isCurrent;
    private readonly Func<string?, CancellationToken, Task<AdminAccessPage<AdminGroupMappingAccount>>> _read;
    private readonly Func<IReadOnlyList<string>, Task<string?>> _adopt;
    private readonly HashSet<string> _cursors = new(StringComparer.Ordinal), _ids = new(StringComparer.Ordinal);
    private readonly List<AdminGroupMappingAccount> _items = [];
    private string? _cursor;
    private bool _started;

    internal AdminGroupMappingAccountList(CancellationToken ownerToken, IReadOnlyList<AdminSignInAccessGroup> groups, Func<bool> isCurrent,
        Func<string?, CancellationToken, Task<AdminAccessPage<AdminGroupMappingAccount>>> read, Func<IReadOnlyList<string>, Task<string?>> adopt)
    {
        OwnerToken = ownerToken; Groups = groups; _isCurrent = isCurrent; _read = read; _adopt = adopt; Items = _items.AsReadOnly();
    }

    public CancellationToken OwnerToken { get; }
    public IReadOnlyList<AdminSignInAccessGroup> Groups { get; }
    public bool IsCurrent => _isCurrent();
    public IReadOnlyList<AdminGroupMappingAccount> Items { get; }
    public bool Loading { get; private set; }
    public bool Failed { get; private set; }
    /// <summary>The first page was read (a list with nothing in it is then known to be empty).</summary>
    public bool Loaded => _started && !Loading && !Failed;
    public bool HasMore => _cursor != null && _items.Count < AdminSignInGroupMappingRules.MaxListedAccounts;

    /// <summary>Hands the chosen accounts to this list's installation. Returns a message if refused or no longer current.</summary>
    public Task<string?> AdoptAsync(IReadOnlyList<string> userIds) => _adopt(userIds);

    public async Task LoadNextAsync(CancellationToken ct = default)
    {
        if (!IsCurrent || Loading || _started && !HasMore && !Failed) return;
        Loading = true; Failed = false;
        try
        {
            var page = await _read(_cursor, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (!IsCurrent) return;
            var next = page.Page!.NextCursor;
            if (next != null && !_cursors.Add(next)) throw new AdminAccessException("invalid_response");
            foreach (var account in page.Items) if (_items.Count < AdminSignInGroupMappingRules.MaxListedAccounts && _ids.Add(account.Id)) _items.Add(account);
            _cursor = next; _started = true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { Failed = true; }
        finally { Loading = false; }
    }
}
