using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Tv;

namespace SiloPlayer.Core.Services.Tv;

/// <summary>How many channels a list holds.</summary>
public sealed record TvCount(int Total);

// What the Live page reads, and what it writes. Each read's freshness is the WebUI's own.
public sealed partial class TvReadCoordinator
{
    private static readonly TvReadOptions ListOptions = new(TimeSpan.FromSeconds(60));
    private static readonly TvReadOptions ProgramOptions = new(TimeSpan.FromMinutes(5));
    private static readonly TvReadOptions BlockOptions = new(TimeSpan.FromSeconds(60)) { KeepFor = TimeSpan.FromSeconds(60) };
    // Whoever watches one channel's answer asks again by itself, after a longer wait each time.
    private static readonly TvReadOptions ChannelOptions = new(TimeSpan.FromSeconds(5)) { Retry = false };

    /// <summary>How wide On Now draws its artwork. Read as each request is made.</summary>
    public TvArtworkWidths OnNowArtwork { get; set; }

    /// <summary>The profile's collections in the administrator's order, with those it hid or without.</summary>
    public TvRead<TvCollectionList> Collections(bool includeHidden = false)
        => Read(TvReadGroup.Lineup, "collections\n" + includeHidden, ListOptions,
            ct => OfLineupAsync(() => _api.GetCollectionsAsync(includeHidden, ct), static list => list.LineupRevision));

    /// <summary>Every group of the profile's channels, by name. Empty for a profile whose channels are in none.</summary>
    public TvRead<TvGroupList> Groups()
        => Read(TvReadGroup.Lineup, "groups", ListOptions,
            ct => OfLineupAsync(() => TvGroups.LoadAsync((cursor, token) => _api.GetGroupsAsync(cursor, ct: token), ct), static list => list.LineupRevision));

    /// <summary>A list's length: a page of one channel says it. The lineup is never read through to count it.</summary>
    public TvRead<TvCount> Count(TvListFilter filter)
        => Read(TvReadGroup.Lineup, "count\n" + filter.Key, ListOptions, async ct =>
        {
            var page = await OfLineupAsync(() => _api.GetChannelsAsync(filter, limit: 1, ct: ct), static page => page.LineupRevision).ConfigureAwait(false);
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
        var first = await _api.GetOnNowAsync(filter, size, TvPageAt.Offset(offset), OnNowArtwork, ct).ConfigureAwait(false);
        var clock = Clock.Measure(first.ServerTime);
        var items = first.Items;
        var page = first;
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        while (page.Items.Count > 0 && items.Count < size && page.Page is { HasMore: true, NextCursor: { Length: > 0 } cursor })
        {
            if (!cursors.Add(cursor)) throw new InvalidDataException("On Now's cursor did not advance.");
            page = await _api.GetOnNowAsync(filter, size - items.Count, TvPageAt.Cursor(cursor), OnNowArtwork, ct).ConfigureAwait(false);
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

    /// <summary>
    /// Marks or unmarks a channel as the profile's favorite. The star turns at once everywhere the channel is held, and
    /// turns back if the server refuses; then this throws. Ends when the lists have been read again.
    /// </summary>
    public async Task SetFavoriteAsync(string channelId, bool favorite)
    {
        var viewer = Current();
        Turn(favorite);
        try { await _api.SetFavoriteAsync(viewer.Identity, channelId, favorite).ConfigureAwait(false); }
        catch
        {
            Turn(!favorite);
            throw;
        }
        await ReloadAfterOwnWriteAsync(viewer).ConfigureAwait(false);

        void Turn(bool on)
        {
            TvRead[] held;
            lock (Gate)
            {
                if (!ReferenceEquals(viewer, _viewer)) return;
                held = [.. _reads.Values];
            }
            foreach (var read in held)
            {
                if (read is TvRead<TvOnNowItem> channel) channel.Patch(item => Turned(item, channelId, on));
                else if (read is TvRead<OnNowBlock> block) block.Patch(items => items.WithFavorite(channelId, on));
            }
        }
    }

    internal static TvOnNowItem Turned(TvOnNowItem item, string channelId, bool favorite)
        => item.Channel.Id != channelId || item.Channel.Favorite == favorite ? item : item with { Channel = item.Channel with { Favorite = favorite } };

    /// <summary>Hides a collection from the profile's own lists, or shows it again. Ends when the lists have been read again.</summary>
    public async Task SetCollectionHiddenAsync(string collectionId, bool hidden)
    {
        var viewer = Current();
        await _api.SetCollectionHiddenAsync(viewer.Identity, collectionId, hidden).ConfigureAwait(false);
        await ReloadAfterOwnWriteAsync(viewer).ConfigureAwait(false);
    }
}
