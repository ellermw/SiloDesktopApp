using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace SiloPlayer.Core.Services;

public class ImageService : IDisposable
{
    private const int MaxArtworkKeys = 4096;
    private readonly object _artworkKeyGate = new();
    private readonly Dictionary<(string ContentId, string ImageType, string Url, string? ServerBaseUrl), (string Key, string FileName)> _artworkKeys = new();
    private bool _artworkKeysDisposed;
    private readonly long _maxMemoryBytes;
    private readonly ArtworkDiskCache _diskCache;
    private readonly int _maxNegativeCacheEntries;
    private readonly long _maxImageBytes;
    private readonly TimeSpan _downloadTimeout;
    private readonly object _memoryGate = new();
    private readonly Dictionary<string, LinkedListNode<(string Key, byte[] Bytes)>> _memoryCache = new();
    private readonly LinkedList<(string Key, byte[] Bytes)> _evictionOrder = new();
    private bool _memoryDisposed;
    private long _currentMemoryBytes;
    private readonly SemaphoreSlim _downloadLock = new(16);
    private readonly ConcurrentDictionary<string, InflightDownload> _inflightDownloads = new();
    private readonly ConcurrentDictionary<string, long> _negativeCache = new();
    private readonly HashSet<string> _missingImages = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _negativeEvictionOrder = new();
    private readonly object _negativeCacheSync = new();
    private static readonly TimeSpan NegativeCacheDuration = TimeSpan.FromSeconds(30);

    public ImageService(
        string diskCacheDir,
        long maxMemoryCacheBytes = 64 * 1024 * 1024,
        long maxDiskCacheBytes = 2L * 1024 * 1024 * 1024,
        int maxNegativeCacheEntries = 2048,
        long maxImageBytes = 64 * 1024 * 1024,
        TimeSpan? downloadTimeout = null)
        : this(diskCacheDir, TimeProvider.System, true, maxMemoryCacheBytes, maxDiskCacheBytes,
            maxNegativeCacheEntries, maxImageBytes, downloadTimeout)
    {
    }

    internal ImageService(string diskCacheDir, TimeProvider clock, bool automaticMaintenance,
        long maxMemoryCacheBytes = 64 * 1024 * 1024, long maxDiskCacheBytes = 2L * 1024 * 1024 * 1024,
        int maxNegativeCacheEntries = 2048, long maxImageBytes = 64 * 1024 * 1024, TimeSpan? downloadTimeout = null)
    {
        _maxMemoryBytes = maxMemoryCacheBytes;
        _maxNegativeCacheEntries = Math.Max(0, maxNegativeCacheEntries);
        _maxImageBytes = maxImageBytes;
        _downloadTimeout = downloadTimeout ?? TimeSpan.FromSeconds(30);
        if (_downloadTimeout <= TimeSpan.Zero || _downloadTimeout.TotalMilliseconds > uint.MaxValue - 1)
            throw new ArgumentOutOfRangeException(nameof(downloadTimeout));
        _diskCache = new ArtworkDiskCache(diskCacheDir, maxDiskCacheBytes, maxImageBytes, clock, automaticMaintenance);
    }

    internal ArtworkDiskCache DiskCache => _diskCache;

    /// <summary>A file accepted by the downloader failed native image decoding.</summary>
    public void RejectImageDecode(string contentId, string imageType, string url)
    {
        var (key, fileName) = GetArtworkKey(contentId, imageType, url);
        _diskCache.RejectDecode(fileName);
        lock (_memoryGate)
        {
            if (!_memoryCache.Remove(key, out var entry)) return;
            _evictionOrder.Remove(entry);
            _currentMemoryBytes -= entry.Value.Bytes.Length;
        }
    }

    /// <summary>Estimates readable, cache-shaped files outside the active linked cache. Does not verify ownership or change files.</summary>
    internal Task<(string TargetPath, string? ActiveDirectoryName, long CandidateBytes)?> ReviewLegacyArtworkStorageAsync()
        => Task.Run(_diskCache.ReviewLegacyStorage);

    /// <summary>Records that artwork appeared in a current Continue Watching or Next Up row.</summary>
    public void ProtectProgressArtwork(string contentId, string imageType, string? url)
    {
        if (!string.IsNullOrWhiteSpace(url) && !NativeApiRetirement.IsRetiredResource(url))
            _diskCache.Protect(GetArtworkKey(contentId, imageType, url).FileName);
    }

    public Task<byte[]?> GetImageAsync(string contentId, string imageType, string url, HttpClient http, CancellationToken ct = default)
        => GetImageAsync(contentId, imageType, url, http, null, null, ct);

    /// <summary>Reports a signed preset 404 to each waiting caller, without treating the image as missing.</summary>
    public Task<byte[]?> GetImageAsync(string contentId, string imageType, string url, HttpClient http,
        string? serverBaseUrl, Action? onPresetRejected, CancellationToken ct = default)
    {
        if (NativeApiRetirement.IsRetiredResource(url)) return Task.FromResult<byte[]?>(null);
        var (cacheKey, fileName) = GetArtworkKey(contentId, imageType, url, serverBaseUrl);

        // 1. Memory cache hit — synchronous fast path. No I/O, safe to run
        //    from any thread including the UI thread.
        if (TryGetMemoryImage(cacheKey, out var cached))
        {
            _diskCache.Touch(fileName);
            return Task.FromResult<byte[]?>(cached);
        }

        // 2/3. Disk or network path — ALL sync I/O (File.Exists, disk reads,
        //      disk writes) is done inside a Task.Run so the UI thread never
        //      blocks on the filesystem. Under contention (many downloads
        //      completing concurrently), File.Exists alone can take 50-100ms
        //      per call; times N visible cards that's a multi-second freeze.
        var use = _diskCache.BeginUse(fileName);
        return Task.Run(async () =>
        {
            using (use)
            {
                ct.ThrowIfCancellationRequested();
                using (var directory = _diskCache.OpenDirectory())
                {
                    if (directory != null && use.Ready.IsCompleted && _diskCache.TryUseFile(directory, fileName))
                    {
                        var diskBytes = await File.ReadAllBytesAsync(Path.Combine(directory.Path, fileName), ct).ConfigureAwait(false);
                        AddToMemoryCache(cacheKey, diskBytes);
                        return (byte[]?)diskBytes;
                    }
                }

                var negativeCacheKey = BuildNegativeCacheKey(cacheKey, url);
                if (IsNegativeCacheHit(negativeCacheKey))
                    return null;

                var (downloadedPath, downloadedBytes) = await GetOrStartDownloadAsync(negativeCacheKey, fileName, url, http, ct,
                    serverBaseUrl: serverBaseUrl, onPresetRejected: onPresetRejected)
                    .ConfigureAwait(false);
                if (downloadedBytes == null)
                {
                    if (downloadedPath == null || !File.Exists(downloadedPath)) return null;
                    downloadedBytes = await File.ReadAllBytesAsync(downloadedPath, ct).ConfigureAwait(false);
                }

                AddToMemoryCache(cacheKey, downloadedBytes);
                return downloadedBytes;
            }
        });
    }

    /// <summary>
    /// Distinguishes a definitive missing image from a transient null download
    /// result, including a rejected proxy document. Uses exact-URL cache identity.
    /// </summary>
    public bool IsKnownUnavailable(string contentId, string imageType, string url)
        => IsKnownUnavailable(contentId, imageType, url, null);

    public bool IsKnownUnavailable(string contentId, string imageType, string url, string? serverBaseUrl)
    {
        if (NativeApiRetirement.IsRetiredResource(url)) return true;
        var key = BuildNegativeCacheKey(GetArtworkKey(contentId, imageType, url, serverBaseUrl).Key, url);
        lock (_negativeCacheSync)
            return IsNegativeCacheHit(key) && _missingImages.Contains(key);
    }

    /// <summary>
    /// Ensures the image for the given cache key exists on disk (downloading
    /// if necessary) and returns the local path. Lets callers point
    /// <c>BitmapImage.UriSource</c> at a file:// URI, which is significantly
    /// faster than <c>SetSourceAsync</c> on a <c>MemoryStream</c> because
    /// WinUI's native decoder does the work off the UI thread without the
    /// COM interop overhead of <c>AsRandomAccessStream</c>.
    /// Returns null when download fails or disk caching is unavailable; display callers can use
    /// <see cref="GetImageDiskPathOrBytesAsync"/> instead. With <paramref name="waitForSharedDownload"/>,
    /// cancellation prevents starting a download but does not abandon an existing
    /// shared download's completion, allowing warmup callers to retain their throttle slot.
    /// </summary>
    public async Task<string?> GetImageDiskPathAsync(string contentId, string imageType, string url, HttpClient http, CancellationToken ct = default, bool waitForSharedDownload = false)
    {
        var result = await GetImageSourceAsync(contentId, imageType, url, http, ct, waitForSharedDownload, allowMemory: false)
            .ConfigureAwait(false);
        return result.Path;
    }

    /// <summary>Prefers a local file for display, or returns artwork bytes when the disk cache is unavailable.</summary>
    public Task<(string? Path, byte[]? Bytes)> GetImageDiskPathOrBytesAsync(string contentId, string imageType, string url,
        HttpClient http, CancellationToken ct = default, bool waitForSharedDownload = false)
        => GetImageSourceAsync(contentId, imageType, url, http, ct, waitForSharedDownload, allowMemory: true);

    private Task<(string? Path, byte[]? Bytes)> GetImageSourceAsync(string contentId, string imageType, string url,
        HttpClient http, CancellationToken ct, bool waitForSharedDownload, bool allowMemory)
    {
        if (NativeApiRetirement.IsRetiredResource(url)) return Task.FromResult<(string?, byte[]?)>(default);
        var (cacheKey, fileName) = GetArtworkKey(contentId, imageType, url);

        // All sync I/O (File.Exists) goes on the thread pool so the UI thread
        // never blocks on disk ops. Fast-path: if download is already inflight,
        // reuse its Task.
        var use = _diskCache.BeginUse(fileName);
        return Task.Run<(string? Path, byte[]? Bytes)>(async () =>
        {
            using (use)
            {
                ct.ThrowIfCancellationRequested();
                using (var directory = _diskCache.OpenDirectory())
                {
                    if (directory == null)
                    {
                        if (!allowMemory) return default;
                        if (TryGetMemoryImage(cacheKey, out var cached)) return (null, cached);
                    }
                    else if (use.Ready.IsCompleted && _diskCache.TryUseFile(directory, fileName))
                        return (Path.Combine(directory.Path, fileName), null);
                }

                var negativeCacheKey = BuildNegativeCacheKey(cacheKey, url);
                if (IsNegativeCacheHit(negativeCacheKey))
                    return default;

                ct.ThrowIfCancellationRequested();
                var result = await GetOrStartDownloadAsync(negativeCacheKey, fileName, url, http, ct, waitForSharedDownload)
                    .ConfigureAwait(false);
                if (!allowMemory) return (result.Path, null);
                if (result.Bytes != null) AddToMemoryCache(cacheKey, result.Bytes);
                return result;
            }
        });
    }

    /// <summary>
    /// One shared download per exact URL. <see cref="Waiters"/> counts the callers still waiting for it;
    /// the state is guarded by a lock on the instance.
    /// </summary>
    private sealed class InflightDownload(string key)
    {
        public readonly string Key = key;
        public bool PresetRejected;
        public Task<(string? Path, byte[]? Bytes)>? Completion;
        public CancellationTokenSource? SlotWait;
        public int Waiters;
        public bool SlotHeld;
        // Abandoned or finished: later callers start their own download.
        public bool Closed;
    }

    private async Task<(string? Path, byte[]? Bytes)> GetOrStartDownloadAsync(
        string negativeCacheKey,
        string fileName,
        string url,
        HttpClient http,
        CancellationToken ct,
        bool waitForSharedDownload = false,
        string? serverBaseUrl = null,
        Action? onPresetRejected = null)
    {
        var download = JoinInflightDownload(negativeCacheKey, fileName, url, http, serverBaseUrl);
        try
        {
            var result = await (waitForSharedDownload ? download.Completion! : download.Completion!.WaitAsync(ct)).ConfigureAwait(false);
            if (download.PresetRejected) onPresetRejected?.Invoke();
            return result;
        }
        finally
        {
            LeaveInflightDownload(download);
        }
    }

    private InflightDownload JoinInflightDownload(
        string negativeCacheKey,
        string fileName,
        string url,
        HttpClient http,
        string? serverBaseUrl)
    {
        // The disk identity intentionally ignores expiring signatures, but an
        // in-flight request may already be using a signature that the CDN has
        // rejected. Share only callers using the exact same URL. A refreshed
        // signature then waits on the common disk lock and either reuses the
        // old request's successful file or performs its own recovery request.
        var inflightKey = negativeCacheKey;
        while (true)
        {
            var download = _inflightDownloads.GetOrAdd(inflightKey, static key => new InflightDownload(key));
            lock (download)
            {
                if (!download.Closed)
                {
                    download.Waiters++;
                    if (download.Completion == null)
                    {
                        download.SlotWait = new CancellationTokenSource();
                        download.Completion = DownloadArtworkAsync(
                            download,
                            download.SlotWait.Token,
                            fileName,
                            url,
                            http,
                            negativeCacheKey,
                            serverBaseUrl);
                        download.Completion.ContinueWith(
                            _ => CloseInflightDownload(download),
                            CancellationToken.None,
                            TaskContinuationOptions.ExecuteSynchronously,
                            TaskScheduler.Default);
                    }
                    return download;
                }
            }

            // Closed, and its removal may not have run yet.
            RemoveInflightDownload(download);
        }
    }

    private void LeaveInflightDownload(InflightDownload download)
    {
        lock (download)
        {
            if (--download.Waiters > 0 || download.SlotHeld || download.Closed)
                return;

            // Nobody waits for it and its transfer has not started: take it out of
            // the slot queue, so posters that scrolled away do not hold back the
            // ones now on screen. A transfer that holds a slot runs to its deadline.
            download.Closed = true;
            RemoveInflightDownload(download);
            download.SlotWait!.Cancel();
            download.SlotWait.Dispose();
        }
    }

    private void CloseInflightDownload(InflightDownload download)
    {
        bool abandoned;
        lock (download)
        {
            abandoned = download.Closed;
            download.Closed = true;
        }

        // An abandoned download's slot wait is cancelled and disposed by the caller that left it.
        if (abandoned)
            return;
        RemoveInflightDownload(download);
        download.SlotWait!.Dispose();
    }

    private void RemoveInflightDownload(InflightDownload download)
    {
        ((ICollection<KeyValuePair<string, InflightDownload>>)_inflightDownloads)
            .Remove(new KeyValuePair<string, InflightDownload>(download.Key, download));
    }

    private async Task<(string? Path, byte[]? Bytes)> DownloadArtworkAsync(
        InflightDownload download,
        CancellationToken slotWait,
        string fileName,
        string url,
        HttpClient http,
        string negativeCacheKey,
        string? serverBaseUrl)
    {
        // The slot wait has no deadline: a download queued behind a full poster grid or a slow server must still run while a
        // caller waits for it, so the deadline bounds only the transfer and starts once the slot is held. The wait ends early
        // only when every caller has left (LeaveInflightDownload); one caller's cancellation abandons its own wait, not this
        // shared download.
        try
        {
            await _downloadLock.WaitAsync(slotWait).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (slotWait.IsCancellationRequested)
        {
            return default;
        }
        using var deadline = new CancellationTokenSource(_downloadTimeout);
        var ct = deadline.Token;
        using var diskUse = _diskCache.BeginUse(fileName);
        try
        {
            lock (download)
            {
                // Abandoned as the slot was granted.
                if (download.Closed)
                    return default;
                download.SlotHeld = true;
            }

            using var directory = _diskCache.OpenDirectory();
            var diskPath = directory == null ? null : Path.Combine(directory.Path, fileName);
            // Double-check after acquiring a slot; another request may have published the file.
            if (directory != null && diskUse.Ready.IsCompleted && _diskCache.TryUseFile(directory, fileName))
                return (diskPath, null);

            using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                // A rejected preset link says nothing about the availability of the picture itself.
                if (response.StatusCode == System.Net.HttpStatusCode.NotFound && Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
                    FarmAvatars.SignedPresetId(uri, serverBaseUrl) != null)
                    download.PresetRejected = true;
                else if (response.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.Gone)
                    SetNegativeCache(negativeCacheKey, missing: true);
                return default;
            }

            // A proxy or captive-portal page returned with 200 is not artwork.
            // An untyped body stays allowed; many CDNs omit the type.
            if (IsDocumentMediaType(response.Content.Headers.ContentType?.MediaType)
                || response.Content.Headers.ContentLength > _maxImageBytes)
            {
                SetNegativeCache(negativeCacheKey);
                return default;
            }

            RemoveNegativeCache(negativeCacheKey);

            var tempName = $"{fileName}.{Guid.NewGuid():N}.tmp";
            using var tempUse = directory == null ? null : _diskCache.BeginUse(tempName);
            if (tempUse != null) await tempUse.Ready.WaitAsync(ct).ConfigureAwait(false);
            await using var remoteStream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var memory = directory == null ? new MemoryStream() : null;
            using (var staged = directory?.Stage(tempName))
            {
                Stream destination = staged == null ? memory! : staged.Stream;
                // Callers read the whole file into memory; bound bodies that
                // omit or misreport their length.
                var buffer = new byte[64 * 1024];
                long length = 0;
                int read;
                while ((read = await remoteStream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    if (length + read > _maxImageBytes)
                    {
                        SetNegativeCache(negativeCacheKey);
                        return default;
                    }
                    await destination.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    length += read;
                }
                await destination.FlushAsync(ct).ConfigureAwait(false);
                destination.Position = 0;
                if (length == 0 || LooksLikeDocument(destination))
                {
                    SetNegativeCache(negativeCacheKey);
                    return default;
                }

                if (staged == null) return (null, memory!.ToArray());
                await diskUse.Ready.WaitAsync(ct).ConfigureAwait(false);
                staged.Publish(fileName);
            }
            _diskCache.RecordDownload(fileName);
            return (diskPath, null);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            return default;
        }
        finally { _downloadLock.Release(); }
    }

    private static bool IsDocumentMediaType(string? mediaType)
    {
        if (string.IsNullOrWhiteSpace(mediaType)) return false;
        mediaType = mediaType.Trim();
        // image/svg+xml is an image; text/* and JSON/XML/HTML documents are not.
        return mediaType.StartsWith("text/", StringComparison.OrdinalIgnoreCase)
            || mediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase)
            || mediaType.Equals("application/xml", StringComparison.OrdinalIgnoreCase)
            || (mediaType.StartsWith("application/", StringComparison.OrdinalIgnoreCase)
                && (mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase)
                    || mediaType.EndsWith("+xml", StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>
    /// True for an HTML page or JSON body, whatever its declared type. No image
    /// format starts with these bytes. XML is not sniffed: SVG starts the same way.
    /// </summary>
    internal static bool LooksLikeDocument(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return LooksLikeDocument(stream);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal static bool LooksLikeDocument(Stream stream)
    {
        Span<byte> head = stackalloc byte[64];
        var length = stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
        var text = head[..length];
        if (text.Length >= 3 && text[0] == 0xEF && text[1] == 0xBB && text[2] == 0xBF) text = text[3..];
        while (text.Length > 0 && text[0] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n') text = text[1..];
        if (text.Length == 0) return false;
        if (text[0] is (byte)'{' or (byte)'[') return true;
        var prefix = System.Text.Encoding.ASCII.GetString(text[..Math.Min(text.Length, 14)]).ToLowerInvariant();
        return prefix.StartsWith("<!doctype html", StringComparison.Ordinal)
            || prefix.StartsWith("<html", StringComparison.Ordinal);
    }

    private bool TryGetMemoryImage(string key, out byte[]? bytes)
    {
        lock (_memoryGate)
        {
            if (_memoryCache.TryGetValue(key, out var entry))
            {
                _evictionOrder.Remove(entry);
                _evictionOrder.AddLast(entry);
                bytes = entry.Value.Bytes;
                return true;
            }
            bytes = null;
            return false;
        }
    }

    private void AddToMemoryCache(string key, byte[] data)
    {
        if (data.Length > _maxMemoryBytes) return;

        lock (_memoryGate)
        {
            if (_memoryDisposed || _memoryCache.ContainsKey(key)) return;
            while (_currentMemoryBytes + data.Length > _maxMemoryBytes && _evictionOrder.First is { } oldest)
            {
                _evictionOrder.RemoveFirst();
                _memoryCache.Remove(oldest.Value.Key);
                _currentMemoryBytes -= oldest.Value.Bytes.Length;
            }

            _memoryCache.Add(key, _evictionOrder.AddLast((key, data)));
            _currentMemoryBytes += data.Length;
        }
    }

    private (string Key, string FileName) GetArtworkKey(string contentId, string imageType, string url, string? serverBaseUrl = null)
    {
        var identity = (contentId, imageType, url, serverBaseUrl);
        lock (_artworkKeyGate)
        {
            if (_artworkKeys.TryGetValue(identity, out var cached)) return cached;
        }

        var key = BuildCacheKey(contentId, imageType, url, serverBaseUrl);
        var result = (key, GetDiskFileName(key));
        lock (_artworkKeyGate)
        {
            if (!_artworkKeysDisposed)
            {
                if (_artworkKeys.Count >= MaxArtworkKeys) _artworkKeys.Clear();
                _artworkKeys.TryAdd(identity, result);
            }
        }
        return result;
    }

    private static string GetDiskFileName(string cacheKey)
        => $"{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(cacheKey)))[..16]}.img";

    private static string BuildCacheKey(string contentId, string imageType, string url, string? serverBaseUrl)
    {
        var normalizedUrl = NormalizeImageUrlForCache(url, serverBaseUrl);
        var urlHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalizedUrl)))[..16];
        return $"{contentId}_{imageType}_{urlHash}";
    }

    private static string BuildNegativeCacheKey(string cacheKey, string url)
    {
        var exactUrlHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url)));
        return $"{cacheKey}\u001F{exactUrlHash}";
    }

    private void SetNegativeCache(string negativeCacheKey, bool missing = false)
    {
        if (_maxNegativeCacheEntries <= 0)
            return;

        lock (_negativeCacheSync)
        {
            var nowTicks = DateTimeOffset.UtcNow.UtcTicks;
            var expiresAtTicks = nowTicks + NegativeCacheDuration.Ticks;
            if (_negativeCache.TryAdd(negativeCacheKey, expiresAtTicks))
                _negativeEvictionOrder.Enqueue(negativeCacheKey);
            else
                _negativeCache[negativeCacheKey] = expiresAtTicks;
            if (missing) _missingImages.Add(negativeCacheKey);
            else _missingImages.Remove(negativeCacheKey);

            PruneNegativeCache(nowTicks);
        }
    }

    private void PruneNegativeCache(long nowTicks)
    {
        while (_negativeEvictionOrder.TryPeek(out var candidate))
        {
            if (_negativeCache.TryGetValue(candidate, out var expiresAtTicks) && expiresAtTicks > nowTicks)
                break;

            _negativeEvictionOrder.TryDequeue(out _);
            _negativeCache.TryRemove(candidate, out _);
            _missingImages.Remove(candidate);
        }

        while (_negativeCache.Count > _maxNegativeCacheEntries &&
               _negativeEvictionOrder.TryDequeue(out var oldest))
        {
            _negativeCache.TryRemove(oldest, out _);
            _missingImages.Remove(oldest);
        }
    }

    private bool IsNegativeCacheHit(string negativeCacheKey)
    {
        lock (_negativeCacheSync)
        {
            if (!_negativeCache.TryGetValue(negativeCacheKey, out var expiresAtTicks))
                return false;

            if (expiresAtTicks > DateTimeOffset.UtcNow.UtcTicks)
                return true;

            _negativeCache.TryRemove(negativeCacheKey, out _);
            _missingImages.Remove(negativeCacheKey);
            return false;
        }
    }

    private void RemoveNegativeCache(string negativeCacheKey)
    {
        lock (_negativeCacheSync)
        {
            _negativeCache.TryRemove(negativeCacheKey, out _);
            _missingImages.Remove(negativeCacheKey);
        }
    }

    internal static string NormalizeImageUrlForCache(string url, string? serverBaseUrl = null)
    {
        // Only a server-relative catalog reference establishes the Silo route here.
        // An absolute URL on another origin can use the same path for a different protocol.
        if (url.StartsWith("/api/v2/artwork/", StringComparison.Ordinal))
        {
            var path = url.Split('#', 2)[0].Split('?', 2);
            if (path.Length == 1) return path[0];
            var fields = path[1].Split('&');
            if (!fields.Any(pair => pair.StartsWith("exp=", StringComparison.Ordinal) && long.TryParse(pair.AsSpan(4), out _)) ||
                !fields.Any(pair => pair.StartsWith("sig=", StringComparison.Ordinal) && pair.Length > 4))
                return path[0] + "?" + path[1];
            var query = string.Join('&', fields.Where(pair => !pair.StartsWith("exp=", StringComparison.Ordinal)
                && !pair.StartsWith("sig=", StringComparison.Ordinal)));
            return query.Length == 0 ? path[0] : path[0] + "?" + query;
        }
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return url.Trim();

        var builder = new UriBuilder(uri)
        {
            Fragment = "",
            // The path of a signed preset picture, and of a live channel's logo or a program's image, names its
            // content, so its expiry (and signature) are only the permission to read it: a renewed link is the same
            // picture. TV links are signed again with every read of the channels.
            Query = BuildStableQuery(uri.Query, alsoVolatile: FarmAvatars.SignedPresetId(uri, serverBaseUrl) is null
                && !Tv.TvImages.IsServed(uri.AbsolutePath) ? null : "exp")
        };

        return builder.Uri.GetComponents(
            UriComponents.SchemeAndServer | UriComponents.PathAndQuery,
            UriFormat.UriEscaped);
    }

    private static string BuildStableQuery(string query, string? alsoVolatile = null)
    {
        if (string.IsNullOrWhiteSpace(query))
            return "";

        var stablePairs = new List<(string Name, string Pair)>();
        foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separatorIndex = pair.IndexOf('=');
            var rawName = separatorIndex >= 0 ? pair[..separatorIndex] : pair;
            var name = Uri.UnescapeDataString(rawName.Replace("+", " "));
            if (IsVolatileImageQueryParameter(name) || string.Equals(name, alsoVolatile, StringComparison.Ordinal))
                continue;

            stablePairs.Add((name, pair));
        }

        stablePairs.Sort((left, right) =>
        {
            var nameCompare = StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name);
            return nameCompare != 0
                ? nameCompare
                : StringComparer.Ordinal.Compare(left.Pair, right.Pair);
        });

        return string.Join('&', stablePairs.Select(pair => pair.Pair));
    }

    private static bool IsVolatileImageQueryParameter(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return true;

        return name.StartsWith("X-Amz-", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("X-Goog-", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("Signature", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("Expires", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("AWSAccessKeyId", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("Key-Pair-Id", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("Policy", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("token", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("access_token", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("authorization", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("jwt", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("sig", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("se", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("sp", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("spr", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("sr", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("sv", StringComparison.OrdinalIgnoreCase);
    }

    public void Dispose()
    {
        lock (_artworkKeyGate)
        {
            _artworkKeysDisposed = true;
            _artworkKeys.Clear();
        }
        _diskCache.Dispose();
        lock (_memoryGate)
        {
            _memoryDisposed = true;
            _memoryCache.Clear();
            _evictionOrder.Clear();
            _currentMemoryBytes = 0;
        }
        lock (_negativeCacheSync)
        {
            _negativeCache.Clear();
            _missingImages.Clear();
            while (_negativeEvictionOrder.TryDequeue(out _)) { }
        }
    }
}
