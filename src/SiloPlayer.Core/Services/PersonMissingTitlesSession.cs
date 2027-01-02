using System.Collections.ObjectModel;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Requests;

namespace SiloPlayer.Core.Services;

/// <summary>A card of the grid whose title is still being read.</summary>
public sealed class PersonMissingPlaceholder;

/// <summary>
/// The titles outside the library that one person page shows: read page by page along the server's cursor, followed past
/// pages with nothing to show, reread in place, and dropped when the server says requests are off (official
/// PersonMissingTitles). <see cref="Slots"/> is what the grid shows: the titles, then the cards still being read. It is
/// changed in place, so a card that did not change stays mounted. Used from one thread.
/// </summary>
public sealed class PersonMissingTitlesSession(PeopleApi people, Func<long> requestRevision)
{
    public const int FirstPlaceholders = 18;
    public const int PagePlaceholders = 20;

    private PersonMissingList? _list;
    private RequestDiscoveryOwner _owner;
    private CancellationTokenSource? _read;
    private long _generation;

    public ObservableCollection<object> Slots { get; } = [];
    public PersonMissingKey? Key { get; private set; }
    /// <summary>The first page is being read and there is nothing to show yet.</summary>
    public bool IsLoading { get; private set; }
    public bool IsLoadingMore { get; private set; }
    /// <summary>The loaded pages are being read again behind the shown titles. No further page is read meanwhile.</summary>
    public bool IsRefreshing { get; private set; }
    /// <summary>The first read failed: there is no list to show.</summary>
    public Exception? Error { get; private set; }
    /// <summary>A further page failed: the titles stay, with Try again under them.</summary>
    public Exception? MoreError { get; private set; }
    public bool HasMore => _list?.Pages is [.., { Next: not null }];
    public bool TmdbLinked => _list?.TmdbLinked ?? false;
    /// <summary>The whole list is read and holds nothing.</summary>
    public bool IsEmpty => _list != null && !IsLoading && !IsLoadingMore && !HasMore && MoreError == null && Shown(_list).Count == 0;

    public event Action? Changed;
    /// <summary>The server refused the list because requests were turned off, for everyone or for this viewer. Nothing
    /// read while they were on is kept.</summary>
    public event Action? Refused;

    /// <summary>Shows one list: as it was last read, or from its first page.</summary>
    public Task ShowAsync(PersonMissingKey key)
    {
        var owner = people.CaptureMissingTitlesOwner();
        if (key == Key && owner == _owner)
        {
            if (IsLoading || IsLoadingMore || IsRefreshing) return Task.CompletedTask;
            if (_list != null) return ContinueAsync();
        }
        Stop();
        Key = key;
        _owner = owner;
        Error = MoreError = null;
        _list = people.MissingTitles.Find(owner, key);
        if (_list == null) return ReadFirstAsync();
        MoreError = _list.RejectedCursor;
        Publish();
        return ContinueAsync();
    }

    /// <summary>Rereads a list that has gone stale, and follows pages that have shown nothing.</summary>
    public Task ContinueAsync()
    {
        if (_list == null || IsLoading || IsLoadingMore || IsRefreshing) return Task.CompletedTask;
        if (people.MissingTitles.IsStale(_list, requestRevision())) return RefreshAsync();
        return Shown(_list).Count == 0 ? LoadMoreAsync() : Task.CompletedTask;
    }

    /// <summary>The next page, once the grid's foot is in reach. A failed one waits for <see cref="RetryAsync"/>.</summary>
    public async Task LoadMoreAsync()
    {
        if (Key is not { } key || _list is not { } list || !HasMore || IsLoading || IsLoadingMore || IsRefreshing || MoreError != null) return;
        var (generation, ct) = Start();
        IsLoadingMore = true;
        Publish();
        try
        {
            var before = Shown(list).Count;
            // A page can be short or empty while more follow (a strict rating limit): read on until one adds a title.
            do
            {
                var cursor = list.Pages[^1].Next!;
                var response = await people.GetMissingTitlesAsync(key.PersonId, key.MediaType, cursor, ct);
                if (!IsCurrent(generation)) return;
                Append(list, response, cursor, null);
            } while (Shown(list).Count == before && list.Pages[^1].Next != null);
            people.MissingTitles.Store(_owner, key, list);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        catch (Exception ex)
        {
            if (!IsCurrent(generation)) return;
            if (IsRefusal(ex)) { Refuse(); return; }
            if (Is(ex, "invalid_cursor")) list.RejectedCursor = ex;
            MoreError = ex;
        }
        IsLoadingMore = false;
        Publish();
    }

    /// <summary>Try again, under the failed first read or the failed further page.</summary>
    public Task RetryAsync()
    {
        if (Key == null) return Task.CompletedTask;
        if (Error != null) return ReadFirstAsync();
        if (MoreError == null || IsRefreshing) return Task.CompletedTask;
        // Keep the retry state until a replacement chain commits, including across failure or cancellation.
        if (_list?.RejectedCursor != null) return RefreshAsync();
        MoreError = null;
        return LoadMoreAsync();
    }

    /// <summary>Reads the loaded pages again and changes only the cards that differ. A failure keeps what is shown.</summary>
    public async Task RefreshAsync()
    {
        if (Key is not { } key || _list is not { } shown) return;
        var (generation, ct) = Start();
        IsLoadingMore = false;
        IsRefreshing = true;
        Publish();
        var fresh = new PersonMissingList { RequestRevision = requestRevision() };
        var known = Shown(shown).ToDictionary(Identity);
        try
        {
            string? cursor = null;
            for (var page = 0; page < shown.Pages.Count; page++)
            {
                var response = await people.GetMissingTitlesAsync(key.PersonId, key.MediaType, cursor, ct);
                if (!IsCurrent(generation)) return;
                Append(fresh, response, cursor, known);
                cursor = fresh.Pages[^1].Next;
                if (cursor == null) break;
            }
            fresh.ReadAt = people.MissingTitles.Now;
            _list = fresh;
            MoreError = null;
            people.MissingTitles.Store(_owner, key, fresh);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        catch (Exception ex)
        {
            if (!IsCurrent(generation)) return;
            if (IsRefusal(ex)) { Refuse(); return; }
        }
        IsRefreshing = false;
        Publish();
        if (_list is { } current && Shown(current).Count == 0) await LoadMoreAsync();
    }

    /// <summary>Ends the reads of a page that is left. What was read stays for its return.</summary>
    public void Cancel()
    {
        var busy = IsLoadingMore || (IsRefreshing && MoreError != null);
        Stop();
        if (busy) Publish();
    }

    /// <summary>Forgets the shown list: another person, or requests were turned off.</summary>
    public void Reset()
    {
        Stop();
        Key = null;
        _list = null;
        Error = MoreError = null;
        Slots.Clear();
        Changed?.Invoke();
    }

    private async Task ReadFirstAsync()
    {
        if (Key is not { } key) return;
        var (generation, ct) = Start();
        _list = null;
        Error = MoreError = null;
        IsLoading = true;
        Publish();
        var list = new PersonMissingList();
        try
        {
            // A write can finish before this filter is cached. Never publish its pre-write snapshot.
            PersonMissingTitlesResponse response;
            do
            {
                list.RequestRevision = requestRevision();
                response = await people.GetMissingTitlesAsync(key.PersonId, key.MediaType, null, ct);
                if (!IsCurrent(generation)) return;
            } while (list.RequestRevision != requestRevision());
            Append(list, response, null, null);
            list.ReadAt = people.MissingTitles.Now;
            _list = list;
            people.MissingTitles.Store(_owner, key, list);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        catch (Exception ex)
        {
            if (!IsCurrent(generation)) return;
            if (IsRefusal(ex)) { Refuse(); return; }
            Error = ex;
        }
        IsLoading = false;
        if (_list != null && HasMore && Shown(_list).Count == 0) { await LoadMoreAsync(); return; }
        Publish();
    }

    private (long Generation, CancellationToken Token) Start()
    {
        _read?.Cancel();
        _read?.Dispose();
        _read = new CancellationTokenSource();
        return (++_generation, _read.Token);
    }

    private void Stop()
    {
        ++_generation;
        _read?.Cancel();
        _read?.Dispose();
        _read = null;
        IsLoading = IsLoadingMore = IsRefreshing = false;
    }

    // An answer for another person, filter, visit or viewer is dropped.
    private bool IsCurrent(long generation) => generation == _generation && people.IsCurrentMissingTitlesOwner(_owner);

    private void Refuse()
    {
        people.MissingTitles.Clear();
        people.InvalidateMissingTitlesCapability();
        Reset();
        Refused?.Invoke();
    }

    private static void Append(PersonMissingList list, PersonMissingTitlesResponse response, string? cursor,
        IReadOnlyDictionary<(string, int), PersonMissingTitle>? known)
    {
        var next = response.Page is { HasMore: true } page ? page.NextCursor : null;
        if (response.Page?.HasMore == true && (string.IsNullOrWhiteSpace(next) || next == cursor || list.Pages.Any(p => p.Next == next)))
            throw new InvalidOperationException("The server returned a non-advancing missing-titles cursor.");
        if (list.Pages.Count == 0) list.TmdbLinked = response.TmdbLinked;
        var items = (response.Items ?? []).Where(item => item != null)
            // A title that reads the same keeps its object, and so its card.
            .Select(item => known != null && known.TryGetValue(Identity(item), out var old) && Reading(old) == Reading(item) ? old : item)
            .ToList();
        list.Pages.Add(new(items, next));
    }

    // TMDB can change the filmography between pages, so a title already shown is dropped.
    private static List<PersonMissingTitle> Shown(PersonMissingList list)
    {
        var seen = new HashSet<(string, int)>();
        return list.Pages.SelectMany(page => page.Items).Where(item => seen.Add(Identity(item))).ToList();
    }

    private static (string, int) Identity(PersonMissingTitle item) => (item.MediaType, item.TmdbId);

    private static (string, int?, string, string, string, string, string, string?, bool?, string, string?, bool, string, bool?, bool?) Reading(PersonMissingTitle item)
        => (item.Title, item.Year, item.PosterPath, item.Overview, item.BackdropPath, item.RolesText, item.Availability, item.LibraryContentId, item.InWatchlist,
            item.Request.Status, item.Request.State, item.Request.Requestable, item.Request.Reason, item.Request.Following, item.Request.RequestedByViewer);

    private static bool IsRefusal(Exception ex) => Is(ex, "capability_disabled") || Is(ex, "permission_denied");

    private static bool Is(Exception ex, string problem) => ex is ApiException api && (api.ProblemType == problem || api.ErrorCode == problem);

    private void Publish()
    {
        var titles = _list == null ? [] : Shown(_list);
        var pending = IsLoading ? FirstPlaceholders
            : IsLoadingMore ? _list?.Pages is [.., { Items.Count: > 0 and var size }] ? size : PagePlaceholders
            : 0;
        // Remove departed titles before patching their neighbours. WinUI can leave a stale realized
        // card after Move then Replace, so express actual reorders as remove/insert too.
        var remaining = titles.Select(Identity).ToHashSet();
        for (var i = Slots.Count - 1; i >= 0; i--)
            if (Slots[i] is PersonMissingTitle departed && !remaining.Contains(Identity(departed))) Slots.RemoveAt(i);
        var index = 0;
        foreach (var title in titles)
        {
            if (index >= Slots.Count) Slots.Add(title);
            else if (!ReferenceEquals(Slots[index], title))
            {
                if (Slots[index] is not PersonMissingTitle old || Identity(old) == Identity(title)) Slots[index] = title;
                else
                {
                    for (var i = index + 1; i < Slots.Count; i++)
                        if (Slots[i] is PersonMissingTitle mounted && Identity(mounted) == Identity(title)) { Slots.RemoveAt(i); break; }
                    Slots.Insert(index, title);
                }
            }
            index++;
        }
        for (var card = 0; card < pending; card++, index++)
        {
            if (index >= Slots.Count) Slots.Add(new PersonMissingPlaceholder());
            else if (Slots[index] is not PersonMissingPlaceholder) Slots[index] = new PersonMissingPlaceholder();
        }
        while (Slots.Count > index) Slots.RemoveAt(Slots.Count - 1);
        Changed?.Invoke();
    }
}
