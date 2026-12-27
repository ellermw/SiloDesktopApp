using SiloPlayer.Core.Api;

namespace SiloPlayer.Core.Services;

/// <summary>
/// A save that did not finish. <see cref="Confirmed"/> holds what the server acknowledged (true: now a favorite),
/// <see cref="Unconfirmed"/> the writes whose outcome is unknown, and <see cref="Interrupted"/> says that no answer
/// came back for them, so they may still be committed later.
/// </summary>
public sealed class TasteSeedSaveException(Exception cause, int added, int removed,
    IReadOnlyDictionary<string, bool> confirmed, IReadOnlyList<string> unconfirmed, bool interrupted, int unsaved)
    : Exception("Incomplete taste seed save", cause)
{
    public int Added { get; } = added;
    public int Removed { get; } = removed;
    public IReadOnlyDictionary<string, bool> Confirmed { get; } = confirmed;
    public IReadOnlyList<string> Unconfirmed { get; } = unconfirmed;
    public bool Interrupted { get; } = interrupted;
    public int Unsaved { get; } = unsaved;
}

/// <summary>The picker's writes and its membership check, as the WebUI's <c>hooks/queries/tasteSeed.ts</c> sends them.</summary>
public static class TasteSeedSave
{
    public const int BatchSize = 200;
    private const int MembershipReads = 4;

    /// <summary>
    /// Additions first, in batches, then one removal at a time: the server answers a batch after its refresh, and only
    /// while no other refresh is queued. A batch must report every title as added.
    /// </summary>
    public static async Task<(int Added, int Removed)> RunAsync(RecommendationsApi api, ApiIdentityContext owner,
        IReadOnlyList<string> add, IReadOnlyList<string> remove, CancellationToken ct = default)
    {
        var added = 0;
        var removed = 0;
        IReadOnlyList<string> pending = [];
        var answered = false;
        var confirmed = new Dictionary<string, bool>(StringComparer.Ordinal);
        try
        {
            foreach (var batch in add.Chunk(BatchSize))
            {
                pending = batch;
                answered = false;
                var result = await api.SubmitTasteSeedAsync(owner, batch, ct);
                answered = true;
                if (result.Added < 0 || result.Added > batch.Length) throw new InvalidDataException("Invalid taste seed count");
                added += result.Added;
                // A short count can mean either existing favorites or skipped writes.
                if (result.Added != batch.Length) throw new InvalidDataException("Incomplete taste seed batch");
                foreach (var id in batch) confirmed[id] = true;
            }
            foreach (var id in remove)
            {
                pending = [id];
                answered = false;
                await api.RemoveFavoriteAsync(owner, id, ct);
                removed++;
                confirmed[id] = false;
            }
        }
        catch (Exception cause)
        {
            // A rejected request has a definite outcome. A lost or malformed answer can follow a committed write.
            var unconfirmed = Rejected(cause) || !api.IsCurrentIdentityContext(owner) ? [] : pending;
            if (added == 0 && removed == 0 && unconfirmed.Count == 0) throw;
            throw new TasteSeedSaveException(cause, added, removed, confirmed, unconfirmed.ToList(), !answered,
                add.Count + remove.Count - confirmed.Count - unconfirmed.Count);
        }
        return (added, removed);
    }

    private static bool Rejected(Exception cause)
        => cause is ApiException problem && (problem.ProblemType != null || problem.StatusCode is >= 400 and < 500);

    /// <summary>
    /// Current favorite state of <paramref name="ids"/>. A title outside the catalog has no readable membership and is
    /// left out. Fails where the server cannot answer by ID (no <c>membership_supported</c>).
    /// </summary>
    public static async Task<IReadOnlyDictionary<string, bool>> CheckAsync(RecommendationsApi api, ApiIdentityContext owner,
        IReadOnlyList<string> ids, CancellationToken ct = default)
    {
        var membership = new Dictionary<string, bool>(StringComparer.Ordinal);
        // Newly added favorites normally fit in the newest page.
        if (ids.Count > MembershipReads)
        {
            var newest = (await api.GetNewestFavoriteIdsAsync(owner, BatchSize, ct)).ToHashSet(StringComparer.Ordinal);
            foreach (var id in ids)
                if (newest.Contains(id)) membership[id] = true;
        }
        var remaining = ids.Where(id => !membership.ContainsKey(id)).ToList();
        if (remaining.Count > 0 && !await api.SupportsFavoriteMembershipAsync(owner, ct))
            throw new NotSupportedException("Membership unavailable");
        foreach (var group in remaining.Chunk(MembershipReads))
        {
            var answers = await Task.WhenAll(group.Select(async id =>
            {
                try
                {
                    var member = await api.ReadFavoriteMembershipAsync(owner, id, ct)
                        ?? throw new InvalidDataException("Missing favorite membership");
                    return (Id: id, Member: (bool?)member);
                }
                catch (ApiException ex) when (ex.StatusCode == 404)
                {
                    return (Id: id, Member: (bool?)null);
                }
            }));
            foreach (var (id, member) in answers)
                if (member is { } value) membership[id] = value;
        }
        if (!api.IsCurrentIdentityContext(owner)) throw new OperationCanceledException("The profile changed.");
        return membership;
    }
}
