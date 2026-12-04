using SiloPlayer.Core.Api;

namespace SiloPlayer.Core.Services.Admin.Users;

public sealed record AdminUsersReconciliation(AdminUsersOperation Operation, string? AccountId, string? Path, bool Collection, bool CanReadBack)
{
    public bool GroupReadUnavailable { get; internal init; }
    public bool GroupEditsVerified { get; internal init; }
    public bool? RequestedPinned { get; internal init; }
    public string? ReviewedGroupId { get; internal init; }
    public string? ReviewedProviderInstallationId { get; internal init; }
    public bool ReviewedMappingOn { get; internal init; }
}

public sealed record GroupManagementFigureRead(string Path, AdminUsersDocument? Document);
// RequestDefaults is present when a figures set was staged; an empty document means the set was withheld.
public sealed record GroupManagementReadback(GroupManagementRead Management, AdminUserReview? Account = null, AdminUsersReconciliation? Receipt = null,
    GroupManagementFigureRead? GroupQuota = null, GroupManagementFigureRead? Usage = null,
    GroupManagementFigureRead? AccountQuota = null, GroupManagementFigureRead? RequestDefaults = null,
    GroupManagementFigureRead? AccountQuotaBaseline = null);

// A replaced page must not forget a lost receipt or race a receipt that is still arriving.
internal sealed class AdminUsersReceiptReviews
{
    private readonly Dictionary<(string Account, AdminUsersOperation Family), AdminUsersReconciliation> _pending = [];
    private readonly HashSet<string> _figuresToRefresh = [];
    internal readonly SemaphoreSlim Writer = new(1, 1);
    private readonly Dictionary<string, SemaphoreSlim> _groupWriters = [];

    internal SemaphoreSlim GroupWriter(string account)
    {
        lock (_pending)
        {
            if (!_groupWriters.TryGetValue(account, out var writer)) _groupWriters.Add(account, writer = new(1, 1));
            return writer;
        }
    }

    private static AdminUsersOperation Family(AdminUsersOperation operation) =>
        operation == AdminUsersOperation.ResetEmail ? AdminUsersOperation.ResetLink : operation;
    internal static bool Tracks(AdminUsersOperation operation) =>
        operation is AdminUsersOperation.ViewAs or AdminUsersOperation.ResetLink or AdminUsersOperation.ResetEmail or AdminUsersOperation.SetGroupManagement;
    internal bool Any { get { lock (_pending) return _pending.Count != 0; } }
    internal bool RequiresSeparateVerification { get { lock (_pending) return _pending.Values.Any(pending => !pending.CanReadBack); } }
    internal AdminUsersReconciliation? Find(string account, AdminUsersOperation operation)
    {
        lock (_pending) return _pending.GetValueOrDefault((account, Family(operation)));
    }
    internal bool NeedsFiguresRefresh(string account)
    {
        lock (_pending) return _figuresToRefresh.Contains(account);
    }
    internal void SetFiguresRefresh(string account, AdminUsersReconciliation? receipt, bool required)
    {
        lock (_pending)
        {
            if (!ReferenceEquals(_pending.GetValueOrDefault((account, AdminUsersOperation.SetGroupManagement)), receipt)) return;
            if (required) _figuresToRefresh.Add(account);
            else _figuresToRefresh.Remove(account);
        }
    }
    internal AdminUsersReconciliation Record(string account, AdminUsersOperation operation, bool? requestedPinned = null, string? reviewedGroupId = null,
        string? reviewedProviderInstallationId = null, bool reviewedMappingOn = false)
    {
        var group = operation == AdminUsersOperation.SetGroupManagement;
        var pending = new AdminUsersReconciliation(operation, account, group ? AdminUsersGroupManagement.Path(account) : null, false, group)
            { RequestedPinned = requestedPinned, ReviewedGroupId = reviewedGroupId, ReviewedProviderInstallationId = reviewedProviderInstallationId,
                ReviewedMappingOn = reviewedMappingOn };
        lock (_pending) _pending[(account, Family(operation))] = pending;
        return pending;
    }
    internal void MarkGroupReadUnavailable(AdminUsersReconciliation pending)
    {
        if (pending.AccountId is not { } account || pending.GroupReadUnavailable) return;
        var key = (account, AdminUsersOperation.SetGroupManagement);
        lock (_pending)
            if (ReferenceEquals(_pending.GetValueOrDefault(key), pending)) _pending[key] = pending with { GroupReadUnavailable = true };
    }
    internal AdminUsersReconciliation? PresentGroupMismatch(AdminUsersReconciliation pending)
    {
        if (pending.AccountId is not { } account) return null;
        var key = (account, AdminUsersOperation.SetGroupManagement);
        lock (_pending)
        {
            if (!ReferenceEquals(_pending.GetValueOrDefault(key), pending)) return null;
            if (!pending.GroupReadUnavailable) return pending;
            return _pending[key] = pending with { GroupReadUnavailable = false, GroupEditsVerified = false };
        }
    }
    internal void VerifyGroupEdits(AdminUsersReconciliation pending)
    {
        if (pending.AccountId is not { } account || !pending.GroupReadUnavailable) return;
        var key = (account, AdminUsersOperation.SetGroupManagement);
        lock (_pending)
            if (ReferenceEquals(_pending.GetValueOrDefault(key), pending)) _pending[key] = pending with { GroupEditsVerified = true };
    }
    internal bool Accept(AdminUsersReconciliation pending)
    {
        if (pending.AccountId is not { } account) return false;
        var key = (account, Family(pending.Operation));
        lock (_pending)
            return ReferenceEquals(_pending.GetValueOrDefault(key), pending) && _pending.Remove(key);
    }
}

public sealed class AdminUsersWorkspace : IDisposable
{
    private static long _nextGeneration;
    private readonly AdminMonitorAuthority _authority;
    private readonly AdminAuthorityLifetime _lifetime;
    private readonly SemaphoreSlim _foreground = new(1, 1);
    private TaskCompletionSource? _readsDrained;
    private int _readers;
    private CancellationTokenSource? _location;
    private long _generation;
    private bool _disposed;
    private bool _needsReview;
    private bool _outcomeUnknown;
    private long? _epoch;
    private AdminUsersReconciliation? _reconciliation;
    private readonly object _gate = new();
    private int _active;
    public event Action? Retired;
    public bool NeedsReview { get { lock (_gate) return _needsReview || CurrentReceiptReviews?.Any == true; } }
    public bool OutcomeUnknown { get { lock (_gate) return _outcomeUnknown || CurrentReceiptReviews?.Any == true; } }
    public bool NeedsReloadReview { get { lock (_gate) return _needsReview; } }
    public AdminUsersReconciliation? Reconciliation { get { lock (_gate) return _reconciliation; } }
    private AdminUsersReceiptReviews? CurrentReceiptReviews => _epoch is long epoch ? _authority.UsersReceiptReviews(epoch) : null;
    public AdminUsersReconciliation? ReceiptReview(string? account, AdminUsersOperation operation)
    {
        lock (_gate) return account == null || !AdminUsersReceiptReviews.Tracks(operation) ? null : CurrentReceiptReviews?.Find(account, operation);
    }
    public bool NeedsGroupReadback(string account) => ReceiptReview(account, AdminUsersOperation.SetGroupManagement) != null;
    public bool NeedsGroupFiguresRefresh(string account)
    {
        lock (_gate) return CurrentReceiptReviews?.NeedsFiguresRefresh(account) == true;
    }
    public void AcceptGroupFiguresReadback(long generation, GroupManagementReadback readback)
    {
        lock (_gate)
        {
            if (!IsCurrent(generation)) throw new MonitorAuthorityRetiredException();
            if (readback.Account is { } account && readback.RequestDefaults is { } defaults)
                CurrentReceiptReviews?.SetFiguresRefresh(account.User.Text("id"), readback.Receipt, required: defaults.Document == null);
        }
    }

    private static bool ConflictsWithGroupManagement(AdminUsersWrite write) => write.Operation switch
    {
        AdminUsersOperation.SetGroupManagement or AdminUsersOperation.LinkIdentity or AdminUsersOperation.UnlinkIdentity => true,
        AdminUsersOperation.UpdateAccount or AdminUsersOperation.UpdatePolicy =>
            write.Body?.ContainsKey("access_group_id") == true || write.Body?.ContainsKey("role") == true,
        _ => false,
    };

    public bool NeedsGroupReviewFor(string account, AdminUsersWrite write) => ConflictsWithGroupManagement(write) &&
        ReceiptReview(account, AdminUsersOperation.SetGroupManagement) is { } pending &&
        (write.Operation == AdminUsersOperation.SetGroupManagement || !pending.GroupEditsVerified);

    public bool NeedsReviewFor(string? account, AdminUsersOperation operation)
    {
        lock (_gate) return _needsReview || ReceiptReview(account, operation) != null;
    }
    public bool OutcomeUnknownFor(string? account, AdminUsersOperation operation)
    {
        lock (_gate) return _outcomeUnknown || ReceiptReview(account, operation) != null;
    }
    public long Generation { get { lock (_gate) return _generation; } }
    public long? EpochOf(long generation)
    {
        lock (_gate) return IsCurrent(generation) ? _lifetime.Owner?.Epoch : null;
    }
    public CancellationToken Token { get { lock (_gate) return _disposed ? new CancellationToken(true) : _location?.Token ?? new CancellationToken(true); } }
    public void AcceptReviewedReadback(long generation)
    {
        lock (_gate)
        {
            if (!IsCurrent(generation)) throw new MonitorAuthorityRetiredException();
            if (_outcomeUnknown || _reconciliation == null && CurrentReceiptReviews?.RequiresSeparateVerification == true)
                throw new AdminUsersReviewRequiredException();
            ClearReviewRequirement();
        }
    }
    public void AcceptReloadReadback(long generation, string? accountId, string? path, bool complete = true)
    {
        lock (_gate)
        {
            if (!IsCurrent(generation)) throw new MonitorAuthorityRetiredException();
            if (_reconciliation is { CanReadBack: true } pending && pending.AccountId == accountId && pending.Path == path &&
                (!pending.Collection || complete)) ClearReviewRequirement();
        }
    }
    public void AcceptVerifiedOutcome(long generation, AdminUsersReconciliation pending)
    {
        lock (_gate)
        {
            if (!IsCurrent(generation)) throw new MonitorAuthorityRetiredException();
            if (pending.Collection && ReferenceEquals(_reconciliation, pending)) ClearReviewRequirement();
            else if (!pending.CanReadBack) CurrentReceiptReviews?.Accept(pending);
            else if (pending.GroupReadUnavailable)
                // Separate verification permits ordinary edits, but cannot confirm the pin or permit another pin/unpin.
                CurrentReceiptReviews?.VerifyGroupEdits(pending);
        }
    }
    public bool AcceptGroupReadback(long generation, AdminUsersReconciliation pending)
    {
        lock (_gate)
        {
            if (!IsCurrent(generation)) throw new MonitorAuthorityRetiredException();
            return pending.Operation == AdminUsersOperation.SetGroupManagement && CurrentReceiptReviews?.Accept(pending) == true;
        }
    }
    public AdminUsersReconciliation? PresentGroupMismatch(long generation, AdminUsersReconciliation pending)
    {
        lock (_gate)
        {
            if (!IsCurrent(generation)) throw new MonitorAuthorityRetiredException();
            return pending.Operation == AdminUsersOperation.SetGroupManagement ? CurrentReceiptReviews?.PresentGroupMismatch(pending) : null;
        }
    }
    private void ClearReviewRequirement()
    {
        _needsReview = _outcomeUnknown = false;
        _reconciliation = null;
    }
    public bool IsCurrent(long generation)
    {
        lock (_gate) return !_disposed && generation == _generation && _location is { IsCancellationRequested: false } && _lifetime.Owner is { IsCurrent: true };
    }

    public AdminUsersWorkspace(AdminMonitorAuthority authority)
    {
        _authority = authority;
        _lifetime = new(authority);
        _lifetime.Retired += AuthorityRetired;
    }
    public long Activate(bool preserveReview = false)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _location?.Cancel();
            _location?.Dispose(); _location = null;
            _generation = Interlocked.Increment(ref _nextGeneration);
            _lifetime.Resume();
            var owner = _lifetime.Open();
            _location = CancellationTokenSource.CreateLinkedTokenSource(owner.Token);
            if (!preserveReview || _epoch != owner.Epoch) ClearReviewRequirement();
            _epoch = owner.Epoch;
            return _generation;
        }
    }
    public Task<T> ReadAsync<T>(long generation, Func<MonitorAuthorityLease, CancellationToken, Task<T>> read) =>
        RunAsync(generation, read, exclusive: false);

    private async Task<T> RunAsync<T>(long generation, Func<MonitorAuthorityLease, CancellationToken, Task<T>> action, bool exclusive)
    {
        CancellationToken token;
        lock (_gate)
        {
            if (!IsCurrent(generation)) throw new MonitorAuthorityRetiredException();
            token = _location!.Token; _active++;
        }
        var entered = false;
        var reading = false;
        try
        {
            await _foreground.WaitAsync(token).ConfigureAwait(false); entered = true;
            if (!IsCurrent(generation)) throw new MonitorAuthorityRetiredException();
            if (exclusive)
            {
                // Keep admission closed while existing reads drain and throughout the reviewed write.
                Task? drain;
                lock (_gate) drain = _readsDrained?.Task;
                if (drain != null) await drain.WaitAsync(token).ConfigureAwait(false);
            }
            else
            {
                lock (_gate)
                {
                    if (_readers++ == 0) _readsDrained = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    reading = true;
                }
                _foreground.Release(); entered = false;
            }
            if (!IsCurrent(generation)) throw new MonitorAuthorityRetiredException();
            using var lease = _lifetime.CaptureAction();
            var value = await action(lease, token).ConfigureAwait(false);
            if (!IsCurrent(generation)) throw new MonitorAuthorityRetiredException();
            token.ThrowIfCancellationRequested();
            return value;
        }
        finally
        {
            if (entered) _foreground.Release();
            lock (_gate)
            {
                if (reading && --_readers == 0)
                {
                    _readsDrained!.SetResult();
                    _readsDrained = null;
                }
                _active--;
                if (_disposed && _active == 0) _foreground.Dispose();
            }
        }
    }
    public Task<GroupManagementReadback> ReadGroupManagementAsync(long generation, AdminUsersApi api,
        AdminUsersGroupManagementReader reader, string account, bool isAdmin, bool reprobeUnsupported = false) =>
        RunAsync<GroupManagementReadback>(generation, async (lease, token) =>
        {
            var receipts = _authority.UsersReceiptReviews(lease.Epoch) ?? throw new MonitorAuthorityRetiredException();
            var writer = receipts.GroupWriter(account);
            await writer.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var pending = receipts.Find(account, AdminUsersOperation.SetGroupManagement);
                var management = isAdmin && pending == null ? new GroupManagementRead(GroupManagementReadKind.Unavailable) :
                    await reader.ReadAsync(api, lease, account, token, reprobeUnsupported).ConfigureAwait(false);
                if (pending == null && !receipts.NeedsFiguresRefresh(account)) return new(management);
                // Keep separate verification until a page publishes a stable readback. Retry once on control or assignment drift.
                for (var attempt = 0; ; attempt++)
                {
                    var before = management.State;
                    if (pending != null && before == null) return Incomplete(pending, management);
                    var review = await api.ReviewAsync(lease, account, token).ConfigureAwait(false);
                    if (!AdminUsersRules.Available(review.Capabilities)) return new(management, review);
                    if (!AdminUsersApi.HasStrongValidator(review.ETag)) return MissingAccountValidator();
                    // Bracket usage (or the staging point when usage is unsupported) with the independently versioned policy layers.
                    var requestUser = "/api/v2/admin/request-users/" + AdminUsersApi.Segment(account);
                    var layers = await Task.WhenAll(
                        ReadFigureAsync(requestUser + "/limit"),
                        ReadFigureAsync(AdminUsersGroupManagement.GroupQuotaPath(review.User)),
                        ReadFigureAsync("/api/v2/admin/request-settings")).ConfigureAwait(false);
                    var usage = await ReadFigureAsync(AdminUsersRules.Feature(review.Capabilities, "request_usage")
                        ? requestUser + "/usage" : null).ConfigureAwait(false);
                    var checkedLayers = usage is { Document: null } ? null :
                        await Task.WhenAll(layers.Select(RecheckRevisionAsync)).ConfigureAwait(false);
                    // The account override is useful on its own, including when a different layer or usage fails.
                    // Use the latest checked record on drift; reset and editing will check it again before writing.
                    var baseline = checkedLayers == null ? layers[0] : checkedLayers[0];
                    if (!AdminUsersApi.HasStrongValidator(baseline?.Document?.ETag) || baseline?.Document?.Body.Text("user_id") != account)
                        baseline = null;
                    if (baseline == null || checkedLayers == null || layers.Zip(checkedLayers).Any(pair => pair.First is { } layer &&
                        (pair.Second?.Document is not { } current || current.ETag != layer.Document?.ETag)))
                    {
                        // Withhold derived figures, but still reconcile the assignment if it is stable.
                        for (var i = 0; i < layers.Length; i++)
                            if (layers[i] is { } layer) layers[i] = layer with { Document = null };
                        if (usage != null) usage = usage with { Document = null };
                    }
                    if (pending != null)
                    {
                        management = await reader.ReadAsync(api, lease, account, token).ConfigureAwait(false);
                        if (management.State is not { } after) return Incomplete(pending, management);
                        if (!AdminUsersGroupManagement.MatchesReviewedControl(before!, after))
                        {
                            if (attempt == 1) return new(new(GroupManagementReadKind.Failed));
                            continue;
                        }
                    }
                    var latest = await api.ReadAsync(lease, AdminUsersApi.UserPath(account), token).ConfigureAwait(false);
                    if (!AdminUsersApi.HasStrongValidator(latest.ETag)) return MissingAccountValidator();
                    if (review.ETag == latest.ETag && latest.Body.Text("id") == account && latest.Body.Text("role") == review.User.Text("role") &&
                        latest.Body.Text("access_group_id") == review.User.Text("access_group_id"))
                    {
                        return new(management, review, pending, GroupQuota: layers[1], Usage: usage,
                            AccountQuota: layers[0], RequestDefaults: layers[2], AccountQuotaBaseline: baseline);
                    }
                    if (attempt == 1) return pending == null ? new(management) : new(new(GroupManagementReadKind.Failed));
                }

                GroupManagementReadback MissingAccountValidator() => pending == null ? new(management) :
                    Incomplete(pending, new(GroupManagementReadKind.AccountValidatorUnavailable));
                GroupManagementReadback Incomplete(AdminUsersReconciliation receipt, GroupManagementRead read)
                {
                    if (read.Unsupported || read.Kind == GroupManagementReadKind.AccountValidatorUnavailable)
                        lock (_gate)
                        {
                            if (!IsCurrent(generation)) throw new MonitorAuthorityRetiredException();
                            receipts.MarkGroupReadUnavailable(receipt);
                        }
                    return new(read);
                }
                Task<GroupManagementFigureRead?> RecheckRevisionAsync(GroupManagementFigureRead? figure) =>
                    ReadFigureAsync(figure != null && AdminUsersApi.HasStrongValidator(figure.Document?.ETag) ? figure.Path : null);
                async Task<GroupManagementFigureRead?> ReadFigureAsync(string? path)
                {
                    if (path == null) return null;
                    try { return new(path, await api.ReadAsync(lease, path, token).ConfigureAwait(false)); }
                    catch (Exception) when (lease.IsCurrent && !token.IsCancellationRequested) { return new(path, null); }
                }
            }
            finally { writer.Release(); }
        }, exclusive: false);

    public async Task<AdminUsersDocument> WriteAsync(long generation, AdminUsersApi api, AdminUserReview review, AdminUsersWrite write)
    {
        var attempted = false;
        AdminUsersDocument? result = null;
        try
        {
            return await RunAsync(generation, async (lease, token) =>
            {
                var account = review.User.Text("id");
                var groupWrite = write.Operation == AdminUsersOperation.SetGroupManagement;
                var groupConflict = ConflictsWithGroupManagement(write);
                var receipts = groupConflict || AdminUsersReceiptReviews.Tracks(write.Operation)
                    ? _authority.UsersReceiptReviews(lease.Epoch) ?? throw new MonitorAuthorityRetiredException() : null;
                var writer = groupConflict ? receipts!.GroupWriter(account) : receipts?.Writer;
                if (writer != null) await writer.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    if (!IsCurrent(generation)) throw new MonitorAuthorityRetiredException();
                    if (NeedsReloadReview || receipts?.Find(account, write.Operation) != null ||
                        NeedsGroupReviewFor(account, write)) throw new AdminUsersReviewRequiredException();
                    // Preflight still follows the page token. Once sent, use the authority and the request's own deadline
                    // so a replacement page waits for the actual PUT, not the old page's cancellation.
                    using var groupLease = groupWrite ? _authority.Capture() : null;
                    if (groupLease != null && groupLease.Epoch != lease.Epoch) throw new MonitorAuthorityRetiredException();
                    AdminUsersReconciliation? groupReceipt = null;
                    try
                    {
                        result = await api.WriteAsync(groupLease ?? lease, review, write, token, () =>
                        {
                            if (groupWrite)
                            {
                                token.ThrowIfCancellationRequested();
                                var pinned = write.Body.Flag("pinned");
                                var state = write.Readbacks?.FirstOrDefault()?.Body;
                                var provider = state?["provider"];
                                groupReceipt = receipts!.Record(account, write.Operation, pinned, review.User.Text("access_group_id"),
                                    pinned ? null : AdminUsersGroupManagement.ProviderInstallationId(state),
                                    reviewedMappingOn: !pinned && (provider.Text("mapping_state") == "on" || provider.Flag("managed")));
                            }
                            attempted = true;
                        }, finishGroupWriteOnPageExit: groupWrite).ConfigureAwait(false);
                        return result;
                    }
                    catch (Exception error)
                    {
                        var failure = AdminFailures.Classify(error);
                        var unknown = attempted && error is not AdminUsersReviewRequiredException && (error is OperationCanceledException ||
                            failure is AdminFailureKind.Transport or AdminFailureKind.Server or AdminFailureKind.Unknown or AdminFailureKind.InvalidResponse or AdminFailureKind.Cancelled);
                        // Page cancellation can lose a sent receipt without retiring its authority epoch.
                        if (groupWrite)
                        {
                            // Even a successful PUT needs readback for the actual assignment. Only a definitive refusal
                            // proves there is no attempted change to reconcile.
                            if (!unknown && error is not ApiException { StatusCode: 408 } && groupReceipt != null)
                                receipts!.Accept(groupReceipt);
                        }
                        else if (unknown && receipts != null && AdminUsersReceiptReviews.Tracks(write.Operation)) receipts.Record(account, write.Operation);
                        else lock (_gate)
                        {
                            if (IsCurrent(generation) && (error is AdminUsersReviewRequiredException || unknown ||
                                attempted && (failure is AdminFailureKind.PreconditionFailed or AdminFailureKind.PreconditionRequired)))
                            {
                                _outcomeUnknown = unknown;
                                _reconciliation = ReconciliationFor(account, write);
                                _needsReview = true;
                            }
                        }
                        throw;
                    }
                }
                finally { writer?.Release(); }
            }, exclusive: true).ConfigureAwait(false);
        }
        catch
        {
            if (result != null) await result.DiscardViewAsAsync().ConfigureAwait(false);
            throw;
        }
    }
    private static AdminUsersReconciliation ReconciliationFor(string account, AdminUsersWrite write)
    {
        var root = AdminUsersApi.UserPath(account);
        var operation = write.Operation;
        return operation switch
        {
            AdminUsersOperation.CreateUser => new(operation, null, "/api/v2/admin/users", true, true),
            AdminUsersOperation.CreateInvitation or AdminUsersOperation.ResendInvitation or AdminUsersOperation.RevokeInvitation
                => new(operation, null, "/api/v2/admin/invitations", true, true),
            AdminUsersOperation.CreateCode or AdminUsersOperation.UpdateCode or AdminUsersOperation.TopUpCode or AdminUsersOperation.DeleteCode
                => new(operation, null, "/api/v2/admin/invite-codes", true, true),
            AdminUsersOperation.CreateProfile or AdminUsersOperation.UpdateProfile or AdminUsersOperation.DeleteProfile
                => new(operation, account, root + "/profiles", true, true),
            AdminUsersOperation.LinkIdentity or AdminUsersOperation.UnlinkIdentity => new(operation, account, root + "/identities", true, true),
            AdminUsersOperation.RevokeSession or AdminUsersOperation.RevokeSessions => new(operation, account, root + "/login-sessions", true, true),
            AdminUsersOperation.SetSetting or AdminUsersOperation.ResetSetting => new(operation, account, root + "/settings/values", true, true),
            AdminUsersOperation.SaveSections or AdminUsersOperation.ResetSections
                => new(operation, account, root + "/profiles/" + AdminUsersApi.Segment(write.ResourceId!) + "/sections?scope=home", true, true),
            AdminUsersOperation.Quota => new(operation, account, "/api/v2/admin/request-users/" + AdminUsersApi.Segment(account) + "/limit", false, true),
            _ => new(operation, account, null, false, true),
        };
    }
    private void AuthorityRetired()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _location?.Cancel();
            _generation = Interlocked.Increment(ref _nextGeneration);
            _needsReview = true;
        }
        Retired?.Invoke();
    }
    public void Suspend()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _location?.Cancel();
            _generation = Interlocked.Increment(ref _nextGeneration);
            _lifetime.Retire();
        }
    }
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            Suspend(); _disposed = true;
            _lifetime.Retired -= AuthorityRetired; _lifetime.Dispose();
            _location?.Dispose();
            if (_active == 0) _foreground.Dispose();
        }
    }
}
