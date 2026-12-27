using SiloPlayer.Core.Api;

namespace SiloPlayer.Core.Services;

/// <summary>
/// The picker's read lineup, kept as long as the WebUI keeps it (five minutes, per profile): a second visit, or one
/// that follows a prefetch from the tour or Settings, shows its cards without another request. Readers of the same
/// page share one request. A favorite that changes, a save, an access change or another language starts over.
/// </summary>
public sealed class TasteSeedPages(RecommendationsApi api)
{
    public const int FirstPageSize = 30;
    public const int NextPageSize = 60;
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);
    private readonly object _gate = new();
    private readonly Dictionary<string, Task<TasteSeedItemsPage>> _pages = new(StringComparer.Ordinal);
    private (ApiIdentityContext Owner, long Access, long Language)? _key;
    private DateTimeOffset _readAt;

    public TimeProvider Clock { get; set; } = TimeProvider.System;

    /// <summary>The page at <paramref name="cursor"/> (null is the first).</summary>
    public Task<TasteSeedItemsPage> ReadAsync(ApiIdentityContext owner, string? cursor)
    {
        lock (_gate)
        {
            var key = (owner, api.AccessGeneration, api.LanguageGeneration);
            var now = Clock.GetUtcNow();
            if (_key != key || now - _readAt >= Lifetime)
            {
                _pages.Clear();
                _key = key;
                _readAt = now;
            }
            if (_pages.TryGetValue(cursor ?? "", out var held) && !held.IsFaulted && !held.IsCanceled) return held;
            var read = api.GetTasteSeedPageAsync(owner, cursor == null ? FirstPageSize : NextPageSize, cursor);
            // A prefetch may have no reader left when its request fails.
            _ = read.ContinueWith(static failed => _ = failed.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            return _pages[cursor ?? ""] = read;
        }
    }

    /// <summary>Reads the first page ahead of the picker.</summary>
    public void Prefetch() => _ = ReadAsync(api.CaptureIdentityContext(), null);

    public void Clear()
    {
        lock (_gate)
        {
            _pages.Clear();
            _key = null;
        }
    }
}
