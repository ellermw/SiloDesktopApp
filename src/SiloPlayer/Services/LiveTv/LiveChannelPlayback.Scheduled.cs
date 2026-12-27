using System.Text.Json;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Services.LiveTv;

namespace SiloPlayer.Services.LiveTv;

// Channels made from the library. Such a channel has no session and no stream of its own: what is on is a
// file, which the library's player plays from where the channel is (IScheduledChannelPlayer). The rules are
// ScheduledChannel's. While a program has its picture the library's controls show, with the channel's name,
// its card and the way back to live; between two programs the channel's cover does, over the last picture.
public sealed partial class LiveChannelPlayback
{
    // The picture is looked at this often. The rules count steps of a playing one under two seconds.
    private const long LookMs = 500;

    private readonly ScheduledChannel? _programs;
    private IDisposable? _lookTimer;
    private ProgramBar? _saidProgram;

    private ScheduledChannel? NewPrograms()
    {
        if (_deps.Scheduled is not { } player) return null;
        var programs = new ScheduledChannel(_clock, start => StartProgram(player, start), () => StopProgram(player),
            _tuner.Recheck, _tuner.ProgramEnded);
        programs.Changed += Publish;
        return programs;
    }

    private void PlayProgram(TunerOnAir onAir)
    {
        // An answer that names the program already on changes nothing for the picture.
        if (_programs!.OnAir?.PlayKey != onAir.PlayKey)
        {
            Remember(onAir.ChannelId);
            DropPicture();
            _controller.Leave();
            _switching.OnProgram(shown: false);
            if (_switching.PictureOn == _channelId) CommitProgramBrowse();
        }
        _programs.Tuned(onAir);
    }

    // A scheduled channel can be the return target without a live session to commit its list.
    private void CommitProgramBrowse()
    {
        if (_channelId == null) return;
        if (_pendingBrowse != null) Browse = _pendingBrowse;
        _heldBrowse = (_channelId, Browse);
        _pendingBrowse = null;
    }

    private void StartProgram(IScheduledChannelPlayer player, ProgramStart start)
    {
        // The program before, or the live channel, may have the account's only stream until the server has heard of its end.
        var vacated = WaitForRelease(Task.WhenAll(_stops));
        AfterHold(() =>
        {
            if (!_stopped && _programs is { Running: true } programs && programs.Attempt == start.Attempt) player.Start(this, start, vacated);
        });
    }

    private void StopProgram(IScheduledChannelPlayer player)
    {
        _lookTimer?.Dispose();
        _lookTimer = null;
        // On leaving there is nobody to look at a copy.
        if (!_stopped)
        {
            if (_programs!.HasPicture) HoldPicture();
            else _surface.SetPaused(true);
        }
        _surface.SetRunning(false);
        AfterHold(player.Stop());
    }

    private void StopPrograms()
    {
        _programs?.Reset();
        _lookTimer?.Dispose();
        _lookTimer = null;
    }

    private const int ReleaseWaitMs = 3_000;
    private Task _programStop = Task.CompletedTask;
    private Task? _retryAfterProgram;

    private static Task WaitForRelease(Task stopping) => stopping.IsCompleted ? Task.CompletedTask
        : Task.WhenAny(stopping, Task.Delay(ReleaseWaitMs));

    /// <summary>A program's stream is being given back: the next one is not started before.</summary>
    public void ProgramStopping(Task stopping)
    {
        Track(stopping);
        _programStop = Task.WhenAll(_stops);
    }

    private void WatchAfterProgram(TunerLive live, long go, Task stopping)
    {
        void Watch(bool released)
        {
            if (_stopped || go != _goes || _channelId != live.ChannelId || !ReferenceEquals(_tuner.State, live)) return;
            // Only a start sent before release can be refused because of our own stream.
            if (!released && !stopping.IsCompleted) _retryAfterProgram = stopping;
            WatchLive(live.ChannelId);
        }
        _clock.ObserveWithin(ReleaseWaitMs, async token =>
        {
            await stopping.WaitAsync(token).ConfigureAwait(false);
            return true;
        }, Watch, _ => Watch(false));
    }

    private async Task RetryAfterProgramAsync(LiveRefused refused, long go, Task stopping)
    {
        await stopping.ConfigureAwait(false);
        _clock.Post(() =>
        {
            if (!_stopped && go == _goes && _channelId == refused.ChannelId && _tuner.State is TunerLive &&
                ReferenceEquals(_controller.State, refused)) _controller.Retry();
        });
    }

    /// <summary>The first picture of a program is there. Called from any thread, as what follows is.</summary>
    public void OnProgramShown(long attempt) => _clock.Post(() =>
    {
        if (_stopped || _programs?.Shown(attempt) != true) return;
        _switching.OnProgram(shown: true);
        CommitProgramBrowse();
        LookAtProgram();
        Publish();
    });

    /// <summary>A program did not start, or lost its picture and the player cannot bring it back.</summary>
    public void OnProgramFailed(long attempt, ProgramFailure kind, double? retryAfterSeconds = null) => _clock.Post(() =>
    {
        if (!_stopped && _programs?.Fail(attempt, kind, retryAfterSeconds) == true) Publish();
    });

    /// <summary>The player came to the end of a program's stream.</summary>
    public void OnProgramEnded(long attempt, ProgramPicture at) => _clock.Post(() =>
    {
        if (_stopped || _programs == null) return;
        _programs.End(attempt, at);
        Publish();
    });

    /// <summary>
    /// Seconds into the file on air where the channel is, for the player's own limit: nothing seeks past it.
    /// Null while no program is on. Read from any thread.
    /// </summary>
    public double? ProgramLivePosition => _programs is { OnAir: not null } programs ? programs.LivePosition : null;

    private void LookAtProgram()
    {
        _lookTimer = null;
        if (_stopped || _programs is not { HasPicture: true } programs) return;
        _lookTimer = _clock.After(LookMs, LookAtProgram);
        if (_deps.Scheduled?.Picture is { } picture) programs.Look(picture);
        PublishProgram();
        PublishLogo();
    }

    private bool GoLiveInProgram()
    {
        if (_stopped || _programs is not { HasPicture: true } programs) return false;
        // Already there, and moving: a seek would only make it stutter.
        if (programs.AtLive && _deps.Scheduled?.Picture is { Playing: true }) return true;
        _deps.Scheduled!.PlayFrom(programs.GoLive());
        Publish();
        return true;
    }

    // --- what is said

    /// <summary>What the library's controls need to know of the channel around a program.</summary>
    /// <param name="On">The program has its picture: the controls are the library's.</param>
    /// <param name="Edge">The second of the file the channel is at, whole: the bar is dark beyond it.</param>
    /// <param name="ZoneSeconds">The zone the channel's times are in, ahead of UTC: the time the file ends is told in the same.</param>
    /// <param name="Zone">That zone in a few letters.</param>
    private sealed record ProgramBar(bool On, bool AtLive, double Edge, double ZoneSeconds, string Zone);

    private void PublishProgram()
    {
        if (_stopped || _moving > 0 || _programs is not { } programs) return;
        var bar = new ProgramBar(false, true, 0, 0, "");
        if (programs.HasPicture)
        {
            var now = DateTimeOffset.FromUnixTimeMilliseconds(_serverClock.NowMs);
            // Nobody sees the bar while the controls are away. It is right again as they come up.
            var edge = _controlsShown || _saidProgram is not { On: true } said ? Math.Floor(programs.LivePosition) : said.Edge;
            bar = new(true, programs.AtLive, edge, _deps.Times().Zone.GetUtcOffset(now).TotalSeconds, _deps.ZoneLabel(now));
        }
        if (bar == _saidProgram || (!bar.On && _saidProgram == null)) return;
        _saidProgram = bar;
        _surface.Send("osc-live-program", JsonSerializer.Serialize(bar, BarJson));
    }

    private static CoverText ProgramCover(ScheduledChannel programs)
    {
        var title = new LiveText("web.tv.player.startFailed.title", "This program can’t be played right now");
        return programs.Failure switch
        {
            // Read again by itself, so it shows as a wait.
            ProgramFailure.Passing => CoverText.Of(new(title, new LiveText("web.tv.player.startFailed.retrying", "Trying again shortly.")), busy: true),
            ProgramFailure.Refused => CoverText.Of(new(title, new LiveText("web.tv.player.startFailed.nextProgram", "The channel continues with the next program."))),
            ProgramFailure.Missing => CoverText.Of(new(new LiveText("web.tv.player.nothingPlaying.title", "Nothing playing right now"),
                new LiveText("web.tv.player.nothingPlaying.between", "The next program starts soon."))),
            _ => CoverText.Waiting("web.tv.live.cover.loading", "Loading the picture"),
        };
    }
}
