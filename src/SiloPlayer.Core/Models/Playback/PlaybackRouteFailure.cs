namespace SiloPlayer.Core.Models.Playback;

public enum PlaybackRouteFailure
{
    StartupTimeout,
    MediaLoad,
    DirectTransport,
    Decoder,
}

internal static class PlaybackRouteFailureClassifier
{
    public static PlaybackRouteFailure FromMpvError(string error) =>
        error.Contains("decoder error", StringComparison.OrdinalIgnoreCase) ||
        error.Contains("decoding failed", StringComparison.OrdinalIgnoreCase)
            ? PlaybackRouteFailure.Decoder
            : PlaybackRouteFailure.MediaLoad;
}
