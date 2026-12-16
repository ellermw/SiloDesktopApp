using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;

namespace SiloPlayer.Core.Services;

/// <summary>Why the server ended a playback session for good (official player-fetch.ts PlaybackSessionEndReason, silo-server #5180).</summary>
public enum PlaybackSessionEndReason
{
    /// <summary>410 playback_session_ended: the attempt stopped without a specific reason in the response.</summary>
    Ended,
    /// <summary>410 playback_session_paused_timeout: it stayed paused past the administrator's timeout.</summary>
    PausedTimeout,
    /// <summary>The server saw no playback progress for a prolonged period.</summary>
    NoProgress,
    /// <summary>The server explicitly attributed the end to an administrator.</summary>
    Administrator,
}

/// <summary>A session request learned the server ended the session; the caller leaves instead of retrying or recovering.</summary>
public sealed class PlaybackSessionEndedException(string sessionId, PlaybackSessionEndReason reason, Exception? inner = null)
    : Exception("The server ended this playback session.", inner)
{
    public string SessionId { get; } = sessionId;
    public PlaybackSessionEndReason Reason { get; } = reason;
}

/// <summary>
/// The owned control check (a progress post or the recovery replan) learned the current attempt is gone for an ordinary
/// reason: a 404 after an idle expiry, the client's own stop, an abort or an unknown id (official #5512). Unlike
/// <see cref="PlaybackSessionEndedException"/> the player may start a replacement attempt at its position.
/// </summary>
public sealed class PlaybackSessionMissingException(string sessionId, Exception? inner = null)
    : Exception("The server no longer has this playback session.", inner)
{
    public string SessionId { get; } = sessionId;
}

/// <summary>
/// The paused-session timeout's client contract (official protocol v3 §6.3, silo-server #5180 and #5225): which starts
/// advertise paused_timeout_v1, which answers end a session, and the notice the player shows when it leaves.
/// </summary>
public static class PlaybackSessionEndRules
{
    public const string PausedTimeoutFeature = "paused_timeout_v1";
    public const string PausedTimeoutCode = "playback_session_paused_timeout";
    public const string EndedCode = "playback_session_ended";

    /// <summary>
    /// The reason a failed session request says the session is over, or null when it does not: only a 410 naming one of the
    /// two problem types. A network failure, a 404 (expired or restarted server) or any other refusal keeps normal recovery.
    /// </summary>
    public static PlaybackSessionEndReason? Classify(Exception? error) => error switch
    {
        PlaybackSessionEndedException ended => ended.Reason,
        ApiException { StatusCode: 410 } api when Names(api, PausedTimeoutCode) => PlaybackSessionEndReason.PausedTimeout,
        ApiException { StatusCode: 410 } api when Names(api, EndedCode) => api.ProblemReason switch
        {
            "no_progress" => PlaybackSessionEndReason.NoProgress,
            "admin" => PlaybackSessionEndReason.Administrator,
            _ => PlaybackSessionEndReason.Ended,
        },
        _ => null,
    };

    /// <summary>
    /// Whether a refused control-ticket mint makes the player leave. Every 410 stops minting, but only the paused timeout's
    /// answer is reported: the server answers playback_session_ended for every stopped attempt, an expiry included.
    /// </summary>
    public static bool TicketRefusalEndsPlayback(Exception? error) => error is ApiException { StatusCode: 410 } && Classify(error) == PlaybackSessionEndReason.PausedTimeout;

    /// <summary>
    /// Whether a failed session request (a progress post or a replan, never a media request) says the attempt is gone
    /// for an ordinary reason: its 404 (official #5512; protocol v3 §2.5 step 3). A media 404, or a proxy's generic 410,
    /// says nothing by itself; it only prompts that request. A 5xx or a network failure is not an answer either.
    /// </summary>
    public static bool IsSessionMissing(Exception? error) =>
        error is ApiException { StatusCode: 404 } api && !Names(api, TransportSupersededCode);

    private const string TransportSupersededCode = "playback_transport_superseded";

    /// <summary>
    /// Whether a start advertises paused_timeout_v1: only a video the viewer watches here, which leaves on the paused
    /// timeout's answer. The official players leave it off Cast (a receiver keeps playing for its sender) and audiobook
    /// starts, and audio-only files are never ended this way.
    /// </summary>
    public static bool AdvertisesPausedTimeout(bool isAudiobook, bool isCastReceiver, bool hasVideo) => hasVideo && !isAudiobook && !isCastReceiver;

    /// <summary>The app toast shown when the player leaves an ended session.</summary>
    public static string Notice(PlaybackSessionEndReason reason) => reason switch
    {
        PlaybackSessionEndReason.PausedTimeout => AppStrings.Get("web.player.session.endedPausedTimeout",
            fallback: "Playback stopped because it was paused for too long."),
        PlaybackSessionEndReason.NoProgress => AppStrings.Get("web.player.session.endedNoProgress",
            fallback: "Playback stopped because it stalled for too long."),
        PlaybackSessionEndReason.Administrator => AppStrings.Get("web.player.session.endedByAdmin",
            fallback: "An administrator ended this playback session."),
        _ => AppStrings.Get("web.player.serverMessage.endedTitle", fallback: "Playback ended"),
    };

    private static bool Names(ApiException error, string code) =>
        string.Equals(error.ErrorCode, code, StringComparison.Ordinal) || string.Equals(error.ProblemType, code, StringComparison.Ordinal);
}
