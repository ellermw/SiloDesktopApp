using SiloPlayer.Core.Api;

namespace SiloPlayer.Core.Services.Tv;

/// <summary>A block of the guide that is held, and the lineup it was kept under.</summary>
internal sealed record HeldGuideBlock(TvRead<GuideBlock> Read, string LineupKey, GuideBlock Data, DateTimeOffset AnsweredAt);

// The Full Guide's own reads. GuideSheetEngine decides which blocks are read and when.
public sealed partial class TvReadCoordinator
{
    /// <summary>The most guide blocks held at once. A guide on screen shows a few of them.</summary>
    internal const int GuideBlocksKept = 64;
    /// <summary>Guide reads out at once. What is on screen goes first.</summary>
    private const int GuideReads = 4;

    // Nothing makes a block of a plain list stale but an event. A list whose channels come and go with what is on does by itself.
    private static readonly TvReadOptions GuideOptions = new(TimeSpan.MaxValue) { KeepFor = TimeSpan.FromMinutes(10), KeepAtMost = GuideBlocksKept };
    private static readonly TvReadOptions FollowingGuideOptions = GuideOptions with { StaleAfter = TimeSpan.FromSeconds(60) };
    private static readonly TvReadOptions PlaceOptions = new(TimeSpan.FromSeconds(60)) { Retry = false };

    private readonly RequestLimiter _guideReads = new(GuideReads);
    private TvArtworkWidths _guideArtwork;

    /// <summary>How wide the guide draws its artwork, in device pixels. A block's pages use one snapshot.</summary>
    public TvArtworkWidths GuideArtwork
    {
        get { lock (Gate) return _guideArtwork; }
        set { lock (Gate) _guideArtwork = value; }
    }

    /// <summary>
    /// Where a channel is in a list: a page of one channel opened around it. The guide opens at the channel watched last, which
    /// can be anywhere in a lineup of thousands. Kept under one lineup, as the guide's blocks are; the present one by default.
    /// </summary>
    public TvRead<TvRowPlace> PlaceOf(TvListFilter filter, string channelId, string? lineupKey = null)
    {
        return Under(lineupKey ?? LineupKey);

        TvRead<TvRowPlace> Under(string key) => Read(TvReadGroup.Lineup, string.Join('\n', "place", key, channelId, filter.Key), PlaceOptions, async ct =>
        {
            try
            {
                var page = await OfLineupAsync(() => _api.GetChannelsAsync(filter, limit: 1, TvPageAt.Around(channelId), ct), static page => page.LineupRevision,
                    (page, kept) => { if (kept != null && kept != key) Under(kept).Put(Place(page)); }, sourceFlight: ct).ConfigureAwait(false);
                return Place(page);
            }
            catch (ApiException error) when (TvProblems.IsNotFound(error)) { return new TvRowPlace(null, null); }
        });

        TvRowPlace Place(Models.Tv.TvChannelPage page)
        {
            var at = page.Items.FindIndex(channel => channel.Id == channelId);
            return new(at < 0 ? null : (page.Position?.Offset ?? 0) + at, page.Position?.Total);
        }
    }

    /// <summary>
    /// One block of a list over one stretch of time, kept under one lineup. Its reads wait their turn outside the request, so a
    /// block that leaves the screen before its turn costs nothing. An answer of another lineup than it was asked under is put
    /// under that lineup's key too, before anybody hears of it: the guide that then reads that key does not read it twice.
    /// </summary>
    internal TvRead<GuideBlock> GuideBlockOf(TvListFilter filter, int number, GuideSpan span, string lineupKey)
    {
        return Under(lineupKey);

        TvRead<GuideBlock> Under(string key)
        {
            TvRead<GuideBlock> read = null!;
            read = Read(TvReadGroup.GuideBlocks, string.Join('\n', key, span.FromMs, span.ToMs, number, filter.Key), filter.FollowsPrograms ? FollowingGuideOptions : GuideOptions, async ct =>
            {
                TimeSpan offset = default;
                var answer = await _guideReads.RunAsync(() => OfLineupAsync(() =>
                    {
                        var artwork = GuideArtwork;
                        return GuideBlockReader.ReadAsync((start, end, limit, at, token) => _api.GetGuideAsync(start, end, filter, limit, at, artwork, token),
                            filter.Key, number, span, serverTime => offset = Clock.Measure(serverTime), ct);
                    }, static block => block.LineupRevision, (block, kept) =>
                    {
                        if (kept != null && kept != key) Under(kept).Put(block);
                    }), () => read.Ahead ? 1 : 0, ct).ConfigureAwait(false);
                Clock.Note(offset);
                return answer;
            }, GuideBlock.Merge);
            return read;
        }
    }

    /// <summary>Every block held of one list, whichever lineup and time it is of.</summary>
    internal List<HeldGuideBlock> HeldGuideBlocks(string listKey)
    {
        Current();
        var held = new List<HeldGuideBlock>();
        lock (Gate)
        {
            foreach (var (name, entry) in _reads)
            {
                if (entry is not TvRead<GuideBlock> read || read.State is not { Data: { } data } state || data.ListKey != listKey) continue;
                // The group's number, then the lineup's key.
                var from = name.IndexOf('\n') + 1;
                held.Add(new(read, name[from..name.IndexOf('\n', from)], data, state.AnsweredAt));
            }
        }
        return held;
    }

    /// <summary>The blocks are drawn: they are the last to go when room is needed.</summary>
    internal void NoteUse(IEnumerable<TvRead<GuideBlock>> drawn)
    {
        lock (Gate)
        {
            var now = Time.GetUtcNow();
            foreach (var read in drawn) read.LeftAt = now;
        }
    }
}
