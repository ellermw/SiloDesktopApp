using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Tv;

namespace SiloPlayer.Core.Services.Tv;

/// <summary>How many channels a list holds.</summary>
public sealed record TvCount(int Total);

/// <summary>Where a channel is in a list, null when the list does not hold it, and the list's length when the server said it.</summary>
public sealed record TvRowPlace(int? Row, int? Total);

// What the Live page reads, and what it writes. Each read's freshness is the WebUI's own.
public sealed partial class TvReadCoordinator
{
    private static readonly TvReadOptions ListOptions = new(TimeSpan.FromSeconds(60));
    private static readonly TvReadOptions ProgramOptions = new(TimeSpan.FromMinutes(5));
    private static readonly TvReadOptions BlockOptions = new(TimeSpan.FromSeconds(60)) { KeepFor = TimeSpan.FromSeconds(60) };
    // Whoever watches one channel's answer asks again by itself, after a longer wait each time.
    private static readonly TvReadOptions ChannelOptions = new(TimeSpan.FromSeconds(5)) { Retry = false };

    private TvArtworkWidths _onNowArtwork;
    /// <summary>How wide On Now draws its artwork. A cursor chain uses one snapshot.</summary>
    public TvArtworkWidths OnNowArtwork
    {
        get { lock (Gate) return _onNowArtwork; }
        set { lock (Gate) _onNowArtwork = value; }
    }

    /// <summary>The profile's collections in the administrator's order, with those it hid or without.</summary>
    public TvRead<TvCollectionList> Collections(bool includeHidden = false)
        => Read(TvReadGroup.Lineup, "collections\n" + includeHidden, ListOptions,
            ct => OfLineupAsync(() => _api.GetCollectionsAsync(includeHidden, ct), static list => list.LineupRevision, sourceFlight: ct));

    /// <summary>Every group of the profile's channels, by name. Empty for a profile whose channels are in none.</summary>
    public TvRead<TvGroupList> Groups()
        => Read(TvReadGroup.Lineup, "groups", ListOptions,
            ct => OfLineupAsync(() => TvGroups.LoadAsync((cursor, token) => _api.GetGroupsAsync(cursor, ct: token), ct), static list => list.LineupRevision, sourceFlight: ct));

    /// <summary>A list's length: a page of one channel says it. The lineup is never read through to count it.</summary>
    public TvRead<TvCount> Count(TvListFilter filter)
        => Read(TvReadGroup.Lineup, "count\n" + filter.Key, ListOptions, async ct =>
        {
            var page = await OfLineupAsync(() => _api.GetChannelsAsync(filter, limit: 1, ct: ct), static page => page.LineupRevision, sourceFlight: ct).ConfigureAwait(false);
            return new TvCount(page.Position?.Total ?? 0);
        });

    /// <summary>A program whole: its description and credits.</summary>
    public TvRead<TvProgram> Program(string programId)
        => Read(TvReadGroup.Programs, programId, ProgramOptions, ct => NoteFailures(() => _api.GetProgramAsync(programId, ct)));

    /// <summary>
    /// What one channel shows now and the five programs after it, by its own small read. Watch it through
    /// <see cref="ChannelPlayingFollower"/>, which walks it by the clock and asks again when it runs out.
    /// </summary>
    internal TvRead<TvOnNowItem> ChannelOnNow(string channelId)
        => Read(TvReadGroup.OnNowChannel, channelId, ChannelOptions, async ct =>
        {
            TimeSpan offset = default;
            var page = await OfLineupAsync(async () =>
            {
                var answer = await _api.GetChannelOnNowAsync(channelId, artwork: OnNowArtwork, ct: ct).ConfigureAwait(false);
                offset = Clock.Measure(answer.ServerTime);
                return answer;
            }, static page => page.LineupRevision).ConfigureAwait(false);
            Clock.Note(offset);
            return page.Items.FirstOrDefault() ?? throw new InvalidDataException("On Now answered without the channel.");
        }, MergeChannel);

    // The same program keeps its object from answer to answer, also when it moves from the list to the air.
    private static TvOnNowItem MergeChannel(TvOnNowItem held, TvOnNowItem next)
    {
        var known = held.Following.Append(held.Now).OfType<TvOnNowProgram>().DistinctBy(slot => slot.Program.Id).ToDictionary(slot => slot.Program.Id, StringComparer.Ordinal);
        return next with
        {
            Channel = held.Channel.Equals(next.Channel) ? held.Channel : next.Channel,
            Now = Known(next.Now),
            Next = Known(next.Next),
            Upcoming = next.Upcoming == null ? null : new(next.Upcoming.Select(slot => Known(slot)!)),
        };

        TvOnNowProgram? Known(TvOnNowProgram? slot) => slot != null && known.TryGetValue(slot.Program.Id, out var before) && before.Equals(slot) ? before : slot;
    }

    /// <summary>
    /// One block of an On Now list, kept under one lineup. An answer of another lineup than it was asked under is put under
    /// that lineup's key too, before anybody hears of it: the list that then reads that key does not read it twice.
    /// </summary>
    internal TvRead<OnNowBlock> BlockOfOnNow(TvListFilter filter, int size, int block, string lineupKey)
    {
        return Under(lineupKey);

        TvRead<OnNowBlock> Under(string key) => Read(TvReadGroup.OnNowBlocks, string.Join('\n', key, size, block, filter.Key), BlockOptions, async ct =>
        {
            TimeSpan offset = default;
            var answer = await OfLineupAsync(async () =>
            {
                var (read, clock) = await ReadOnNowBlockAsync(filter, size, block, ct).ConfigureAwait(false);
                offset = clock;
                return read;
            }, static read => read.LineupRevision, (read, kept) =>
            {
                if (kept != null && kept != key) Under(kept).Put(read);
            }).ConfigureAwait(false);
            Clock.Note(offset);
            return answer;
        }, OnNowBlock.Merge);
    }

    /// <summary>Marks every kept block of an On Now list stale. Whoever shows one reads it again.</summary>
    internal void ForgetOnNowBlocks(TvListFilter filter)
    {
        lock (Gate)
        {
            foreach (var (name, read) in _reads)
                if (read.Group == TvReadGroup.OnNowBlocks && name.EndsWith("\n" + filter.Key, StringComparison.Ordinal)) read.InvalidateLocked();
        }
    }

    /// <summary>
    /// One read opened at the block's place. A page the server cut short of the block (its size limit) goes on by its cursor
    /// to the block's end. The clock is measured on the first page: the rest can take a while, and that is not the clocks
    /// being apart.
    /// </summary>
    private async Task<(OnNowBlock Block, TimeSpan Clock)> ReadOnNowBlockAsync(TvListFilter filter, int size, int block, CancellationToken ct)
    {
        var offset = block * size;
        var artwork = OnNowArtwork;
        var first = await _api.GetOnNowAsync(filter, size, TvPageAt.Offset(offset), artwork, ct).ConfigureAwait(false);
        var clock = Clock.Measure(first.ServerTime);
        var items = first.Items;
        var page = first;
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        while (page.Items.Count > 0 && items.Count < size && page.Page is { HasMore: true, NextCursor: { Length: > 0 } cursor })
        {
            if (!cursors.Add(cursor)) throw new InvalidDataException("On Now's cursor did not advance.");
            page = await _api.GetOnNowAsync(filter, size - items.Count, TvPageAt.Cursor(cursor), artwork, ct).ConfigureAwait(false);
            if (page.LineupRevision != first.LineupRevision || page.SearchRevision != first.SearchRevision) throw new TvLineupMovedException();
            items = new([.. items, .. page.Items]);
        }
        var at = first.Position?.Offset ?? offset;
        var end = at + items.Count;
        // The last page ends the list even if its reported count is stale.
        var more = items.Count == size && page.Page?.HasMore != false;
        var total = first.Position?.Total ?? end;
        return (new(items, at, more ? total : Math.Min(total, end), first.LineupRevision, first.SearchRevision, first.SearchPartial), clock);
    }

    // ---- writes -----------------------------------------------------------------------------------------------

    private sealed class FavoriteWrites(bool confirmed)
    {
        public bool Confirmed = confirmed;
        public bool Desired;
        public Task? Tail;
    }

    private bool? FavoriteLocked(string channelId)
    {
        // Blocks from previous lineups can still be cached for the way back.
        bool? favorite = null;
        var newest = DateTimeOffset.MinValue;
        foreach (var read in _reads.Values)
        {
            if (read.Watchers == 0) continue;
            if (read is TvRead<TvOnNowItem> channel && channel.State is { Data.Channel: { } held, AnsweredAt: var at }
                && held.Id == channelId && at >= newest) (favorite, newest) = (held.Favorite, at);
            if (read is TvRead<OnNowBlock> block && block.State is { Data: { } data, AnsweredAt: var whenRead }
                && whenRead >= newest && data.Items.Find(item => item.Channel.Id == channelId) is { } match)
                (favorite, newest) = (match.Channel.Favorite, whenRead);
            if (read is TvRead<GuideBlock> rows && rows.State is { Data: { } guide, AnsweredAt: var whenGuide }
                && whenGuide >= newest && guide.FavoriteOf(channelId) is { } starred)
                (favorite, newest) = (starred, whenGuide);
        }
        return favorite;
    }

    /// <summary>
    /// Marks or unmarks a channel as the profile's favorite. The star turns at once everywhere the channel is held, and
    /// turns back if the server refuses; then this throws. Ends when the lists have been read again.
    /// </summary>
    public Task SetFavoriteAsync(string channelId, bool favorite)
        => SetFavoriteAsync(CaptureIdentityContext(), channelId, favorite, null);

    internal bool? PendingFavorite(string channelId)
    {
        var viewer = Current();
        lock (Gate) return viewer.Favorites.GetValueOrDefault(channelId)?.Desired;
    }

    internal async Task SetFavoriteAsync(ApiIdentityContext owner, string channelId, bool favorite, Action<bool>? rollback)
    {
        var viewer = Current();
        if (viewer.Identity != owner) throw new OperationCanceledException("Live viewer changed.");
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        FavoriteWrites writes;
        Task? previous;
        lock (Gate)
        {
            if (!viewer.Favorites.TryGetValue(channelId, out writes!))
                viewer.Favorites[channelId] = writes = new(rollback != null ? !favorite : FavoriteLocked(channelId) ?? !favorite);
            previous = writes.Tail;
            writes.Tail = done.Task;
            writes.Desired = favorite;
        }
        try
        {
            Turn();
            // Queue only this viewer's writes to this channel. A refusal never faults the queue.
            if (previous != null) await previous.ConfigureAwait(false);
            EnsureCurrent(viewer);
            try { await _api.SetFavoriteAsync(viewer.Identity, channelId, favorite).ConfigureAwait(false); }
            catch (Exception error)
            {
                bool latest;
                lock (Gate)
                {
                    latest = writes.Tail == done.Task;
                    if (latest) writes.Desired = writes.Confirmed;
                }
                if (latest)
                {
                    rollback?.Invoke(writes.Confirmed);
                    Turn();
                    // An isolated refusal is definitive. A lost reply or a series of changes
                    // needs the actual star, even if the lineup revision did not move.
                    if (previous != null || error is not ApiException || error is ApiException { StatusCode: 408 or 502 or 504 })
                    {
                        Release();
                        ReloadSchedule(viewer, blocks: true);
                        await ReloadLineupAsync(viewer).ConfigureAwait(false);
                    }
                }
                throw;
            }
            lock (Gate)
            {
                writes.Confirmed = favorite;
                if (writes.Tail != done.Task) return;
            }
            Release();
            await ReloadAfterOwnWriteAsync(viewer).ConfigureAwait(false);
        }
        finally
        {
            Release();
            done.TrySetResult();
        }

        void Release()
        {
            lock (Gate)
            {
                if (writes.Tail != done.Task || viewer.Favorites.GetValueOrDefault(channelId) != writes) return;
                viewer.Favorites.Remove(channelId);
            }
            ListsWritten?.Invoke(viewer.Identity);
        }

        void Turn()
        {
            TvRead[] held;
            lock (Gate)
            {
                if (!ReferenceEquals(viewer, _viewer)) return;
                held = [.. _reads.Values];
            }
            foreach (var read in held)
            {
                if (read is TvRead<TvOnNowItem> channel) channel.Patch(ApplyFavoritesLocked);
                else if (read is TvRead<OnNowBlock> block) block.Patch(ApplyFavoritesLocked);
                else if (read is TvRead<GuideBlock> rows) rows.Patch(ApplyFavoritesLocked);
            }
        }
    }

    // A simultaneous refresh must not overwrite a newer optimistic choice.
    internal T ApplyFavoritesLocked<T>(T data) where T : class
    {
        if (_viewer.Favorites.Count == 0) return data;
        if (data is TvOnNowItem item && _viewer.Favorites.TryGetValue(item.Channel.Id, out var write))
            return (T)(object)Turned(item, item.Channel.Id, write.Desired);
        if (data is OnNowBlock block)
        {
            foreach (var (id, pending) in _viewer.Favorites) block = block.WithFavorite(id, pending.Desired);
            return (T)(object)block;
        }
        if (data is GuideBlock rows)
        {
            foreach (var (id, pending) in _viewer.Favorites) rows = rows.WithFavorite(id, pending.Desired);
            return (T)(object)rows;
        }
        return data;
    }

    internal static TvOnNowItem Turned(TvOnNowItem item, string channelId, bool favorite)
        => item.Channel.Id != channelId || item.Channel.Favorite == favorite ? item : item with { Channel = item.Channel with { Favorite = favorite } };

    public ApiIdentityContext CaptureIdentityContext() => _api.CaptureIdentityContext();

    /// <summary>Hides a collection from the profile's own lists, or shows it again. Ends when the lists have been read again.</summary>
    public Task SetCollectionHiddenAsync(string collectionId, bool hidden)
        => SetCollectionHiddenAsync(CaptureIdentityContext(), collectionId, hidden);

    public async Task SetCollectionHiddenAsync(ApiIdentityContext owner, string collectionId, bool hidden)
    {
        var viewer = Current();
        if (viewer.Identity != owner) throw new OperationCanceledException("Live viewer changed.");
        try { await _api.SetCollectionHiddenAsync(owner, collectionId, hidden).ConfigureAwait(false); }
        finally { ListsWritten?.Invoke(owner); }
        await ReloadAfterOwnWriteAsync(viewer).ConfigureAwait(false);
    }
}
