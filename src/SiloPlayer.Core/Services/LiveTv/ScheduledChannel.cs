using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Playback;

namespace SiloPlayer.Core.Services.LiveTv;

/// <summary>Why a program of a scheduled channel does not play.</summary>
public enum ProgramFailure
{
    /// <summary>It did not start, or broke off, in a way that may pass: the same program is tried again after a wait.</summary>
    Passing,
    /// <summary>The server refused it, and would again: only the next program can play.</summary>
    Refused,
    /// <summary>The profile cannot read what the schedule names. The channel says that nothing is on until the next program.</summary>
    Missing,
}

/// <summary>One try to play the program on air, from where the channel is when it begins.</summary>
/// <param name="Attempt">Comes back with everything that is said of this try.</param>
public sealed record ProgramStart(TunerOnAir OnAir, long Attempt)
{
    public WatchDetailResponse? ReadAhead { get; init; }
}

/// <summary>What the player of a program shows now, in seconds of its file.</summary>
/// <param name="Playing">The picture runs, rather than standing paused or waiting for more.</param>
public readonly record struct ProgramPicture(double Position, double Duration, bool Playing)
{
    /// <summary>The player has finished seeking and is paused here, not waiting for a picture.</summary>
    public bool ConfirmedPaused { get; init; }
}

/// <summary>
/// A scheduled channel, program by program: when each starts, what becomes of one that does not play,
/// and where the picture is beside the channel. The rules of the WebUI's <c>TVWatch.tsx</c>; it holds
/// no player. The channel moves on while the viewer pauses or goes back, so a program ends with its
/// slot, wherever its picture is by then.
/// </summary>
/// <param name="start">Plays a program. What an earlier try says after this is dropped.</param>
/// <param name="stop">The program that was started last is not wanted any more.</param>
/// <param name="recheck">The schedule may no longer hold the program on air: ask again.</param>
/// <param name="ended">The picture reached the end of the file of this play key.</param>
public sealed class ScheduledChannel(ILiveClock clock, Action<ProgramStart> start, Action stop, Action recheck, Action<string> ended)
{
    // Further behind the channel than this reads as paused or rewound, not as the second or two a stream needs to start.
    private const double BehindSeconds = 5;
    // A play starts where the channel is when it is asked for, and shows its first picture a moment later.
    // That delay is the start's, not the viewer's: up to this much of it still counts as live.
    private const double StartAllowanceSeconds = 15;
    // Two looks at a playing picture are closer than this. A longer step is a seek, and says nothing of when the picture moved.
    private const double PlayedStepSeconds = 2;
    // Each failure in a row waits longer.
    private static readonly long[] RetryMs = [5_000, 15_000, 30_000, 60_000];
    // A picture has to run this long before the failures before it stop counting.
    private const long SettledMs = 30_000;
    // A stream that stops further than this from the end of its file broke: the program is not over.
    private const double EarlyEndSeconds = 10;

    private sealed record Failed(string PlayKey, ProgramFailure Kind, long NotBeforeMs, string? Message);

    private Failed? _failed;
    private int _failures;
    private IDisposable? _retry;
    private long _attempt;
    private ProgramPicture? _picture;
    private long? _playingSinceMs;
    // How far behind the channel the picture was when it started, or came back to live; null until it has moved.
    private double? _joinedBehind;
    private double _versionOffset;
    // A seek can be refused. Even a jump to the target is provisional until the picture moves there.
    private (double Target, double? ArrivalBehind)? _goLive;

    /// <summary>The program on air, by the last answer; null while the channel has none.</summary>
    public TunerOnAir? OnAir { get; private set; }

    /// <summary>A program has the player, from its start to its end.</summary>
    public bool Running { get; private set; }

    /// <summary>Its first picture has shown.</summary>
    public bool HasPicture { get; private set; }

    /// <summary>The try that has the player.</summary>
    public long Attempt => _attempt;

    /// <summary>The failure holding off a start, even if the channel has moved on.</summary>
    public ProgramFailure? Failure => _failed?.Kind;
    public ProgramFailure? CurrentFailure => _failed?.PlayKey == OnAir?.PlayKey ? Failure : null;
    public string? FailureMessage => CurrentFailure != null ? _failed?.Message : null;

    /// <summary>Seconds into the file where the channel is now. Read from any thread.</summary>
    public double LivePosition => OnAir is { } onAir
        ? Math.Max(0, onAir.Tune.LivePositionSeconds(clock.NowMs) + Volatile.Read(ref _versionOffset))
        : 0;

    /// <summary>Align this attempt's seek limit with the version and start accepted by the server.</summary>
    public bool AlignVersion(long attempt, double offset)
    {
        if (!Running || attempt != _attempt || !double.IsFinite(offset)) return false;
        Volatile.Write(ref _versionOffset, offset);
        return true;
    }

    /// <summary>The picture is about where the channel is. It is, too, until it has moved: there is nothing to be behind with.</summary>
    public bool AtLive => _picture is not { } picture || (_goLive?.ArrivalBehind ?? _joinedBehind) is not { } joined ||
        LivePosition - picture.Position <= joined + BehindSeconds;

    /// <summary>The tuner says what is on. The program that plays already is left alone.</summary>
    public void Tuned(TunerOnAir onAir)
    {
        var before = OnAir?.PlayKey;
        OnAir = onAir;
        if (before == onAir.PlayKey) return;
        Halt();
        if (_failed == null) Begin();
        // Neither a new program nor the same one is tried sooner than the wait after a failure.
        else ArmRetry();
    }

    /// <summary>The channel has no program to play now.</summary>
    public void Off()
    {
        OnAir = null;
        Halt();
    }

    /// <summary>Another channel, or none: nothing of this one counts any more.</summary>
    public void Reset()
    {
        Off();
        _failed = null;
        _failures = 0;
        _retry?.Dispose();
        _retry = null;
    }

    /// <summary>The first picture of a try is there.</summary>
    public bool Shown(long attempt)
    {
        if (!Running || attempt != _attempt || HasPicture) return false;
        return HasPicture = true;
    }

    /// <param name="retryAfterSeconds">The server's own wait, which counts when it is the longer one.</param>
    public bool Fail(long attempt, ProgramFailure kind, double? retryAfterSeconds = null, string? message = null)
    {
        if (!Running || attempt != _attempt || OnAir is not { } onAir) return false;
        Halt();
        var wait = 0L;
        if (kind != ProgramFailure.Missing)
            wait = Math.Max(RetryMs[Math.Min(_failures++, RetryMs.Length - 1)], (long)(Math.Clamp(retryAfterSeconds ?? 0, 0, 3600) * 1000));
        _failed = new(onAir.PlayKey, kind, clock.NowMs + wait, message);
        ArmRetry();
        // Its file may be gone: the channel is asked again, and shows what it answers.
        if (kind == ProgramFailure.Refused) recheck();
        return true;
    }

    /// <summary>Only a missing tail longer than the channel's allowance calls for recovery.</summary>
    public static bool IsEarlyEnd(double position, double duration) => duration > 0 && position < duration - EarlyEndSeconds;

    /// <summary>The player came to the end of a try's stream.</summary>
    public void End(long attempt, ProgramPicture at, bool mediaEndConfirmed = false)
    {
        if (!Running || attempt != _attempt || OnAir is not { } onAir) return;
        if (!mediaEndConfirmed && IsEarlyEnd(at.Position, at.Duration)) Fail(attempt, ProgramFailure.Passing);
        else ended(onAir.PlayKey);
    }

    /// <summary>Looks at the picture, a few times in two seconds.</summary>
    public void Look(ProgramPicture picture)
    {
        if (!Running || !HasPicture) return;
        var live = LivePosition;
        // A new transport's offset plus the old file's position can put the picture past the channel.
        // Don't use that sample even as the previous position: the real one would look like a rewind.
        if (_goLive != null && picture.Position > live + 1) return;
        var before = _picture;
        _picture = picture;
        var step = picture.Position - (before?.Position ?? picture.Position);
        var moved = picture.Playing && step is > 0 and < PlayedStepSeconds;
        var behind = Math.Clamp(live - picture.Position, 0, StartAllowanceSeconds);
        // A pause can be the first observation. Count the delay from then, not from resume.
        if (_joinedBehind == null && (!picture.Playing || moved)) _joinedBehind = behind;
        if (_goLive is { } request)
        {
            var arrived = request.ArrivalBehind != null;
            // A rewind, a second seek or a late sample must not reset the baseline.
            if (step < 0 || (arrived && step >= PlayedStepSeconds) || live - request.Target > StartAllowanceSeconds)
                _goLive = null;
            else if (arrived || step >= PlayedStepSeconds || behind <= BehindSeconds)
            {
                if (picture.Position < request.Target - 1) _goLive = null;
                else if (picture.ConfirmedPaused || (arrived && moved))
                {
                    _joinedBehind = behind;
                    _goLive = null;
                }
                // time-pos can name the destination while the seek is still buffering.
                else if (!arrived) _goLive = (request.Target, behind);
            }
        }
        if (!picture.Playing) return;
        _playingSinceMs ??= clock.NowMs;
        if (clock.NowMs - _playingSinceMs >= SettledMs) _failures = 0;
    }

    /// <summary>The viewer goes back to live. The answer is the second to seek to.</summary>
    public double GoLive()
    {
        var live = LivePosition;
        _goLive = (live, null);
        return live;
    }

    private void Begin()
    {
        if (OnAir is not { } onAir) return;
        Running = true;
        start(new(onAir, ++_attempt));
    }

    private void Halt()
    {
        var running = Running;
        // Before the player hears of it, for what it does may come back here.
        Running = false;
        _picture = null;
        _playingSinceMs = null;
        _joinedBehind = null;
        Volatile.Write(ref _versionOffset, 0);
        _goLive = null;
        if (running) stop();
        HasPicture = false;
    }

    private void ArmRetry()
    {
        _retry?.Dispose();
        _retry = null;
        if (_failed is not { } failed) return;
        // Refused, and still what is on: nothing is tried until the program has changed.
        if (failed.Kind != ProgramFailure.Passing && (OnAir == null || OnAir.PlayKey == failed.PlayKey)) return;
        var wait = failed.NotBeforeMs - clock.NowMs;
        if (wait > 0) _retry = clock.After(wait, Again);
        else Again();
    }

    private void Again()
    {
        _retry = null;
        _failed = null;
        Changed?.Invoke();
        if (!Running) Begin();
    }

    /// <summary>A failure is over, by itself.</summary>
    public event Action? Changed;

    /// <summary>
    /// What an error of the player means for the program. What the server considered and turned away stays
    /// so; anything that did not get through, that it may allow later, or that broke off may pass.
    /// </summary>
    public static ProgramFailure FailureOf(Exception error) => error switch
    {
        PlaybackPlanTerminalException { Retryable: false, Reason: not "session_expired" } => ProgramFailure.Refused,
        ApiException { ErrorCode: "installation_changed" } => ProgramFailure.Passing,
        ApiException { StatusCode: >= 400 and < 500 and not (408 or 429) } => ProgramFailure.Refused,
        _ => ProgramFailure.Passing,
    };

    /// <summary>The same for the program's catalog item: one that is not found is not this profile's to see.</summary>
    public static ProgramFailure LookupFailureOf(Exception error)
        => error is ApiException { StatusCode: 404 } || LiveSessionRules.IsProblem(error, "not_found") ? ProgramFailure.Missing : ProgramFailure.Passing;
}
