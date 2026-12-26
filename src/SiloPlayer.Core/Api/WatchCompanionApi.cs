using System.Globalization;
using System.Text;
using SiloPlayer.Core.Models.Playback;

namespace SiloPlayer.Core.Api;

/// <summary>What a read of the playing file's recaps asks for.</summary>
public sealed record WatchCompanionReadRequest(string ContentId, int FileId, string AppLanguage,
    bool OpenLastSeason = false, bool Original = false, int? AtSeconds = null);

/// <summary>A recap to write, in the name of the viewer's playback attempt. <see cref="AtSeconds"/> is for "So far" only.</summary>
public sealed record WatchRecapRequest(string ContentId, int FileId, string Kind, string AttemptId, string AppLanguage, int? AtSeconds = null)
{
    public const string Previously = "previously", LastSeason = "last_season", SoFar = "so_far";
}

/// <summary>A question about the story up to <see cref="AtSeconds"/>. Printing it never shows the question.</summary>
public sealed class WatchQuestion(string contentId, int fileId, string attemptId, double atSeconds, string question)
{
    public string ContentId { get; } = contentId;
    public int FileId { get; } = fileId;
    public string AttemptId { get; } = attemptId;
    public double AtSeconds { get; } = atSeconds;
    public string Question { get; } = question;
}

/// <summary>The Watch Companion operations the player uses; a seam for tests and fixtures.</summary>
public interface IWatchCompanionApi
{
    /// <summary>The server's answer, or one in state <c>unsupported</c> when the server has no such document.</summary>
    Task<WatchCompanionCapability> GetCapabilityAsync(ApiIdentityContext owner, CancellationToken ct);
    Task<WatchDialogueLines> GetDialogueLinesAsync(ApiIdentityContext owner, string contentId, int fileId, int atSeconds, string? language, CancellationToken ct);
    /// <summary>Where the recaps stand. A read: it starts nothing on the server.</summary>
    Task<WatchCompanionSections> GetSectionsAsync(ApiIdentityContext owner, WatchCompanionReadRequest request, CancellationToken ct);
    /// <summary>Asks for a recap, or for the translation of a ready one.</summary>
    Task<WatchRecapSection> RequestRecapAsync(ApiIdentityContext owner, WatchRecapRequest request, CancellationToken ct);
    Task<WatchEarlierEpisodes> GetEarlierAsync(ApiIdentityContext owner, string contentId, int fileId, string? cursor, CancellationToken ct);
    /// <summary>Asks a question. Every accepted request is paid for, so nothing here repeats one after a lost reply.</summary>
    Task<WatchAnswer> AskAsync(ApiIdentityContext owner, WatchQuestion question, CancellationToken ct);
}

public sealed class WatchCompanionApi(SiloApiClient client) : IWatchCompanionApi
{
    public const string CapabilityPath = "/api/v2/capabilities/watch-companion";

    public async Task<WatchCompanionCapability> GetCapabilityAsync(ApiIdentityContext owner, CancellationToken ct)
    {
        try { return await client.SendIdentityBoundRequestAsync<WatchCompanionCapability>(owner, HttpMethod.Get, CapabilityPath, null, ct).ConfigureAwait(false); }
        catch (ApiException ex) when (ex.StatusCode is 404 or 405 or 501)
        {
            return new() { State = WatchCompanionCapability.UnsupportedState };
        }
    }

    public async Task<WatchDialogueLines> GetDialogueLinesAsync(ApiIdentityContext owner, string contentId, int fileId, int atSeconds,
        string? language, CancellationToken ct)
    {
        var path = new StringBuilder(Watch(contentId)).Append("/dialogue/lines?file_id=").Append(Number(fileId)).Append("&at=").Append(Number(atSeconds));
        if (!string.IsNullOrEmpty(language)) path.Append("&language=").Append(Uri.EscapeDataString(language));
        var lines = await client.SendIdentityBoundRequestAsync<WatchDialogueLines>(owner, HttpMethod.Get, path.ToString(), null, ct).ConfigureAwait(false);
        lines.Lines ??= [];
        return lines;
    }

    public async Task<WatchCompanionSections> GetSectionsAsync(ApiIdentityContext owner, WatchCompanionReadRequest request, CancellationToken ct)
    {
        var path = new StringBuilder(Watch(request.ContentId)).Append("/companion?file_id=").Append(Number(request.FileId));
        if (request.OpenLastSeason) path.Append("&open=last_season");
        if (request.AtSeconds is { } at) path.Append("&at=").Append(Number(at));
        path.Append("&app_language=").Append(Uri.EscapeDataString(request.AppLanguage));
        if (request.Original) path.Append("&original=true");
        var sections = await client.SendIdentityBoundRequestAsync<WatchCompanionSections>(owner, HttpMethod.Get, path.ToString(), null, ct).ConfigureAwait(false);
        sections.Previously ??= new();
        sections.LastSeason ??= new();
        return sections;
    }

    public Task<WatchRecapSection> RequestRecapAsync(ApiIdentityContext owner, WatchRecapRequest request, CancellationToken ct)
    {
        var body = new Dictionary<string, object?>
        {
            ["file_id"] = Number(request.FileId),
            ["kind"] = request.Kind,
            ["playback_attempt_id"] = request.AttemptId,
            ["app_language"] = request.AppLanguage,
        };
        if (request.AtSeconds is { } at) body["at_seconds"] = at;
        return client.SendIdentityBoundRequestAsync<WatchRecapSection>(owner, HttpMethod.Post, Watch(request.ContentId) + "/companion/recaps", body, ct);
    }

    public async Task<WatchEarlierEpisodes> GetEarlierAsync(ApiIdentityContext owner, string contentId, int fileId, string? cursor, CancellationToken ct)
    {
        var path = Watch(contentId) + "/companion/earlier?file_id=" + Number(fileId);
        if (!string.IsNullOrEmpty(cursor)) path += "&cursor=" + Uri.EscapeDataString(cursor);
        var page = await client.SendIdentityBoundRequestAsync<WatchEarlierEpisodes>(owner, HttpMethod.Get, path, null, ct).ConfigureAwait(false);
        page.Items ??= [];
        return page;
    }

    public async Task<WatchAnswer> AskAsync(ApiIdentityContext owner, WatchQuestion question, CancellationToken ct)
    {
        var answer = await client.SendIdentityBoundRequestAsync<WatchAnswer>(owner, HttpMethod.Post, Watch(question.ContentId) + "/companion/ask",
            new Dictionary<string, object?>
            {
                ["file_id"] = Number(question.FileId),
                ["playback_attempt_id"] = question.AttemptId,
                ["at_seconds"] = question.AtSeconds,
                ["question"] = question.Question,
            }, ct).ConfigureAwait(false);
        answer.Sources ??= [];
        answer.Coverage ??= new();
        return answer;
    }

    private static string Watch(string contentId) => "/api/v2/watch/" + Uri.EscapeDataString(contentId);
    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);
}

/// <summary>Which failures of a Watch Companion request pass by themselves, and how long to wait before the next try.</summary>
public static class WatchCompanionErrors
{
    public static bool IsTransient(Exception error) => error switch
    {
        ApiException api => api.StatusCode is 429 or >= 500,
        HttpRequestException or IOException => true,
        // The client's own timeout; a cancellation asked for by the caller is not a failure.
        OperationCanceledException { InnerException: TimeoutException } => true,
        _ => false,
    };

    /// <summary>Doubles from one second, up to thirty, or as long as the server's <c>Retry-After</c> when that is longer.</summary>
    public static TimeSpan RetryDelay(Exception error, int failures)
    {
        var seconds = Math.Min(Math.Pow(2, failures), 30);
        // A longer wait than a day is not a wait the player can outlive.
        if (error is ApiException { RetryAfterSeconds: { } after }) seconds = Math.Min(Math.Max(seconds, after), 86_400);
        return TimeSpan.FromSeconds(seconds);
    }
}
