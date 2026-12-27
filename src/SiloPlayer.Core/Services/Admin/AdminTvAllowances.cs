using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using Text = SiloPlayer.Core.Services.Admin.AdminTvAccessText;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>An allowance in the editor: its target, the names it is shown with, and what a read said of it.</summary>
public sealed record AdminTvAccessItem(AdminTvAccessTarget Target, string? SourceName = null, string? CollectionName = null,
    long? Channels = null, string? GrantedAt = null, string? GrantedBy = null)
{
    public string Key => Target.Key;
    public string Describe() => Text.Target(Target, SourceName, CollectionName);

    public static IReadOnlyList<AdminTvAccessItem> From(AdminTvAccessAllowances allowances) =>
        (allowances.Allowances ?? []).Select(item => new AdminTvAccessItem(item.Target, item.SourceName, item.CollectionName,
            item.Channels, item.GrantedAt, item.GrantedByUserId)).ToArray();
}

/// <summary>What a re-read after a conflict changed on screen, and what saving will do.</summary>
public sealed record AdminTvAccessReload(IReadOnlyList<string> Updated, IReadOnlyList<string> Kept, IReadOnlyList<string> Overwrites);

/// <summary>
/// One subject's Live allowances: an access group's, an account's or a profile's (official <c>TvAllowancesCard</c>). Each target added or
/// removed is saved at once, as the whole set, under the validator the read handed back. A save that failed leaves the change as a draft, to
/// save again or discard. One refused because the set changed elsewhere reads the latest set at once and keeps this administrator's additions
/// and removals on it, saying what changed. Retirement can run off-thread and permanently ends this card's authority.
/// </summary>
public sealed class AdminTvAllowances : IDisposable
{
    /// <summary>The most allowances one subject holds.</summary>
    public const int Limit = 200;
    private static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(30);

    // PUT receipts share the authorization of their GET, even when a denial arrives out of order.
    private sealed class ReadAuthorization { public bool Denied; }
    private sealed record Baseline(AdminTvAccessRead Read, MonitorAuthorityLease Owner, AdminTvAccessSubjectRef Subject)
    {
        public AdminTvAccessAllowances Value => Read.Value;
        public ReadAuthorization Authorization { get; } = new();
        public bool Writable => !Authorization.Denied && AdminValidators.IsStrong(Read.ETag);
    }
    private sealed record Draft(IReadOnlyList<AdminTvAccessItem> Items, Baseline Base);
    private readonly object _gate = new();

    private readonly AdminTvAccessApi _api;
    private readonly AdminAuthorityLifetime _lifetime;
    private readonly TimeProvider _time;
    private Baseline? _read;
    private Draft? _draft;
    private long _readAt, _groupReadAt;
    private Task? _loading, _groupLoading;
    // Raised by every write and retirement: an answer taken before it is older than what is shown.
    private int _version, _groupVersion;
    private bool _disposed, _retired;

    public AdminTvAllowances(AdminTvAccessApi api, AdminMonitorAuthority authority, AdminTvAccessSubjectRef subject, TimeProvider? time = null)
    {
        _api = api;
        _lifetime = new AdminAuthorityLifetime(authority);
        _lifetime.Retired += Retired;
        _time = time ?? TimeProvider.System;
        Subject = subject;
    }

    public AdminTvAccessSubjectRef Subject { get; }
    /// <summary>The access group of an account, whose allowances its members have too.</summary>
    public string? GroupId { get; private set; }
    public IReadOnlyList<AdminTvAccessItem>? GroupItems { get; private set; }
    public string? GroupError { get; private set; }

    public event Action? Changed;
    /// <summary>A change was written.</summary>
    public event Action? Saved;

    /// <summary>The set the draft was made on, or the newest one read.</summary>
    public AdminTvAccessAllowances? Base => _draft?.Base.Value ?? _read?.Value;
    public bool Loaded => Base != null;
    public bool Loading => _loading is { IsCompleted: false };
    /// <summary>The first read failed, or a later one did and what is shown may be out of date.</summary>
    public string? LoadError { get; private set; }
    public IReadOnlyList<AdminTvAccessItem> Items => _draft?.Items ?? (Base is { } value ? AdminTvAccessItem.From(value) : []);
    public int Changes => _draft is { } draft ? Difference(draft.Items, AdminTvAccessItem.From(draft.Base.Value)) : 0;
    public bool Dirty => Changes > 0;
    public bool Saving { get; private set; }
    public bool OutcomeUnknown { get; private set; }
    public bool ReviewRequired { get; private set; }
    public bool NeedsReadback => _draft != null && _read == null;
    public bool CanWrite => !_disposed && !_retired && !Saving && LoadError == null && _read is { } basis &&
        basis.Writable && basis.Owner.IsCurrent && (WriteAllowed?.Invoke() ?? true);
    public bool CanSave => _draft is { } draft && ReferenceEquals(_read, draft.Base) && draft.Items.Count <= Limit && CanWrite;
    // The Users page also reserves its workspace writer for the PUT and any readback.
    public Func<bool>? WriteAllowed { get; set; }
    public Func<IDisposable?>? TryEnterWrite { get; set; }
    /// <summary>The draft still needs a decision or a readback.</summary>
    public bool Unsaved { get; private set; }
    public bool OverCap => Items.Count > Limit;
    public bool Full => Items.Count >= Limit;
    public bool Child => Base is { Subject: { Kind: "profile", Child: true } };
    public bool Everyone => (_read?.Value ?? Base)?.Mode == "everyone";
    public bool ReachesAll => Items.Any(item => item.Target.Kind == "all");
    public string? SaveError { get; private set; }
    public string? ReloadError { get; private set; }
    public AdminTvAccessReload? Reloaded { get; private set; }

    /// <summary>Reads the set, and an account's group set, unless each was read under 30 seconds ago.</summary>
    public Task LoadAsync(bool force = false) => Task.WhenAll(LoadOwnAsync(force), LoadGroupAsync(force));

    /// <summary>The account moved to another group, or to none.</summary>
    public Task SetGroupAsync(string? groupId)
    {
        lock (_gate)
        {
            if (_disposed || _retired || groupId == GroupId) return Task.CompletedTask;
            GroupId = groupId;
            GroupItems = null;
            GroupError = null;
            _groupVersion++;
            _groupLoading = null;
        }
        Raise();
        return LoadGroupAsync(false);
    }

    /// <summary>A read of the pickers or the access check, under this card's authority.</summary>
    public async Task<T> ReadAsync<T>(Func<AdminTvAccessApi, MonitorAuthorityLease, CancellationToken, Task<T>> read, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using var lease = Lease();
        var result = await read(_api, lease, ct);
        lease.ThrowIfRetired();
        return result;
    }

    private Task LoadOwnAsync(bool force)
    {
        lock (_gate)
        {
            if (_disposed || _retired || Saving) return Task.CompletedTask;
            if (_loading is { IsCompleted: false } pending) return pending;
            if (_draft == null)
            {
                if (!force && _read != null && LoadError == null && _time.GetElapsedTime(_readAt) < StaleAfter) return Task.CompletedTask;
                return _loading = ReadOwnAsync();
            }
        }
        // A normal refresh must not replace a draft's baseline behind its back.
        return force ? RetryReloadAsync() : Task.CompletedTask;
    }

    private async Task ReadOwnAsync()
    {
        var version = _version;
        var basis = _read;
        var failed = LoadError;
        LoadError = null;
        if (failed != null) Raise();
        try
        {
            using var lease = Lease();
            await Task.Yield();   // the pending task is stored before the answer can arrive
            var read = await _api.AccessAsync(lease, Subject);
            lock (_gate)
            {
                if (Stale(version) || !_lifetime.IsCurrent(lease) || _lifetime.Owner is not { } owner) return;
                Adopt(new(read, owner, Subject));
            }
        }
        catch (MonitorAuthorityRetiredException) { return; }
        catch (Exception error)
        {
            lock (_gate)
            {
                // An edit supersedes the snapshot, but not a denial against the baseline it retained.
                var denied = InvalidateIfDenied(error, basis);
                if (Stale(version) && !denied) return;
                LoadError = Describe(error, Text.T("access.card.loadFailed"));
            }
        }
        finally { lock (_gate) if (version == _version) _loading = null; }
        Raise();
    }

    private Task LoadGroupAsync(bool force)
    {
        lock (_gate)
        {
            if (_disposed || _retired || GroupId == null) return Task.CompletedTask;
            if (_groupLoading is { IsCompleted: false } pending) return pending;
            if (!force && GroupItems != null && GroupError == null && _time.GetElapsedTime(_groupReadAt) < StaleAfter) return Task.CompletedTask;
            return _groupLoading = ReadGroupAsync(GroupId);
        }
    }

    private async Task ReadGroupAsync(string groupId)
    {
        var version = _groupVersion;
        var failed = GroupError;
        GroupError = null;
        if (failed != null) Raise();
        try
        {
            using var lease = Lease();
            await Task.Yield();
            var read = await _api.AccessAsync(lease, AdminTvAccessSubjectRef.Group(groupId));
            lock (_gate)
            {
                if (_disposed || version != _groupVersion || !_lifetime.IsCurrent(lease)) return;
                GroupItems = AdminTvAccessItem.From(read.Value);
                _groupReadAt = _time.GetTimestamp();
            }
        }
        catch (MonitorAuthorityRetiredException) { return; }
        catch (Exception error)
        {
            lock (_gate)
            {
                if (_disposed || version != _groupVersion) return;
                GroupItems = null;
                GroupError = Describe(error, Text.T("access.card.loadFailed"));
            }
        }
        finally { lock (_gate) if (version == _groupVersion) _groupLoading = null; }
        Raise();
    }

    public Task AddAsync(AdminTvAccessItem item) => EditAsync(items =>
        items.Count >= Limit || items.Any(existing => existing.Key == item.Key) ? null : [.. items, item]);

    public Task RemoveAsync(string key) => EditAsync(items => items.Where(item => item.Key != key).ToArray());

    private Task EditAsync(Func<IReadOnlyList<AdminTvAccessItem>, IReadOnlyList<AdminTvAccessItem>?> edit)
    {
        Draft? save = null;
        lock (_gate)
        {
            if (!CanWrite || _read is not { } basis || edit(Items) is not { } next) return Task.CompletedTask;
            if (Difference(next, AdminTvAccessItem.From(basis.Value)) == 0) Drop();
            else
            {
                SaveError = null;
                Reloaded = null;
                // Supersede any refresh that started before this edit, even when the draft cannot autosave.
                _version++;
                _loading = null;
                _draft = new(next, basis);
                Unsaved = true;
                if (!ReviewRequired && !OverCap) save = _draft;
            }
        }
        if (save != null) return RunDraftAsync(save, false);
        Raise();
        return Task.CompletedTask;
    }

    public Task<bool> SaveAsync() => RunDraftAsync(_draft, false);
    public Task RetryReloadAsync() => RunDraftAsync(_draft, true);

    private bool Owns(Draft mine) => ReferenceEquals(_draft, mine) && Owns(mine.Base);
    private bool Owns(Baseline basis) => basis.Subject == Subject &&
        ReferenceEquals(_lifetime.Owner, basis.Owner) && basis.Owner.IsCurrent;

    private async Task<bool> RunDraftAsync(Draft? mine, bool reloadOnly)
    {
        int version;
        lock (_gate)
        {
            if (mine == null || _disposed || _retired || Saving || !Owns(mine)) return false;
            if (!reloadOnly && !CanSave) return false;
            Saving = true;
            ReloadError = null;
            Reloaded = null;
            version = ++_version;
            _loading = null;
        }
        var written = false;
        try
        {
            // Never open an owner for a draft, even if capture or a Changed handler retires the card.
            using var lease = _lifetime.CaptureAction();
            bool Current() => !Stale(version) && Owns(mine) && lease.Epoch == mine.Base.Owner.Epoch && _lifetime.IsCurrent(lease);
            Raise();
            using var admission = reloadOnly ? null : TryEnterWrite?.Invoke();
            if (!reloadOnly)
            {
                try
                {
                    Task<AdminTvAccessRead> sending;
                    lock (_gate)
                    {
                        if (!Current() || !ReferenceEquals(_read, mine.Base) || !mine.Base.Writable || WriteAllowed?.Invoke() == false ||
                            TryEnterWrite != null && admission == null) return false;
                        SaveError = null;
                        sending = _api.ReplaceAsync(lease, Subject, mine.Base.Read.ETag, mine.Items.Select(item => item.Target).ToArray());
                    }
                    var saved = await sending;
                    // This model sends only changed sets; a reused strong version cannot confirm that change.
                    if (saved.ETag == mine.Base.Read.ETag) throw new AdminResourceOutcomeUnknownException();
                    lock (_gate)
                    {
                        if (!Current()) return false;
                        Adopt(mine.Base with { Read = saved });
                        Drop();
                        written = true;
                        return true;
                    }
                }
                catch (Exception error) when (error is not MonitorAuthorityRetiredException)
                {
                    lock (_gate)
                    {
                        if (!Current()) return false;
                        if (error is not (AdminResourceOutcomeUnknownException or ApiException { StatusCode: 412 or 428 }))
                        {
                            if (InvalidateIfDenied(error, mine.Base)) ReloadError = Text.T("access.card.validator");
                            SaveError = Refusal(error, mine);
                            return false;
                        }
                        // An uncertain write or rejected precondition requires a verified readback before discard.
                        _read = null;
                        OutcomeUnknown = error is AdminResourceOutcomeUnknownException;
                        ReviewRequired |= OutcomeUnknown || error is ApiException { StatusCode: 428 };
                        if (OutcomeUnknown) SaveError = Text.T("access.card.saveFailed");
                    }
                }
            }
            lock (_gate) if (!Current()) return false;
            Raise();
            var read = await _api.AccessAsync(lease, Subject);
            lock (_gate)
            {
                if (!Current()) return false;
                if (!AdminValidators.IsStrong(read.ETag))
                {
                    // Refresh the discard snapshot, not the draft's base or a still-unverified write.
                    if (_read != null) _read = new(read, mine.Base.Owner, Subject);
                    ReloadError = Text.T("access.card.validator");
                }
                // A GET can overtake a timed-out PUT or repeat the validator that a 412/428 rejected.
                else if (NeedsReadback && read.ETag == mine.Base.Read.ETag)
                    ReloadError = Text.T(OutcomeUnknown ? "access.card.pending" : "access.card.validator");
                else
                {
                    Reconcile(mine, new(read, mine.Base.Owner, Subject));
                    // The requested changes are verified, even if we cannot attribute them to this PUT.
                    return !reloadOnly && !Unsaved;
                }
            }
            return false;
        }
        catch (MonitorAuthorityRetiredException) { return false; }
        catch (Exception error)
        {
            lock (_gate)
            {
                if (!Stale(version) && Owns(mine))
                {
                    InvalidateIfDenied(error, _read);
                    ReloadError = Describe(error, Text.T("access.card.reloadFailed"));
                }
            }
            return false;
        }
        finally
        {
            bool publish;
            lock (_gate)
            {
                publish = !Stale(version);
                if (publish) Saving = false;
            }
            if (publish) Raise();
            if (written && !Stale(version) && mine.Base.Owner.IsCurrent) Saved?.Invoke();
        }
    }

    public void Discard()
    {
        lock (_gate)
        {
            if (_disposed || Saving || NeedsReadback) return;
            Drop();
            if (_read is { Writable: false }) LoadError ??= Text.T("access.card.validator");
        }
        Raise();
    }

    /// <summary>Only after acknowledging the unresolved change on departure. Never display the stale set as saved.</summary>
    public bool LeaveUnverified()
    {
        lock (_gate)
        {
            if (_disposed || Saving || !NeedsReadback) return false;
            Drop();
            LoadError = Text.T("access.card.reloadFailed");
        }
        Raise();
        return true;
    }

    // Keep this administrator's delta, not their entire old snapshot, on top of the new read.
    private void Reconcile(Draft mine, Baseline fresh)
    {
        Adopt(fresh);
        OutcomeUnknown = false;
        SaveError = null;
        var before = Keyed(AdminTvAccessItem.From(mine.Base.Value));
        var wanted = Keyed(mine.Items);
        var theirs = Keyed(AdminTvAccessItem.From(fresh.Value));
        var next = new List<AdminTvAccessItem>();
        var updated = new List<string>();
        var kept = new List<string>();
        var overwrites = new List<string>();
        foreach (var key in before.Keys.Concat(wanted.Keys).Concat(theirs.Keys).Distinct(StringComparer.Ordinal))
        {
            var item = theirs.GetValueOrDefault(key) ?? wanted.GetValueOrDefault(key) ?? before.GetValueOrDefault(key)!;
            var changedHere = wanted.ContainsKey(key) != before.ContainsKey(key);
            var changedThere = theirs.ContainsKey(key) != before.ContainsKey(key);
            if (changedHere ? wanted.ContainsKey(key) : theirs.ContainsKey(key)) next.Add(item);
            var text = item.Describe();
            if (!changedHere && changedThere) updated.Add(text);
            else if (changedHere && wanted.ContainsKey(key) != theirs.ContainsKey(key))
            {
                kept.Add(text);
                // A removal can target a replacement grant even when membership is unchanged.
                if (before.GetValueOrDefault(key) is { } old && theirs.GetValueOrDefault(key) is { } current &&
                    (old.GrantedAt != current.GrantedAt || old.GrantedBy != current.GrantedBy))
                    overwrites.Add(text);
            }
        }
        if (Difference(next, AdminTvAccessItem.From(fresh.Value)) > 0) _draft = new(next, fresh);
        else
        {
            Drop();
        }
        Reloaded = new(updated, kept, overwrites);
    }

    private string Refusal(Exception error, Draft mine)
    {
        // A refused target is named by its place in what was sent.
        if (error is ApiException api)
            foreach (var field in api.FieldErrors)
            {
                const string prefix = "body.allowances[";
                if (field.Location?.StartsWith(prefix, StringComparison.Ordinal) != true) continue;
                var end = field.Location.IndexOf(']', prefix.Length);
                if (end > 0 && int.TryParse(field.Location.AsSpan(prefix.Length, end - prefix.Length), out var place) && place >= 0 && place < mine.Items.Count)
                    return Text.T("access.card.refused", ("target", mine.Items[place].Describe()), ("reason", field.Detail ?? field.Code));
                break;
            }
        return Describe(error, Text.T("access.card.saveFailed"));
    }

    public static string Describe(Exception error, string fallback) =>
        error is ApiException { ProblemDetail: { Length: > 0 } detail } ? detail : fallback;

    private bool InvalidateIfDenied(Exception error, Baseline? basis)
    {
        // A failed authorization check invalidates write access even if the resource version hasn't changed.
        if (error is not ApiException { StatusCode: 401 or 403 } || _disposed || basis == null ||
            !ReferenceEquals(_read?.Authorization, basis.Authorization) || !Owns(basis)) return false;
        basis.Authorization.Denied = true;
        return true;
    }

    private void Adopt(Baseline record)
    {
        _read = record;
        _readAt = _time.GetTimestamp();
        if (!record.Authorization.Denied)
            LoadError = AdminValidators.IsStrong(record.Read.ETag) ? null : Text.T("access.card.validator");
    }

    private void Drop()
    {
        _draft = null;
        Unsaved = OutcomeUnknown = ReviewRequired = false;
        Reloaded = null;
        ReloadError = null;
        SaveError = null;
    }

    private bool Stale(int version) => _disposed || version != _version;

    private MonitorAuthorityLease Lease()
    {
        lock (_gate)
        {
            if (_disposed || _retired) throw new MonitorAuthorityRetiredException();
            if (_lifetime.Owner == null) _lifetime.Open().ThrowIfRetired();
            if (_retired) throw new MonitorAuthorityRetiredException();
            return _lifetime.CaptureAction();
        }
    }

    private void Retired()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _retired = true;
            _version++;
            _groupVersion++;
            _loading = _groupLoading = null;
            _read = null;
            GroupId = null;
            GroupItems = null;
            LoadError = GroupError = null;
            Saving = false;
            Drop();
        }
        Raise();
    }

    private void Raise()
    {
        if (!_disposed) Changed?.Invoke();
    }

    /// <summary>How many targets one set adds or removes against another.</summary>
    private static int Difference(IReadOnlyList<AdminTvAccessItem> left, IReadOnlyList<AdminTvAccessItem> right)
    {
        var a = left.Select(item => item.Key).ToHashSet(StringComparer.Ordinal);
        var b = right.Select(item => item.Key).ToHashSet(StringComparer.Ordinal);
        return a.Count(key => !b.Contains(key)) + b.Count(key => !a.Contains(key));
    }

    private static Dictionary<string, AdminTvAccessItem> Keyed(IReadOnlyList<AdminTvAccessItem> items)
    {
        var keyed = new Dictionary<string, AdminTvAccessItem>(StringComparer.Ordinal);
        foreach (var item in items) keyed[item.Key] = item;
        return keyed;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        _lifetime.Retired -= Retired;
        _lifetime.Dispose();
        Changed = null;
        Saved = null;
    }
}
