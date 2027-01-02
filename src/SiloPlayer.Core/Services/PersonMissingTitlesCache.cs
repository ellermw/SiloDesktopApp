using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Requests;

namespace SiloPlayer.Core.Services;

/// <summary>One list of a person's titles outside the library.</summary>
public sealed record PersonMissingKey(string PersonId, string TmdbId, string? MediaType);

public sealed record PersonMissingPage(IReadOnlyList<PersonMissingTitle> Items, string? Next);

/// <summary>The pages of one list as they were read.</summary>
public sealed class PersonMissingList
{
    public List<PersonMissingPage> Pages { get; } = [];
    public bool TmdbLinked { get; set; }
    public long ReadAt { get; set; }
    public long UsedAt { get; set; }
    /// <summary>The request status revision the pages were read under: a later request makes them stale.</summary>
    public long RequestRevision { get; set; }
    // A rejected chain stays blocked even if another filter is shown before recovery succeeds.
    internal Exception? RejectedCursor { get; set; }
}

/// <summary>
/// Keeps the lists as long as the web's query cache does: shown without a reread for five minutes, reread behind the
/// shown titles after that, and dropped ten minutes after they were last looked at. Another account, profile or access
/// never sees them.
/// </summary>
public sealed class PersonMissingTitlesCache(TimeProvider clock)
{
    public static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan DropAfter = TimeSpan.FromMinutes(10);
    private readonly Dictionary<(RequestDiscoveryOwner Owner, PersonMissingKey Key), PersonMissingList> _lists = [];

    public long Now => clock.GetTimestamp();

    public bool IsStale(PersonMissingList list, long requestRevision)
        => list.RequestRevision != requestRevision || clock.GetElapsedTime(list.ReadAt) >= StaleAfter;

    public PersonMissingList? Find(RequestDiscoveryOwner owner, PersonMissingKey key)
    {
        lock (_lists)
        {
            Prune(owner);
            if (!_lists.TryGetValue((owner, key), out var list)) return null;
            list.UsedAt = Now;
            return list;
        }
    }

    public void Store(RequestDiscoveryOwner owner, PersonMissingKey key, PersonMissingList list)
    {
        lock (_lists)
        {
            Prune(owner);
            list.UsedAt = Now;
            _lists[(owner, key)] = list;
        }
    }

    public void UpdateTitle(RequestDiscoveryOwner owner, PersonMissingTitle title, Action<PersonMissingTitle> update)
    {
        lock (_lists)
        {
            foreach (var entry in _lists.Where(entry => entry.Key.Owner == owner))
                foreach (var item in entry.Value.Pages.SelectMany(page => page.Items))
                    if (!ReferenceEquals(item, title) && item.MediaType == title.MediaType && item.TmdbId == title.TmdbId)
                        update(item);
        }
    }

    public void Clear()
    {
        lock (_lists) _lists.Clear();
    }

    private void Prune(RequestDiscoveryOwner owner)
    {
        foreach (var entry in _lists.Where(entry => entry.Key.Owner != owner || clock.GetElapsedTime(entry.Value.UsedAt) >= DropAfter)
            .Select(entry => entry.Key).ToList())
            _lists.Remove(entry);
    }
}
