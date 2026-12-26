using System.Text.Json.Nodes;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using Health = SiloPlayer.Core.Services.Admin.AdminTvSourceHealth;
using Text = SiloPlayer.Core.Services.Admin.AdminTvSourcesText;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>What a save asks before it goes ahead.</summary>
public enum AdminTvSaveQuestionKind
{
    /// <summary>It numbers the source's channels again, from <c>Value</c>.</summary>
    Renumber,
    /// <summary>It lowers the removal window to <c>Value</c> days, which makes channels due.</summary>
    Lower,
}

/// <param name="Count">How many channels it is about.</param>
public sealed record AdminTvSaveQuestion(AdminTvSaveQuestionKind Kind, long Count, long Value)
{
    public AdminTvSourceQuestion Question => Kind == AdminTvSaveQuestionKind.Renumber
        ? new(Text.T("live.numbers.confirmTitle"), Text.Counted("live.numbers.confirmBody", Count, ("start", Text.Digits(Value))), Text.T("live.numbers.confirm"), false)
        : new(Text.T("live.lower.confirmTitle"), Text.Counted(Value == 0 ? "live.lower.confirmBodyZero" : "live.lower.confirmBody", Count), Text.T("live.lower.confirm"), true);
}

/// <summary>The page of one channel source (WebUI <c>AdminTvSourceDetail</c>).</summary>
public sealed class AdminTvSourceEditor(AdminTvSourcesApi api, AdminTvSourcesStore store, AdminMonitorAuthority authority, TimeProvider? time = null)
    : AdminTvRecordEditor<AdminTvSourceRecord, AdminTvSourceDraft>(api, store, authority, time)
{
    private bool _limitWrong;
    private bool _startWrong;
    private bool _daysWrong;
    private AdminTvSourcesWatching? _watching;
    /// <summary>Moves with every new address: a test answers for the one that was stored when it began.</summary>
    private int _addressVersion;
    private string? _testEtag;
    private readonly HashSet<string> _invalidTestEtags = new(StringComparer.Ordinal);
    private bool _testSourceMissing;

    private protected override async Task<AdminTvSourceRecord> ReadAsync(MonitorAuthorityLease owner, string id, CancellationToken ct)
    {
        // Only a detail read started after the verification 404 can restore testing.
        var missing = _testSourceMissing;
        var record = await Api.SourceAsync(owner, id, ct);
        if (missing && IsMine(owner) && record.Id == id) _testSourceMissing = false;
        return record;
    }

    private protected override Task<AdminTvSourceRecord> WriteAsync(MonitorAuthorityLease owner, AdminTvSourceRecord record, JsonObject patch, CancellationToken ct) =>
        Api.UpdateSourceAsync(owner, record, patch, ct);
    private protected override Task DeleteAsync(MonitorAuthorityLease owner, AdminTvSourceRecord record, CancellationToken ct) => Api.DeleteSourceAsync(owner, record, ct);
    private protected override Task<AdminTvSourcesJob> StartRefreshAsync(MonitorAuthorityLease owner, string id, bool force, CancellationToken ct) => Api.RefreshSourceAsync(owner, id, force, ct);
    private protected override IReadOnlyList<AdminTvSourceRecord>? Listed => Store.Sources.Value;
    private protected override AdminTvSourceDraft DraftOf(AdminTvSourceRecord record) => AdminTvSourceDraft.Of(record);
    private protected override IReadOnlyList<AdminTvDraftField<AdminTvSourceDraft>> Fields => AdminTvSourceDraft.Fields;
    private protected override bool EditsDetails(AdminTvSourceDraft draft, AdminTvSourceRecord record) => draft.Edits(record);
    private protected override bool IsPlaced(string field) => field is "name" or "stream_limit" or "number_start" or "remove_unlisted_after_days"
        || field.StartsWith("playlist", StringComparison.Ordinal) || field.StartsWith("tuner", StringComparison.Ordinal);
    private protected override string DeleteText => Text.Counted("live.detail.deleteSourceDescription", Status!.ChannelCount);
    public override AdminTvAddressKind AddressKind => Record is { IsTuner: true } ? AdminTvAddressKind.Tuner : AdminTvAddressKind.Playlist;

    // --- The form ------------------------------------------------------------------

    public string? LimitError => _limitWrong ? Text.T("live.field.streamLimitInvalid") : Refusals.GetValueOrDefault("stream_limit");
    public string? NumberStartError => _startWrong ? Text.T("live.field.numberStartInvalid") : Refusals.GetValueOrDefault("number_start");
    public string? RemoveDaysError => _daysWrong ? Text.T("live.field.removeUnlistedInvalid") : Refusals.GetValueOrDefault("remove_unlisted_after_days");
    public override bool HasRefusal => base.HasRefusal || _limitWrong || _startWrong || _daysWrong;

    public void SetName(string name)
    {
        if (Draft is not { } draft || draft.Name == name) return;
        NameMissing = false;
        Edit(draft with { Name = name }, "name");
    }

    public void SetStreamLimit(string limit)
    {
        if (Draft is not { } draft || draft.StreamLimit == limit) return;
        _limitWrong = false;
        Edit(draft with { StreamLimit = limit }, "stream_limit");
    }

    public void SetRefreshEvery(long seconds) => Change(draft => draft with { RefreshSeconds = seconds });
    public void SetNumberMode(string mode) => Change(draft => draft with { NumberMode = mode });

    public void SetNumberStart(string start)
    {
        if (Draft is not { } draft || draft.NumberStart == start) return;
        _startWrong = false;
        Edit(draft with { NumberStart = start }, "number_start");
    }

    public void SetNewChannels(string choice)
    {
        if (Record is not { } record) return;
        Change(draft => draft.WithNewChannels(choice, record));
        SyncGroups();
        Raise();
    }

    public void SetInferKinds(bool on) => Change(draft => draft with { InferKinds = on });

    public void SetRemoveDays(string days)
    {
        if (Draft is not { } draft || draft.RemoveDays == days) return;
        _daysWrong = false;
        Edit(draft with { RemoveDays = days }, "remove_unlisted_after_days");
    }

    public void SetChangesHeavily(bool on) => Change(draft => draft with { ChangesHeavily = on });

    internal void SetFollowedGroups(IReadOnlyList<string> groups)
    {
        if (Draft is { } draft) Edit(draft with { FollowedGroups = AdminTvSourceDraft.Followed(groups) }, "followed_groups");
    }

    private void Change(Func<AdminTvSourceDraft, AdminTvSourceDraft> change)
    {
        if (Draft is { } draft) Edit(change(draft));
    }

    /// <summary>The groups to follow, while new channels are enabled by group.</summary>
    public AdminTvFollowedGroups? Groups { get; private set; }

    private void SyncGroups()
    {
        if (Draft?.NewChannels == "groups" && Record != null && Owner is { IsCurrent: true } owner)
        {
            Groups ??= new(this, owner);
            Groups.Follow();
            return;
        }
        Groups?.Dispose();
        Groups = null;
    }

    private protected override void ResetForm(AdminTvSourceRecord record)
    {
        base.ResetForm(record);
        _limitWrong = _startWrong = _daysWrong = false;
        SyncGroups();
    }

    private protected override void Loaded() => SyncGroups();

    // --- Saving ----------------------------------------------------------------------

    // The form owns the write validator, but a list poll can change the impact without changing that validator.
    // Compare the normalized edits (including group contents), not the objects parsed by each detail read.
    private sealed record SaveScope(string Id, string Etag, string Details, AdminTvAddressDraft Address,
        string StatusEtag, DateTimeOffset? LastRefresh, long Channels, long Present, long Due);
    private SaveScope? CurrentSaveScope => Record is { } record && Draft is { } draft && Status is { } status
        ? new(record.Id, record.Etag, draft.Patch(record, AdminTvAddressDraft.Keep).ToJsonString(), Address,
            status.Etag, status.LastRefreshAt, status.ChannelCount, status.PresentCount, status.RemovalDueCount) : null;
    private (SaveScope Scope, AdminTvSaveQuestion Question)? _askingSave;

    /// <summary>What the save asks first, while it does.</summary>
    public AdminTvSaveQuestion? AskingSave => _askingSave?.Question;

    public void CloseSaveQuestion()
    {
        if (AskingSave == null) return;
        _askingSave = null;
        Raise();
    }

    /// <summary>Goes ahead with the save. What was agreed to is not asked twice.</summary>
    public Task ConfirmSaveAsync()
    {
        if (_askingSave is not { } asked) return Task.CompletedTask;
        CloseSaveQuestion();
        return SaveAsync(asked);
    }

    public Task SaveAsync() => SaveAsync(null);

    /// <summary>
    /// Saves the details. A save that numbers the source's channels again, or that lowers the removal window so that channels no longer listed become
    /// due, is asked about first.
    /// </summary>
    private async Task SaveAsync((SaveScope Scope, AdminTvSaveQuestion Question)? approved)
    {
        if (IsBusy || HasConflict || Owner is not { IsCurrent: true } owner || Record is not { } record || Draft is not { } draft || CurrentSaveScope is not { } scope) return;
        if (approved is { } prior && prior.Scope != scope)
        {
            SavePreviewChanged();
            Raise();
            return;
        }
        Problem = scope.Address.Problem();
        NameMissing = draft.Name.Trim().Length == 0;
        _limitWrong = !record.IsTuner && AdminTvSourceDraft.ParseStreamLimit(draft.StreamLimit) == null;
        _startWrong = draft.NumberMode == "list_order" && AdminTvSourceDraft.ParseNumberStart(draft.NumberStart) == null;
        _daysWrong = AdminTvSourceDraft.ParseRemoveDays(draft.RemoveDays) == null;
        AdminTvSourceField? wrong = NameMissing ? AdminTvSourceField.Name : _limitWrong ? AdminTvSourceField.StreamLimit : _startWrong ? AdminTvSourceField.NumberStart
            : _daysWrong ? AdminTvSourceField.RemoveDays : Problem != null ? AdminTvSourceField.Address : null;
        if (wrong is { } field)
        {
            Raise();
            AskFocus(field);
            return;
        }
        var patch = draft.Patch(record, scope.Address);
        // Saving numbers the source's channels again: the server does it at once.
        if (approved == null && scope.Channels > 0 && (draft.NumberMode == "list_order" && patch.ContainsKey("number_mode") || patch.ContainsKey("number_start")))
        {
            _askingSave = (scope, new(AdminTvSaveQuestionKind.Renumber, scope.Channels, AdminTvSourceDraft.ParseNumberStart(draft.NumberStart) ?? record.NumberStart));
            Raise();
            return;
        }
        var lowerTo = approved?.Question.Kind != AdminTvSaveQuestionKind.Lower && patch["remove_unlisted_after_days"]?.GetValue<long>() is { } days
            && days < record.RemoveUnlistedAfterDays ? days : (long?)null;
        AdminTvSourceRecord? written = null;
        // The count a lower window asks about is read as part of the save, busy.
        var saved = await AttemptAsync(async (lease, current) =>
        {
            if (lowerTo is { } window)
            {
                var due = await Api.RemovalDueAsync(lease, Id, window, lease.Token);
                if (!IsMine(lease)) return null;
                if (scope != CurrentSaveScope)
                {
                    SavePreviewChanged();
                    return null;
                }
                if (due > 0)
                {
                    _askingSave = (scope, new(AdminTvSaveQuestionKind.Lower, due, window));
                    return null;
                }
            }
            written = await WriteEditsAsync(lease, current, patch);
            return written;
        }, ofEdits: true);
        if (!IsMine(owner) || AskingSave != null) return;
        // The lineup shows the source's name and its channels too.
        InvalidateLists();
        if (saved)
        {
            Reloaded = null;
            _tested = null;
            SyncGroups();
            // The server's count, as written, which the page's own may not have foreseen.
            Say(AdminTvSourcesToastKind.Success, written?.TurnedOn is > 0 and var turnedOn ? Text.Counted("live.detail.savedTurnedOn", turnedOn) : Text.T("live.detail.saved"));
        }
        Raise();
        if (saved) AskFocus(AdminTvSourceField.Details);
    }

    // --- Trying the stored address --------------------------------------------------------

    // On a timestamp tie a cached list and a fresh detail read can disagree. Wait for the list to catch up.
    private AdminTvSourceRecord? TestSource => !IsDeleted && !_testSourceMissing && Status is { ConfigPresent: true } status
        && !string.IsNullOrWhiteSpace(status.Etag) && !status.Etag.StartsWith("W/", StringComparison.Ordinal)
        && !_invalidTestEtags.Contains(status.Etag) && status.Etag == SectionSource?.Etag ? status : null;
    private bool TestIsCurrent => _testEtag != null && _testEtag == TestSource?.Etag;
    private AdminTvSourcesTestResult? _tested;
    private string? _testError;
    public bool IsTesting { get; private set; }
    public bool CanTest => !IsTesting && TestSource != null;
    public string TestLabel => Text.T(IsTesting ? "live.test.running" : "live.test.run");
    public AdminTvSourceTestText? Tested => _tested != null && TestIsCurrent ? Health.TestText(_tested) : null;
    public string? TestError => _testSourceMissing ? Text.T("live.detail.notFoundTitle") : _testError != null && TestIsCurrent ? _testError : null;

    private protected override void ConfigurationChanged(string? invalidatedEtag = null)
    {
        if (HasConflict) _askingSave = null;
        if (invalidatedEtag != null) _invalidTestEtags.Add(invalidatedEtag);
        _addressVersion++;
        _testEtag = null;
        _tested = null;
        _testError = null;
    }

    public async Task TestAsync()
    {
        if (IsTesting || TestSource is not { } source || Owner is not { IsCurrent: true } owner) return;
        var asked = _addressVersion;
        _testEtag = source.Etag;
        IsTesting = true;
        _testError = null;
        _tested = null;
        Raise();
        AdminTvSourcesTestResult? result = null;
        Exception? failed = null;
        try { result = await Api.TestSourceAsync(owner, Id, owner.Token); }
        catch (Exception error) { failed = error; }
        if (!IsMine(owner)) return;
        // The test POST only names the source. Check the stored version again before attributing its answer to the displayed address.
        AdminTvSourceRecord? verified = null;
        if (_addressVersion == asked && TestIsCurrent)
        {
            try { verified = await Api.SourceAsync(owner, Id, owner.Token); }
            catch (ApiException error) when (error.StatusCode == 404)
            {
                if (!IsMine(owner)) return;
                _testSourceMissing = true;
                ConfigurationChanged();
                Store.Sources.Invalidate();
            }
            catch (Exception) { }
            if (!IsMine(owner)) return;
        }
        IsTesting = false;
        // A shared read may have finished before its notification reaches the page thread.
        if (_addressVersion == asked && TestIsCurrent)
        {
            if (verified == null) _testError = Text.T("live.test.unverified");
            else if (verified.Id != source.Id || !verified.ConfigPresent || verified.Etag != source.Etag)
            {
                ConfigurationChanged(source.Etag);
                Store.Sources.Invalidate();
            }
            else
            {
                _tested = result;
                _testError = failed == null ? null : Text.Failure(failed);
            }
        }
        Raise();
    }

    // --- On and off --------------------------------------------------------------------------

    /// <summary>The question before the source is turned on or off, while it is asked.</summary>
    public AdminTvSourceSwitch? AskingSwitch { get; private set; }

    public void AskSwitch(bool enable)
    {
        if (!CanSwitch || AskingSwitch != null || Record is not { } record || record.Enabled == enable) return;
        AskingSwitch = new(Store, record, enable, OnShared, !Shown);
        Raise();
    }

    public void CloseSwitch()
    {
        if (AskingSwitch is not { Working: false } asking) return;
        asking.Dispose();
        AskingSwitch = null;
        Raise();
    }

    public async Task ConfirmSwitchAsync()
    {
        if (AskingSwitch is not { Working: false } asking || Owner is not { IsCurrent: true } owner) return;
        asking.Working = true;
        var landed = await SwitchAsync(asking.Enable);
        if (!IsMine(owner)) return;
        asking.Working = false;
        if (landed && asking.Enable) _ = WarnSharedNumbersAsync(owner, Id);
        CloseSwitch();
    }

    // --- What else the page says ------------------------------------------------------------------

    /// <summary>
    /// The address was replaced on a source that is on, and the server has yet to read it. A new address makes the channels' own unusable, so the server
    /// refreshes by itself even without a schedule.
    /// </summary>
    private bool IsReplacing => Record is { Enabled: true, ConfigPresent: true, IsNeverRefreshed: true, ChannelCount: > 0 };

    public override string? StatusNotice => IsReplacing ? Text.T("live.refresh.pendingAddress") : Status is { RemovalStalled: true } ? Text.T("live.refresh.removalStalled") : null;

    /// <summary>The source has no channels and was never read: its refresh is what loads the channels to choose from.</summary>
    public bool IsReview => Status is { ChannelCount: 0, IsNeverRefreshed: true };
    public string RefreshLabel => Text.T(IsRefreshing ? "live.refresh.running" : IsReview ? "setup.review" : "live.refresh.now");

    /// <summary>
    /// A channel of the source rests because the source sent a short clip in a loop: what a provider sends an account that has expired or is at its
    /// connection limit.
    /// </summary>
    public bool IsRepeatingClip => (_watching?.Data?.Resting ?? []).Any(channel => channel.SourceId == Id && channel.Reason == "repeating_clip");

    public string SettingsSummary => Record is { } record ? Health.SettingsSummary(record) : "";

    /// <summary>Who may watch it.</summary>
    public AdminTvSourceReach? Reach { get; private set; }

    // --- For the section of its channels -------------------------------------------------------------

    /// <summary>The source as the section of its channels shows it: the row of the list unless an edit made here is newer.</summary>
    public AdminTvSourceRecord? SectionSource => Record is { } record
        ? Listed?.FirstOrDefault(row => row.Id == record.Id) is { } listed && listed.UpdatedAt >= record.UpdatedAt ? listed : record : null;
    public IReadOnlyList<AdminTvGuideSourceRecord> GuideSources => Store.Guides.Value ?? [];
    /// <summary>The source was just added and has been read, and so have the guides there are: its channels are matched to them once.</summary>
    public bool ShouldMatchNow => JustAdded && Record is { IsNeverRefreshed: false } && !IsRefreshing && Store.Guides.Answered && !Store.Guides.IsReading;

    // --- Following ------------------------------------------------------------------------------------

    private protected override void Opened(MonitorAuthorityLease owner)
    {
        _watching = new(Store, OnShared, !Shown);
        Reach = new(this, owner);
    }

    private protected override void Settle()
    {
        base.Settle();
        // A poll can see a replacement before the form is reloaded. Never move the draft's validator with it.
        if (_testEtag != null && !TestIsCurrent) ConfigurationChanged();
        // The result of the server's own refresh of a new address comes with the list, for the record this form still holds.
        if (IsReplacing && !IsRefreshing && Listed?.FirstOrDefault(row => row.Id == Id) is { IsNeverRefreshed: false } listed && listed.Etag == Record!.Etag) Record = listed;
        if (_askingSave is { } asked && asked.Scope != CurrentSaveScope)
        {
            _askingSave = null;
            SavePreviewChanged();
        }
        SyncGroups();
    }

    private protected override void ListsChanged()
    {
        Groups?.Invalidate();
        _ = Reach?.ReadAgainAsync();
    }

    private protected override void ShownChanged()
    {
        if (_watching != null) _watching.Paused = !Shown;
        if (AskingSwitch != null) AskingSwitch.Paused = !Shown;
        Groups?.Follow();
    }

    private protected override void Clear()
    {
        base.Clear();
        _watching?.Dispose();
        _watching = null;
        AskingSwitch?.Dispose();
        AskingSwitch = null;
        _askingSave = null;
        Groups?.Dispose();
        Groups = null;
        Reach?.Dispose();
        Reach = null;
        _invalidTestEtags.Clear();
        _testSourceMissing = false;
        _testEtag = null;
        _tested = null;
        _testError = null;
        IsTesting = _limitWrong = _startWrong = _daysWrong = false;
    }
}
