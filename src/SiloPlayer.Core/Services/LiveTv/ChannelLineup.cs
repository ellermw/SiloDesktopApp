using SiloPlayer.Core.Models.LiveTv;

namespace SiloPlayer.Core.Services.LiveTv;

/// <summary>What a lineup revision an answer carried means for that answer.</summary>
public enum LineupVerdict { Current, Newer, Older }

/// <summary>
/// The revision of the acting profile's lineup, as the TV answers and events have said it. A read
/// takes a ticket as it starts and its answer is judged by it: one of another revision is news when
/// nothing newer was heard since the read left, and old news otherwise.
/// </summary>
public sealed class TvLineupRevision
{
    private string? _revision;
    private long _generation;

    /// <summary>The lineup changed: what was read of it before is out of date.</summary>
    public event Action? Moved;

    public long Ticket() => _generation;

    public LineupVerdict Judge(long ticket, string? revision)
    {
        if (string.IsNullOrEmpty(revision) || revision == _revision) return LineupVerdict.Current;
        if (_revision == null)
        {
            _revision = revision;
            return LineupVerdict.Current;
        }
        if (ticket != _generation) return LineupVerdict.Older;
        Push(revision);
        return LineupVerdict.Newer;
    }

    /// <summary>A revision the server said outright (an event). True when it is another than the one held.</summary>
    public bool Push(string? revision)
    {
        if (string.IsNullOrEmpty(revision) || revision == _revision) return false;
        var first = _revision == null;
        _revision = revision;
        if (first) return false;
        _generation++;
        Moved?.Invoke();
        return true;
    }
}

/// <summary>What the player needs of the lineup around the channel it plays.</summary>
public sealed record LineupView
{
    /// <summary>The channel as the lists have it; null while unknown, and when they do not hold it.</summary>
    public TvPlayChannel? Channel { get; init; }
    /// <summary>Whether the lists hold the channel; null until the read has said.</summary>
    public bool? Listed { get; init; }
    /// <summary>The lists could not be read. The channel still tunes and plays.</summary>
    public bool IsError { get; init; }
    /// <summary>Where channel up goes; null when there is nowhere else to go, or not known yet.</summary>
    public TvPlayChannel? Up { get; init; }
    public TvPlayChannel? Down { get; init; }
    /// <summary>A read that may yet say where they go is on its way.</summary>
    public bool Reading { get; init; }
    /// <summary>The lineup's first channel, where it is known: where a remembered channel that is gone gives way.</summary>
    public TvPlayChannel? First { get; init; }
    /// <summary>Whether the lists hold the channel is not known yet, or they do not and their first channel is being read.</summary>
    public bool ResolvingFirst { get; init; }
    /// <summary>The profile has channels to list.</summary>
    public bool HasLineup { get; init; }
}

/// <summary>
/// The channels around the one that plays; the WebUI's <c>useChannelLineup.ts</c>. It reads a few
/// channels each side in one small request whatever the lineup's length, and never the lineup.
/// Channel up and down within that stretch ask nothing; a press that comes near its end reads the
/// stretch around the new channel before it is needed. At an end of the lineup the other end is read,
/// one channel, so the keys wrap round. A channel the lists do not hold answers "not found": the
/// first channel is then where both keys go. Until the read has said, the keys go nowhere.
/// </summary>
/// <param name="mode">Only channels of this kind (<c>live</c>), or null for every channel.</param>
public sealed class ChannelLineup(ILiveClock clock, Func<TvPlayChannelQuery, CancellationToken, Task<TvPlayChannelList>> read,
    TvLineupRevision revision, string? mode = null)
{
    /// <summary>Channels read each side of the playing one: a few presses, with no request.</summary>
    public const int NeighboursEachSide = 5;
    // A press this close to an end of the stretch held reads the next stretch, before it is needed.
    private const int NearEdge = 2;
    // An end read this recently is taken as it is.
    private const long EndFreshMs = 60_000;
    private const int OlderAnswerRetries = 2;
    private static readonly long[] RetryMs = [1_000, 2_000];

    private enum Outcome { None, Reading, Held, NotFound, Failed }

    /// <summary>A stretch of the lineup, and where it is in the whole.</summary>
    private sealed class Stretch(IReadOnlyList<TvPlayChannel> items, int offset, int total)
    {
        public List<TvPlayChannel> Items { get; } = [.. items];
        public int Total { get; } = total;
        public bool ReachesStart { get; } = offset == 0;
        public bool ReachesEnd { get; } = offset + items.Count >= total;
    }

    /// <summary>One read with its timed retries. Disposing it lets the read go.</summary>
    private sealed class Reading : IDisposable
    {
        public CancellationTokenSource Cancel { get; } = new();
        public IDisposable? Retry { get; set; }
        public bool Over { get; private set; }
        public void Dispose()
        {
            Over = true;
            Retry?.Dispose();
            Cancel.Cancel();
        }
    }

    /// <summary>One end of the lineup, read as one channel.</summary>
    private sealed class End
    {
        public TvPlayChannel? Channel { get; set; }
        /// <summary>An answer is in; without a channel the lineup is empty.</summary>
        public bool Known { get; set; }
        public bool Failed { get; set; }
        public long AtMs { get; set; }
        /// <summary>The lineup's length the last channel's place was taken from.</summary>
        public int Total { get; set; }
        public Reading? Reading { get; set; }

        /// <summary>It is read again when it is wanted, and stands until that has answered.</summary>
        public void Age()
        {
            Reading?.Dispose();
            Reading = null;
            Failed = false;
            AtMs = long.MinValue / 2;
        }

        /// <summary>It is no end to go to until it is read again. The channel is kept for its name.</summary>
        public void Forget()
        {
            Age();
            Known = false;
        }
    }

    private string? _channelId;
    /// <summary>The channel the stretch held was read around. It stays while the viewer steps inside the stretch.</summary>
    private string? _anchor;
    private Stretch? _held;
    private Outcome _outcome;
    private Reading? _reading;
    private readonly End _first = new();
    private readonly End _last = new();
    private TvPlayChannel? _known;
    // An answer of this lineup's own is being judged, and it brought the news.
    private bool _judging;
    private bool _news;
    private bool _subscribed;

    public LineupView View { get; private set; } = new();

    /// <summary>The view changed.</summary>
    public event Action? Changed;

    /// <summary>The viewer is on this channel. The view is right for it at once, as far as it is known.</summary>
    public void Watch(string channelId)
    {
        if (!_subscribed)
        {
            _subscribed = true;
            revision.Moved += OnMoved;
        }
        var retry = channelId == _channelId && _outcome == Outcome.Failed;
        _channelId = channelId;
        if (retry) ReadAround(channelId);
        Refresh();
    }

    public void Stop()
    {
        if (_subscribed) revision.Moved -= OnMoved;
        _subscribed = false;
        _channelId = _anchor = null;
        _reading?.Dispose();
        _reading = null;
        _outcome = Outcome.None;
        _held = null;
        _known = null;
        _first.Forget();
        _last.Forget();
        _first.Channel = _last.Channel = null;
        View = new();
    }

    /// <summary>The lineup changed, or the network is back: reads around the channel again. What is held stays until the answer is in.</summary>
    public void Reload()
    {
        if (_channelId is not { } channelId) return;
        _first.Age();
        _last.Age();
        ReadAround(channelId);
        Refresh();
    }

    /// <summary>The viewer turned the channel's star: shown at once in what is held.</summary>
    public void SetFavorite(string channelId, bool favorite)
    {
        TvPlayChannel? Turn(TvPlayChannel? channel) => channel?.Id == channelId ? channel with { Favorite = favorite } : channel;
        for (var i = 0; i < (_held?.Items.Count ?? 0); i++) _held!.Items[i] = Turn(_held.Items[i])!;
        _first.Channel = Turn(_first.Channel);
        _last.Channel = Turn(_last.Channel);
        _known = Turn(_known);
        Refresh();
    }

    private void OnMoved()
    {
        if (_judging) _news = true;
        else Reload();
    }

    private void Refresh()
    {
        if (_channelId is not { } channelId) return;
        var index = IndexOf(channelId);
        // Out of the stretch: read around this channel now, whatever read is on its way. Near an end of
        // the stretch that the lineup goes on past: read on, once the read before has answered, so a run
        // of presses is not a run of requests.
        if (_anchor != channelId && (index < 0 || (_outcome != Outcome.Reading && NearOpenEdge(index)))) ReadAround(channelId);

        var held = _held;
        var failed = _anchor == channelId && _outcome == Outcome.Failed;
        var unlisted = _anchor == channelId && index < 0 && _outcome is Outcome.Held or Outcome.NotFound;
        var fromEnd = index < 0 ? 0 : held!.Items.Count - 1 - index;
        // The lineup's last channel, or next to it: channel up will want the first. And the reverse.
        var wantsFirst = unlisted || (index >= 0 && held!.ReachesEnd && fromEnd < NearEdge && !held.ReachesStart);
        var wantsLast = index >= 0 && held!.ReachesStart && index < NearEdge && !held.ReachesEnd;
        if (wantsFirst) EnsureEnd(_first, 0);
        if (wantsLast) EnsureEnd(_last, held!.Total);

        // An end read earlier is not this lineup's end unless it was asked for now.
        var first = held is { ReachesStart: true } ? held.Items.FirstOrDefault() : wantsFirst && _first.Known ? _first.Channel : null;
        var last = held is { ReachesEnd: true } ? held.Items.LastOrDefault() : wantsLast && _last.Known ? _last.Channel : null;

        // As the lists have it: in the stretch held, or one of the ends (going round the end of the
        // lineup lands on a channel already read).
        var found = index >= 0 ? held!.Items[index]
            : _first.Channel?.Id == channelId ? _first.Channel : _last.Channel?.Id == channelId ? _last.Channel : null;
        if (found != null) _known = found;
        // The lists are read again when the lineup changes, around a channel that may be gone or have
        // moved away: until that answer is in, the channel is as it was last known.
        var channel = found ?? (_known?.Id == channelId && !unlisted ? _known : null);

        // Past the lineup's last channel is its first, and before its first its last. A channel outside
        // the lists has no place in them: both keys go to the first.
        var up = unlisted ? first : index < 0 ? null
            : index + 1 < held!.Items.Count ? held.Items[index + 1] : held.ReachesEnd ? first : null;
        var down = unlisted ? first : index < 0 ? null
            : index > 0 ? held!.Items[index - 1] : held!.ReachesStart ? last : null;
        bool? listed = index >= 0 ? true : unlisted ? false : null;
        var view = new LineupView
        {
            Channel = channel,
            Listed = listed,
            IsError = failed,
            Up = up?.Id == channelId ? null : up,
            Down = down?.Id == channelId ? null : down,
            Reading = _outcome == Outcome.Reading || _first.Reading != null || _last.Reading != null,
            First = first,
            ResolvingFirst = (listed == null && !failed) || (unlisted && !_first.Known && !_first.Failed),
            HasLineup = held != null ? held.Total > 0 : first != null,
        };
        if (view == View) return;
        View = view;
        Changed?.Invoke();
    }

    private int IndexOf(string channelId) => _held?.Items.FindIndex(channel => channel.Id == channelId) ?? -1;

    private bool NearOpenEdge(int index) => _held is { } held && index >= 0
        && ((index < NearEdge && !held.ReachesStart) || (held.Items.Count - 1 - index < NearEdge && !held.ReachesEnd));

    private void ReadAround(string anchor)
    {
        // A failure of the read of another channel's stretch says nothing of what is held.
        var keep = anchor == _anchor || _held?.Items.Exists(channel => channel.Id == anchor) == true;
        _anchor = anchor;
        _outcome = Outcome.Reading;
        _reading?.Dispose();
        _reading = Read(new(2 * NeighboursEachSide + 1) { Around = anchor, Mode = mode }, page =>
        {
            _reading = null;
            _outcome = Outcome.Held;
            var items = page.Items ?? [];
            var offset = page.Position?.Offset ?? 0;
            _held = new(items, offset, page.Position?.Total ?? offset + items.Count);
            Refresh();
        }, error =>
        {
            _reading = null;
            // The lists do not hold the channel: an answer, not a failure.
            _outcome = LiveSessionRules.IsProblem(error, "not_found") ? Outcome.NotFound : Outcome.Failed;
            if (_outcome == Outcome.NotFound || !keep) _held = null;
            Refresh();
        });
    }

    /// <summary>
    /// Reads one end of the lineup. The last is asked for by its place, one before the lineup's length,
    /// which is right whatever the channels' numbers are.
    /// </summary>
    private void EnsureEnd(End end, int total)
    {
        if (end.Total != total)
        {
            end.Forget();
            end.Total = total;
        }
        if (end.Reading != null || ((end.Known || end.Failed) && clock.NowMs - end.AtMs < EndFreshMs)) return;
        void Done(TvPlayChannel? channel)
        {
            end.Reading = null;
            end.Channel = channel;
            end.Known = true;
            end.Failed = false;
            end.AtMs = clock.NowMs;
            Refresh();
        }
        void Fail(Exception _)
        {
            end.Reading = null;
            end.Failed = true;
            end.AtMs = clock.NowMs;
            Refresh();
        }
        end.Reading = Read(new(1) { Offset = end == _last ? Math.Max(0, total - 1) : null, Mode = mode }, page =>
        {
            // The lineup got shorter since it was counted: the page before its end is its last.
            if (end == _last && page.Items is not { Count: > 0 } && page.Position?.PreviousCursor is { } cursor)
                end.Reading = Read(new(1) { Cursor = cursor, Mode = mode }, before => Done(before.Items?.LastOrDefault()), Fail);
            else Done(end == _last ? page.Items?.LastOrDefault() : page.Items?.FirstOrDefault());
        }, Fail);
    }

    /// <summary>A read under the revision rule, tried twice more when it did not get through. Neither callback runs once it is disposed.</summary>
    private Reading Read(TvPlayChannelQuery query, Action<TvPlayChannelList> done, Action<Exception> failed)
    {
        var reading = new Reading();
        var older = 0;
        var failures = 0;
        void Send()
        {
            var ticket = revision.Ticket();
            clock.Observe(() => read(query, reading.Cancel.Token), page =>
            {
                if (reading.Over) return;
                _judging = true;
                _news = false;
                LineupVerdict verdict;
                try { verdict = revision.Judge(ticket, page.LineupRevision); }
                finally { _judging = false; }
                if (reading.Over) return;
                if (_news && reading != _reading)
                {
                    // One end of a new lineup: where the channel is in it is not known any more.
                    Reload();
                    return;
                }
                if (_news)
                {
                    // The stretch that brought the news is fresh as it is; the ends are not.
                    _first.Age();
                    _last.Age();
                }
                if (verdict == LineupVerdict.Older && older++ < OlderAnswerRetries) Send();
                else if (verdict == LineupVerdict.Older) failed(new InvalidOperationException("The lineup kept changing while it was read."));
                else done(page);
            }, error =>
            {
                if (reading.Over) return;
                if (failures < RetryMs.Length && LiveSessionRules.IsTransient(error))
                {
                    var wait = Math.Max(RetryMs[failures++], LiveSessionRules.RetryAfterSeconds(error) * 1000);
                    reading.Retry = clock.After(wait, Send);
                }
                else failed(error);
            });
        }
        Send();
        return reading;
    }
}
