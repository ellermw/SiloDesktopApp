using SiloPlayer.Core.Models.LiveTv;

namespace SiloPlayer.Core.Services.LiveTv;

public enum ChannelStep { Up, Down }

/// <summary>How the viewer came to the channel they are on.</summary>
public enum ChannelMove
{
    /// <summary>Picked: from a list, the guide or a press on an address.</summary>
    Pick,
    /// <summary>Channel up or down.</summary>
    Step,
    /// <summary>Back from a channel that was refused.</summary>
    Return,
}

/// <summary>A change that was refused and goes back.</summary>
/// <param name="AskedFor">The channel that did not start, as far as it is known.</param>
public sealed record ChannelReturn(string BackTo, string AskedForId, TvPlayChannel? AskedFor, LiveRefusal Refusal);

/// <summary>
/// Which channel comes next, and which one a refused change goes back to; the rules of the WebUI's
/// watch page (<c>TVWatch.tsx</c>). A step pressed before the channel beside this one is known waits,
/// and each goes on from the last, so none is lost. After a refused step the keys count from the
/// refused channel for a while, or a dead channel would be the end of the lineup.
/// </summary>
public sealed class ChannelSwitching
{
    // Without a press for this long the keys count from the picture again.
    private const long StepFromRefusedMs = 60_000;
    // A held key repeats faster than channels can be named: it steps at most this often.
    private const long HeldKeyMs = 80;

    private readonly ILiveClock _clock;
    private readonly ChannelLineup _lineup;
    /// <summary>The lineup around the channel the keys count from, when that is not the one on screen.</summary>
    private readonly ChannelLineup _beside;
    private readonly Action<TvPlayChannel, ChannelMove> _go;
    private readonly Queue<ChannelStep> _steps = new();
    private string? _channelId;
    private ChannelMove _by;
    /// <summary>The channel that last had the picture, unless it had stopped by the time the viewer left it.</summary>
    private string? _pictureOn;
    private (string From, string To)? _refusedStep;
    private IDisposable? _refusedTimer;
    private long? _steppedAtMs;
    private bool _taking;

    /// <param name="go">Moves to a channel: tunes it and calls <see cref="On"/>. It may be called from within <see cref="Press"/>.</param>
    public ChannelSwitching(ILiveClock clock, ChannelLineup lineup, ChannelLineup beside, Action<TvPlayChannel, ChannelMove> go)
    {
        _clock = clock;
        _lineup = lineup;
        _beside = beside;
        _go = go;
        lineup.Changed += OnLineup;
        beside.Changed += OnLineup;
    }

    /// <summary>Whether, or where, the keys can go has changed.</summary>
    public event Action? Changed;

    public string? PictureOn => _pictureOn;
    public TvPlayChannel? Up => Beside(static view => view.Up);
    public TvPlayChannel? Down => Beside(static view => view.Down);

    /// <summary>The viewer is on this channel now.</summary>
    public void On(string channelId, ChannelMove by)
    {
        _channelId = channelId;
        _by = by;
        // The viewer's own pick is where they want to be.
        if (by == ChannelMove.Pick) _steps.Clear();
        _lineup.Watch(channelId);
        SettleRefusedStep();
        FollowRefusedStep();
        Changed?.Invoke();
        TakeSteps();
    }

    /// <summary>The viewer left the player.</summary>
    public void Stop()
    {
        _channelId = _pictureOn = null;
        _steps.Clear();
        ForgetRefusedStep();
        _lineup.Stop();
        _beside.Stop();
    }

    /// <summary>The lineup changed, or the network is back.</summary>
    public void Reload()
    {
        _lineup.Reload();
        _beside.Reload();
    }

    /// <param name="held">The key repeats because it is held: it goes as fast as the player can follow, and ends when it is let go.</param>
    public void Press(ChannelStep step, bool held = false)
    {
        if (_channelId == null) return;
        if (held && (_steps.Count > 0 || _clock.NowMs - _steppedAtMs < HeldKeyMs)) return;
        if (_refusedStep != null) ArmRefusedStep();
        _steps.Enqueue(step);
        TakeSteps();
    }

    /// <summary>
    /// What the session says of the channel the viewer is on. When a change was refused, the answer is
    /// where it goes back to: the caller tells the viewer why and moves there with <see cref="ChannelMove.Return"/>.
    /// </summary>
    public ChannelReturn? On(LiveState state)
    {
        if (_channelId is not { } channelId || state.ChannelId != channelId) return null;
        if (state is LivePlaying)
        {
            _pictureOn = channelId;
            SettleRefusedStep();
            FollowRefusedStep();
        }
        if (state is LiveRefused or LiveEnded && _pictureOn == channelId) _pictureOn = null;
        // With the server out of reach there is nothing to go back to.
        if (state is not LiveRefused { Refusal: var refusal } refused || refusal.Kind == LiveRefusalKind.Unreachable) return null;
        if ((_pictureOn ?? refused.BackTo) is not { } backTo || backTo == channelId) return null;
        // One picked some other way leaves the keys where the picture is.
        if (_by == ChannelMove.Step)
        {
            _refusedStep = (backTo, channelId);
            ArmRefusedStep();
        }
        else ForgetRefusedStep();
        return new(backTo, channelId, _lineup.View.Channel, refusal);
    }

    /// <summary>
    /// The channel the viewer is on plays a file, which no session tells of. It has the picture once
    /// that shows; one that still loads will do when no channel had it.
    /// </summary>
    public void OnProgram(bool shown)
    {
        if (_channelId == null || (!shown && _pictureOn != null)) return;
        _pictureOn = _channelId;
        SettleRefusedStep();
        FollowRefusedStep();
    }

    /// <summary>Until another channel has the picture or was picked some other way. Not when the one gone back to does not start.</summary>
    private void SettleRefusedStep()
    {
        if (_refusedStep is { } refused && _channelId != refused.From && (_by != ChannelMove.Step || _pictureOn == _channelId)) ForgetRefusedStep();
    }

    private void ArmRefusedStep()
    {
        _refusedTimer?.Dispose();
        _refusedTimer = _clock.After(StepFromRefusedMs, () =>
        {
            ForgetRefusedStep();
            Changed?.Invoke();
        });
    }

    private void ForgetRefusedStep()
    {
        _refusedStep = null;
        _refusedTimer?.Dispose();
        _refusedTimer = null;
    }

    private bool CountsFromRefused => _refusedStep is { } refused && refused.From == _channelId;

    private void FollowRefusedStep()
    {
        if (CountsFromRefused) _beside.Watch(_refusedStep!.Value.To);
    }

    /// <summary>The channel playing is passed over too: a key always goes somewhere else.</summary>
    private TvPlayChannel? Beside(Func<LineupView, TvPlayChannel?> way)
    {
        if (!CountsFromRefused) return way(_lineup.View);
        var next = way(_beside.View);
        return next?.Id == _channelId ? way(_lineup.View) : next;
    }

    private void OnLineup()
    {
        if (_channelId == null) return;
        Changed?.Invoke();
        TakeSteps();
    }

    private void TakeSteps()
    {
        // Going to a channel comes back here: the loop below takes the next step itself.
        if (_taking) return;
        _taking = true;
        try
        {
            while (_channelId is { } from && _steps.TryPeek(out var step))
            {
                if ((step == ChannelStep.Up ? Up : Down) is not { } next)
                {
                    if (!_lineup.View.Reading && !(CountsFromRefused && _beside.View.Reading)) _steps.Clear();
                    return;
                }
                _steps.Dequeue();
                _steppedAtMs = _clock.NowMs;
                _go(next, ChannelMove.Step);
                // Nobody went anywhere: the steps after it would do the same.
                if (_channelId == from) _steps.Clear();
            }
        }
        finally { _taking = false; }
    }
}
