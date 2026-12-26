namespace SiloPlayer.Core.Services.LiveTv;

/// <summary>
/// Where a list of rows stands and how it moves. The player's channel list gets pages put in before the rows on screen while
/// it is being scrolled: the rows and the place they stand at have to change in one step, and the movement has to go on from
/// there. A <c>ScrollViewer</c> takes a new place a moment after its new content, so the list keeps the place itself.
/// </summary>
public sealed class ListScroller
{
    /// <summary>One notch of a wheel, as a share of the view, and how fast the view follows it: as on the app's pages.</summary>
    public const double NotchShare = .15, Omega = 30;
    // A view let go by a finger comes to rest over a third of a second or so.
    private const double GlideSeconds = .325;

    private enum Motion { None, Follow, Glide }

    private Motion _motion;
    private double _target, _velocity;

    public double Position { get; private set; }
    public double Extent { get; private set; }
    public double Viewport { get; private set; }
    /// <summary>The furthest place there is.</summary>
    public double End => Math.Max(0, Extent - Viewport);
    public bool IsMoving => _motion != Motion.None;

    /// <summary>The view has another height. It keeps its place as far as there is one.</summary>
    public void Resize(double viewport)
    {
        Viewport = Math.Max(0, viewport);
        Position = Within(Position);
        _target = Within(_target);
    }

    /// <summary>Other rows, and the place to stand at among them.</summary>
    /// <param name="sameRows">The rows on screen are the ones that were there, at another place: a movement goes on.</param>
    public void Replace(double extent, double position, bool sameRows)
    {
        var by = position - Position;
        Extent = Math.Max(0, extent);
        Position = Within(position);
        if (sameRows) _target = Within(_target + by);
        else Stop();
    }

    /// <summary>Goes there at once.</summary>
    public void StandAt(double position)
    {
        Position = Within(position);
        Stop();
    }

    /// <summary>Moves with a finger, or a touchpad that has a movement of its own.</summary>
    public void Drag(double by) => StandAt(Position + by);

    /// <summary>A wheel turned: the view follows, and a next notch adds to what is still to go.</summary>
    /// <returns>False at an end, where there is nowhere to go.</returns>
    public bool Follow(double by)
    {
        var from = _motion == Motion.Follow ? _target : Position;
        var target = Within(from + by);
        if (!IsMoving && Math.Abs(target - from) < .5) return false;
        if (_motion != Motion.Follow) _velocity = 0;
        (_motion, _target) = (Motion.Follow, target);
        return true;
    }

    /// <summary>A finger let go, at this many pixels a second.</summary>
    public void Glide(double velocity)
    {
        _target = Within(Position + velocity * GlideSeconds);
        _motion = Math.Abs(_target - Position) < 1 ? Motion.None : Motion.Glide;
    }

    public void Stop()
    {
        (_motion, _velocity, _target) = (Motion.None, 0, Position);
    }

    /// <summary>Moves on by a frame. After a late frame it goes on from where it was instead of making up the lost time.</summary>
    public void Advance(double seconds)
    {
        if (!IsMoving || seconds <= 0) return;
        seconds = Math.Min(seconds, 1 / 30d);
        var away = Position - _target;
        if (_motion == Motion.Follow)
        {
            // The exact step of a critically damped spring.
            var slope = _velocity + Omega * away;
            var decay = Math.Exp(-Omega * seconds);
            away = (away + slope * seconds) * decay;
            _velocity = (_velocity - Omega * slope * seconds) * decay;
        }
        else away *= Math.Exp(-seconds / GlideSeconds);
        Position = Within(_target + away);
        if (Math.Abs(away) < .5 && Math.Abs(_velocity) < 20) StandAt(_target);
    }

    private double Within(double position) => Math.Clamp(position, 0, End);
}
