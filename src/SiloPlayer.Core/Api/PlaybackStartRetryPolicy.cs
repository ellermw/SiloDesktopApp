using System.Text.Json;

namespace SiloPlayer.Core.Api;

/// <summary>
/// When a playback start that failed for a moment asks again, as the official web player does (start-v2.ts, #5982 and
/// #6711). Within 60 seconds every 5xx and every lost answer is repeated, never sooner than <c>Retry-After</c>. The
/// sixth 500 ends the start, about 12.5 seconds after the first when every answer is quick. A 4xx is final.
/// One instance covers one start: the reads that prepare it and the start itself share the budget and the backoff.
/// </summary>
internal sealed class PlaybackStartRetryPolicy
{
    internal static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);
    /// <summary>Covers the server's manifest preparation plus transport overhead.</summary>
    internal static readonly TimeSpan RequestLimit = TimeSpan.FromSeconds(45);
    internal const int MaxServerFailures = 6;

    private int _serverFailures;

    /// <summary>Failures so far that were worth asking again for.</summary>
    internal int Failures { get; private set; }
    /// <summary>An answer never arrived, so the server may already hold what was asked for.</summary>
    internal bool AnswerLost { get; private set; }
    /// <summary>Time used by finished requests and waits. Work between them is not counted.</summary>
    internal TimeSpan Spent { get; set; }

    /// <summary>The wait before the same request is sent again, or null when this failure is final.</summary>
    internal TimeSpan? Next(Exception error, bool timedOut, TimeSpan elapsed)
    {
        double? retryAfterSeconds = null;
        switch (error)
        {
            case ApiException { StatusCode: >= 500 } answer:
                retryAfterSeconds = answer.RetryAfterSeconds;
                if (answer.StatusCode == 500) _serverFailures++;
                break;
            // A cut-off body looks like a malformed one, which stays malformed: bounded like a 500.
            case JsonException:
                AnswerLost = true;
                _serverFailures++;
                break;
            case HttpRequestException or IOException or TimeoutException:
            case OperationCanceledException when timedOut || error.InnerException is TimeoutException:
                AnswerLost = true;
                break;
            default:
                return null;
        }
        return Wait(Failures++, _serverFailures, retryAfterSeconds, elapsed);
    }

    /// <summary>
    /// The larger of <c>Retry-After</c> and 0.5, 1, 2, 4, 5, 5... seconds. Null once nothing could be sent inside the
    /// budget any more: asking sooner than the server said cannot help.
    /// </summary>
    internal static TimeSpan? Wait(int earlierFailures, int serverFailures, double? retryAfterSeconds, TimeSpan elapsed)
    {
        if (serverFailures >= MaxServerFailures) return null;
        var backoff = Math.Min(5, 0.5 * Math.Pow(2, Math.Min(earlierFailures, 4)));
        var seconds = Math.Max(backoff, retryAfterSeconds ?? 0);
        return seconds < (Budget - elapsed).TotalSeconds ? TimeSpan.FromSeconds(seconds) : null;
    }

    internal static TimeSpan RequestTime(TimeSpan elapsed)
    {
        var remaining = Budget - elapsed;
        return remaining >= RequestLimit ? RequestLimit
            : remaining > TimeSpan.FromMilliseconds(1) ? remaining : TimeSpan.FromMilliseconds(1);
    }

    /// <summary>A later start (a new attempt ID, or another start with the same prepared reads) begins again.</summary>
    internal void Reset()
    {
        _serverFailures = 0;
        Failures = 0;
        AnswerLost = false;
        Spent = TimeSpan.Zero;
    }
}
