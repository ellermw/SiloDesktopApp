using System.Text.Json;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Playback;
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
    private ProgramReadAhead? _readAhead;

    private sealed class ProgramReadAhead(string id, long slotStart)
    {
        public string Id { get; } = id;
        public long SlotStart { get; } = slotStart;
        public CancellationTokenSource Lifetime { get; } = new();
        public IDisposable? Timer { get; set; }
        public WatchDetailResponse? Detail { get; set; }
    }

    private void PlanProgramReadAhead()
    {
        var tune = _tuner.State switch
        {
            TunerOnAir onAir => onAir.Tune,
            TunerUnavailable { Between: true } gap when _readAhead != null => gap.EndedTune,
            _ => null,
        };
        if (_stopped || !_shown || _disabled || _deps.Scheduled is not { } player || tune == null)
        {
            CancelProgramReadAhead();
            return;
        }
        // The tuner can publish the new slot while the old program still holds its last picture.
        // Keep the matching read until StartProgram claims the file named by that tune.
        if (_tuner.State is TunerOnAir && _readAhead is { } ready && MatchesTune(ready, tune)) return;

        // Listed also retains old entries. Only the current schedule can authorize a read.
        var schedule = _nowPlaying.View;
        var next = schedule.Now?.Program.StartAt.ToUnixTimeMilliseconds() == tune.SlotEndAtMs
            ? schedule.Now : LiveHudText.NextAfter(tune.Program, schedule.Upcoming);
        var nextId = next?.Summary?.MediaItemId ?? next?.Program.MediaItemId;
        if (next == null || next.Program.IsUnlisted || next.Program.StartAt.ToUnixTimeMilliseconds() != tune.SlotEndAtMs
            || string.IsNullOrEmpty(nextId) || nextId == tune.MediaItemId)
        {
            CancelProgramReadAhead();
            return;
        }
        if (_readAhead is { } existing && existing.Id == nextId && existing.SlotStart == tune.SlotEndAtMs) return;
        CancelProgramReadAhead();
        if (_tuner.State is not TunerOnAir || tune.SlotEndAtMs <= _serverClock.NowMs) return;
        var read = _readAhead = new(nextId, tune.SlotEndAtMs);
        var wait = Math.Max(0, tune.SlotEndAtMs - _serverClock.NowMs - 8_000);
        read.Timer = _clock.After(wait, () => _ = ReadNextProgramAsync(player, read));
    }

    private static bool MatchesTune(ProgramReadAhead read, OnAirTune tune) =>
        read.Id == tune.MediaItemId && read.SlotStart == tune.Program.StartAt.ToUnixTimeMilliseconds();

    private async Task ReadNextProgramAsync(IScheduledChannelPlayer player, ProgramReadAhead read)
    {
        if (_readAhead != read) return;
        PlanProgramReadAhead();
        if (_readAhead != read || read.SlotStart <= _serverClock.NowMs) return;
        var token = read.Lifetime.Token;
        try
        {
            var detail = await player.ReadAheadAsync(read.Id, token).ConfigureAwait(false);
            _clock.Post(() =>
            {
                if (_readAhead == read && !token.IsCancellationRequested && detail is { Versions.Count: 1 }
                    && detail.ContentId == read.Id)
                    read.Detail = detail;
            });
        }
        catch (Exception)
        {
            // Speculative only. The regular watch-detail read reports the result of its own request.
        }
    }

    private void CancelProgramReadAhead()
    {
        var read = _readAhead;
        _readAhead = null;
        if (read == null) return;
        read.Timer?.Dispose();
        read.Lifetime.Cancel();
        read.Lifetime.Dispose();
    }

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
            if (_stopped || _programs is not { Running: true } programs || programs.Attempt != start.Attempt) return;
            var tune = start.OnAir.Tune;
            if (_readAhead is { } prepared && MatchesTune(prepared, tune))
            {
                start = start with { ReadAhead = prepared.Detail };
                CancelProgramReadAhead();
            }
            player.Start(this, start, vacated);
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
    public void OnProgramFailed(long attempt, ProgramFailure kind, double? retryAfterSeconds = null, string? message = null) => _clock.Post(() =>
    {
        if (!_stopped && _programs?.Fail(attempt, kind, retryAfterSeconds, message) == true) Publish();
    });

    /// <summary>The player came to the end of a program's stream.</summary>
    public void OnProgramEnded(long attempt, ProgramPicture at, bool mediaEndConfirmed = false) => _clock.Post(() =>
    {
        if (_stopped || _programs == null) return;
        _programs.End(attempt, at, mediaEndConfirmed);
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

    internal void AlignProgramVersion(long attempt, double offset) => _programs?.AlignVersion(attempt, offset);

    private CoverText ProgramCover(ScheduledChannel programs)
    {
        var title = new LiveText("web.tv.player.startFailed.title", "This program can’t be played right now");
        var next = programs.CurrentFailure is ProgramFailure.Refused or ProgramFailure.Missing
            ? NextOnCover(programs.OnAir?.Tune.Program) : null;
        return programs.CurrentFailure switch
        {
            // Read again by itself, so it shows as a wait.
            ProgramFailure.Passing => CoverText.Of(new(title, new LiveText("web.tv.player.startFailed.retrying", "Trying again shortly.")), busy: true),
            ProgramFailure.Refused => CoverText.Of(new(title, new LiveText("web.tv.player.startFailed.nextProgram", "The channel continues with the next program.")))
                with { Reason = programs.FailureMessage, Next = next },
            ProgramFailure.Missing => CoverText.Of(new(new LiveText("web.tv.player.nothingPlaying.title", "Nothing playing right now"),
                next == null ? new LiveText("web.tv.player.nothingPlaying.between", "The next program starts soon.") : null))
                with { Next = next },
            _ => CoverText.Waiting("web.tv.live.cover.loading", "Loading the picture"),
        };
    }
}
