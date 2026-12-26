namespace SiloPlayer.Core.Services.LiveTv;

/// <summary>
/// How a viewer is kept at live, for a playlist whose segments are up to its target duration long.
/// A playlist's end moves a whole segment at a time, so every distance grows with the segment.
/// The web player's small changes of speed are not among them: they correct a browser's buffer.
/// </summary>
/// <param name="Delay">"Live" is this far before the playlist's end: its own hold-back, or three target durations.</param>
/// <param name="Lost">Further from the end than this, a follower is moved to live.</param>
/// <param name="Tolerance">A viewer who resumes this close to the live point is at live too.</param>
/// <param name="TooFar">With no rewind, a pause that left the picture further behind live than this says that it picks up at live.</param>
public sealed record LiveFollow(double Delay, double Lost, double Tolerance, double TooFar)
{
    // A playlist that claims segments of an hour is not taken at its word.
    private const double MaxTargetSeconds = 60;

    /// <param name="target">The playlist's target duration.</param>
    /// <param name="holdBack">The distance from its end the playlist itself asks for, which stands over the usual one.</param>
    public static LiveFollow For(double target, double? holdBack = null)
    {
        var t = double.IsFinite(target) && target > 0 ? Math.Min(target, MaxTargetSeconds) : 2;
        var usual = 3 * t;
        var delay = holdBack is { } asked && asked > 0 ? Math.Max(t + 1, asked) : usual;
        // A source that sends in bursts moves the playlist's end by a whole burst at a time. How much
        // further back its playlist asks to play is how far that is.
        var burst = Math.Max(0, delay - usual);
        var tolerance = Math.Max(12, delay + t + 2 + burst) - delay;
        return new(delay, Math.Max(20, delay + 2 * t + 4 + burst), tolerance, tolerance + 4);
    }
}
