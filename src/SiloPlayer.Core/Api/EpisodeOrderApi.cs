using System.Net.Http.Headers;
using System.Text.Json;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Models.MediaMaintenance;

namespace SiloPlayer.Core.Api;

/// <summary>Series episode orders and arrangements for administrators and metadata curators.</summary>
public sealed class EpisodeOrderApi(SiloApiClient client, MediaMaintenanceApi maintenance)
{
    private const string OrderRoute = "/episode-order";
    private const string SeasonsRoute = "/custom-seasons";
    private const double MinPollSeconds = 1.5;
    private static readonly TimeSpan CustomSeasonsTimeout = TimeSpan.FromSeconds(60);
    private readonly TimeSpan _renumberWaitTimeout = TimeSpan.FromMinutes(2);

    internal EpisodeOrderApi(SiloApiClient client, MediaMaintenanceApi maintenance, TimeSpan renumberWaitTimeout)
        : this(client, maintenance)
    {
        _renumberWaitTimeout = renumberWaitTimeout;
    }

    /// <summary>
    /// Null means unsupported. A server that reports support can still refuse this series.
    /// Use withOrders=false when only the saved choice and inheritance are needed.
    /// </summary>
    public async Task<ApiResponse<AdminEpisodeOrder>?> GetEpisodeOrderAsync(
        ApiRequestContext owner, string seriesId, bool withOrders, CancellationToken ct = default)
    {
        if (!await CanUseEpisodeOrderingAsync(owner, ct).ConfigureAwait(false)) return null;
        return await ReadEpisodeOrderAsync(owner, ItemPath(seriesId), withOrders, ct).ConfigureAwait(false);
    }

    /// <summary>Null means unsupported. Pass a base choice to start over from that order.</summary>
    public async Task<ApiResponse<AdminCustomSeasons>?> GetCustomSeasonsAsync(
        ApiRequestContext owner, string seriesId, EpisodeOrderChoice? startFrom = null, CancellationToken ct = default)
    {
        if (!await CanUseEpisodeOrderingAsync(owner, ct).ConfigureAwait(false)) return null;
        return await ReadCustomSeasonsAsync(owner, ItemPath(seriesId), startFrom, ct).ConfigureAwait(false);
    }

    /// <summary>Null means unsupported. Image format and size refusals come from the server.</summary>
    public async Task<CustomSeasonPosterUploaded?> UploadCustomSeasonPosterAsync(
        ApiRequestContext owner, string seriesId, string fileName, byte[] bytes, string mediaType, CancellationToken ct = default)
    {
        if (!await CanUseEpisodeOrderingAsync(owner, ct).ConfigureAwait(false)) return null;
        using var form = new MultipartFormDataContent();
        using var image = new ByteArrayContent(bytes);
        image.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
        form.Add(image, "image", fileName);
        try
        {
            var poster = await client.SendMultipartOnceAsync<CustomSeasonPosterUploaded>(owner, HttpMethod.Post,
                ItemPath(seriesId) + SeasonsRoute + "/posters", form, ct).ConfigureAwait(false);
            RequireCurrent(owner, ct);
            return poster;
        }
        catch (ApiException error) when (IsUnsupported(error))
        {
            RequireCurrent(owner, ct);
            return null;
        }
    }

    /// <summary>
    /// Checks the library capability when visible. Curators may probe their item route if the
    /// admin-only capability read is forbidden.
    /// </summary>
    public async Task<bool> CanUseEpisodeOrderingAsync(ApiRequestContext owner, CancellationToken ct = default)
    {
        if (!Uri.TryCreate(owner.BaseUrl, UriKind.Absolute, out var origin) || origin.Scheme != Uri.UriSchemeHttps)
            throw new InvalidOperationException("Episode ordering requires an HTTPS Silo server connection.");

        try
        {
            var capability = await client.SendRequestAsync<JsonElement>(owner, HttpMethod.Get,
                "/api/v2/libraries/capabilities", null, ct).ConfigureAwait(false);
            RequireCurrent(owner, ct);
            return capability.ValueKind == JsonValueKind.Object &&
                capability.TryGetProperty("episode_ordering", out var supported) && supported.ValueKind == JsonValueKind.True;
        }
        catch (ApiException error) when (IsUnsupported(error) || error.StatusCode == 403)
        {
            RequireCurrent(owner, ct);
            return error.StatusCode == 403;
        }
    }

    /// <summary>Reuses the observed ETag. onSaved runs once after acceptance and before job polling.</summary>
    public Task<EpisodeOrderSaveResult> SaveEpisodeOrderAndWaitAsync(
        ApiRequestContext owner, string seriesId, string etag, EpisodeOrderChoice choice,
        Action<EpisodeOrderJobReceipt>? onSaved = null, CancellationToken ct = default)
        => SaveAndWaitAsync(owner, ItemPath(seriesId), OrderRoute, etag, choice, choice, null, onSaved, ct);

    public Task<EpisodeOrderSaveResult> SaveCustomSeasonsAndWaitAsync(
        ApiRequestContext owner, string seriesId, string etag, CustomSeasonsSave arrangement,
        Action<EpisodeOrderJobReceipt>? onSaved = null, CancellationToken ct = default)
    {
        // Capture the season and episode order sent for the later read-back.
        var save = arrangement with
        {
            Seasons = arrangement.Seasons.Select(season => season with { Episodes = season.Episodes.ToArray() }).ToArray(),
        };
        var choice = new EpisodeOrderChoice(save.Provider, save.OrderId, save.FileOrder, "custom");
        return SaveAndWaitAsync(owner, ItemPath(seriesId), SeasonsRoute, etag, save, choice, save.Seasons, onSaved, ct);
    }

    private async Task<EpisodeOrderSaveResult> SaveAndWaitAsync(
        ApiRequestContext owner, string itemPath, string route, string etag, object body, EpisodeOrderChoice choice,
        IReadOnlyList<CustomSeasonSave>? seasons, Action<EpisodeOrderJobReceipt>? onSaved, CancellationToken ct)
    {
        if (!await CanUseEpisodeOrderingAsync(owner, ct).ConfigureAwait(false))
            return new(EpisodeOrderSaveOutcome.NotSupported);

        if (!EntityTagHeaderValue.TryParse(etag, out var validator) || validator.IsWeak || validator.Tag == "*")
            throw new ArgumentException("A strong validator is required.", nameof(etag));

        var identity = client.CaptureIdentityContext();
        RequireCurrent(owner, ct);
        EpisodeOrderJobReceipt receipt;
        try
        {
            receipt = await client.PutEpisodeOrderOnceAsync(owner, itemPath + route, body, etag, ct).ConfigureAwait(false);
        }
        catch (Exception error) when (IsRequestFailure(error, ct))
        {
            var current = RequireCommittedOwner(identity, owner, ct);
            if (error is ApiException problem)
            {
                if (IsUnsupported(problem)) return new(EpisodeOrderSaveOutcome.NotSupported);
                if (problem.StatusCode == 412) return new(EpisodeOrderSaveOutcome.Conflict, problem.CurrentETag, Error: problem);
            }

            var stored = await StoredDespiteErrorAsync(current, itemPath, etag, choice, seasons, ct).ConfigureAwait(false);
            RequireCommittedOwner(identity, owner, ct);
            if (stored is not null) return new(EpisodeOrderSaveOutcome.SavedNotApplied, stored, Error: error);
            var outcome = error is ApiException { StatusCode: >= 400 and < 500 }
                ? EpisodeOrderSaveOutcome.Refused
                : EpisodeOrderSaveOutcome.SaveFailed;
            return new(outcome, Error: error);
        }

        RequireCommittedOwner(identity, owner, CancellationToken.None);
        onSaved?.Invoke(receipt);
        return await WaitForRenumberingAsync(identity, owner, receipt, ct).ConfigureAwait(false);
    }

    private async Task<EpisodeOrderSaveResult> WaitForRenumberingAsync(
        ApiIdentityContext identity, ApiRequestContext owner, EpisodeOrderJobReceipt receipt, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(_renumberWaitTimeout);
        var pollToken = budget.Token;
        var job = receipt.Job;
        var jobId = job.Id;
        var retryAfterSeconds = receipt.RetryAfterSeconds;
        while (!job.IsFinished && (job.State is "queued" or "running" or "canceling") && !string.IsNullOrWhiteSpace(jobId))
        {
            try
            {
                var pollSeconds = Math.Max(MinPollSeconds, retryAfterSeconds ?? MinPollSeconds);
                // A hint beyond the wait budget must not cause an earlier poll.
                var delay = pollSeconds >= _renumberWaitTimeout.TotalSeconds
                    ? Timeout.InfiniteTimeSpan : TimeSpan.FromSeconds(pollSeconds);
                await Task.Delay(delay, pollToken).ConfigureAwait(false);
                RequireCommittedOwner(identity, owner, pollToken);
                var read = await maintenance.GetJobAsync(identity, jobId, pollToken).ConfigureAwait(false);
                job = read.Job;
                retryAfterSeconds = read.RetryAfterSeconds;
            }
            catch (ApiException error) when (error.StatusCode is 429 or 502 or 503 or 504)
            {
                retryAfterSeconds = error.RetryAfterSeconds;
            }
            catch (Exception error) when (IsRequestFailure(error, default))
            {
                RequireCommittedOwner(identity, owner, CancellationToken.None);
                return new(EpisodeOrderSaveOutcome.RenumberUnconfirmed, Job: job, Error: error);
            }
        }

        RequireCommittedOwner(identity, owner, CancellationToken.None);
        var outcome = job.Succeeded ? EpisodeOrderSaveOutcome.Applied
            : job.IsFinished ? EpisodeOrderSaveOutcome.RenumberFailed : EpisodeOrderSaveOutcome.RenumberUnconfirmed;
        return new(outcome, Job: job);
    }

    private async Task<string?> StoredDespiteErrorAsync(
        ApiRequestContext owner, string itemPath, string sentETag, EpisodeOrderChoice sent,
        IReadOnlyList<CustomSeasonSave>? seasons, CancellationToken ct)
    {
        try
        {
            var state = await ReadEpisodeOrderAsync(owner, itemPath, withOrders: false, ct).ConfigureAwait(false);
            if (state?.ETag is not { Length: > 0 } storedETag || storedETag == sentETag || state.Body.Choice != sent)
                return null;
            if (seasons is null) return storedETag;

            var arrangement = await ReadCustomSeasonsAsync(owner, itemPath, startFrom: null, ct).ConfigureAwait(false);
            return arrangement?.ETag == storedETag && ArrangementStored(arrangement.Body, seasons) ? storedETag : null;
        }
        catch (Exception error) when (IsRequestFailure(error, ct))
        {
            return null;
        }
    }

    private static bool ArrangementStored(AdminCustomSeasons stored, IReadOnlyList<CustomSeasonSave> sent)
    {
        var wanted = new Dictionary<long, IReadOnlyList<string>>();
        foreach (var season in sent.Where(season => season.Episodes.Count > 0))
            if (!wanted.TryAdd(season.Number, season.Episodes)) return false;
        var actual = stored.Seasons.Where(season => season.Episodes.Count > 0).ToArray();
        return wanted.Count == actual.Length && actual.All(season => wanted.TryGetValue(season.Number, out var keys)
            && keys.SequenceEqual(season.Episodes.Select(episode => episode.Key), StringComparer.Ordinal));
    }

    private Task<ApiResponse<AdminEpisodeOrder>?> ReadEpisodeOrderAsync(
        ApiRequestContext owner, string itemPath, bool withOrders, CancellationToken ct)
        => ReadAsync<AdminEpisodeOrder>(owner, itemPath + OrderRoute + (withOrders ? "?orders=true" : "?orders=false"), ct);

    private async Task<ApiResponse<AdminCustomSeasons>?> ReadCustomSeasonsAsync(
        ApiRequestContext owner, string itemPath, EpisodeOrderChoice? startFrom, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(CustomSeasonsTimeout);
        var path = itemPath + SeasonsRoute;
        if (startFrom is not null)
            path += $"?start_over=true&provider={Uri.EscapeDataString(startFrom.Provider)}" +
                $"&order_id={Uri.EscapeDataString(startFrom.OrderId)}&file_order={Uri.EscapeDataString(startFrom.FileOrder)}";
        return await ReadAsync<AdminCustomSeasons>(owner, path, budget.Token).ConfigureAwait(false);
    }

    private async Task<ApiResponse<T>?> ReadAsync<T>(ApiRequestContext owner, string path, CancellationToken ct)
    {
        try { return await client.GetWithETagAsync<T>(owner, path, ct).ConfigureAwait(false); }
        catch (ApiException error) when (IsUnsupported(error))
        {
            RequireCurrent(owner, ct);
            return null;
        }
    }

    private static string ItemPath(string seriesId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(seriesId);
        return $"/api/v2/admin/items/{Uri.EscapeDataString(seriesId)}";
    }

    private static bool IsUnsupported(ApiException error) => error.StatusCode is 404 or 405;

    private static bool IsRequestFailure(Exception error, CancellationToken ct)
        => error is ApiException or HttpRequestException or JsonException or IOException or InvalidDataException
            || error is OperationCanceledException && !ct.IsCancellationRequested;

    private void RequireCurrent(ApiRequestContext owner, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!client.IsCurrentContext(owner)) throw new OperationCanceledException("Episode order owner changed.", ct);
    }

    private ApiRequestContext RequireCommittedOwner(ApiIdentityContext identity, ApiRequestContext owner, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var current = client.CaptureContext();
        if (!client.IsCurrentIdentityContext(identity) || current.AccessGeneration != owner.AccessGeneration)
            throw new OperationCanceledException("Episode order owner changed.", ct);
        return current;
    }
}
