using System.Text;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Playback;

namespace SiloPlayer.Core.Services.WatchCompanion;

public enum AskPhase
{
    /// <summary>The playhead is being reported, or the question is with the server.</summary>
    Sending,
    /// <summary>The server is reading the file's subtitles; nothing was sent to the AI provider yet.</summary>
    Preparing,
    /// <summary>The question is no longer sent again by itself.</summary>
    Stopped,
    Answered,
    Failed,
}

public enum AskFailure
{
    None,
    /// <summary>429 with a wait: see <see cref="AskExchange.RetryAfterSeconds"/>.</summary>
    RateLimited,
    /// <summary>The video has no position that stands for what the viewer sees, or the server refused the moment.</summary>
    PositionMismatch,
    /// <summary>409: the library or the server no longer offers it.</summary>
    Off,
    Failed,
}

/// <summary>A question's poll that is out. Its reply may be the paid answer, so it is read even when no other may follow it.</summary>
public enum AskPoll { None, Out, Final }

/// <summary>The source being replayed, and where Ask's own seek is headed until it arrives.</summary>
public readonly record struct AskReplay(int N, double? To)
{
    // The playhead may already be within the arrival tolerance before the host even announces the seek.
    internal double? DispatchedAt { get; init; }
}

/// <summary>A seek the viewer made. Each seek is a new object.</summary>
/// <param name="replay">The companion made it, to play a line it shows or to go back from one: what it shows stays.</param>
internal sealed class PlayerSeek(double to, bool replay = false)
{
    public double To { get; } = to;
    public bool Replay { get; } = replay;
}

/// <summary>The one question the viewer has asked, and its answer. It lives in memory only and never prints its text.</summary>
public sealed record AskExchange
{
    /// <summary>Ends the question's requests, and tells this question from a later one.</summary>
    internal CancellationTokenSource Controller { get; init; } = null!;
    internal WatchCompanionPlay Play { get; init; } = null!;
    public required string Question { get; init; }
    /// <summary>
    /// The moment asked about: the playhead at Send, then the position of the accepted report, never a later second than the
    /// playhead showed.
    /// </summary>
    public required double At { get; init; }
    public AskPhase Phase { get; init; }
    public int Polls { get; init; }
    public AskPoll Poll { get; init; }
    /// <summary>When the server says to ask again while it prepares, or how long a rate limit lasts.</summary>
    public double RetryAfterSeconds { get; init; }
    public WatchAnswer? Response { get; init; }
    public AskFailure Failure { get; init; }
    /// <summary>The furthest the playhead has been, up to <see cref="At"/>, so small moves back add up.</summary>
    internal double Seen { get; init; }
    public AskReplay? Replay { get; init; }
    /// <summary>The last seek the question has been checked against.</summary>
    internal PlayerSeek? Seek { get; init; }

    public override string ToString() => nameof(AskExchange);
}

/// <summary>
/// One question at a time (official <c>useAsk</c>). Send reports the playhead first and asks about the position the server
/// accepted, so the asked moment never runs ahead of what the server holds, nor past the playhead the viewer was shown. The answer
/// stays through Ask's own replays. A seek to before that moment, a change to the account's access, or another profile, attempt or
/// file forgets it and ends what is in flight. The question and the answer are held here and nowhere else.
/// </summary>
public sealed class AskConversation
{
    /// <summary>A replay of a source starts this long before its line.</summary>
    public const double ReplayLeadSeconds = 2;
    /// <summary>The question's length in code points, spaces at both ends aside.</summary>
    public const int MinQuestionLength = 3, MaxQuestionLength = 300;
    /// <summary>The playhead may move back this far by itself while the video settles.</summary>
    private const double SettleSeconds = 1;
    /// <summary>Ask's replay has arrived once the playhead is within this of its target; the video and the playhead agree within it.</summary>
    private const double SeekSeconds = 2;
    /// <summary>libmpv lands a fast seek on the keyframe before its target, up to one long GOP early.</summary>
    private const double KeyframeSeconds = 15;
    /// <summary>While the server reads the file's subtitles the question is sent again, at most this often. Picture subtitles can take over a minute.</summary>
    private const int MaxPolls = 40;
    /// <summary>No poll is sent once the playhead is this far past the asked moment: the server takes one no more than 30 s behind.</summary>
    private const double PollLapseSeconds = 20;

    private readonly CompanionStore _store;
    private readonly TimeProvider _clock;
    private readonly IWatchCompanionApi _api;
    private readonly IWatchCompanionHost _host;
    private WatchCompanionPlay? _play;
    private PlayerSeek? _seek;
    private double _now;
    private (CancellationTokenSource Controller, int Polls, ITimer Timer)? _poll;

    internal AskConversation(CompanionStore store, TimeProvider clock, IWatchCompanionApi api, IWatchCompanionHost host)
    {
        _store = store;
        _clock = clock;
        _api = api;
        _host = host;
    }

    internal string Draft { get; private set; } = "";
    internal AskExchange? Exchange { get; private set; }
    internal bool CanSend => _play?.AttemptId is { Length: > 0 } && Exchange?.Phase is not (AskPhase.Sending or AskPhase.Preparing) &&
        Length(Draft) is >= MinQuestionLength and <= MaxQuestionLength;

    private static int Length(string draft)
    {
        var count = 0;
        foreach (var _ in draft.AsSpan().Trim().EnumerateRunes()) count++;
        return count;
    }

    /// <summary>The question field's text, cut where a question ends: no more is sent, so no more can be typed.</summary>
    public static string Cut(string text)
    {
        var (count, end) = (0, 0);
        foreach (var rune in text.EnumerateRunes())
        {
            if (count++ == MaxQuestionLength) return text[..end];
            end += rune.Utf16SequenceLength;
        }
        return text;
    }

    // -- What the viewer does --

    public void SetDraft(string draft) => _store.Mutate(() => Draft = draft);

    /// <summary>Asks the typed question about the playhead of this moment. The question stays in the field until it is answered.</summary>
    public void Send() => _ = SendAsync();

    internal async Task SendAsync()
    {
        AskExchange? asked = null;
        _store.Mutate(() =>
        {
            if (!CanSend) return;
            asked = new()
            {
                Controller = new(),
                Play = _play!,
                Question = Draft.Trim(),
                At = _now,
                Seen = _now,
                Seek = _seek,
            };
            Set(asked);
        });
        if (asked == null) return;
        var ended = asked.Controller.Token;
        try
        {
            var report = await _host.ReportPositionAsync().ConfigureAwait(false);
            // A seek, or another profile, attempt or file, ended the question while the report was out.
            if (ended.IsCancellationRequested) return;
            // The report reads the video, which keeps the old stream while a seek is pending. After a seek back its position is
            // later than anything the viewer has been shown, and after a seek ahead it is at the scene the viewer left.
            if (Math.Abs(report.Position - asked.At) > SeekSeconds)
                throw new PlaybackPositionException("The video has not caught up with the playhead.");
            // The video runs a little ahead of the playhead on screen. The moment sent never names a later second than the line
            // beside Send did.
            var at = Math.Floor(report.Position) > Math.Floor(asked.At) ? asked.At : report.Position;
            Update(asked.Controller, exchange => exchange with { At = at });
            await RequestAsync(asked.Controller).ConfigureAwait(false);
        }
        catch (Exception ex) { Fail(asked.Controller, ex); }
    }

    /// <summary>Replays a line of the file playing. The answer knows this seek is its own.</summary>
    public void Replay(WatchAnswerSource source)
    {
        var target = Math.Max(0, source.StartSeconds - ReplayLeadSeconds);
        AskExchange? before = null;
        // Marked before the seek, so neither the seek nor the playhead's move is ever read as the viewer's.
        _store.Mutate(() =>
        {
            before = Exchange;
            if (before != null) Set(before with { Replay = new(source.N, target) });
        });
        if (before == null || _host.Seek(target, source.StartSeconds)) return;
        Update(before.Controller, exchange => exchange with { Replay = before.Replay });
    }

    /// <summary>Returns to the asked moment after a replay.</summary>
    public void BackToAsked()
    {
        if (_store.Read(() => Exchange) is { } exchange) _host.Seek(exchange.At, null);
    }

    // -- What the player does. Called under the store's lock. --

    internal void SetPlay(WatchCompanionPlay? play)
    {
        var same = play != null && _play is { } held && held.Owner == play.Owner && held.AttemptId == play.AttemptId && held.FileId == play.FileId;
        _play = play;
        if (same) return;
        Draft = "";
        Set(null);
    }

    internal void NoteSeek(PlayerSeek seek) => _seek = seek;

    /// <summary>The answer may quote an episode the viewer may no longer open. The field loses the question asked; other text stays.</summary>
    internal void AccessChanged()
    {
        if (Exchange is { } exchange && Draft.Trim() == exchange.Question) Draft = "";
        Set(null);
    }

    /// <summary>Checks the question against the playhead, the viewer's last seek and whether its tab is on screen.</summary>
    internal void Follow(double now, bool shown)
    {
        _now = now;
        if (Exchange is { } exchange) Set(Follow(exchange, now, shown, _seek));
        SchedulePoll();
    }

    /// <summary>
    /// A seek that lands before the asked moment, other than Ask's own, or a move back there, forgets the question, and a
    /// preparing one stops polling. Returns the same object when nothing changes.
    /// </summary>
    private static AskExchange? Follow(AskExchange exchange, double now, bool shown, PlayerSeek? seek)
    {
        var at = exchange.At;
        var to = exchange.Replay?.To;
        var sought = !ReferenceEquals(seek, exchange.Seek);
        // The player's own word for a seek counts whatever its size. Ask's replay is the one headed where Ask is replaying to.
        var ownSeek = sought && seek != null && exchange.Replay is { To: { } own, DispatchedAt: null } && Math.Abs(seek.To - own) < 0.001;
        if (sought && seek != null && seek.To < at && !ownSeek) return null;
        // A move back below the asked moment also shows in the playhead when it never passes through the player, and a small one
        // may be the video settling. A move forward keeps the question: an automatic intro or recap skip makes one, and it is
        // nobody's seek. Past the asked moment only a return below it matters.
        var shownAt = Math.Min(now, at);
        var furthest = Math.Min(exchange.Seen, at);
        var arrived = to is { } target && Math.Abs(now - target) <= SeekSeconds;
        var early = to is { } ahead && now < ahead && ahead - now <= KeyframeSeconds;
        if (now < at && !arrived && !early && furthest - shownAt > SettleSeconds) return null;

        var seen = arrived || early ? shownAt : Math.Max(furthest, shownAt);
        var next = sought ? exchange with { Seek = seek } : exchange;
        if (next.Replay is { } replay)
        {
            // Back (or another seek ahead) supersedes an outstanding citation even before the playhead moves.
            if (sought && !ownSeek) replay = replay with { To = null };
            else if (ownSeek) replay = replay with { DispatchedAt = now };
            if (replay.To is { } destination && replay.DispatchedAt is { } from)
            {
                // The old stream can still advance inside the arrival window. For a short seek back the host
                // may never report a lower frame, so also accept playback past the window or up to the asked moment.
                var playedThrough = destination < from && from - destination <= SettleSeconds && from < at &&
                    (now > destination + SeekSeconds || now >= at);
                if (playedThrough || (arrived && (destination < from ? now < from : now >= destination))) replay = replay with { To = null };
                else seen = Math.Min(seen, destination);
            }
            if (now >= at && replay.To == null) next = next with { Replay = null };
            else if (replay != exchange.Replay) next = next with { Replay = replay };
        }
        if (seen != exchange.Seen) next = next with { Seen = seen };
        if (next.Phase == AskPhase.Preparing && next.Poll != AskPoll.Final && (!shown || next.Polls >= MaxPolls || now > at + PollLapseSeconds))
            next = next.Poll == AskPoll.Out ? next with { Poll = AskPoll.Final } : next with { Phase = AskPhase.Stopped };
        return next;
    }

    private void Set(AskExchange? next)
    {
        // A question that is forgotten or replaced ends its requests.
        if (Exchange is { } held && !ReferenceEquals(held.Controller, next?.Controller)) _store.Cancel(held.Controller);
        Exchange = next;
    }

    // -- Requests --

    private void Update(CancellationTokenSource from, Func<AskExchange, AskExchange> change) => _store.Mutate(() =>
    {
        // A question that was forgotten or replaced takes no late reply.
        if (Exchange is not { } asked || !ReferenceEquals(asked.Controller, from)) return;
        var next = change(asked);
        if (next.Phase == AskPhase.Answered && Draft.Trim() == next.Question) Draft = "";
        Set(next);
    });

    private void Fail(CancellationTokenSource from, Exception error)
    {
        var failure = error switch
        {
            ApiException { StatusCode: 429, RetryAfterSeconds: not null } => AskFailure.RateLimited,
            PlaybackPositionException or ApiException { StatusCode: 422 } => AskFailure.PositionMismatch,
            ApiException { StatusCode: 409 } => AskFailure.Off,
            _ => AskFailure.Failed,
        };
        Update(from, asked => asked with
        {
            Phase = AskPhase.Failed,
            Poll = AskPoll.None,
            Failure = failure,
            RetryAfterSeconds = (error as ApiException)?.RetryAfterSeconds ?? 0,
        });
    }

    private async Task RequestAsync(CancellationTokenSource controller)
    {
        if (_store.Read(() => Exchange) is not { } asked || !ReferenceEquals(asked.Controller, controller)) return;
        try
        {
            var response = await _api.AskAsync(asked.Play.Owner,
                new(asked.Play.ContentId, asked.Play.FileId, asked.Play.AttemptId!, asked.At, asked.Question), controller.Token).ConfigureAwait(false);
            Update(controller, current => response.State == WatchCompanionStates.Preparing
                ? current with
                {
                    Phase = current.Poll == AskPoll.Final ? AskPhase.Stopped : AskPhase.Preparing,
                    Poll = AskPoll.None,
                    RetryAfterSeconds = response.RetryAfterSeconds ?? 3,
                    Polls = current.Phase == AskPhase.Preparing ? current.Polls + 1 : 0,
                }
                : current with { Phase = AskPhase.Answered, Poll = AskPoll.None, Response = response });
        }
        catch (Exception ex) { Fail(controller, ex); }
    }

    // A poll keeps the asked moment: the disclosure line named it. The timer hangs on the question and its count of polls, so
    // playback moving on does not restart it.
    private void SchedulePoll()
    {
        var waiting = Exchange is { Phase: AskPhase.Preparing, Poll: AskPoll.None } ? Exchange : null;
        if (_poll is { } held)
        {
            if (waiting != null && ReferenceEquals(held.Controller, waiting.Controller) && held.Polls == waiting.Polls) return;
            held.Timer.Dispose();
            _poll = null;
        }
        if (waiting == null) return;
        var (controller, polls) = (waiting.Controller, waiting.Polls);
        var timer = _clock.CreateTimer(_ =>
        {
            var due = false;
            _store.Mutate(() =>
            {
                if (Exchange is not { Phase: AskPhase.Preparing, Poll: AskPoll.None } current ||
                    !ReferenceEquals(current.Controller, controller) || current.Polls != polls) return;
                due = true;
                Set(current with { Poll = AskPoll.Out });
            });
            if (due) _ = RequestAsync(controller);
        }, null, TimeSpan.FromSeconds(Math.Clamp(waiting.RetryAfterSeconds, 0, 3600)), Timeout.InfiniteTimeSpan);
        _poll = (controller, polls, timer);
    }
}
