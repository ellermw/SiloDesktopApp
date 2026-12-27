using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.LiveTv;

namespace SiloPlayer.Core.Services.LiveTv;

public enum LiveRefusalKind
{
    /// <summary>No stream is free. A retry helps only after someone stops watching.</summary>
    StreamLimit,
    /// <summary>The channel's stream is of a kind the server cannot play. Never retried.</summary>
    Unsupported,
    /// <summary>The server may not connect to the channel's source. Final until an administrator changes it.</summary>
    SourceRefused,
    /// <summary>The server's playback policy denies this start. The next try is the viewer's.</summary>
    Denied,
    /// <summary>Not a channel the profile may watch now.</summary>
    NotFound,
    /// <summary>An administrator stopped the stream while it started. The next try is the viewer's.</summary>
    Stopped,
    /// <summary>The source sends a short clip in a loop instead of the channel. The next try is the viewer's.</summary>
    RepeatingClip,
    /// <summary>Live channels are off, or not part of this server.</summary>
    Disabled,
    /// <summary>The source could not be reached, or the channel did not start in time. Tried again at <see cref="LiveRefusal.RetryAtMs"/>; without it the next try is the viewer's.</summary>
    Unavailable,
    /// <summary>The server itself cannot be reached. The next try is the viewer's.</summary>
    Unreachable,
    Error,
    /// <summary>Not a refusal: ask at once for what <see cref="ILiveCapabilityProvider"/> says now.</summary>
    AskOther,
}

/// <summary>Which limit left no stream free, or none that may convert this channel's.</summary>
public enum LiveStreamLimit { Unknown, Source, Server, Account, ConversionOff, ConversionLimit, ConversionTooSlow }

/// <summary>Why a channel did not start.</summary>
/// <param name="Again">The viewer may try again, though the reason alone would not say so.</param>
public sealed record LiveRefusal(LiveRefusalKind Kind, LiveStreamLimit Limit = LiveStreamLimit.Unknown, long? RetryAtMs = null, bool Again = false)
{
    public static readonly LiveRefusal AskOther = new(LiveRefusalKind.AskOther);
}

/// <summary>Where the channel the viewer is on stands. <see cref="ChannelId"/> is empty only when there is none.</summary>
public abstract record LiveState(string ChannelId);

public sealed record LiveIdle() : LiveState("");

/// <param name="SinceMs">When this start began, for an honest "starting" display.</param>
public sealed record LiveStarting(string ChannelId, long SinceMs) : LiveState(ChannelId);

/// <param name="LoadKey">Changes when the player must load the master address again.</param>
/// <param name="Resting">
/// The viewer had paused, and there is nothing left to play on from: the session ended, or its
/// player failed. The picture stays as it is, and Play is the viewer's own try (<see cref="LiveSessionController.Retry"/>).
/// </param>
public sealed record LivePlaying(string ChannelId, TvPlaySession Session, string LoadKey, bool Resting = false) : LiveState(ChannelId);

/// <summary>The session is being read before anything is loaded again; or a start got no answer, and is asked again.</summary>
public sealed record LiveRecovering(string ChannelId) : LiveState(ChannelId);

/// <param name="Reason">As the server says it; one this build does not know is possible.</param>
public sealed record LiveEnded(string ChannelId, string Reason) : LiveState(ChannelId);

/// <param name="BackTo">The channel that was playing, when this was a refused change: the viewer goes back to it.</param>
public sealed record LiveRefused(string ChannelId, LiveRefusal Refusal, string? BackTo = null) : LiveState(ChannelId);

/// <summary>
/// What the player says it takes beyond H.264, asked for each start, and what follows when that
/// came to nothing. Without one of its own the player takes H.264 for every channel.
/// </summary>
public interface ILiveCapabilityProvider
{
    /// <summary>The start's <c>client_capabilities</c>; empty for H.264 alone.</summary>
    Task<IReadOnlyDictionary<string, object?>> ForStartAsync(string channelId);

    /// <summary>The channel's HEVC gave no picture here: it is left out for this channel from now on.</summary>
    void HevcFailed(string channelId);

    /// <summary>What follows a refused start: the same refusal, another, or <see cref="LiveRefusal.AskOther"/>.</summary>
    LiveRefusal AfterRefusal(string channelId, LiveRefusal refusal, bool hevc);
}

public sealed class H264LiveCapabilities : ILiveCapabilityProvider
{
    public static readonly H264LiveCapabilities Instance = new();
    private static readonly IReadOnlyDictionary<string, object?> Nothing = new Dictionary<string, object?>();
    public Task<IReadOnlyDictionary<string, object?>> ForStartAsync(string channelId) => Task.FromResult(Nothing);
    public void HevcFailed(string channelId) { }
    public LiveRefusal AfterRefusal(string channelId, LiveRefusal refusal, bool hevc) => refusal;
}

/// <summary>A stop and the owner-bound operation that can repeat it after an uncertain result.</summary>
public sealed class LiveSessionStop(Task initial, Func<Task> retry)
{
    public LiveSessionStop(Func<Task> send) : this(send(), send) { }

    public Task Completion { get; private set; } = initial;

    public void RetryFailed()
    {
        if (Completion.IsCompleted && !Completion.IsCompletedSuccessfully) Completion = retry();
    }

    internal static LiveSessionStop For(TvPlaybackApi api, ApiIdentityContext owner, string id)
    {
        // Keep Retry-After across viewer retries, without keeping a long timer alive.
        double notBeforeMs = 0;
        async Task SendAsync()
        {
            const int budgetMs = 5_000;
            var deadline = Environment.TickCount64 + budgetMs;
            using var budget = new CancellationTokenSource(budgetMs);
            for (var attempt = 0; ; attempt++)
            {
                if (notBeforeMs >= deadline)
                    throw new InvalidOperationException("The server deferred the Live TV stop. Try switching profiles later.");
                var wait = notBeforeMs - Environment.TickCount64;
                if (wait > 0) await Task.Delay((int)Math.Ceiling(wait), budget.Token).ConfigureAwait(false);
                try
                {
                    await api.StopSessionAsync(owner, id, budget.Token).ConfigureAwait(false);
                    return;
                }
                catch (Exception error) when (!budget.IsCancellationRequested && LiveSessionRules.IsTransient(error))
                {
                    var seconds = LiveSessionRules.RetryAfterSeconds(error);
                    notBeforeMs = Environment.TickCount64 + 1000 * (attempt == 0 ? Math.Max(1, seconds) : seconds);
                    if (attempt != 0) throw;
                }
            }
        }
        return new(SendAsync);
    }
}

/// <summary>What the session controller needs from outside.</summary>
public sealed class LiveSessionDeps
{
    public required Func<string, TvPlaySessionStart, CancellationToken, Task<TvPlaySession>> Start { get; init; }
    public required Func<string, Task<TvPlaySession>> Read { get; init; }
    public required Func<string, bool, TvPlayStalls, CancellationToken, Task<TvPlaySession>> Heartbeat { get; init; }
    public required Func<string, Task> Stop { get; init; }
    /// <summary>The installation playback is checked against.</summary>
    public required Func<Task<string>> InstallationId { get; init; }
    /// <summary>The server said it is another installation now: the next <see cref="InstallationId"/> is read anew.</summary>
    public Action? InstallationChanged { get; init; }
    /// <summary>A new unguessable id.</summary>
    public Func<string> NewId { get; init; } = static () => Guid.NewGuid().ToString();
    /// <summary>A number from 0 to 1, to spread retries.</summary>
    public Func<double> Random { get; init; } = System.Random.Shared.NextDouble;
    /// <summary>Nobody is looking and nothing was running: retries hold still.</summary>
    public Func<bool>? Hidden { get; init; }
    /// <summary>There is no network: nothing can be asked, a heartbeat included.</summary>
    public Func<bool>? Offline { get; init; }
    /// <summary>The viewer's longest wanted rewind, in seconds; null asks for the server's.</summary>
    public int? MaxTimeshiftSeconds { get; init; }
    public ILiveCapabilityProvider Capabilities { get; init; } = H264LiveCapabilities.Instance;
    /// <summary>A channel answered that its stream cannot be played.</summary>
    public Action<string>? OnUnsupported { get; init; }
    /// <summary>An administrator changed the lineup under the session.</summary>
    public Action? OnLineupChanged { get; init; }

    /// <summary>The server's own routes, as the profile that starts the channel.</summary>
    /// <param name="takesStalls">Whether the server said that a heartbeat takes stall counts.</param>
    /// <param name="onStopping">Told of each stop as it goes out: closing the app waits a moment for the last one.</param>
    public static LiveSessionDeps For(TvPlaybackApi api, ApiIdentityContext owner, Func<bool> takesStalls,
        ILiveCapabilityProvider? capabilities = null, int? maxTimeshiftSeconds = null,
        Func<bool>? hidden = null, Func<bool>? offline = null, Action<string>? onUnsupported = null, Action? onLineupChanged = null,
        Action<LiveSessionStop>? onStopping = null)
    {
        Task<string>? installation = null;
        return new()
        {
            Start = (channelId, start, ct) => api.StartSessionAsync(owner, channelId, start, ct),
            Read = id => api.ReadSessionAsync(owner, id),
            Heartbeat = (id, paused, stalls, ct) => api.HeartbeatAsync(owner, id, paused, takesStalls() ? stalls : null, ct),
            Stop = id =>
            {
                var stopping = LiveSessionStop.For(api, owner, id);
                onStopping?.Invoke(stopping);
                return stopping.Completion;
            },
            // Read once for the player's life; one that failed is read again by the next request.
            InstallationId = () => installation is { IsFaulted: false, IsCanceled: false } known ? known : (installation = api.InstallationIdAsync(owner)),
            InstallationChanged = () => installation = null,
            Capabilities = capabilities ?? H264LiveCapabilities.Instance,
            MaxTimeshiftSeconds = maxTimeshiftSeconds,
            Hidden = hidden,
            Offline = offline,
            OnUnsupported = onUnsupported,
            OnLineupChanged = onLineupChanged,
        };
    }
}

/// <summary>The waits and limits of a live session, and what the server's answers mean.</summary>
public static class LiveSessionRules
{
    /// <summary>How often a starting session is read.</summary>
    public const long StartPollMs = 1_000;
    /// <summary>A channel may take this long to become ready before the start is given up.</summary>
    public const long StartGiveUpMs = 45_000;
    /// <summary>How long a start may take to answer. The server gives a channel 30 s, so one later than a little over that is not coming.</summary>
    public const long StartDeadlineMs = 35_000;
    /// <summary>How long the repeat of a start that did not answer may take: it only asks what the first one made.</summary>
    public const long RepeatDeadlineMs = 10_000;
    /// <summary>How long a heartbeat may take to answer; the next is sent in its turn.</summary>
    public const long HeartbeatDeadlineMs = 10_000;
    /// <summary>After this long of a channel not starting, or not coming back, the player stops trying by itself.</summary>
    public const long UnavailableGiveUpMs = 10 * 60_000;
    /// <summary>Channels picked closer together than this settle on the last one before it is started.</summary>
    public const long QuickPickMs = 300;
    /// <summary>While retries hold still, this often they look whether they may go on.</summary>
    public const long SuspendedCheckMs = 2_000;
    /// <summary>The session of a channel the viewer left is given up after this long with no word of where they are.</summary>
    public const long LeftBehindMs = 3 * 60_000;
    /// <summary>How long after the viewer's own change of channel an earlier start of theirs can still end the session they went on to.</summary>
    public const long OvertakenMs = 10_000;
    /// <summary>A session the server ended is started again by itself at most this often in a row.</summary>
    public const int MaxRestarts = 3;
    /// <summary>After this long with a picture, earlier failures stop counting.</summary>
    public const long SettledMs = 60_000;

    private static readonly long[] UnavailableRetryMs = [5_000, 15_000, 30_000, 60_000];
    private static readonly long[] ReconnectMs = [1_000, 2_000, 4_000, 8_000, 15_000];

    private static long Rung(long[] ladder, int failures) => ladder[Math.Min(failures, ladder.Length - 1)];

    /// <summary>The end reasons after which a new session is started by itself.</summary>
    public static bool Restarts(string? reason) => reason is "expired" or "ingest_ended" or "upstream_lost" or "server_stopping";

    /// <summary>The wait an answer asked for, whatever kind of error carried it.</summary>
    public static double RetryAfterSeconds(Exception error) => (error as ApiException)?.RetryAfterSeconds is { } seconds && seconds > 0 ? seconds : 0;

    /// <summary>How long to wait before the server is asked again, after <paramref name="failures"/> in a row before this one.</summary>
    public static double ReconnectWaitMs(int failures, double retryAfterSeconds, double random)
        => Math.Max(Rung(ReconnectMs, failures) * (0.75 + random * 0.5), retryAfterSeconds * 1000);

    /// <summary>The server answered with a problem of its own, of the given type.</summary>
    public static bool IsProblem(Exception error, string? type = null)
        => error is ApiException { ProblemType: { } known } && (type == null || known == type);

    /// <summary>
    /// Whether a request came to nothing on its way: no connection, a lost or cut answer, a gateway
    /// with no server behind it. It may work a little later. What a server or a proxy turned away
    /// stays turned away.
    /// </summary>
    public static bool IsUnanswered(Exception error) => error switch
    {
        TvPlayOwnerChangedException => false,
        ApiException { ProblemType: not null } => false,
        ApiException { StatusCode: var status } => status is < 400 or >= 500 or 408 or 429,
        _ => true,
    };

    /// <summary>A read worth a timed retry: it did not get through, or the server says it may later.</summary>
    public static bool IsTransient(Exception error) => IsUnanswered(error) || error is ApiException { StatusCode: 429 or >= 500 };

    private static LiveRefusal RefusalFrom(string? type, string? code, double retryAfterSeconds, long now, int failures) => type switch
    {
        "tv_stream_limit_reached" => new(LiveRefusalKind.StreamLimit, code switch
        {
            "source" => LiveStreamLimit.Source,
            "server" => LiveStreamLimit.Server,
            "account" => LiveStreamLimit.Account,
            "conversion_off" => LiveStreamLimit.ConversionOff,
            "conversion_limit" => LiveStreamLimit.ConversionLimit,
            "conversion_too_slow" => LiveStreamLimit.ConversionTooSlow,
            _ => LiveStreamLimit.Unknown,
        }),
        "tv_unsupported_source" => new(LiveRefusalKind.Unsupported),
        "tv_source_refused" => new(LiveRefusalKind.SourceRefused),
        "permission_denied" => new(LiveRefusalKind.Denied),
        "tv_stream_stopped" => new(LiveRefusalKind.Stopped),
        "not_found" => new(LiveRefusalKind.NotFound),
        "capability_disabled" or "capability_unsupported" => new(LiveRefusalKind.Disabled),
        "dependency_unavailable" when code == "repeating_clip" => new(LiveRefusalKind.RepeatingClip),
        "dependency_unavailable" => new(LiveRefusalKind.Unavailable,
            RetryAtMs: now + (long)Math.Max(Rung(UnavailableRetryMs, failures), retryAfterSeconds * 1000)),
        _ => new(LiveRefusalKind.Error),
    };

    /// <summary>The refusal for a channel that did not become ready in time, tried again further apart each time.</summary>
    public static LiveRefusal NotStarting(long now, int failures) => RefusalFrom("dependency_unavailable", null, 0, now, failures);

    /// <summary>Why a start was refused, from the problem it was answered with.</summary>
    public static LiveRefusal RefusalOf(Exception error, long now, int failures)
        => error is ApiException { ProblemType: { } type } problem
            ? RefusalFrom(type, problem.FieldErrors.Count > 0 ? problem.FieldErrors[0].Code : null, RetryAfterSeconds(error), now, failures)
            : new(LiveRefusalKind.Error);

    /// <summary>Why a start was refused after it had been answered <c>starting</c>, from the session it made.</summary>
    public static LiveRefusal RefusalOfSession(TvPlaySession session, long now, int failures)
    {
        if (session.Refusal is { } refusal) return RefusalFrom(refusal.Type, refusal.Code, refusal.RetryAfterSeconds ?? 0, now, failures);
        // A server that gives only the reason.
        var (type, code) = session.EndReason switch
        {
            "unsupported_source" => ("tv_unsupported_source", (string?)null),
            "repeating_clip" => ("dependency_unavailable", "repeating_clip"),
            "stopped_by_admin" => ("tv_stream_stopped", null),
            "outranked" => ("tv_stream_limit_reached", "source"),
            "upstream_lost" or "ingest_ended" or "server_stopping" or "expired" => ("dependency_unavailable", null),
            "access_changed" => ("not_found", null),
            _ => ("", null),
        };
        return RefusalFrom(type, code, 0, now, failures);
    }
}
