using System.Text.RegularExpressions;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.LiveTv;

namespace SiloPlayer.Core.Services.LiveTv;

/// <summary>What one channel plays now and after, kept right by the clock between reads.</summary>
public sealed record NowPlayingView
{
    /// <summary>The channel as its own read gave it, also one the lists do not hold; null before the answer.</summary>
    public TvPlayChannel? Channel { get; init; }
    /// <summary>The program on air at this moment; none when nothing plays, or before the answer.</summary>
    public TvPlaySlot? Now { get; init; }
    /// <summary>The programs that follow, in time order, as far as the last read listed them.</summary>
    public IReadOnlyList<TvPlaySlot> Upcoming { get; init; } = [];
    /// <summary>Every program the reads have named, in time order, those that ended in the last two minutes included.</summary>
    public IReadOnlyList<TvPlaySlot> Listed { get; init; } = [];
    /// <summary>An answer is in: without <see cref="Now"/> nothing is playing.</summary>
    public bool Known { get; init; }
}

/// <summary>
/// The program on air on one channel and what follows; the WebUI's <c>useTVPlaying.ts</c>. The
/// channel's own On Now read answers, with the five programs after the one on air. Between reads the
/// list is walked by the clock, so "now" and "next" change at each program's own start and end with no
/// request. It is read again when its last listed program starts, no sooner than the floor after the
/// last answer and at least every five minutes.
/// </summary>
public sealed class ChannelNowPlaying(ILiveClock clock, TvServerClock serverClock, Func<string, CancellationToken, Task<TvPlayOnNow>> read,
    Action<Exception>? onFailed = null)
{
    /// <summary>A channel is asked about again no sooner than this after its last answer, however short its programs.</summary>
    public const long RefreshFloorMs = 5_000;
    private const long IdleRefreshMs = 5 * 60_000;
    // A moment past the instant, so the server has moved on when it is asked.
    private const long SlackMs = 1_000;
    // An answer that lists nothing the profile may play says only that the slots the server looked at hold nothing.
    private const long NothingListedRetryMs = 30_000;
    private const long RetryFirstMs = 5_000;
    private const long RetryMaxMs = 60_000;
    private const long KeepEndedMs = 2 * 60_000;

    private string? _channelId;
    private TvPlayOnNowItem? _item;
    private List<TvPlaySlot> _listed = [];
    private CancellationTokenSource? _reading;
    private bool _again;
    private bool _failing;
    /// <summary>A channel that is gone, or TV turned off, answers the same again: only a change of the lineup asks anew.</summary>
    private bool _final;
    private int _attempts;
    private long _answeredAtMs;
    private bool _paused;
    private IDisposable? _stepTimer;
    private IDisposable? _readTimer;

    public NowPlayingView View { get; private set; } = new();

    public event Action? Changed;

    /// <summary>Follows this channel. What another one played is forgotten at once.</summary>
    public void Watch(string channelId)
    {
        if (_channelId == channelId) return;
        Forget();
        _channelId = channelId;
        Show();
        Ask();
    }

    public void Stop()
    {
        Forget();
        View = new();
    }

    /// <summary>The schedule or the lineup may have changed. A read on its way is left to finish, and one more follows it.</summary>
    public void Refresh()
    {
        if (_channelId == null) return;
        if (_reading != null) _again = true;
        else Ask();
    }

    /// <summary>While the window is not shown nothing is read; what fell due meanwhile is read once on its return.</summary>
    public void SetShown(bool shown)
    {
        if (_paused == !shown) return;
        _paused = !shown;
        if (_channelId == null) return;
        Step();
        Arm();
    }

    /// <summary>The viewer turned the channel's star: shown at once, without putting off the next read.</summary>
    public void SetFavorite(string channelId, bool favorite)
    {
        if (_item?.Channel.Id != channelId) return;
        _item = _item with { Channel = _item.Channel with { Favorite = favorite } };
        Show();
    }

    private void Forget()
    {
        _channelId = null;
        _item = null;
        _listed = [];
        _reading?.Cancel();
        _reading = null;
        _again = _failing = _final = false;
        _attempts = 0;
        _answeredAtMs = 0;
        _stepTimer?.Dispose();
        _readTimer?.Dispose();
        _stepTimer = _readTimer = null;
    }

    private void Ask()
    {
        if (_channelId is not { } channelId || _reading != null) return;
        _readTimer?.Dispose();
        _readTimer = null;
        _again = false;
        var reading = _reading = new CancellationTokenSource();
        void Landed(Action apply)
        {
            if (_reading != reading) return;
            _reading = null;
            _answeredAtMs = clock.NowMs;
            apply();
            if (_channelId != channelId) return;
            Step();
            if (_again) Ask();
            else Arm();
        }
        clock.Observe(() => read(channelId, reading.Token), page => Landed(() =>
        {
            // Measured as the answer arrives, not as it was asked for.
            serverClock.Note(page.ServerTime);
            _failing = _final = false;
            _attempts = 0;
            _item = page.Items?.FirstOrDefault();
            if (_item != null) Remember(_item);
        }), error => Landed(() =>
        {
            _failing = true;
            var gone = LiveSessionRules.IsProblem(error, "not_found");
            _final = gone || LiveSessionRules.IsProblem(error, "capability_disabled");
            // An answer from before the channel left is not what it plays any more.
            if (gone) _item = null;
            onFailed?.Invoke(error);
        }));
    }

    private static IEnumerable<TvPlaySlot> After(TvPlayOnNowItem item)
    {
        if (item.Upcoming != null) return item.Upcoming;
        return item.Next == null ? [] : new[] { item.Next };
    }

    private void Remember(TvPlayOnNowItem item)
    {
        var fresh = item.Now is { } now ? After(item).Prepend(now).ToList() : After(item).ToList();
        var from = fresh.Count > 0 ? fresh[0].Program.StartAt.ToUnixTimeMilliseconds() : serverClock.NowMs;
        var ids = fresh.Select(slot => slot.Program.Id).ToHashSet();
        _listed = [.. _listed.Where(slot => !ids.Contains(slot.Program.Id)
            && slot.Program.StartAt.ToUnixTimeMilliseconds() < from
            && slot.Program.EndAt.ToUnixTimeMilliseconds() > from - KeepEndedMs), .. fresh];
    }

    /// <summary>Walks the list to this moment, and again at the next start or end it names.</summary>
    private void Step()
    {
        _stepTimer?.Dispose();
        _stepTimer = null;
        Show();
        if (_item is not { } item || _paused) return;
        var at = serverClock.NowMs;
        long? next = null;
        foreach (var slot in item.Now is { } now ? After(item).Prepend(now) : After(item))
            foreach (var instant in new[] { slot.Program.StartAt.ToUnixTimeMilliseconds(), slot.Program.EndAt.ToUnixTimeMilliseconds() })
                if (instant > at && (next == null || instant < next)) next = instant;
        if (next is { } due) _stepTimer = clock.After(Math.Max(50, due - at), Step);
    }

    private void Show()
    {
        var view = new NowPlayingView();
        if (_item is { } item)
        {
            var at = serverClock.NowMs;
            TvPlaySlot? onAir = null;
            var upcoming = new List<TvPlaySlot>();
            foreach (var slot in item.Now is { } now ? After(item).Prepend(now) : After(item))
            {
                if (slot.Program.EndAt.ToUnixTimeMilliseconds() <= at) continue;
                if (slot.Program.StartAt.ToUnixTimeMilliseconds() > at) upcoming.Add(slot);
                else onAir ??= slot;
            }
            view = new() { Channel = item.Channel, Now = onAir, Upcoming = upcoming, Listed = _listed, Known = true };
        }
        if (view.Known == View.Known && view.Channel == View.Channel && view.Now == View.Now && ReferenceEquals(view.Listed, View.Listed)
            && view.Upcoming.SequenceEqual(View.Upcoming)) return;
        View = view;
        Changed?.Invoke();
    }

    /// <summary>When the channel is asked about again.</summary>
    private void Arm()
    {
        _readTimer?.Dispose();
        _readTimer = null;
        if (_channelId == null || _reading != null || _final || _paused) return;
        double due;
        if (_failing) due = _answeredAtMs + Math.Min(RetryMaxMs, RetryFirstMs * Math.Pow(2, Math.Min(_attempts, 10)));
        else
        {
            // As the last listed program starts, there is nothing known to follow. With no list, when the program on air ends.
            var runsOut = _item == null ? null : After(_item).LastOrDefault()?.Program.StartAt ?? _item.Now?.Program.EndAt;
            due = runsOut is { } outAt
                ? Math.Min(Math.Max(outAt.ToUnixTimeMilliseconds() + SlackMs - serverClock.OffsetMs, _answeredAtMs + RefreshFloorMs), _answeredAtMs + IdleRefreshMs)
                : _answeredAtMs + NothingListedRetryMs;
        }
        _readTimer = clock.After(Math.Max(0, due - clock.NowMs), () =>
        {
            _readTimer = null;
            if (_failing) _attempts++;
            Ask();
        });
    }
}

/// <summary>How a program is named in the player.</summary>
public static partial class ProgramHeading
{
    /// <summary>
    /// The title a program is known by: its series for an episode, else its own, with its year: the
    /// catalog's, or the guide's for a live channel's program.
    /// </summary>
    public static string For(TvPlayProgram program, TvPlaySummary? summary)
        => WithYear(FirstText(summary?.SeriesTitle, summary?.Title) ?? program.Title, summary?.Year ?? program.Year);

    /// <summary>A title with its release year after it, unless it already ends with that year in brackets.</summary>
    public static string WithYear(string title, int? year)
    {
        if (year is not > 0) return title;
        var text = year.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (EndsWithYear().Match(title) is { Success: true } match && match.Groups[1].Value == text) return title;
        return AppStrings.Get("web.tv.program.titleYear", new Dictionary<string, object?> { ["title"] = title, ["year"] = text }, $"{title} ({text})");
    }

    /// <summary>An episode's own title, when the program is an episode that has one.</summary>
    public static string? EpisodeTitle(TvPlayProgram program, TvPlaySummary? summary)
        => FirstText(summary?.Type == "episode" ? summary.Title : null, program.Subtitle);

    private static string? FirstText(string? first, string? second)
        => !string.IsNullOrEmpty(first) ? first : !string.IsNullOrEmpty(second) ? second : null;

    [GeneratedRegex(@"\(\s*(\d+)\s*\)\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex EndsWithYear();
}
