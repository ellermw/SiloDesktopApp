using SiloPlayer.Core.Services.LiveTv;

namespace SiloPlayer.Core.Services;

/// <summary>
/// Maps a transport-local player timeline onto the canonical media timeline
/// used by progress, markers, watch-together, and the UI.
/// </summary>
public static class PlaybackTimeline
{
    public static double ToMediaTime(double playerSeconds, double timelineOffsetSeconds)
        => Math.Max(0, playerSeconds) + Math.Max(0, timelineOffsetSeconds);

    public static double ToPlayerTime(double mediaSeconds, double timelineOffsetSeconds)
        // Preserve a negative result so callers can distinguish a target that
        // predates the currently exposed HLS/remux window from local time zero.
        => Math.Max(0, mediaSeconds) - Math.Max(0, timelineOffsetSeconds);

    public static double ResolveMediaDuration(
        double playerDurationSeconds,
        double timelineOffsetSeconds,
        double? authoritativeDurationSeconds)
    {
        if (authoritativeDurationSeconds is > 0)
            return authoritativeDurationSeconds.Value;
        return playerDurationSeconds > 0
            ? playerDurationSeconds + Math.Max(0, timelineOffsetSeconds)
            : 0;
    }

    public static bool IsInsideExposedWindow(
        double mediaSeconds,
        double timelineOffsetSeconds,
        double playerWindowDurationSeconds)
    {
        if (playerWindowDurationSeconds <= 0 || mediaSeconds < timelineOffsetSeconds)
            return false;
        return ToPlayerTime(mediaSeconds, timelineOffsetSeconds) <= playerWindowDurationSeconds;
    }

    public static bool IsPrematureEnd(double position, double duration, bool scheduled, bool mediaEndConfirmed) =>
        !mediaEndConfirmed && duration > 0 && position >= 0 &&
        (scheduled ? ScheduledChannel.IsEarlyEnd(position, duration) : !IsAtMediaEnd(position, duration));

    public static bool IsAtMediaEnd(double position, double duration)
    {
        if (duration <= 0 || position < 0)
            return false;

        // Catalog/plan duration is rounded independently from the final decoded timestamp.
        // Bound rounding allowance to three seconds and 2% for short clips.
        var tolerance = Math.Min(duration * 0.02, 3.0);
        return position >= duration - tolerance;
    }
}
