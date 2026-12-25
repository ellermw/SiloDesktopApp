namespace SiloPlayer.Core.Services;

/// <summary>
/// One read per picture for the cards that share it, such as a season's poster behind every missing episode.
/// A failed read is kept for a short time too: <see cref="ImageService"/> remembers only pictures the server says do
/// not exist, so without this every card scrolled into view would ask again for one it refuses or cannot deliver.
/// A changed address, or a read its page cancelled, is asked for again at once. Used from the UI thread only.
/// </summary>
public sealed class SharedArtworkReads<T>(TimeProvider? clock = null) where T : struct
{
    /// <summary>As long as <see cref="ImageService"/> remembers a missing picture.</summary>
    public static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(30);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Dictionary<string, Entry> _reads = new(StringComparer.Ordinal);

    private sealed class Entry(Uri address)
    {
        public Uri Address { get; } = address;
        public Task<T?> Read { get; set; } = null!;
        public long? FailedAt { get; set; }
    }

    /// <summary>The picture's current read, or a new one. <paramref name="read"/> answers null when there is no picture.</summary>
    public Task<T?> Get(string id, Uri address, Func<Task<T?>> read)
    {
        if (_reads.TryGetValue(id, out var held) && held.Address == address && !held.Read.IsCanceled
            && (held.FailedAt is not { } failedAt || _clock.GetElapsedTime(failedAt) < RetryAfter)) return held.Read;
        var entry = _reads[id] = new Entry(address);
        return entry.Read = ReadAsync(entry, read);
    }

    public void Clear() => _reads.Clear();

    private async Task<T?> ReadAsync(Entry entry, Func<Task<T?>> read)
    {
        try
        {
            var picture = await read();
            if (picture == null) entry.FailedAt = _clock.GetTimestamp();
            return picture;
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            entry.FailedAt = _clock.GetTimestamp();
            throw;
        }
    }
}
