using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.HomeOnNow;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>A change was asked for a row that is no longer there, or while the rows cannot be written.</summary>
public sealed class AdminHomeOnNowChangedException : Exception;

/// <summary>
/// The On Now rows the Home sections page lists among its sections (official <c>useOnNowAdminRows</c>, <c>useOnNowEditor</c>). The rows are
/// saved as one whole list through their own route: each change builds on the one before it and is sent over the validator that one
/// answered, and a write that fails takes the changes built on it with it. Used from the page's thread.
/// </summary>
public sealed class AdminHomeOnNowRows(AdminHomeOnNowApi api, HomeOnNowStore? viewer = null)
{
    private sealed class Session(MonitorAuthorityLease owner)
    {
        public readonly MonitorAuthorityLease Owner = owner;
        public IReadOnlyList<HomeOnNowEditRow> Saved = [];
        public IReadOnlyList<HomeOnNowEditRow>? Draft;
        public string? ETag;
        public AdminHomeSectionsFailure Review;
        public Task<string>? Tail;
        public int Writing;
        public bool Stale, Loading = true, Retrying, Failed, Supported, ReadingSettings;
        public bool? Live, Enabled;
    }

    private Session? _session;

    public AdminHomeOnNowApi Api => api;
    public string? ETag => _session?.ETag;
    public AdminHomeSectionsFailure Review => _session?.Review ?? AdminHomeSectionsFailure.None;
    public bool SettingsFailed => _session is { Loading: false, Supported: true, Enabled: null };
    public bool ReadingSettings => _session?.ReadingSettings == true;
    public event Action? Changed;

    /// <summary>The rows as the page shows them: those on their way while a write is, else those last read or saved.</summary>
    public IReadOnlyList<HomeOnNowEditRow> Rows => _session is { } session ? session.Draft ?? session.Saved : [];
    /// <summary>The first read of this opening has answered, one way or the other.</summary>
    public bool Settled => _session is { Loading: false };
    /// <summary>The rows could not be read: the page says so and offers to read them again.</summary>
    public bool Failed => _session is { Loading: false, Failed: true };
    public bool Busy => _session is { Writing: > 0 } or { Retrying: true };
    /// <summary>The server has the rows and they were read, so a whole list can be written over them.</summary>
    public bool Writable => _session is { Loading: false, Retrying: false, Failed: false, Review: AdminHomeSectionsFailure.None, Supported: true, ETag: not null, Owner.IsCurrent: true };
    /// <summary>A new row may be an On Now row.</summary>
    public bool Offered => Writable && _session!.Enabled == true;
    /// <summary>Whether Live is on for the acting profile; null when that is not known.</summary>
    public bool? LiveAvailable => _session?.Live;

    /// <summary>Forgets the rows: another page or another viewer is shown.</summary>
    public void Clear() => _session = null;

    public async Task LoadAsync(MonitorAuthorityLease owner)
    {
        var session = _session = new(owner);
        Changed?.Invoke();
        await ReadAsync(session);
        if (!owner.IsCurrent || !ReferenceEquals(_session, session)) return;
        session.Loading = false;
        Changed?.Invoke();
    }

    /// <summary>Reads again (Retry, Reload rows, after a section goes): the rows last answered stay on screen while they are read.</summary>
    public async Task ReloadAsync(bool review = true)
    {
        if (_session is not { Loading: false, Retrying: false, Writing: 0 } session) return;
        session.Retrying = true;
        Changed?.Invoke();
        await ReadAsync(session);
        if (review && !session.Failed) session.Review = AdminHomeSectionsFailure.None;
        session.Retrying = false;
        if (ReferenceEquals(_session, session)) Changed?.Invoke();
    }

    private async Task ReadAsync(Session session)
    {
        var owner = session.Owner;
        try
        {
            var read = await api.ReadAsync(owner, owner.Token);
            session.Failed = false;
            session.Supported = read != null;
            if (read == null) { session.Saved = []; session.ETag = null; return; }
            session.Saved = read.Rows;
            session.ETag = read.ETag;
        }
        catch (Exception) when (owner.IsCurrent) { session.Failed = true; return; }
        catch (Exception) { return; }
        // What the form offers and says. Without an answer no new row is an On Now row and nothing is said about Live.
        var enabled = ReadSettingsAsync(session);
        var live = api.LiveAvailableAsync(owner, owner.Token);
        await enabled;
        try { session.Live = await live; }
        catch (Exception) { session.Live = null; }
    }

    public async Task RetrySettingsAsync()
    {
        if (_session is not { ReadingSettings: false, Owner.IsCurrent: true } session || !SettingsFailed || Busy) return;
        session.ReadingSettings = true;
        Changed?.Invoke();
        await ReadSettingsAsync(session);
        session.ReadingSettings = false;
        if (ReferenceEquals(_session, session)) Changed?.Invoke();
    }

    private async Task ReadSettingsAsync(Session session)
    {
        try { session.Enabled = await api.EnabledAsync(session.Owner, session.Owner.Token); }
        catch (Exception) { session.Enabled = null; }
    }

    /// <summary>Replaces the rows with <paramref name="next"/>. A failure is thrown once the rows have been read again.</summary>
    public async Task SaveAsync(IReadOnlyList<HomeOnNowEditRow> next, string? reviewedETag = null)
    {
        if (_session is not { } session || !Writable) throw new AdminHomeOnNowChangedException();
        session.Draft = next;
        session.Writing++;
        var run = session.Tail = WriteAsync(session, session.Tail ?? Task.FromResult(session.ETag!), next, reviewedETag);
        Changed?.Invoke();
        try { await run; }
        catch (Exception error)
        {
            var failure = Classify(error);
            if (failure != AdminHomeSectionsFailure.Refused) session.Review = failure;
            session.Stale = true;
            throw;
        }
        finally
        {
            // Once nothing else is on its way: after a failure, the rows as the server has them.
            if (session.Writing == 1 && session.Stale)
            {
                session.Stale = false;
                await ReadAsync(session);
            }
            if (--session.Writing == 0) { session.Draft = null; session.Tail = null; }
            if (ReferenceEquals(_session, session)) Changed?.Invoke();
        }
    }

    private async Task<string> WriteAsync(Session session, Task<string> previous, IReadOnlyList<HomeOnNowEditRow> rows, string? reviewedETag)
    {
        var etag = await previous;
        if (reviewedETag != null && reviewedETag != etag) throw new AdminHomeOnNowChangedException();
        // The store checks this viewer identity even if navigation retires the page during the PUT.
        var context = session.Owner.Context;
        AdminHomeOnNowRead written;
        try { written = await api.ReplaceAsync(session.Owner, etag, rows, session.Owner.Token); }
        catch (Exception error)
        {
            if (Classify(error) == AdminHomeSectionsFailure.Unknown) viewer?.NoteRowsWritten(context);
            throw;
        }
        session.Saved = written.Rows;
        session.ETag = written.ETag;
        viewer?.NoteRowsWritten(context);
        return written.ETag;
    }

    public Task SetShownAsync(string id, bool shown) => SaveAsync(Rows.Select(row => row.EditorId == id ? row with { Shown = shown } : row).ToArray());

    /// <summary>Turns the picked rows on or off in one write, and says what became of each.</summary>
    public async Task<IReadOnlyList<AdminHomeSectionsRowResult>> SetShownManyAsync(IReadOnlyList<string> ids, bool shown)
    {
        var picked = Rows.Where(row => ids.Contains(row.EditorId, StringComparer.Ordinal)).ToArray();
        var changed = picked.Where(row => row.Shown != shown).ToArray();
        var results = picked.Where(row => row.Shown == shown).Select(row => Result(row, AdminHomeSectionsRowOutcome.Skipped)).ToList();
        if (changed.Length == 0) return results;
        try
        {
            var wanted = changed.Select(row => row.EditorId).ToHashSet(StringComparer.Ordinal);
            await SaveAsync(Rows.Select(row => wanted.Contains(row.EditorId) ? row with { Shown = shown } : row).ToArray());
            results.AddRange(changed.Select(row => Result(row, AdminHomeSectionsRowOutcome.Applied)));
        }
        catch (Exception error)
        {
            var outcome = Classify(error) switch
            {
                AdminHomeSectionsFailure.Unknown => AdminHomeSectionsRowOutcome.Unknown,
                AdminHomeSectionsFailure.Conflict => AdminHomeSectionsRowOutcome.Changed,
                _ => AdminHomeSectionsRowOutcome.Failed
            };
            results.AddRange(changed.Select(row => Result(row, outcome, FailureText(error))));
        }
        return results;
    }

    /// <summary>Deletes the rows, with every profile's choice about them.</summary>
    public Task DeleteAsync(IReadOnlyList<string> ids, string? reviewedETag = null) =>
        SaveAsync(Rows.Where(row => !ids.Contains(row.EditorId, StringComparer.Ordinal)).ToArray(), reviewedETag);

    /// <summary>Saves where a move left the rows among the sections. False when it moved no On Now row.</summary>
    public async Task<bool> PlaceAsync(IReadOnlyList<string> orderedIds)
    {
        if (HomeOnNowEditing.Place(orderedIds, Rows) is not { } placed) return false;
        await SaveAsync(placed);
        return true;
    }

    /// <summary>Adds a row at the bottom: after the last section, below its rows. Answers the new row's editor id.</summary>
    public async Task<string?> CreateAsync(string title, HomeOnNowSource source, int itemLimit, string? lastSectionId)
    {
        var before = Rows.Select(row => row.Id).ToHashSet();
        var added = HomeOnNowEditRow.New(title, source, itemLimit, lastSectionId) with { Own = false };
        await SaveAsync([.. Rows, added]);
        return Rows.FirstOrDefault(row => row.Id != null && !before.Contains(row.Id))?.EditorId;
    }

    public async Task EditAsync(string id, string title, HomeOnNowSource source, int itemLimit, string? reviewedETag = null)
    {
        if (Rows.All(row => row.EditorId != id)) throw new AdminHomeOnNowChangedException();
        await SaveAsync(Rows.Select(row => row.EditorId == id
            ? row with { Title = title.Trim(), Source = source, ItemLimit = Math.Clamp(itemLimit, 1, HomeOnNowSource.MostShown) }
            : row).ToArray(), reviewedETag);
    }

    private static AdminHomeSectionsFailure Classify(Exception error) => error switch
    {
        AdminHomeOnNowChangedException or ApiException { StatusCode: 412 } => AdminHomeSectionsFailure.Conflict,
        ApiException { StatusCode: >= 400 and < 500 and not 408 } => AdminHomeSectionsFailure.Refused,
        _ => AdminHomeSectionsFailure.Unknown
    };

    public static string FailureText(Exception error) => Classify(error) switch
    {
        AdminHomeSectionsFailure.Refused => AdminHomeSectionsController.RefusalText((ApiException)error),
        AdminHomeSectionsFailure.Conflict => new AdminHomeSectionsConflictException().Message,
        _ => new AdminHomeSectionsUnknownException().Message
    };

    private static AdminHomeSectionsRowResult Result(HomeOnNowEditRow row, AdminHomeSectionsRowOutcome outcome, string? message = null) =>
        new(row.EditorId, Title(row), outcome, message);

    private static string Title(HomeOnNowEditRow row) => string.IsNullOrWhiteSpace(row.Title) ? AdminHomeSectionsKinds.Label(HomeOnNowEditRow.Kind) : row.Title;

    /// <summary>A row as the page's list draws it: a section of its own kind, which no section write ever sees.</summary>
    public static AdminHomeSection AsSection(HomeOnNowEditRow row)
    {
        var config = new Dictionary<string, object?> { ["source"] = row.Source.Kind };
        if (row.Source.CollectionId != null) config["collection_id"] = row.Source.CollectionId;
        if (row.Source.Group != null) config["group"] = row.Source.Group;
        return new()
        {
            Id = row.EditorId, Scope = "home", SectionType = HomeOnNowEditRow.Kind, Title = Title(row), Enabled = row.Shown,
            ItemLimit = row.ItemLimit, Config = JsonSerializer.SerializeToElement(config),
        };
    }

    /// <summary>Home's list: each On Now row right after the section it stands after, and at the top when it has none.</summary>
    public static IReadOnlyList<AdminHomeSection> Merge(IReadOnlyList<AdminHomeSection> sections, IReadOnlyList<HomeOnNowEditRow> rows) =>
        rows.Count == 0 ? sections : HomeOnNowLayout.Merge(sections, section => section.Id, rows, row => row.After)
            .Select(slot => slot.Section ?? AsSection(slot.Row!)).ToArray();
}

/// <summary>
/// The lists the On Now form picks from: every TV collection, and the groups of all sources together, a page at a time with search. One
/// for each editor; disposed with it.
/// </summary>
public sealed class AdminHomeOnNowLists(AdminHomeOnNowApi api, MonitorAuthorityLease owner) : IDisposable
{
    private CancellationTokenSource? _lifetime = CancellationTokenSource.CreateLinkedTokenSource(owner.Token);
    private Task? _collections, _sources;

    public event Action? Changed;
    /// <summary>Every collection by name; null until they are read.</summary>
    public IReadOnlyList<(string Id, string Name)>? Collections { get; private set; }
    public bool CollectionsFailed { get; private set; }
    /// <summary>The groups' pages; null until the sources are read.</summary>
    public AdminTvGroupBrowser? Groups { get; private set; }
    private bool _sourcesFailed;

    public bool GroupsFailed => _sourcesFailed || Groups?.Failed == true;
    public bool GroupsLoading => !_sourcesFailed && (Groups == null || Groups.Loading);

    /// <summary>Reads both lists once, so that neither has to arrive after its field is shown.</summary>
    public Task LoadAsync() => Task.WhenAll(LoadCollectionsAsync(), LoadGroupsAsync());

    public Task LoadCollectionsAsync()
    {
        if (Collections != null || _collections is { IsCompleted: false }) return _collections ?? Task.CompletedTask;
        return _collections = ReadCollectionsAsync();
    }

    private async Task ReadCollectionsAsync()
    {
        if (_lifetime is not { } lifetime) return;
        var token = lifetime.Token;
        CollectionsFailed = false;
        Changed?.Invoke();
        try
        {
            var read = await api.Channels.CollectionsAsync(owner, token);
            if (token.IsCancellationRequested) return;
            Collections = read.Select(collection => (collection.Id, collection.Name)).ToArray();
        }
        catch (Exception) when (!token.IsCancellationRequested) { CollectionsFailed = true; }
        catch (Exception) { return; }
        Changed?.Invoke();
    }

    /// <summary>The first page of groups, or, after a failure, the read that failed.</summary>
    public Task LoadGroupsAsync()
    {
        if (Groups != null) return Groups.Failed ? Groups.RetryAsync() : Task.CompletedTask;
        if (_sources is { IsCompleted: false }) return _sources;
        return _sources = ReadGroupsAsync();
    }

    private async Task ReadGroupsAsync()
    {
        if (_lifetime is not { } lifetime) return;
        var token = lifetime.Token;
        _sourcesFailed = false;
        Changed?.Invoke();
        try
        {
            var sources = await api.Channels.SourcesAsync(owner, token);
            if (token.IsCancellationRequested) return;
            Groups = new AdminTvGroupBrowser(api.Channels, owner, sources.Select(source => source.Id).ToArray(), one: false, TimeProvider.System,
                () => Changed?.Invoke(), () => null);
        }
        catch (Exception) when (!token.IsCancellationRequested) { _sourcesFailed = true; Changed?.Invoke(); return; }
        catch (Exception) { return; }
        await Groups.StartAsync();
    }

    public void Dispose()
    {
        Changed = null;
        Groups?.Dispose();
        _lifetime?.Cancel();
        _lifetime?.Dispose();
        _lifetime = null;
    }
}
