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

    internal bool IsCurrent(ApiIdentityContext owner, long access)
        => api.IsCurrentIdentityContext(owner) && api.AccessGeneration == access;

    /// <summary>The page at <paramref name="cursor"/> (null is the first).</summary>
    public Task<TasteSeedItemsPage> ReadAsync(ApiIdentityContext owner, string? cursor)
        => ReadAsync(owner, api.AccessGeneration, cursor);

    internal Task<TasteSeedItemsPage> ReadAsync(ApiIdentityContext owner, long access, string? cursor)
    {
        lock (_gate)
        {
            var key = (owner, access, api.LanguageGeneration);
            var now = Clock.GetUtcNow();
            if (!IsCurrent(owner, access)) return Task.FromCanceled<TasteSeedItemsPage>(new CancellationToken(canceled: true));
            if (_key != key || now - _readAt >= Lifetime)
            {
                _pages.Clear();
                _key = key;
                _readAt = now;
            }
            if (_pages.TryGetValue(cursor ?? "", out var held) && !held.IsFaulted && !held.IsCanceled) return held;
            var read = FetchAsync(owner, access, cursor);
            // A prefetch may have no reader left when its request fails.
            _ = read.ContinueWith(static failed => _ = failed.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            return _pages[cursor ?? ""] = read;
        }
    }

    private async Task<TasteSeedItemsPage> FetchAsync(ApiIdentityContext owner, long access, string? cursor)
    {
        var page = await api.GetTasteSeedPageAsync(owner, cursor == null ? FirstPageSize : NextPageSize, cursor);
        if (!IsCurrent(owner, access)) throw new OperationCanceledException("The picker access changed.");
        return page;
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
