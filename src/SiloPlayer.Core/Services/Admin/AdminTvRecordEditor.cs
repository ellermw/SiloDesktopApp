using System.Text.Json.Nodes;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Admin;
using Health = SiloPlayer.Core.Services.Admin.AdminTvSourceHealth;
using Text = SiloPlayer.Core.Services.Admin.AdminTvSourcesText;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>A failed write in words: the server's sentence, then each refusal the form has no field for.</summary>
public sealed record AdminTvWriteError(string Text, IReadOnlyList<(string Field, string Detail)> Unplaced);

/// <summary>
/// The page of one source or guide source: its record under the validator it was read with, the form over it, its refresh, and deleting it (WebUI
/// <c>useGuardedEditor</c>, <c>useRefreshJob</c>, <c>AdminTvSourceDetail</c>, <c>AdminTvGuideSourceDetail</c>).
/// <para>
/// One write at a time. A write that answers 412 is a conflict: what was entered stays, and nothing else is written until the newest record was read.
/// </para>
/// </summary>
public abstract class AdminTvRecordEditor<TRecord, TDraft> : AdminTvSourcesModel where TRecord : AdminTvAnySource where TDraft : class
{
    private AdminTvRefreshJob? _refresh;
    private string? _error;
    private bool _saveFailed;
    private HeldScope? _askingHeld;
    private readonly HashSet<string> _invalidEtags = new(StringComparer.Ordinal);
    private int _detailRead, _acceptedRead, _missingThrough;

    private protected AdminTvRecordEditor(AdminTvSourcesApi api, AdminTvSourcesStore store, AdminMonitorAuthority authority, TimeProvider? time) : base(api, store, authority, time) { }

    // --- What each kind of source does its own way ------------------------------------

    private protected abstract Task<TRecord> ReadAsync(MonitorAuthorityLease owner, string id, CancellationToken ct);
    private protected abstract Task<TRecord> WriteAsync(MonitorAuthorityLease owner, TRecord record, JsonObject patch, CancellationToken ct);
    private protected abstract Task DeleteAsync(MonitorAuthorityLease owner, TRecord record, CancellationToken ct);
    private protected abstract Task<AdminTvSourcesJob> StartRefreshAsync(MonitorAuthorityLease owner, string id, bool force, CancellationToken ct);
    private protected abstract IReadOnlyList<TRecord>? Listed { get; }
    private protected abstract TDraft DraftOf(TRecord record);
    private protected abstract IReadOnlyList<AdminTvDraftField<TDraft>> Fields { get; }
    /// <summary>What changed of the details, the address aside.</summary>
    private protected abstract bool EditsDetails(TDraft draft, TRecord record);
    private protected abstract bool IsPlaced(string field);
    /// <summary>The record or its lists moved: what the page reads beside them is read again.</summary>
    private protected virtual void ListsChanged() { }
    /// <summary>A replacement was saved or the stored configuration may have changed elsewhere.</summary>
    private protected virtual void ConfigurationChanged(string? invalidatedEtag = null)
    {
        if (invalidatedEtag != null) _invalidEtags.Add(invalidatedEtag);
        if (DetailMissing || _askingHeld?.Etag == invalidatedEtag) _askingHeld = null;
    }

    public abstract AdminTvAddressKind AddressKind { get; }

    // --- Loading -------------------------------------------------------------------------

    public string Id { get; private set; } = "";
    /// <summary>The record as the form holds it. Null until it was read.</summary>
    public TRecord? Record { get; private protected set; }
    /// <summary>The server has no such source: it may have been deleted.</summary>
    public bool NotFound { get; private set; }
    /// <summary>Why the record could not be read, while there is none.</summary>
    public string? LoadError { get; private set; }
    /// <summary>The page was opened by adding what it shows. It is true for as long as the page stays open.</summary>
    public bool JustAdded { get; private set; }
    /// <summary>
    /// The record, the settings and the lists were answered: the page can be drawn whole, with its notices in place.
    /// </summary>
    public bool IsReady => Record != null && Store.Settings.Answered && Store.Sources.Answered && Store.Guides.Answered;

    public void Open(string id, bool justAdded = false)
    {
        var owner = OpenOwner();
        Id = id;
        JustAdded = justAdded;
        _refresh = new((force, ct) => StartRefreshAsync(owner, id, force, ct), (job, ct) => Api.JobAsync(owner, job, ct), RereadAsync, OnRefresh, Time);
        Opened(owner);
        _ = LoadAsync(owner);
        Raise();
    }

    private protected virtual void Opened(MonitorAuthorityLease owner) { }

    /// <summary>Reads the record again after it could not be.</summary>
    public Task RetryLoadAsync()
    {
        if (Record != null || LoadError == null || Owner is not { IsCurrent: true } owner) return Task.CompletedTask;
        LoadError = null;
        Raise();
        return LoadAsync(owner);
    }

    private async Task LoadAsync(MonitorAuthorityLease owner)
    {
        try
        {
            var record = await ReadAsync(owner, Id, owner.Token);
            if (!IsMine(owner)) return;
            Record = record;
            Draft = DraftOf(record);
            Loaded();
            // A source just added has no channels until it is read: that is not left to the administrator.
            if (JustAdded && record.IsNeverRefreshed) _ = _refresh!.StartAsync(force: false, owner.Token);
        }
        catch (Exception error)
        {
            if (!IsMine(owner)) return;
            NotFound = error is ApiException { StatusCode: 404 };
            LoadError = NotFound ? null : Text.Failure(error);
        }
        Raise();
    }

    private protected virtual void Loaded() { }

    private protected bool DetailMissing => _missingThrough != 0;

    // A detail 404 overrides the cached row, but not a later accepted read. Keep the form for recovery.
    private protected async Task<(TRecord Record, int Read)> ReadDetailAsync(MonitorAuthorityLease owner)
    {
        var read = ++_detailRead;
        try { return (await ReadAsync(owner, Id, owner.Token), read); }
        catch (ApiException error) when (error.StatusCode == 404)
        {
            if (IsMine(owner) && !IsDeleted && read > _acceptedRead)
            {
                _missingThrough = _detailRead;
                ConfigurationChanged();
            }
            throw;
        }
    }

    private protected bool IsMine(MonitorAuthorityLease owner) => owner.IsCurrent && ReferenceEquals(owner, Owner);

    // --- The form ----------------------------------------------------------------------------

    /// <summary>The details as entered. Null until the record was read.</summary>
    public TDraft? Draft { get; private protected set; }
    public AdminTvAddressDraft Address { get; private set; } = AdminTvAddressDraft.Keep;
    private protected AdminTvAddressProblem? Problem { get; set; }
    private protected bool NameMissing { get; set; }
    private protected IReadOnlyDictionary<string, string> Refusals { get; private set; } = new Dictionary<string, string>();

    /// <summary>A write or a reload is on its way: the form is off meanwhile.</summary>
    public bool IsBusy { get; private set; }
    /// <summary>The source was changed elsewhere. Nothing is written until <see cref="ReloadAsync"/>.</summary>
    public bool HasConflict { get; private set; }
    /// <summary>What a newer record did to the form, to be said until the form is saved or discarded.</summary>
    public AdminTvReloadOutcome? Reloaded { get; private protected set; }
    public bool IsDirty => Record is { } record && Draft is { } draft && !IsDeleted && (Address.Replaces || EditsDetails(draft, record));
    /// <summary>There are edits that leaving would lose.</summary>
    public bool RequiresLeaveConfirmation => IsDirty;

    public string? NameError => NameMissing ? Text.T("live.field.nameRequired") : Refusals.GetValueOrDefault("name");
    public string? AddressError => Address.ProblemText(Problem) ?? Address.RefusalText(Refusals, AddressKind);
    public string? HeadersError => AdminTvAddressDraft.HeadersProblemText(Problem);
    /// <summary>A field is refused now: the section that holds it opens, and nothing but the administrator closes it again.</summary>
    public virtual bool HasRefusal => NameMissing || Problem != null || Refusals.Count > 0;

    /// <summary>A failure that is not said at a field. One whose every refusal is at its field is not said twice.</summary>
    public AdminTvWriteError? WriteError
    {
        get
        {
            if (_error == null) return null;
            var unplaced = Refusals.Where(pair => !IsPlaced(pair.Key)).Select(pair => (pair.Key, pair.Value)).ToArray();
            return unplaced.Length == 0 && Refusals.Count > 0 ? null : new(_error, unplaced);
        }
    }

    /// <summary>The words of the save bar, and of its button.</summary>
    public string SaveMessage => HasConflict ? Text.T("builder.save.afterReload") : Text.T("builder.save.unsaved", ("parts", AppStrings.JoinList([.. ChangedParts])));
    public string SaveLabel => Text.T(IsBusy ? "web.ui.saving" : _error != null ? "common.tryAgain" : "common.save");
    public bool CanSave => IsDirty && !HasConflict && !IsBusy;

    private IEnumerable<string> ChangedParts
    {
        get
        {
            if (Record is not { } record || Draft is not { } draft) yield break;
            if (EditsDetails(draft, record)) yield return Text.T("live.detail.details");
            if (Address.Replaces) yield return Text.T("live.address.label");
        }
    }

    /// <summary>A field that is wrong has to be moved to, or the details once they were saved or discarded.</summary>
    public event Action<AdminTvSourceField>? FocusAsked;
    private protected void AskFocus(AdminTvSourceField field) => FocusAsked?.Invoke(field);

    /// <summary>Takes an edit. What was said of the field goes with it.</summary>
    private protected void Edit(TDraft draft, string? field = null)
    {
        if (Draft == null || draft.Equals(Draft)) return;
        Draft = draft;
        if (field != null) ClearRefusal(name => name == field);
        Touched();
        Raise();
    }

    public void SetAddress(AdminTvAddressDraft address)
    {
        if (address == Address) return;
        Problem = null;
        ClearRefusal(AdminTvAddressDraft.IsAddressField);
        Address = address;
        Touched();
        Raise();
    }

    // A failed save is about the edits: once none is left it is not said any more. Any other failure stays.
    private void Touched()
    {
        if (_saveFailed && !IsDirty) ClearError();
    }

    /// <summary>
    /// Forgets the refusal of a field once it is edited. The summary goes with the last of them: it was only ever shown through its fields. A failure
    /// that named no field has none to clear, so it stays.
    /// </summary>
    private void ClearRefusal(Func<string, bool> answersFor)
    {
        var kept = Refusals.Where(pair => !answersFor(pair.Key)).ToDictionary();
        if (kept.Count == Refusals.Count) return;
        Refusals = kept;
        if (kept.Count == 0) _error = null;
    }

    private void ClearError()
    {
        _error = null;
        Refusals = new Dictionary<string, string>();
        _saveFailed = false;
    }

    /// <summary>Puts the form back to the record.</summary>
    public void Discard()
    {
        if (Record is not { } record || IsBusy) return;
        ClearError();
        ResetForm(record);
        Raise();
        AskFocus(AdminTvSourceField.Details);
    }

    private protected virtual void ResetForm(TRecord record)
    {
        Draft = DraftOf(record);
        Address = AdminTvAddressDraft.Keep;
        Problem = null;
        NameMissing = false;
        Reloaded = null;
    }

    // --- Writing ---------------------------------------------------------------------------------

    private void EnterConflict(string invalidatedEtag)
    {
        HasConflict = true;
        ConfigurationChanged(invalidatedEtag);
    }

    private protected void SavePreviewChanged()
    {
        if (!IsDirty) return;
        _error = Text.T("live.detail.saveChanged");
        _saveFailed = true;
    }

    /// <summary>Runs one write; a question or an invalidated preview is not a completed write.</summary>
    private protected async Task<bool> AttemptAsync(Func<MonitorAuthorityLease, TRecord, Task<TRecord?>> write, bool ofEdits)
    {
        if (HasConflict || IsBusy || IsDeleted || Record is not { } record || Owner is not { IsCurrent: true } owner) return false;
        CloseDelete();
        IsBusy = true;
        ClearError();
        Raise();
        var landed = false;
        try
        {
            var next = await write(owner, record);
            if (!IsMine(owner)) return false;
            if (next != null)
            {
                Record = next;
                landed = true;
            }
        }
        catch (Exception error)
        {
            if (!IsMine(owner)) return false;
            if (error is ApiException { StatusCode: 412 }) EnterConflict(record.Etag);
            else
            {
                _error = Text.Failure(error);
                Refusals = AdminTvSourcesRefusals.Of(error);
                _saveFailed = ofEdits;
            }
        }
        IsBusy = false;
        Raise();
        return landed;
    }

    /// <summary>
    /// Writes the edits. The record is taken over as soon as it is answered: a read that began before the write can answer right after it, and must
    /// find that the validator has moved.
    /// </summary>
    private protected async Task<TRecord> WriteEditsAsync(MonitorAuthorityLease owner, TRecord record, JsonObject patch)
    {
        var written = await WriteAsync(owner, record, patch, owner.Token);
        if (!IsMine(owner)) return written;
        Record = written;
        Draft = DraftOf(written);
        if (Address.Replaces) ConfigurationChanged();
        Address = AdminTvAddressDraft.Keep;
        return written;
    }

    /// <summary>Reads the newest record and carries the form over to it. An address typed here is kept: there is nothing to compare it with.</summary>
    public async Task ReloadAsync()
    {
        if (IsBusy || IsDeleted || Record is not { } record || Owner is not { IsCurrent: true } owner) return;
        CloseDelete();
        IsBusy = true;
        Raise();
        try
        {
            var (latest, read) = await ReadDetailAsync(owner);
            if (!IsMine(owner)) return;
            HasConflict = false;
            ClearError();
            Carry(record, latest, read, say: true);
        }
        catch (Exception error)
        {
            if (!IsMine(owner)) return;
            _error = Text.Failure(error);
            _saveFailed = false;
        }
        IsBusy = false;
        Raise();
    }

    /// <summary>
    /// Carries the form over to a newer record, field by field: an edit stays, and every field left alone takes the newer value, so that a later save
    /// does not write an old value back over someone else's change.
    /// </summary>
    private void Carry(TRecord previous, TRecord latest, int read, bool say)
    {
        // Only a read begun after the last 404 and accepted by the editor can restore the source.
        if (latest.Id == Id && read > _missingThrough)
        {
            _acceptedRead = Math.Max(_acceptedRead, read);
            _missingThrough = 0;
        }
        if (previous.Etag != latest.Etag) ConfigurationChanged();
        Record = latest;
        var (next, outcome) = AdminTvReloadOutcome.Rebase(Fields, Draft!, DraftOf(previous), DraftOf(latest));
        Draft = next;
        Touched();
        if (Address.Replaces)
        {
            var address = Text.T("live.address.label");
            outcome = outcome with { Kept = [.. outcome.Kept, address] };
            if (previous.Etag != latest.Etag) outcome = outcome with { Overwrites = [.. outcome.Overwrites, address] };
        }
        // A later read of the same value must not erase a warning about an edit still on the form.
        if (Reloaded is { } prior)
            outcome = outcome with
            {
                Updated = [.. prior.Updated.Union(outcome.Updated)],
                Overwrites = [.. prior.Overwrites.Intersect(outcome.Kept).Union(outcome.Overwrites)],
            };
        if (say || Reloaded != null || outcome.Updated.Count > 0 || outcome.Overwrites.Count > 0) Reloaded = outcome;
        Settle();
    }

    /// <summary>Reads the source again: after a refresh, or after a write of another part of its page.</summary>
    private async Task RereadAsync()
    {
        if (Record is not { } asked || Owner is not { IsCurrent: true } owner) return;
        var listed = Status?.Etag;
        try
        {
            var (latest, read) = await ReadDetailAsync(owner);
            if (!IsMine(owner)) return;
            // Even a discarded detail can disprove the listed policy, but not a newer row or write that arrived during the read.
            if (Record.Etag != asked.Etag || HasConflict || IsDeleting || IsDeleted)
            {
                if (listed != latest.Etag && Status?.Etag == listed) ConfigurationChanged(listed);
                return;
            }
            var previous = Record;
            if (previous.Etag != latest.Etag || previous.Id != latest.Id || previous.Name != latest.Name) CloseDelete();
            // A write-only address cannot be compared. Only an explicit reload may move its precondition.
            if (Address.Replaces && previous.Etag != latest.Etag)
            {
                if (listed != latest.Etag && Status?.Etag == listed) ConfigurationChanged(listed);
                if (IsBusy) ConfigurationChanged(previous.Etag);
                else EnterConflict(previous.Etag);
                return;
            }
            Carry(previous, latest, read, say: false);
        }
        finally
        {
            if (IsMine(owner)) InvalidateLists();
        }
    }

    /// <summary>A write, or a refresh that ended, changed what the lists say.</summary>
    private protected void InvalidateLists()
    {
        Store.Invalidate();
        ListsChanged();
    }

    /// <summary>A part of the page that writes by itself has written: the source is read again. What it says when that fails is its own.</summary>
    public async Task SectionWroteAsync()
    {
        try { await RereadAsync(); }
        catch (Exception) { }
        Raise();
    }

    // --- On and off ---------------------------------------------------------------------------------

    public bool IsSwitching { get; private set; }
    public override bool IsWriting => IsBusy || IsSwitching || IsDeleting || Refresh.Phase == AdminTvRefreshPhase.Starting;
    /// <summary>Whether the switch of the page's header can be used.</summary>
    public bool CanSwitch => Record != null && !IsBusy && !HasConflict && !IsSwitching && !IsDeleted;

    private protected async Task<bool> SwitchAsync(bool enable)
    {
        if (IsSwitching || Record is not { } record || Owner is not { IsCurrent: true } owner) return false;
        IsSwitching = true;
        var landed = await AttemptAsync(async (lease, current) =>
        {
            var written = await WriteAsync(lease, current, AdminTvSourcesController.Enabled(enable), lease.Token);
            if (IsMine(lease)) Record = written;
            return written;
        }, ofEdits: false);
        if (!IsMine(owner)) return landed;
        IsSwitching = false;
        InvalidateLists();
        if (landed) Say(AdminTvSourcesToastKind.Success, Text.T(enable ? "live.detail.turnedOn" : "live.detail.turnedOff", ("name", record.Name)));
        Raise();
        return landed;
    }

    // --- Refreshing -------------------------------------------------------------------------------------

    /// <summary>The source as its status is told: the row of the list once a refresh ended since the page read its own. The form keeps the record.</summary>
    public TRecord? Status => Record is { } record ? Health.Latest(record, Listed) : null;
    public AdminTvRefreshState Refresh => _refresh?.State ?? AdminTvRefreshState.Idle;
    public bool IsRefreshing => Refresh.IsRunning;
    /// <summary>False while there is nothing to read: no address is stored.</summary>
    public bool CanRefresh => Status is { ConfigPresent: true } && !IsRefreshing && !IsAskingDelete && !IsDeleted;
    public IReadOnlyList<AdminTvSourceFact> StatusFacts => Status is { } status ? Health.StatusFacts(status, ImportDir, Time.GetUtcNow()) : [];
    public IReadOnlyList<AdminTvSourceLine> RefreshLines => Status is { } status ? Health.RefreshLines(Refresh, status) : [];
    /// <summary>A warning that stands while the source is as it is.</summary>
    public abstract string? StatusNotice { get; }
    public string Subtitle => Record is { } record ? Health.Subtitle(record, Status!) : "";

    public Task RefreshAsync() => Owner is { IsCurrent: true } owner && CanRefresh ? _refresh!.StartAsync(force: false, owner.Token) : Task.CompletedTask;
    /// <summary>Only reads the source again; it starts no refresh.</summary>
    public Task ReadStatusAgainAsync() => Owner is { IsCurrent: true } owner && _refresh is { } refresh ? refresh.ReadAgainAsync(owner.Token) : Task.CompletedTask;

    private void OnRefresh()
    {
        Settle();
        Raise();
    }

    /// <summary>The refresh that is held, while one is.</summary>
    public AdminTvHeldRefresh? Held => Status is { } status ? Health.Held(status) : null;
    public string? HeldText => Held is { } held ? Health.HeldText(held) : null;
    public string? HeldAgainText => Held is { } held ? Health.HeldAgainText(held) : null;

    // Both testing and applying a hold send only the ID. Never use a configuration known to be obsolete.
    private protected TRecord? TrustedStatus => !DetailMissing && Status is { ConfigPresent: true } status
        && !string.IsNullOrWhiteSpace(status.Etag) && !status.Etag.StartsWith("W/", StringComparison.Ordinal)
        && !_invalidEtags.Contains(status.Etag) ? status : null;
    public bool CanApplyHeld => CanRefresh && CurrentHeldScope != null;
    private sealed record HeldScope(string Etag, AdminTvHeldRefresh Held, long? RemoveAfterDays);
    private HeldScope? CurrentHeldScope => TrustedStatus is { } status && Health.Held(status) is { } held
        ? new(status.Etag, held, status is AdminTvSourceRecord source ? source.RemoveUnlistedAfterDays : null) : null;

    /// <summary>The question before it is applied anyway, while it is asked.</summary>
    public AdminTvSourceQuestion? AskingHeld => _askingHeld is { } asked && asked == CurrentHeldScope ? Health.HeldQuestion(asked.Held, asked.RemoveAfterDays) : null;

    public void AskHeld()
    {
        if (!CanRefresh || CurrentHeldScope is not { } scope) return;
        _askingHeld = scope;
        Raise();
    }

    public void CloseHeld()
    {
        if (_askingHeld == null) return;
        _askingHeld = null;
        Raise();
    }

    public Task ConfirmHeldAsync()
    {
        if (!CanRefresh || Owner is not { IsCurrent: true } owner || AskingHeld == null) return Task.CompletedTask;
        _askingHeld = null;
        return _refresh!.StartAsync(force: true, owner.Token);
    }

    private protected override void SharedChanged() => Settle();

    /// <summary>What follows from a newer record, a newer list or the end of a refresh.</summary>
    private protected virtual void Settle()
    {
        if (_askingHeld != null && _askingHeld != CurrentHeldScope) _askingHeld = null;
    }

    // --- Deleting -----------------------------------------------------------------------------------------

    private TRecord? _deleteRecord;
    public bool IsAskingDelete => _deleteRecord != null;
    public bool CanDelete => Record != null && !IsWriting && !HasConflict && !IsDeleted;
    public bool IsDeleting { get; private set; }
    /// <summary>Why it was not deleted, said in the question.</summary>
    public string? DeleteError { get; private set; }
    /// <summary>It is gone: the page goes back to its list.</summary>
    public bool IsDeleted { get; private set; }
    private protected abstract string DeleteText { get; }
    public AdminTvSourceQuestion? AskingDelete => _deleteRecord is { } record
        ? new(Text.T("live.detail.deleteTitle", ("name", record.Name)), DeleteText, Text.T("live.detail.delete"), true) : null;

    public void AskDelete()
    {
        if (!CanDelete || IsAskingDelete) return;
        _deleteRecord = Record;
        Raise();
    }

    public void CloseDelete()
    {
        if (!IsAskingDelete || IsDeleting) return;
        _deleteRecord = null;
        DeleteError = null;
        Raise();
    }

    public async Task ConfirmDeleteAsync()
    {
        if (!CanDelete || _deleteRecord is not { } record || Owner is not { IsCurrent: true } owner) return;
        if (Record!.Id != record.Id || Record.Etag != record.Etag || Record.Name != record.Name)
        {
            CloseDelete();
            return;
        }
        IsBusy = IsDeleting = true;
        DeleteError = null;
        Raise();
        try
        {
            await DeleteAsync(owner, record, owner.Token);
            if (!IsMine(owner)) return;
            IsDeleted = true;
            _deleteRecord = null;
            // The source itself is not read again: it is gone.
            Store.Invalidate();
            Say(AdminTvSourcesToastKind.Success, Text.T("live.detail.deleted", ("name", record.Name)));
        }
        catch (Exception error)
        {
            if (!IsMine(owner)) return;
            if (error is ApiException { StatusCode: 412 })
            {
                _deleteRecord = null;
                EnterConflict(record.Etag);
            }
            else DeleteError = Text.Failure(error);
        }
        IsBusy = IsDeleting = false;
        Raise();
    }

    private protected override void Clear()
    {
        _refresh?.Dispose();
        _refresh = null;
        Record = null;
        Draft = null;
        Address = AdminTvAddressDraft.Keep;
        Problem = null;
        Reloaded = null;
        LoadError = DeleteError = null;
        _deleteRecord = null;
        _askingHeld = null;
        _invalidEtags.Clear();
        _detailRead = _acceptedRead = _missingThrough = 0;
        NameMissing = NotFound = IsBusy = HasConflict = IsSwitching = IsDeleting = IsDeleted = false;
        ClearError();
    }
}
