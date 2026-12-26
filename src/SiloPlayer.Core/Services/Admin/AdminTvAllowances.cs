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
/// and removals on it, saying what changed. A change of the acting authority drops everything. All members run on the caller's thread.
/// </summary>
public sealed class AdminTvAllowances : IDisposable
{
    /// <summary>The most allowances one subject holds.</summary>
    public const int Limit = 200;
    private static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(30);

    private sealed record Draft(IReadOnlyList<AdminTvAccessItem> Items, AdminTvAccessRead Base);

    private readonly AdminTvAccessApi _api;
    private readonly AdminAuthorityLifetime _lifetime;
    private readonly TimeProvider _time;
    private AdminTvAccessRead? _read;
    private Draft? _draft;
    private long _readAt, _groupReadAt;
    private Task? _loading, _groupLoading;
    // Raised by every write and retirement: an answer taken before it is older than what is shown.
    private int _version, _groupVersion;
    private bool _disposed;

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
    /// <summary>The last save did not go through: what is on screen waits for Save or Discard.</summary>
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
        if (groupId == GroupId) return Task.CompletedTask;
        GroupId = groupId;
        GroupItems = null;
        GroupError = null;
        _groupVersion++;
        _groupLoading = null;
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
        if (_disposed || Saving) return Task.CompletedTask;
        if (_loading is { IsCompleted: false } pending) return pending;
        if (!force && _read != null && LoadError == null && _time.GetElapsedTime(_readAt) < StaleAfter) return Task.CompletedTask;
        return _loading = ReadOwnAsync();
    }

    private async Task ReadOwnAsync()
    {
        var version = _version;
        var failed = LoadError;
        LoadError = null;
        if (failed != null) Raise();
        try
        {
            using var lease = Lease();
            await Task.Yield();   // the pending task is stored before the answer can arrive
            var read = await _api.AccessAsync(lease, Subject);
            if (_disposed || version != _version || !lease.IsCurrent) return;
            _read = read;
            _readAt = _time.GetTimestamp();
        }
        catch (MonitorAuthorityRetiredException) { return; }
        catch (Exception error)
        {
            if (_disposed || version != _version) return;
            LoadError = Describe(error, Text.T("access.card.loadFailed"));
        }
        finally { if (version == _version) _loading = null; }
        Raise();
    }

    private Task LoadGroupAsync(bool force)
    {
        if (_disposed || GroupId == null) return Task.CompletedTask;
        if (_groupLoading is { IsCompleted: false } pending) return pending;
        if (!force && GroupItems != null && GroupError == null && _time.GetElapsedTime(_groupReadAt) < StaleAfter) return Task.CompletedTask;
        return _groupLoading = ReadGroupAsync(GroupId);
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
            if (_disposed || version != _groupVersion || !lease.IsCurrent) return;
            GroupItems = AdminTvAccessItem.From(read.Value);
            _groupReadAt = _time.GetTimestamp();
        }
        catch (MonitorAuthorityRetiredException) { return; }
        catch (Exception error)
        {
            if (_disposed || version != _groupVersion) return;
            GroupError = Describe(error, Text.T("access.card.loadFailed"));
        }
        finally { if (version == _groupVersion) _groupLoading = null; }
        Raise();
    }

    public Task AddAsync(AdminTvAccessItem item)
    {
        var items = Items;
        return Full || items.Any(existing => existing.Key == item.Key) ? Task.CompletedTask : EditAsync([.. items, item]);
    }

    public Task RemoveAsync(string key) => EditAsync(Items.Where(item => item.Key != key).ToArray());

    private Task EditAsync(IReadOnlyList<AdminTvAccessItem> next)
    {
        if (_disposed || Saving || (_draft?.Base ?? _read) is not { } basis) return Task.CompletedTask;
        if (Difference(next, AdminTvAccessItem.From(basis.Value)) == 0)
        {
            Discard();
            return Task.CompletedTask;
        }
        SaveError = null;
        _draft = new(next, basis);
        return SaveAsync();
    }

    /// <summary>Writes the draft. A set whose re-read failed is saved only once it is read again: its validator is stale.</summary>
    public async Task<bool> SaveAsync()
    {
        if (_disposed || Saving || _draft is not { } mine || mine.Items.Count > Limit || ReloadError != null) return false;
        Saving = true;
        SaveError = null;
        Reloaded = null;
        _version++;
        _loading = null;
        var version = _version;
        Raise();
        try
        {
            using var lease = Lease();
            var saved = await _api.ReplaceAsync(lease, Subject, mine.Base.ETag, mine.Items.Select(item => item.Target).ToArray());
            if (Stale(version) || !lease.IsCurrent) return false;
            Adopt(saved);
            _draft = null;
            Unsaved = false;
            Saving = false;
            Raise();
            Saved?.Invoke();
            return true;
        }
        catch (MonitorAuthorityRetiredException) { return false; }
        catch (Exception error)
        {
            if (Stale(version)) return false;
            Unsaved = true;
            if (error is ApiException { StatusCode: 412 }) await ReconcileAsync(mine);
            else SaveError = Refusal(error, mine);
            return false;
        }
        finally
        {
            if (version == _version && Saving) { Saving = false; Raise(); }
        }
    }

    /// <summary>Reads the latest set again after that read failed.</summary>
    public async Task RetryReloadAsync()
    {
        if (_disposed || Saving || _draft is not { } mine) return;
        Saving = true;
        var version = _version;
        Raise();
        try { await ReconcileAsync(mine); }
        finally
        {
            if (version == _version && Saving) { Saving = false; Raise(); }
        }
    }

    public void Discard()
    {
        if (_disposed || Saving) return;
        Drop();
        Raise();
    }

    /// <summary>
    /// After a 412: read the latest set and lay this administrator's changes over it. A target they added or removed keeps that choice; every
    /// other one takes the latest set's, so saving never undoes another administrator's change.
    /// </summary>
    private async Task ReconcileAsync(Draft mine)
    {
        ReloadError = null;
        var version = _version;
        AdminTvAccessRead fresh;
        try
        {
            using var lease = Lease();
            fresh = await _api.AccessAsync(lease, Subject);
            if (Stale(version) || !lease.IsCurrent) return;
        }
        catch (MonitorAuthorityRetiredException) { return; }
        catch (Exception error)
        {
            if (!Stale(version)) ReloadError = Describe(error, Text.T("access.card.reloadFailed"));
            return;
        }
        Adopt(fresh);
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
            _draft = null;
            Unsaved = false;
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

    private void Adopt(AdminTvAccessRead record)
    {
        _read = record;
        _readAt = _time.GetTimestamp();
        LoadError = null;
    }

    private void Drop()
    {
        _draft = null;
        Unsaved = false;
        Reloaded = null;
        ReloadError = null;
        SaveError = null;
    }

    private bool Stale(int version) => _disposed || version != _version;

    private MonitorAuthorityLease Lease()
    {
        if (_lifetime.Owner is not { IsCurrent: true }) _lifetime.Open().ThrowIfRetired();
        return _lifetime.CaptureAction();
    }

    private void Retired()
    {
        if (_disposed) return;
        _version++;
        _groupVersion++;
        _loading = _groupLoading = null;
        _read = null;
        GroupItems = null;
        LoadError = GroupError = null;
        Saving = false;
        Drop();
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
        if (_disposed) return;
        _disposed = true;
        _lifetime.Retired -= Retired;
        _lifetime.Dispose();
        Changed = null;
        Saved = null;
    }
}
