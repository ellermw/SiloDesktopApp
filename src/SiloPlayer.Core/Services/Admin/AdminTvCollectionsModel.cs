using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Admin;
using Presentation = SiloPlayer.Core.Services.Admin.AdminTvChannelsPresentation;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>The addresses these pages link to. A link is drawn only when its page exists.</summary>
public static class AdminTvCollectionLinks
{
    public const string List = "/admin/live/collections";
    /// <summary>Where the access mode is set.</summary>
    public const string AccessSettings = "/admin/settings/live-tv";
    public static string Collection(string id) => List + "/" + Uri.EscapeDataString(id);
    public static string Source(string id) => "/admin/live/sources/" + Uri.EscapeDataString(id);
}

/// <summary>One read at a time: a newer one takes the place of the one on its way, whose answer is then dropped. Used from the page's thread.</summary>
internal sealed class AdminTvCollectionRead
{
    private CancellationTokenSource? _running;

    public bool IsRunning => _running != null;

    /// <summary>False when it was not started, or its answer was no longer wanted: nothing was taken then.</summary>
    /// <param name="scope">Ends the read together with what it was asked for.</param>
    public async Task<bool> RunAsync<T>(MonitorAuthorityLease? owner, Func<CancellationToken, Task<T>> read, Action<T> taken, Action<Exception> failed, CancellationToken scope = default)
    {
        Stop();
        if (owner is not { IsCurrent: true } || scope.IsCancellationRequested) return false;
        var running = CancellationTokenSource.CreateLinkedTokenSource(owner.Token, scope);
        _running = running;
        T value;
        try { value = await read(running.Token); }
        catch (Exception error)
        {
            if (!End(running)) return false;
            failed(error);
            return true;
        }
        if (!End(running)) return false;
        taken(value);
        return true;
    }

    private bool End(CancellationTokenSource running)
    {
        var latest = ReferenceEquals(_running, running);
        if (latest) _running = null;
        var wanted = latest && !running.IsCancellationRequested;
        running.Dispose();
        return wanted;
    }

    public void Stop()
    {
        var running = _running;
        _running = null;
        running?.Cancel();
    }
}

/// <summary>A list that is kept between the pages for five minutes, for the administrator who read it. It is read again when it is older than 30 seconds.</summary>
public sealed class AdminTvCollectionKept<T>(AdminMonitorAuthority authority, TimeProvider time) where T : class
{
    internal static readonly TimeSpan Fresh = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan KeepFor = TimeSpan.FromMinutes(5);
    private T? _value;
    private long _epoch;
    private DateTimeOffset _readAt;
    private bool _stale;

    private bool IsMine => _value != null && authority.IsAvailable && _epoch == authority.Epoch;
    public T? Value => At(time.GetUtcNow());
    // Retention limits reuse at entry, not the lifetime of an answer on a mounted page.
    internal T? At(DateTimeOffset opened) => IsMine && opened - _readAt < KeepFor ? _value : null;
    public bool IsFresh => IsMine && !_stale && time.GetUtcNow() - _readAt < Fresh;

    internal void Set(T value)
    {
        _value = value;
        _epoch = authority.Epoch;
        _readAt = time.GetUtcNow();
        _stale = false;
    }

    /// <summary>What a write made of it, until it is read again.</summary>
    internal void Change(Func<T, T> change)
    {
        if (IsMine && _value is { } value) _value = change(value);
        _stale = true;
    }

    internal void MarkStale() => _stale = true;
}

/// <summary>What the pages of the channel collections share. One for the app.</summary>
public sealed class AdminTvCollectionsStore
{
    public AdminTvCollectionsStore(AdminTvCollectionsApi api, AdminMonitorAuthority authority, TimeProvider? time = null)
    {
        Api = api;
        Authority = authority;
        Time = time ?? TimeProvider.System;
        Collections = new(authority, Time);
        Sources = new(authority, Time);
    }

    internal AdminTvCollectionsApi Api { get; }
    internal AdminMonitorAuthority Authority { get; }
    internal TimeProvider Time { get; }
    internal AdminTvCollectionKept<IReadOnlyList<AdminTvCollectionRecord>> Collections { get; }
    internal AdminTvCollectionKept<IReadOnlyList<AdminTvListSource>> Sources { get; }

    /// <summary>What the list knows of a collection before its page is read: its name, and how much it holds. Null when the list is not there.</summary>
    public AdminTvCollectionRecord? Known(string id) => Collections.Value?.FirstOrDefault(row => row.Id == id);

    /// <summary>Puts a collection that was written in its place in the list, so that the list does not show what it was before.</summary>
    internal void Wrote(AdminTvCollectionRecord record) => Collections.Change(rows =>
    {
        var row = record with { ChannelIds = [], LeftOutChannelIds = [] };
        return rows.Any(held => held.Id == record.Id) ? [.. rows.Select(held => held.Id == record.Id ? row : held)] : [.. rows, row];
    });

    internal void Deleted(string id) => Collections.Change(rows => [.. rows.Where(row => row.Id != id)]);
}

/// <summary>
/// What the list of collections and the page of one have in common: the administrator they belong to, the shared lists, and how they say that something
/// changed.
/// <para>
/// A model belongs to one page and one thread: open it and call it from the page's, and its answers come back there. It draws nothing.
/// <see cref="Changed"/> is raised often, also when nothing visible changed: collect it, compare with what is on screen, and never rebuild a list for it.
/// </para>
/// </summary>
public abstract class AdminTvCollectionsModel : IDisposable
{
    /// <summary>One read the whole page shares.</summary>
    internal sealed class Shared<T>(AdminTvCollectionsModel page, AdminTvCollectionKept<T> kept, Func<MonitorAuthorityLease, CancellationToken, Task<T>> read) where T : class
    {
        private readonly AdminTvCollectionRead _read = new();

        /// <summary>The last answer. A read that fails keeps the one before it.</summary>
        public T? Value => page.Owner is { IsCurrent: true } ? kept.At(page._opened) : null;
        public Exception? Error { get; private set; }
        /// <summary>There is an answer, or the read failed.</summary>
        public bool Answered => Value != null || Error != null;

        /// <summary>Reads it unless a fresh answer is there or on its way.</summary>
        public Task EnsureAsync() => kept.IsFresh || _read.IsRunning ? Task.CompletedTask : ReadAsync();

        public async Task ReadAsync()
        {
            var owner = page.Owner;
            if (await _read.RunAsync(owner, ct => read(owner!, ct), value => { kept.Set(value); Error = null; }, error => Error = error)) page.SharedAnswered();
        }

        public Task ReadAgainAsync()
        {
            kept.MarkStale();
            return ReadAsync();
        }

        public void Stop()
        {
            _read.Stop();
            Error = null;
        }
    }

    private static readonly TimeSpan NewsWait = TimeSpan.FromSeconds(1);
    private readonly AdminAuthorityLifetime _lifetime;
    private readonly AdminTvCollectionRead _news = new();
    private DateTimeOffset _opened;
    private SynchronizationContext? _context;
    private bool _newsPending;
    private bool _shown = true;
    private bool _holdsNews;

    private protected AdminTvCollectionsModel(AdminTvCollectionsStore store)
    {
        Store = store;
        CollectionsRead = new(this, store.Collections, store.Api.ListAsync);
        SourcesRead = new(this, store.Sources, store.Api.SourcesAsync);
        _lifetime = new(store.Authority);
        _lifetime.Retired += OnRetired;
    }

    internal AdminTvCollectionsStore Store { get; }
    internal AdminTvCollectionsApi Api => Store.Api;
    internal TimeProvider Time => Store.Time;
    internal Shared<IReadOnlyList<AdminTvCollectionRecord>> CollectionsRead { get; }
    internal Shared<IReadOnlyList<AdminTvListSource>> SourcesRead { get; }
    private protected bool IsDisposed { get; private set; }

    public event Action? Changed;
    public event Action<AdminTvListToast>? Toast;
    /// <summary>The administrator's authority ended: everything read is gone. Open again if it is available.</summary>
    public event Action? Retired;

    public MonitorAuthorityLease? Owner => _lifetime.Owner;
    /// <summary>The live sources by name, once they are read.</summary>
    public IReadOnlyList<AdminTvListSource>? Sources => SourcesRead.Value;
    /// <summary>False once the server said that it has no live channels: only channels picked by hand can be added then, and nothing of a source is shown.</summary>
    public bool HasLivePart => !Presentation.IsNotInBuild(SourcesRead.Error);

    private protected MonitorAuthorityLease OpenOwner()
    {
        _context = SynchronizationContext.Current;
        _lifetime.Resume();
        var owner = _lifetime.Open();
        _opened = Time.GetUtcNow();
        Clear();
        return owner;
    }

    /// <summary>Leaves the page: every read and every question ends, and what was edited is dropped.</summary>
    public void Suspend()
    {
        _lifetime.Retire();
        Clear();
    }

    private void OnRetired()
    {
        void Run()
        {
            if (IsDisposed || Owner != null) return;
            Clear();
            Raise();
            Retired?.Invoke();
        }
        if (_context == null || ReferenceEquals(_context, SynchronizationContext.Current)) Run();
        else _context.Post(_ => Run(), null);
    }

    private void Clear()
    {
        _news.Stop();
        _newsPending = false;
        CollectionsRead.Stop();
        SourcesRead.Stop();
        ClearPage();
    }

    private protected abstract void ClearPage();
    /// <summary>A shared list was read, or could not be.</summary>
    private protected virtual void SharedAnswered() => Raise();

    internal void Raise()
    {
        if (!IsDisposed) Changed?.Invoke();
    }

    internal void Say(AdminTvToastKind kind, string message) => Toast?.Invoke(new(kind, message));

    /// <summary>A refused write's field errors by member, without <c>body.</c>, each with its text. The first of a member counts.</summary>
    internal static IReadOnlyDictionary<string, string> Refusals(Exception error)
    {
        var refusals = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var field in (error as ApiException)?.FieldErrors ?? [])
            if (field.Location is { Length: > 5 } location && location.StartsWith("body.", StringComparison.Ordinal))
                refusals.TryAdd(location[5..], ApiProblemText.FieldDetail(field));
        return refusals;
    }

    // --- News from the server -------------------------------------------------------

    /// <summary>Whether the window shows the page. News waits while it does not.</summary>
    public bool Shown
    {
        get => _shown;
        set { _shown = value; ReadNews(); }
    }

    /// <summary>A row is being dragged or a menu of the page is open: news waits.</summary>
    public bool HoldsNews
    {
        get => _holdsNews;
        set { _holdsNews = value; ReadNews(); }
    }

    private protected virtual bool IsAtRest => true;

    /// <summary>Channels or sources changed on the server. Several changes come together: they are one quiet read, once the page is at rest.</summary>
    public void LineupChanged()
    {
        _newsPending = true;
        ReadNews();
    }

    private bool CanReadNews => _shown && !_holdsNews && IsAtRest;

    private protected void ReadNews()
    {
        if (!_newsPending || _news.IsRunning || !CanReadNews || IsDisposed) return;
        _ = _news.RunAsync(Owner, async ct => { await Task.Delay(NewsWait, Time, ct); return true; }, _ =>
        {
            // Not at rest any more: whatever ends that asks again.
            if (!CanReadNews) return;
            ReadEverythingAgain();
        }, _ => { });
    }

    /// <summary>Everything read is out of date. What is shown stays until its answer is in.</summary>
    private protected void ReadEverythingAgain()
    {
        var news = _newsPending;
        _newsPending = false;
        ReadAgain(news);
    }

    private protected abstract void ReadAgain(bool news);

    public void Dispose()
    {
        if (IsDisposed) return;
        IsDisposed = true;
        _lifetime.Retired -= OnRetired;
        _lifetime.Dispose();
        Clear();
        Changed = null;
        Retired = null;
        GC.SuppressFinalize(this);
    }
}
