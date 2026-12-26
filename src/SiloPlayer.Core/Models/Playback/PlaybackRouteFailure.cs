namespace SiloPlayer.Core.Models.Playback;

public enum PlaybackRouteFailure
{
    StartupTimeout,
    MediaLoad,
    DirectTransport,
    Decoder,
    NothingToPlay,
}

internal static class PlaybackRouteFailureClassifier
{
    // libmpv client.h: MPV_ERROR_NOTHING_TO_PLAY means neither audio nor video played.
    private const int MpvErrorNothingToPlay = -16;

    public static PlaybackRouteFailure FromMpvError(int error) =>
        error == MpvErrorNothingToPlay ? PlaybackRouteFailure.NothingToPlay : PlaybackRouteFailure.MediaLoad;

    public static PlaybackRouteFailure FromMpvError(string error) =>
        error.Contains("decoder error", StringComparison.OrdinalIgnoreCase) ||
        error.Contains("decoding failed", StringComparison.OrdinalIgnoreCase)
            ? PlaybackRouteFailure.Decoder
            : PlaybackRouteFailure.MediaLoad;
}
