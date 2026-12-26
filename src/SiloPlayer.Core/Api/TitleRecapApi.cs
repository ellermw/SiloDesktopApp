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
    private readonly Dictionary<(ApiRequestContext, string, string), TitleRecapMemory> _memory = [];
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
    public async Task<TitleRecapRead> ReadAsync(ApiRequestContext context, string contentId, int? fileId, bool openLastSeason,
        bool original, string language, CancellationToken ct = default)
    {
        var path = $"/api/v2/watch/{Uri.EscapeDataString(contentId)}/companion?title_page=true&app_language={Uri.EscapeDataString(language)}";
        if (fileId is { } file) path += "&file_id=" + file.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (openLastSeason) path += "&open=last_season";
        if (original) path += "&original=true";
        var read = await _client.SendRequestAsync<TitleRecapRead>(context, HttpMethod.Get, path, null, ct).ConfigureAwait(false);
        foreach (var section in new[] { read.SoFar, read.Previously, read.LastSeason })
        {
            if (section == null) continue;
            var removed = CleanEvents(section.Events);
            removed += section.Bullets?.RemoveAll(bullet => bullet?.Text is not { Length: > 0 }) ?? 0;
            if (section.Bullets != null)
                foreach (var bullet in section.Bullets)
                    if (bullet.Line?.Text is not { Length: > 0 }) bullet.Line = null;
            if (removed > 0 && section.State == "ready" && section.Events is not { Count: > 0 } && section.Bullets is not { Count: > 0 })
                section.State = "failed";
        }
        return read;
    }

    // JSON nulls can occur even in lists and properties declared non-nullable.
    private static int CleanEvents(List<TitleRecapSentence>? events)
    {
        if (events == null) return 0;
        var removed = events.RemoveAll(sentence => sentence?.Text is not { Length: > 0 });
        foreach (var sentence in events)
            if (sentence.Line?.Text is not { Length: > 0 }) sentence.Line = null;
        return removed;
    }

    /// <summary>The episodes "Previously on" covers, each with what the server noted in it.</summary>
    public async Task<TitleRecapEarlier> ReadRecappedAsync(ApiRequestContext context, string contentId, string fileId, bool original,
        string language, CancellationToken ct = default)
    {
        var path = $"/api/v2/watch/{Uri.EscapeDataString(contentId)}/companion/earlier?file_id={Uri.EscapeDataString(fileId)}"
            + $"&recapped=true&app_language={Uri.EscapeDataString(language)}";
        if (original) path += "&original=true";
        var earlier = await _client.SendRequestAsync<TitleRecapEarlier>(context, HttpMethod.Get, path, null, ct).ConfigureAwait(false);
        earlier.Items?.RemoveAll(item => item?.Episode?.Id is not { Length: > 0 });
        foreach (var item in earlier.Items ?? [])
            if (CleanEvents(item.Events) > 0 && item.Events?.Count == 0) item.Events = null;
        return earlier;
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
                var seconds = (error as ApiException)?.RetryAfterSeconds ?? 0;
                if (seconds > 30) throw; // Don't retry early or leave a dialog waiting for a long backoff.
                var wait = TimeSpan.FromSeconds(Math.Max(1 << attempt, seconds));
                await _delay(wait, ct).ConfigureAwait(false);
                if (!_client.IsCurrentContext(context)) throw;
            }
        }
    }

    public TitleRecapMemory? Recall(ApiRequestContext context, string contentId, string language = "en")
    {
        lock (_gate) return _memory.GetValueOrDefault((context, contentId, language));
    }

    public void Remember(ApiRequestContext context, string contentId, TitleRecapMemory? memory, string language = "en")
    {
        lock (_gate)
        {
            var key = (context, contentId, language);
            if (memory == null) { _memory.Remove(key); return; }
            if (_memory.Count >= Remembered && !_memory.ContainsKey(key)) _memory.Clear();
            _memory[key] = memory;
        }
    }
}
