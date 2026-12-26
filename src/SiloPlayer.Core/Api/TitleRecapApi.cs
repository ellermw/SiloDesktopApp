using System.Runtime.CompilerServices;
using SiloPlayer.Core.Models.Catalog;

namespace SiloPlayer.Core.Api;

/// <summary>The last answer a title page had, shown at once when the page is opened again.</summary>
public sealed record TitleRecapMemory(TitleRecapRead Read, TitleRecapPlayEpisode? Episode);

/// <summary>
/// The requests behind "Catch Me Up" on a title page (official #6930, #6941). A title page opens no playback
/// attempt, so nothing here names an attempt or a position: the server takes the profile's resume point.
/// Every request is bound to the account and profile it was started for.
/// </summary>
public sealed class TitleRecapApi
{
    private const string CapabilityPath = "/api/v2/capabilities/watch-companion";
    private static readonly TimeSpan CapabilityLifetime = TimeSpan.FromSeconds(60);
    private const int Retries = 2;
    private const int Remembered = 64;
    private static readonly ConditionalWeakTable<SiloApiClient, TitleRecapApi> Instances = new();

    private readonly SiloApiClient _client;
    private readonly Func<DateTimeOffset> _now;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly object _gate = new();
    private readonly Dictionary<(ApiRequestContext, string), TitleRecapMemory> _memory = [];
    private (ApiRequestContext Context, TitleRecapCapability Value, string? ETag, DateTimeOffset At)? _capability;
    private (ApiRequestContext Context, Task<TitleRecapCapability> Read)? _pending;

    public TitleRecapApi(SiloApiClient client, Func<DateTimeOffset>? now = null, Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _client = client;
        _now = now ?? (() => DateTimeOffset.UtcNow);
        _delay = delay ?? Task.Delay;
    }

    /// <summary>One instance for each client, so the capability is read once for every title page.</summary>
    public static TitleRecapApi For(SiloApiClient client) => Instances.GetValue(client, static value => new TitleRecapApi(value));

    /// <summary>The capability last read for this profile, however old; null before the first answer.</summary>
    public TitleRecapCapability? PeekCapability(ApiRequestContext context)
    {
        lock (_gate) return _capability is { } held && held.Context == context ? held.Value : null;
    }

    /// <summary>
    /// The capability, kept 60 seconds and then asked for again with its ETag. Callers share one read in
    /// flight. A server without the route (404, 405 or 501) has no recaps, which is not an error.
    /// </summary>
    public Task<TitleRecapCapability> GetCapabilityAsync(ApiRequestContext context, CancellationToken ct = default)
    {
        Task<TitleRecapCapability> read;
        lock (_gate)
        {
            if (_capability is { } held && held.Context == context && _now() - held.At < CapabilityLifetime)
                return Task.FromResult(held.Value);
            if (_pending is { } pending && pending.Context == context && !pending.Read.IsCompleted) read = pending.Read;
            else
            {
                read = ReadCapabilityAsync(context, _capability is { } old && old.Context == context ? (old.Value, old.ETag) : null);
                _pending = (context, read);
            }
        }
        return read.WaitAsync(ct);
    }

    private async Task<TitleRecapCapability> ReadCapabilityAsync(ApiRequestContext context, (TitleRecapCapability Value, string? ETag)? held)
    {
        TitleRecapCapability value;
        string? etag = null;
        try
        {
            var read = await _client.GetConditionalAsync<TitleRecapCapability>(context, CapabilityPath, held?.ETag).ConfigureAwait(false);
            value = read.NotModified && held is { } kept ? kept.Value : read.Value ?? new TitleRecapCapability();
            etag = read.ETag;
        }
        catch (ApiException error) when (error.StatusCode is 404 or 405 or 501)
        {
            value = new TitleRecapCapability();
        }
        lock (_gate) _capability = (context, value, etag, _now());
        return value;
    }

    /// <summary>Where the recaps of what Play would start stand. It is a read: the server starts nothing.</summary>
    public Task<TitleRecapRead> ReadAsync(ApiRequestContext context, string contentId, int? fileId, bool openLastSeason,
        bool original, string language, CancellationToken ct = default)
    {
        var path = $"/api/v2/watch/{Uri.EscapeDataString(contentId)}/companion?title_page=true&app_language={Uri.EscapeDataString(language)}";
        if (fileId is { } file) path += "&file_id=" + file.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (openLastSeason) path += "&open=last_season";
        if (original) path += "&original=true";
        return _client.SendRequestAsync<TitleRecapRead>(context, HttpMethod.Get, path, null, ct);
    }

    /// <summary>The episodes "Previously on" covers, each with what the server noted in it.</summary>
    public Task<TitleRecapEarlier> ReadRecappedAsync(ApiRequestContext context, string contentId, string fileId, bool original,
        string language, CancellationToken ct = default)
    {
        var path = $"/api/v2/watch/{Uri.EscapeDataString(contentId)}/companion/earlier?file_id={Uri.EscapeDataString(fileId)}"
            + $"&recapped=true&app_language={Uri.EscapeDataString(language)}";
        if (original) path += "&original=true";
        return _client.SendRequestAsync<TitleRecapEarlier>(context, HttpMethod.Get, path, null, ct);
    }

    /// <summary>
    /// Asks for a recap, or for the translation of a stored one. A busy server or a lost connection is sent
    /// again at most twice, after the server's Retry-After, and never after the profile changed.
    /// </summary>
    public async Task<TitleRecapSection> RequestAsync(ApiRequestContext context, string contentId, string kind, string? fileId,
        string? episodeId, string language, CancellationToken ct = default)
    {
        var body = new Dictionary<string, object?> { ["kind"] = kind, ["app_language"] = language };
        if (fileId != null) body["file_id"] = fileId;
        if (episodeId != null) body["episode_id"] = episodeId;
        var path = $"/api/v2/watch/{Uri.EscapeDataString(contentId)}/companion/recaps";
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await _client.SendRequestAsync<TitleRecapSection>(context, HttpMethod.Post, path, body, ct).ConfigureAwait(false);
            }
            catch (Exception error) when (attempt < Retries && !ct.IsCancellationRequested && TvProblems.IsTransient(error))
            {
                var wait = TimeSpan.FromSeconds(Math.Max(1 << attempt, (error as ApiException)?.RetryAfterSeconds ?? 0));
                await _delay(wait, ct).ConfigureAwait(false);
                if (!_client.IsCurrentContext(context)) throw;
            }
        }
    }

    public TitleRecapMemory? Recall(ApiRequestContext context, string contentId)
    {
        lock (_gate) return _memory.GetValueOrDefault((context, contentId));
    }

    public void Remember(ApiRequestContext context, string contentId, TitleRecapMemory? memory)
    {
        lock (_gate)
        {
            if (memory == null) { _memory.Remove((context, contentId)); return; }
            if (_memory.Count >= Remembered && !_memory.ContainsKey((context, contentId))) _memory.Clear();
            _memory[(context, contentId)] = memory;
        }
    }
}
