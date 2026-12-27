using System.Net;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

public sealed class ImageServiceTests
{
    [Theory]
    [InlineData(HttpStatusCode.NotFound, true)]
    [InlineData(HttpStatusCode.Gone, true)]
    [InlineData(HttpStatusCode.ServiceUnavailable, false)]
    [InlineData(HttpStatusCode.Unauthorized, false)]
    public async Task NullArtworkDistinguishesDefinitiveAbsenceFromInterruptedReads(HttpStatusCode status, bool unavailable)
    {
        var cacheDir = CreateTempCacheDir();
        try
        {
            using var service = new ImageService(cacheDir);
            using var http = new HttpClient(new DelegateHandler((_, _) =>
                Task.FromResult(new HttpResponseMessage(status))));
            const string url = "https://cdn.example.test/backdrop.jpg?token=first";
            Assert.Null(await service.GetImageAsync("series", "backdrop", url, http));
            Assert.Equal(unavailable, service.IsKnownUnavailable("series", "backdrop", url));
            Assert.False(service.IsKnownUnavailable("series", "poster", url));
            Assert.False(service.IsKnownUnavailable("series", "backdrop", url + "-new-signature"));
        }
        finally { DeleteTempCacheDir(cacheDir); }
    }

    [Theory]
    // The path of a TV image names its content, so a link signed again is the same picture; another size or another image is not.
    [InlineData("/api/v2/tv/channel-logos/c/ab?exp=1&sig=a&w=128", "/api/v2/tv/channel-logos/c/ab?exp=2&sig=b&w=128", true)]
    [InlineData("/api/v2/tv/program-images/p/ab?exp=1&sig=a&w=640", "/api/v2/tv/program-images/p/ab?w=640&exp=2&sig=b", true)]
    [InlineData("/api/v2/tv/program-images/p/ab?exp=1&sig=a&w=640", "/api/v2/tv/program-images/p/ab?exp=2&sig=b&w=1280", false)]
    [InlineData("/api/v2/tv/channel-logos/c/ab?exp=1&sig=a&w=128", "/api/v2/tv/channel-logos/c/cd?exp=1&sig=a&w=128", false)]
    // Any other signed artwork keeps the rule it had.
    [InlineData("/api/v2/artwork/posters/a.jpg?exp=1&sig=a", "/api/v2/artwork/posters/a.jpg?exp=2&sig=b", false)]
    public void ARenewedTvImageLinkIsTheSamePicture(string first, string second, bool same)
    {
        const string server = "https://silo.invalid";
        Assert.Equal(same, ImageService.NormalizeImageUrlForCache(server + first, server) == ImageService.NormalizeImageUrlForCache(server + second, server));
    }

    [Fact]
    public async Task TvDisplayReusesOnlyRenewalsFromTheConfiguredServer()
    {
        var cacheDir = CreateTempCacheDir();
        try
        {
            const string server = "https://silo.invalid/base";
            const string logo = "/api/v2/tv/channel-logos/c/ab?";
            var requests = 0;
            using var service = new ImageService(cacheDir);
            using var http = new HttpClient(new DelegateHandler((request, _) =>
            {
                Interlocked.Increment(ref requests);
                return Task.FromResult(request.RequestUri!.Query.Contains("missing")
                    ? new HttpResponseMessage(HttpStatusCode.NotFound) : ImageResponse());
            }));
            async Task<string?> Display(string url) => (await service.GetImageDiskPathOrBytesAsync(
                "live-tv", "tv-logo", url, http, serverBaseUrl: server)).Path;
            var path = await Display(server + logo + "exp=1&sig=a&w=128");
            Assert.NotNull(path);
            Assert.Equal(path, await Display(server + logo + "w=128&exp=2&sig=b"));
            Assert.Equal(1, requests);
            Assert.NotEqual(path, await Display(server + logo + "exp=2&sig=b&w=256"));
            var external = "https://other.invalid/base" + logo;
            Assert.NotEqual(await Display(external + "exp=1&sig=a&w=128"), await Display(external + "exp=2&sig=b&w=128"));
            Assert.Equal(4, requests);
            var missing = server + logo + "exp=3&sig=missing&w=512";
            Assert.Null(await Display(missing));
            Assert.True(service.IsKnownUnavailable("live-tv", "tv-logo", missing, server));
            Assert.False(service.IsKnownUnavailable("live-tv", "tv-logo", missing + "2", server));
        }
        finally { DeleteTempCacheDir(cacheDir); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LateOldTransferCannotOverwriteTheRenewedImage(bool memoryOnly)
    {
        var cacheDir = CreateTempCacheDir();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var directory = memoryOnly ? Path.Combine(cacheDir, "not-a-directory") : cacheDir;
            if (memoryOnly) File.WriteAllText(directory, "occupied");
            using var service = new ImageService(directory, TimeProvider.System, automaticMaintenance: false);
            var requests = 0;
            using var http = new HttpClient(new DelegateHandler(async (request, ct) =>
            {
                Interlocked.Increment(ref requests);
                if (!request.RequestUri!.Query.EndsWith("old", StringComparison.Ordinal)) return ImageResponse();
                started.TrySetResult();
                await release.Task.WaitAsync(ct);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([9]) };
            }));
            const string url = "https://fixture.s3.amazonaws.com/poster?X-Amz-Signature=";
            var old = service.GetImageForDecodeAsync("movie", "poster", url + "old", http);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var fresh = await service.GetImageForDecodeAsync("movie", "poster", url + "new", http).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(fresh.FromCache);
            release.TrySetResult();
            Assert.True((await old).FromCache);
            var opened = await service.ReadForDecodeAsync(fresh, default);
            Assert.Equal(new byte[] { 1, 2, 3, 4 }, opened.Bytes);
            Assert.Equal(opened.Bytes, await service.GetImageAsync("movie", "poster", url + "new", http));
            Assert.Equal(2, requests);
        }
        finally { release.TrySetResult(); DeleteTempCacheDir(cacheDir); }
    }

    [Fact]
    public async Task ATemporaryDiskOutageDoesNotLoseTheRejectedRevision()
    {
        var cacheDir = CreateTempCacheDir();
        var offline = cacheDir + "-offline";
        try
        {
            using var service = new ImageService(cacheDir, TimeProvider.System, automaticMaintenance: false);
            const string url = "https://fixture.s3.amazonaws.com/image?X-Amz-Signature=";
            var requests = 0;
            using var http = new HttpClient(new DelegateHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent([(byte)Interlocked.Increment(ref requests)])
            })));
            var first = await service.GetImageAsync("movie", "poster", url + "old", http);
            Directory.Move(cacheDir, offline);
            var hit = await service.GetImageForDecodeAsync("movie", "poster", url + "new", http);
            Assert.True(hit.FromCache);
            Assert.Same(first, hit.Bytes);
            service.RejectImageDecode(hit);
            Directory.Move(offline, cacheDir);
            var retry = await service.GetImageForDecodeAsync("movie", "poster", url + "new", http);
            Assert.False(retry.FromCache);
            Assert.Equal(new byte[] { 2 }, (await service.ReadForDecodeAsync(retry, default)).Bytes);
        }
        finally { DeleteTempCacheDir(offline); DeleteTempCacheDir(cacheDir); }
    }

    [Fact]
    public async Task SnapshotChecksTheOpenedFileEvenWhenSizeAndWriteTimeMatch()
    {
        var cacheDir = CreateTempCacheDir();
        try
        {
            using var service = new ImageService(cacheDir, TimeProvider.System, automaticMaintenance: false, maxImageBytes: 4);
            using var http = new HttpClient(new DelegateHandler((_, _) => Task.FromResult(ImageResponse())));
            var first = await service.GetImageForDecodeAsync("movie", "poster", "https://fixture.invalid/image", http);
            var path = first.Path!;
            var written = File.GetLastWriteTimeUtc(path);
            File.Move(path, path + ".old");
            File.WriteAllBytes(path, [4, 3, 2, 1]);
            File.SetLastWriteTimeUtc(path, written);
            var replacement = await service.ReadForDecodeAsync(first, default);
            Assert.NotSame(first.DiskRevision, replacement.DiskRevision);
            Assert.Equal(new byte[] { 4, 3, 2, 1 }, replacement.Bytes);
            File.WriteAllBytes(path, [1, 2, 3, 4, 5]);
            Assert.Null((await service.ReadForDecodeAsync(first, default)).Bytes);
        }
        finally { DeleteTempCacheDir(cacheDir); }
    }

    // When the directory is unavailable OpenDirectory checks the retry clock on the lookup worker.
    private sealed class LookupClock : TimeProvider
    {
        internal int HoldNext;
        internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override DateTimeOffset GetUtcNow()
        {
            if (Interlocked.Exchange(ref HoldNext, 0) == 1)
            {
                Started.TrySetResult();
                Release.Task.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
            }
            return DateTimeOffset.UnixEpoch;
        }
    }

    [Theory]
    [InlineData(64, false)]
    [InlineData(1, false)]
    [InlineData(1, true)]
    public async Task RequestOrderSurvivesDelayedLookupAndAnUncacheableWinner(int budget, bool reject)
    {
        var cacheDir = CreateTempCacheDir();
        var clock = new LookupClock();
        var freshStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseOld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var blocked = Path.Combine(cacheDir, "blocked");
            File.WriteAllText(blocked, "occupied");
            using var service = new ImageService(blocked, clock, automaticMaintenance: false, maxMemoryCacheBytes: budget);
            using var http = new HttpClient(new DelegateHandler(async (request, ct) =>
            {
                var isNew = request.RequestUri!.Query.EndsWith("new", StringComparison.Ordinal);
                (isNew ? freshStarted : oldStarted).TrySetResult();
                await (isNew ? releaseFresh : releaseOld).Task.WaitAsync(ct);
                return isNew ? ImageResponse() : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([9]) };
            }));
            const string url = "https://fixture.s3.amazonaws.com/image?X-Amz-Signature=";
            clock.HoldNext = 1;
            var old = service.GetImageAsync("movie", "poster", url + "old", http);
            await clock.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var fresh = service.GetImageForDecodeAsync("movie", "poster", url + "new", http);
            await freshStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            clock.Release.TrySetResult();
            await oldStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            releaseFresh.TrySetResult();
            var winner = await fresh;
            Assert.Equal(new byte[] { 1, 2, 3, 4 }, winner.Bytes);
            if (reject) service.RejectImageDecode(winner);
            releaseOld.TrySetResult();
            Assert.Same(reject ? null : winner.Bytes, await old);
        }
        finally
        {
            clock.Release.TrySetResult(); releaseFresh.TrySetResult(); releaseOld.TrySetResult();
            DeleteTempCacheDir(cacheDir);
        }
    }

    [Fact]
    public async Task DelayedDecoderRejectsTheRevisionItActuallyOpened()
    {
        var cacheDir = CreateTempCacheDir();
        try
        {
            using var service = new ImageService(cacheDir, TimeProvider.System, automaticMaintenance: false);
            var requests = 0;
            using var http = new HttpClient(new DelegateHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent([(byte)Interlocked.Increment(ref requests)])
            })));
            const string url = "https://fixture.s3.amazonaws.com/poster?X-Amz-Signature=";
            Task<ImageService.ArtworkSource> Read(string signature) => service.GetImageForDecodeAsync("movie", "poster", url + signature, http);
            var lookup = await Read("old");
            var opened = await service.ReadForDecodeAsync(lookup, default);
            service.RejectImageDecode(opened);
            var replacement = await Read("new");
            Assert.Equal(new byte[] { 1 }, opened.Bytes);
            var delayed = await service.ReadForDecodeAsync(lookup, default);
            Assert.Equal(new byte[] { 2 }, delayed.Bytes);
            Assert.Same(replacement.DiskRevision, delayed.DiskRevision);
            Assert.True(delayed.FromCache);
            service.RejectImageDecode(delayed);
            Assert.False((await Read("new")).FromCache);
            Assert.Equal(3, requests);
        }
        finally { DeleteTempCacheDir(cacheDir); }
    }

    [Fact]
    public async Task GetImageDiskPathAsync_DoesNotReuseACompletedDownloadAfterItsFileIsRemoved()
    {
        var cacheDir = CreateTempCacheDir();
        try
        {
            var requestCount = 0;
            using var http = new HttpClient(new DelegateHandler((_, _) =>
            {
                Interlocked.Increment(ref requestCount);
                return Task.FromResult(ImageResponse());
            }));
            using var service = new ImageService(cacheDir);
            const string url = "https://cdn.example.test/poster.jpg?token=stable";

            var firstPath = await service.GetImageDiskPathAsync("movie-1", "poster", url, http);
            Assert.NotNull(firstPath);
            File.Delete(firstPath);

            var secondPath = await service.GetImageDiskPathAsync("movie-1", "poster", url, http);

            Assert.Equal(firstPath, secondPath);
            Assert.True(File.Exists(secondPath));
            Assert.Equal(2, Volatile.Read(ref requestCount));
        }
        finally
        {
            DeleteTempCacheDir(cacheDir);
        }
    }

    [Fact]
    public async Task RejectedNativeDecodeDoesNotMaskARenewedDownload()
    {
        var cacheDir = CreateTempCacheDir();
        try
        {
            using var service = new ImageService(cacheDir);
            var requests = 0;
            using var http = new HttpClient(new DelegateHandler((_, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent([(byte)Interlocked.Increment(ref requests)])
                })));
            const string old = "https://fixture.s3.amazonaws.com/p.jpg?X-Amz-Signature=old";
            const string fresh = "https://fixture.s3.amazonaws.com/p.jpg?X-Amz-Signature=new";
            var path = await service.GetImageDiskPathAsync("movie", "poster", old, http);
            Assert.NotNull(path);
            Assert.Equal(new byte[] { 1 }, await service.GetImageAsync("movie", "poster", old, http));
            var cached = await service.GetImageForDecodeAsync("movie", "poster", fresh, http);
            Assert.True(cached.FromCache);
            Assert.Equal(path, cached.Path);
            Assert.Equal(1, requests);
            service.RejectImageDecode(cached);
            Assert.Equal(path, await service.GetImageDiskPathAsync("movie", "poster", fresh, http));
            Assert.Equal(new byte[] { 2 }, await File.ReadAllBytesAsync(path));
            Assert.Equal(new byte[] { 2 }, await service.GetImageAsync("movie", "poster", fresh, http));
            service.RejectImageDecode(cached);
            Assert.Equal(new byte[] { 2 }, await service.GetImageAsync("movie", "poster", old, http));
            Assert.Equal(path, await service.GetImageDiskPathAsync("movie", "poster", fresh, http));
            Assert.Equal(2, requests);
        }
        finally { DeleteTempCacheDir(cacheDir); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LateDecodeFailureDoesNotRejectAReplacement(bool memoryOnly)
    {
        var cacheDir = CreateTempCacheDir();
        try
        {
            var directory = memoryOnly ? Path.Combine(cacheDir, "not-a-directory") : cacheDir;
            if (memoryOnly) File.WriteAllText(directory, "occupied");
            using var service = new ImageService(directory, TimeProvider.System, automaticMaintenance: false);
            var requests = 0;
            using var http = new HttpClient(new DelegateHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent([(byte)Interlocked.Increment(ref requests)])
            })));
            Task<ImageService.ArtworkSource> Read(string signature) => service.GetImageForDecodeAsync("movie", "poster",
                "https://fixture.s3.amazonaws.com/movie.jpg?X-Amz-Signature=" + signature, http);
            var first = await Read("old");
            var late = await Read("old");
            Assert.False(first.FromCache);
            Assert.True(late.FromCache);
            Assert.Equal(memoryOnly, first.Bytes != null);
            service.RejectImageDecode(first);
            var replacement = await Read("new");
            Assert.False(replacement.FromCache);
            service.RejectImageDecode(late);
            if (!memoryOnly) await service.DiskCache.MaintainAsync();
            var current = await Read("new");
            Assert.True(current.FromCache);
            Assert.Equal(new byte[] { 2 }, current.Bytes ?? await File.ReadAllBytesAsync(current.Path!));
            Assert.Equal(2, requests);
        }
        finally { DeleteTempCacheDir(cacheDir); }
    }

    [Fact]
    public async Task ReopenedRejectedFileIsACacheHitNotADownloadOfTheRenewedAddress()
    {
        var cacheDir = CreateTempCacheDir();
        try
        {
            const string url = "https://fixture.s3.amazonaws.com/movie.jpg?X-Amz-Signature=";
            var requests = 0;
            using var http = new HttpClient(new DelegateHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent([(byte)Interlocked.Increment(ref requests)])
            })));
            using (var original = new ImageService(cacheDir, TimeProvider.System, automaticMaintenance: false))
            {
                var first = await original.GetImageForDecodeAsync("movie", "poster", url + "old", http);
                await original.DiskCache.MaintainAsync();
                original.RejectImageDecode(first);
            }
            using var reopened = new ImageService(cacheDir, TimeProvider.System, automaticMaintenance: false);
            await reopened.DiskCache.MaintainAsync();
            var stale = await reopened.GetImageForDecodeAsync("movie", "poster", url + "new", http);
            Assert.True(stale.FromCache);
            Assert.Equal(1, requests);
            reopened.RejectImageDecode(stale);
            var fresh = await reopened.GetImageForDecodeAsync("movie", "poster", url + "new", http);
            Assert.False(fresh.FromCache);
            Assert.Equal(new byte[] { 2 }, await File.ReadAllBytesAsync(fresh.Path!));
            Assert.Equal(2, requests);
        }
        finally { DeleteTempCacheDir(cacheDir); }
    }

    [Fact]
    public async Task GetImageDiskPathAsync_ReusesPoster_WhenOnlySignedQueryChanges()
    {
        var cacheDir = CreateTempCacheDir();
        try
        {
            var requestCount = 0;
            using var service = new ImageService(cacheDir, maxMemoryCacheBytes: 1024 * 1024, maxDiskCacheBytes: 1024 * 1024);
            using var http = new HttpClient(new DelegateHandler((_, _) =>
            {
                Interlocked.Increment(ref requestCount);
                return Task.FromResult(ImageResponse());
            }));

            var firstPath = await service.GetImageDiskPathAsync(
                "movie-1",
                "poster",
                "https://fixture.s3.amazonaws.com/posters/movie-1.jpg?X-Amz-Date=20260430T000000Z&X-Amz-Expires=900&X-Amz-Signature=aaa",
                http);

            var secondPath = await service.GetImageDiskPathAsync(
                "movie-1",
                "poster",
                "https://fixture.s3.amazonaws.com/posters/movie-1.jpg?X-Amz-Date=20260430T001500Z&X-Amz-Expires=900&X-Amz-Signature=bbb",
                http);

            Assert.Equal(firstPath, secondPath);
            Assert.Equal(1, requestCount);
        }
        finally
        {
            DeleteTempCacheDir(cacheDir);
        }
    }

    [Fact]
    public async Task GetImageDiskPathAsync_RefreshesPoster_WhenStableVersionQueryChanges()
    {
        var cacheDir = CreateTempCacheDir();
        try
        {
            var requestCount = 0;
            using var service = new ImageService(cacheDir, maxMemoryCacheBytes: 1024 * 1024, maxDiskCacheBytes: 1024 * 1024);
            using var http = new HttpClient(new DelegateHandler((_, _) =>
            {
                Interlocked.Increment(ref requestCount);
                return Task.FromResult(ImageResponse());
            }));

            var firstPath = await service.GetImageDiskPathAsync(
                "movie-1",
                "poster",
                "https://fixture.s3.amazonaws.com/posters/movie-1.jpg?v=1&X-Amz-Signature=aaa",
                http);

            var secondPath = await service.GetImageDiskPathAsync(
                "movie-1",
                "poster",
                "https://fixture.s3.amazonaws.com/posters/movie-1.jpg?v=2&X-Amz-Signature=bbb",
                http);

            Assert.NotEqual(firstPath, secondPath);
            Assert.Equal(2, requestCount);
        }
        finally
        {
            DeleteTempCacheDir(cacheDir);
        }
    }

    [Fact]
    public async Task GetImageDiskPathAsync_KeepsSharedDownload_WhenFirstWaiterCancels()
    {
        var cacheDir = CreateTempCacheDir();
        try
        {
            var requestCount = 0;
            var readStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseContent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var service = new ImageService(cacheDir, maxMemoryCacheBytes: 1024 * 1024, maxDiskCacheBytes: 1024 * 1024);
            using var http = new HttpClient(new DelegateHandler((_, _) =>
            {
                Interlocked.Increment(ref requestCount);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new BlockingImageContent(readStarted, releaseContent)
                });
            }));

            using var firstWaiter = new CancellationTokenSource();
            var first = service.GetImageDiskPathAsync(
                "movie-1",
                "poster",
                "https://cdn.example.test/posters/movie-1.jpg?X-Amz-Signature=aaa",
                http,
                firstWaiter.Token);

            await readStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var second = service.GetImageDiskPathAsync(
                "movie-1",
                "poster",
                "https://cdn.example.test/posters/movie-1.jpg?X-Amz-Signature=aaa",
                http,
                CancellationToken.None);

            firstWaiter.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => first.WaitAsync(TimeSpan.FromSeconds(5)));
            releaseContent.SetResult();
            var secondPath = await second.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.True(File.Exists(secondPath));
            Assert.Equal(1, requestCount);
        }
        finally
        {
            DeleteTempCacheDir(cacheDir);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SharedDownloadDeadline_CancelsStalledTransfersAndReleasesEverySlot(bool stallBody)
    {
        var cacheDir = CreateTempCacheDir();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<string?>[] downloads = [];
        try
        {
            var requests = 0;
            using var service = new ImageService(cacheDir, downloadTimeout: TimeSpan.FromSeconds(1));
            using var http = new HttpClient(new DelegateHandler(async (request, cancellation) =>
            {
                if (request.RequestUri!.AbsolutePath == "/recovered.jpg") return ImageResponse();
                if (Interlocked.Increment(ref requests) == 16) started.TrySetResult();
                if (!stallBody) await release.Task.WaitAsync(cancellation);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new BlockingImageContent(new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), release)
                };
            })) { Timeout = Timeout.InfiniteTimeSpan };
            downloads = Enumerable.Range(0, 16).Select(index => service.GetImageDiskPathAsync(
                $"stalled-{index}", "poster", $"https://cdn.example.test/stalled-{index}.jpg", http)).ToArray();
            try
            {
                await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var paths = await Task.WhenAll(downloads).WaitAsync(TimeSpan.FromSeconds(5));
                Assert.All(paths, path => Assert.Null(path));
                Assert.Empty(Directory.GetFiles(cacheDir, "*.tmp"));
                var recovered = await service.GetImageDiskPathAsync(
                    "recovered", "poster", "https://cdn.example.test/recovered.jpg", http).WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(File.Exists(recovered));
                Assert.Equal(16, requests);
            }
            finally
            {
                release.TrySetResult();
                await Task.WhenAll(downloads).WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
        finally
        {
            DeleteTempCacheDir(cacheDir);
        }
    }

    [Fact]
    public async Task SharedDownloadDeadline_DoesNotCountTimeSpentQueuedForASlot()
    {
        var cacheDir = CreateTempCacheDir();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<string?>[] holders = [];
        try
        {
            var holding = 0;
            var deadline = TimeSpan.FromMilliseconds(250);
            using var service = new ImageService(cacheDir, downloadTimeout: deadline);
            // The sixteen holders ignore their token, so they keep their slot past the deadline until released.
            using var http = new HttpClient(new DelegateHandler(async (request, _) =>
            {
                if (request.RequestUri!.AbsolutePath == "/queued.jpg") return ImageResponse();
                if (Interlocked.Increment(ref holding) == 16) started.TrySetResult();
                await release.Task;
                return ImageResponse();
            })) { Timeout = Timeout.InfiniteTimeSpan };
            holders = Enumerable.Range(0, 16).Select(index => service.GetImageDiskPathAsync(
                $"holder-{index}", "poster", $"https://cdn.example.test/holder-{index}.jpg", http)).ToArray();
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var queued = service.GetImageDiskPathAsync("queued", "poster", "https://cdn.example.test/queued.jpg", http);
            await Task.Delay(deadline * 3); // queued for longer than the transfer deadline
            Assert.False(queued.IsCompleted);

            release.TrySetResult();
            var path = await queued.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.NotNull(path);
            Assert.True(File.Exists(path));
            Assert.False(service.IsKnownUnavailable("queued", "poster", "https://cdn.example.test/queued.jpg"));
        }
        finally
        {
            release.TrySetResult();
            try { await Task.WhenAll(holders).WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
            DeleteTempCacheDir(cacheDir);
        }
    }

    [Fact]
    public async Task QueuedDownloadsLeaveTheSlotQueue_WhenEveryCallerHasCancelled()
    {
        var cacheDir = CreateTempCacheDir();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var stalledRequests = 0;
            using var service = new ImageService(cacheDir);
            // The image host stalls: the first sixteen transfers hold every slot until it recovers.
            using var http = new HttpClient(new DelegateHandler(async (request, cancellation) =>
            {
                if (request.RequestUri!.AbsolutePath == "/fresh.jpg") return ImageResponse();
                if (Interlocked.Increment(ref stalledRequests) == 16) started.TrySetResult();
                await release.Task.WaitAsync(cancellation);
                return ImageResponse();
            })) { Timeout = Timeout.InfiniteTimeSpan };
            using var scrolledAway = new CancellationTokenSource();
            Task<string?> Card(int index) => service.GetImageDiskPathAsync(
                $"card-{index}", "poster", $"https://cdn.example.test/card-{index}.jpg", http, scrolledAway.Token);
            var cards = Enumerable.Range(0, 16).Select(index => Card(index)).ToList();
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cards.AddRange(Enumerable.Range(16, 32).Select(index => Card(index)));
            var queuedBy = DateTime.UtcNow.AddSeconds(5);
            while (InflightDownloadCount(service) < 48 && DateTime.UtcNow < queuedBy) await Task.Delay(10);
            Assert.Equal(48, InflightDownloadCount(service));

            scrolledAway.Cancel();
            foreach (var card in cards)
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => card.WaitAsync(TimeSpan.FromSeconds(5)));

            // Only the sixteen transfers that hold a slot remain; the queued downloads are gone.
            Assert.Equal(16, InflightDownloadCount(service));
            var fresh = service.GetImageDiskPathAsync("fresh", "poster", "https://cdn.example.test/fresh.jpg", http);
            release.TrySetResult(); // the host recovers

            Assert.True(File.Exists(await fresh.WaitAsync(TimeSpan.FromSeconds(5))));
            var drainedBy = DateTime.UtcNow.AddSeconds(5);
            while (InflightDownloadCount(service) > 0 && DateTime.UtcNow < drainedBy) await Task.Delay(10);
            Assert.Equal(0, InflightDownloadCount(service));
            // No abandoned poster was requested ahead of, or after, the one now on screen.
            Assert.Equal(16, Volatile.Read(ref stalledRequests));
        }
        finally
        {
            release.TrySetResult();
            DeleteTempCacheDir(cacheDir);
        }
    }

    private static int InflightDownloadCount(ImageService service)
    {
        var field = typeof(ImageService).GetField(
            "_inflightDownloads",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        return Assert.IsAssignableFrom<System.Collections.ICollection>(field?.GetValue(service)).Count;
    }

    [Fact]
    public async Task GetImageDiskPathAsync_CanceledWarmupDoesNotStartDownload()
    {
        var cacheDir = CreateTempCacheDir();
        try
        {
            var requests = 0;
            using var service = new ImageService(cacheDir);
            using var http = new HttpClient(new DelegateHandler((_, _) =>
            {
                Interlocked.Increment(ref requests);
                return Task.FromResult(ImageResponse());
            }));
            using var canceled = new CancellationTokenSource();
            canceled.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.GetImageDiskPathAsync(
                "warmup", "poster", "https://cdn.example.test/warmup.jpg", http, canceled.Token, waitForSharedDownload: true));

            Assert.Equal(0, Volatile.Read(ref requests));
        }
        finally { DeleteTempCacheDir(cacheDir); }
    }

    [Fact]
    public async Task GetImageDiskPathAsync_StartedWarmupRetainsThrottleSlotWhenCanceled()
    {
        var cacheDir = CreateTempCacheDir();
        try
        {
            var readStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseContent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var service = new ImageService(cacheDir);
            using var throttle = new AsyncWorkThrottle(1);
            using var http = new HttpClient(new DelegateHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new BlockingImageContent(readStarted, releaseContent)
            })));
            using var canceled = new CancellationTokenSource();
            var first = throttle.RunAsync(token => service.GetImageDiskPathAsync(
                "warmup", "poster", "https://cdn.example.test/warmup.jpg", http, token, waitForSharedDownload: true), canceled.Token);
            Task? queued = null;
            try
            {
                await readStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                canceled.Cancel();
                queued = throttle.RunAsync(_ => Task.CompletedTask);
                Assert.False(first.IsCompleted);
                Assert.False(queued.IsCompleted);
            }
            finally { releaseContent.TrySetResult(); }

            Assert.True(File.Exists(await first.WaitAsync(TimeSpan.FromSeconds(5))));
            await queued!.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { DeleteTempCacheDir(cacheDir); }
    }

    [Theory]
    [InlineData("https://cdn.example.test/posters/missing.jpg?X-Amz-Signature=aaa", false)]
    [InlineData("https://silo.invalid/api/v2/artwork/posters/missing.jpg?exp=1767225600&sig=abc", true)]
    public async Task GetImageDiskPathAsync_DoesNotRepeatMissingImageRequestWithinNegativeCacheWindow(string url, bool noStore)
    {
        var cacheDir = CreateTempCacheDir();
        try
        {
            var requestCount = 0;
            using var service = new ImageService(cacheDir, maxMemoryCacheBytes: 1024 * 1024, maxDiskCacheBytes: 1024 * 1024);
            using var http = new HttpClient(new DelegateHandler((_, _) =>
            {
                Interlocked.Increment(ref requestCount);
                var response = new HttpResponseMessage(HttpStatusCode.NotFound);
                if (noStore) response.Headers.CacheControl = new() { NoStore = true };
                return Task.FromResult(response);
            }));

            var firstPath = await service.GetImageDiskPathAsync("missing-movie", "poster", url, http);
            Assert.True(service.IsKnownUnavailable("missing-movie", "poster", url));
            var secondPath = await service.GetImageDiskPathAsync("missing-movie", "poster", url, http);

            Assert.Null(firstPath);
            Assert.Null(secondPath);
            Assert.Equal(1, requestCount);
        }
        finally
        {
            DeleteTempCacheDir(cacheDir);
        }
    }

    [Fact]
    public async Task GetImageDiskPathAsync_RetriesMissingImageWhenSignedUrlChanges()
    {
        var cacheDir = CreateTempCacheDir();
        try
        {
            var requestCount = 0;
            using var service = new ImageService(cacheDir, maxMemoryCacheBytes: 1024 * 1024, maxDiskCacheBytes: 1024 * 1024);
            using var http = new HttpClient(new DelegateHandler((_, _) =>
            {
                var attempt = Interlocked.Increment(ref requestCount);
                return Task.FromResult(attempt == 1
                    ? new HttpResponseMessage(HttpStatusCode.NotFound)
                    : ImageResponse());
            }));

            var firstPath = await service.GetImageDiskPathAsync(
                "movie-1",
                "poster",
                "https://fixture.s3.amazonaws.com/posters/movie-1.jpg?X-Amz-Signature=expired",
                http);
            var secondPath = await service.GetImageDiskPathAsync(
                "movie-1",
                "poster",
                "https://fixture.s3.amazonaws.com/posters/movie-1.jpg?X-Amz-Signature=fresh",
                http);

            Assert.Null(firstPath);
            Assert.True(File.Exists(secondPath));
            Assert.Equal(2, requestCount);
        }
        finally
        {
            DeleteTempCacheDir(cacheDir);
        }
    }

    [Fact]
    public async Task GetImageDiskPathAsync_FreshSignedUrlDoesNotJoinExpiredInflightFailure()
    {
        var cacheDir = CreateTempCacheDir();
        try
        {
            var requestCount = 0;
            var expiredRequestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseExpiredRequest = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var service = new ImageService(cacheDir, maxMemoryCacheBytes: 1024 * 1024, maxDiskCacheBytes: 1024 * 1024);
            using var http = new HttpClient(new DelegateHandler(async (request, ct) =>
            {
                Interlocked.Increment(ref requestCount);
                if (request.RequestUri!.Query.Contains("expired", StringComparison.Ordinal))
                {
                    expiredRequestStarted.TrySetResult();
                    await releaseExpiredRequest.Task.WaitAsync(ct);
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                }

                return ImageResponse();
            }));

            var expired = service.GetImageDiskPathAsync(
                "movie-1",
                "poster",
                "https://fixture.s3.amazonaws.com/posters/movie-1.jpg?X-Amz-Signature=expired",
                http);
            await expiredRequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var fresh = service.GetImageDiskPathAsync(
                "movie-1",
                "poster",
                "https://fixture.s3.amazonaws.com/posters/movie-1.jpg?X-Amz-Signature=fresh",
                http);
            releaseExpiredRequest.SetResult();

            Assert.Null(await expired.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(File.Exists(await fresh.WaitAsync(TimeSpan.FromSeconds(5))));
            Assert.Equal(2, requestCount);
        }
        finally
        {
            DeleteTempCacheDir(cacheDir);
        }
    }

    [Fact]
    public async Task GetImageDiskPathAsync_BoundsNegativeCacheAcrossDistinctMissingUrls()
    {
        var cacheDir = CreateTempCacheDir();
        try
        {
            var requestCount = 0;
            using var service = new ImageService(
                cacheDir,
                maxMemoryCacheBytes: 1024 * 1024,
                maxDiskCacheBytes: 1024 * 1024,
                maxNegativeCacheEntries: 2);
            using var http = new HttpClient(new DelegateHandler((_, _) =>
            {
                Interlocked.Increment(ref requestCount);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }));

            await service.GetImageDiskPathAsync("movie-1", "poster", "https://cdn.example.test/1.jpg?token=secret-1", http);
            await service.GetImageDiskPathAsync("movie-2", "poster", "https://cdn.example.test/2.jpg?token=secret-2", http);
            await service.GetImageDiskPathAsync("movie-3", "poster", "https://cdn.example.test/3.jpg?token=secret-3", http);
            await service.GetImageDiskPathAsync("movie-1", "poster", "https://cdn.example.test/1.jpg?token=secret-1", http);

            Assert.Equal(4, requestCount);
            var field = typeof(ImageService).GetField(
                "_negativeCache",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            var cache = Assert.IsType<System.Collections.Concurrent.ConcurrentDictionary<string, long>>(
                field?.GetValue(service));
            Assert.True(cache.Count <= 2);
            Assert.All(cache.Keys, key => Assert.DoesNotContain("secret-", key, StringComparison.Ordinal));
        }
        finally
        {
            DeleteTempCacheDir(cacheDir);
        }
    }

    [Theory]
    [InlineData("text/html")]
    [InlineData("application/json")]
    [InlineData("application/problem+json")]
    [InlineData("application/problem+xml")]
    [InlineData("application/rss+xml")]
    public async Task GetImageDiskPathAsync_DoesNotCacheADocumentReturnedWithSuccess(string mediaType)
    {
        var cacheDir = CreateTempCacheDir();
        try
        {
            using var service = new ImageService(cacheDir);
            using var http = new HttpClient(new DelegateHandler((_, _) =>
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<!doctype html><title>Sign in</title>") };
                response.Content.Headers.ContentType = new(mediaType);
                return Task.FromResult(response);
            }));

            var path = await service.GetImageDiskPathAsync("movie-1", "poster", "https://cdn.example.test/poster.jpg", http);

            Assert.Null(path);
            Assert.False(service.IsKnownUnavailable("movie-1", "poster", "https://cdn.example.test/poster.jpg"));
            Assert.Empty(Directory.EnumerateFiles(cacheDir));
        }
        finally
        {
            DeleteTempCacheDir(cacheDir);
        }
    }

    [Theory]
    [InlineData("image/svg+xml")]
    [InlineData("image/jpeg")]
    [InlineData("application/octet-stream")]
    [InlineData("binary/octet-stream")]
    public async Task GetImageDiskPathAsync_CachesImageAndUntypedBinaryResponses(string mediaType)
    {
        var cacheDir = CreateTempCacheDir();
        try
        {
            using var service = new ImageService(cacheDir);
            using var http = new HttpClient(new DelegateHandler((_, _) =>
            {
                var response = ImageResponse();
                response.Content.Headers.ContentType = new(mediaType);
                return Task.FromResult(response);
            }));

            var path = await service.GetImageDiskPathAsync("movie-1", "poster", "https://cdn.example.test/poster", http);

            Assert.NotNull(path);
            Assert.Equal(new byte[] { 1, 2, 3, 4 }, await File.ReadAllBytesAsync(path));
        }
        finally
        {
            DeleteTempCacheDir(cacheDir);
        }
    }

    [Theory]
    [InlineData("<!DOCTYPE html><html><body>Sign in</body></html>")]
    [InlineData("\uFEFF \r\n<html lang=\"en\">")]
    [InlineData("{\"error\":\"expired\"}")]
    [InlineData("  [1,2]")]
    public async Task GetImageDiskPathAsync_DoesNotCacheAnUntypedDocument(string body)
    {
        var cacheDir = CreateTempCacheDir();
        try
        {
            using var service = new ImageService(cacheDir);
            using var http = new HttpClient(new DelegateHandler((_, _) =>
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(System.Text.Encoding.UTF8.GetBytes(body)) };
                return Task.FromResult(response);
            }));

            var path = await service.GetImageDiskPathAsync("movie-1", "poster", "https://cdn.example.test/poster.jpg", http);

            Assert.Null(path);
            Assert.False(service.IsKnownUnavailable("movie-1", "poster", "https://cdn.example.test/poster.jpg"));
            Assert.Empty(Directory.EnumerateFiles(cacheDir));
        }
        finally
        {
            DeleteTempCacheDir(cacheDir);
        }
    }

    [Theory]
    [InlineData(false, "<!doctype html><title>Portal</title>")]
    [InlineData(false, "{\"error\":\"not found\"}")]
    [InlineData(true, "123456789")]
    public async Task CachedEntriesFromBeforeTheChecksAreReplacedOnFirstUse(bool viaBytes, string legacyBody)
    {
        var cacheDir = CreateTempCacheDir();
        try
        {
            const string url = "https://cdn.example.test/poster.jpg";
            string diskPath;
            using (var seeding = new ImageService(cacheDir))
            using (var seedHttp = new HttpClient(new DelegateHandler((_, _) => Task.FromResult(ImageResponse()))))
                diskPath = (await seeding.GetImageDiskPathAsync("movie-1", "poster", url, seedHttp))!;
            // An earlier version stored whatever the server returned.
            await File.WriteAllTextAsync(diskPath, legacyBody);

            var requests = 0;
            using var service = new ImageService(cacheDir, maxImageBytes: 8);
            using var http = new HttpClient(new DelegateHandler((_, _) =>
            {
                Interlocked.Increment(ref requests);
                return Task.FromResult(ImageResponse());
            }));

            if (viaBytes)
                Assert.Equal(new byte[] { 1, 2, 3, 4 }, await service.GetImageAsync("movie-1", "poster", url, http));
            else
                Assert.Equal(diskPath, await service.GetImageDiskPathAsync("movie-1", "poster", url, http));

            Assert.Equal(new byte[] { 1, 2, 3, 4 }, await File.ReadAllBytesAsync(diskPath));
            Assert.Equal(1, requests);
            // A checked, valid entry is reused without another request.
            Assert.Equal(diskPath, await service.GetImageDiskPathAsync("movie-1", "poster", url, http));
            Assert.Equal(1, requests);
        }
        finally
        {
            DeleteTempCacheDir(cacheDir);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GetImageAsync_RejectsBodiesOverTheImageLimit(bool declaresLength)
    {
        var cacheDir = CreateTempCacheDir();
        try
        {
            using var service = new ImageService(cacheDir, maxImageBytes: 8);
            using var http = new HttpClient(new DelegateHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = declaresLength
                    ? new ByteArrayContent(new byte[9])
                    : new StreamContent(new UnknownLengthStream(new byte[64 * 1024 * 3]))
            })));

            var bytes = await service.GetImageAsync("movie-1", "poster", "https://cdn.example.test/trailer.mkv", http);

            Assert.Null(bytes);
            Assert.False(service.IsKnownUnavailable("movie-1", "poster", "https://cdn.example.test/trailer.mkv"));
            Assert.Empty(Directory.EnumerateFiles(cacheDir));
        }
        finally
        {
            DeleteTempCacheDir(cacheDir);
        }
    }

    [Fact]
    public async Task GetImageAsync_AcceptsABodyExactlyAtTheImageLimit()
    {
        var cacheDir = CreateTempCacheDir();
        try
        {
            using var service = new ImageService(cacheDir, maxImageBytes: 8);
            using var http = new HttpClient(new DelegateHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new UnknownLengthStream(new byte[8]))
            })));

            var bytes = await service.GetImageAsync("movie-1", "poster", "https://cdn.example.test/poster.jpg", http);

            Assert.Equal(8, bytes?.Length);
        }
        finally
        {
            DeleteTempCacheDir(cacheDir);
        }
    }

    private sealed class UnknownLengthStream(byte[] data) : MemoryStream(data)
    {
        public override bool CanSeek => false;
    }

    private static string CreateTempCacheDir()
    {
        var path = Path.Combine(Path.GetTempPath(), "SiloPlayer.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteTempCacheDir(string path)
    {
        try { Directory.Delete(path, recursive: true); }
        catch { }
    }

    private static HttpResponseMessage ImageResponse()
    {
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(new byte[] { 1, 2, 3, 4 })
        };
    }

    private sealed class BlockingImageContent : HttpContent
    {
        private readonly TaskCompletionSource _readStarted;
        private readonly TaskCompletionSource _releaseContent;

        public BlockingImageContent(TaskCompletionSource readStarted, TaskCompletionSource releaseContent)
        {
            _readStarted = readStarted;
            _releaseContent = releaseContent;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => throw new NotSupportedException();

        protected override bool TryComputeLength(out long length)
        {
            length = -1;
            return false;
        }

        protected override Task<Stream> CreateContentReadStreamAsync()
            => Task.FromResult<Stream>(new BlockingImageStream(_readStarted, _releaseContent));

        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken)
            => Task.FromResult<Stream>(new BlockingImageStream(_readStarted, _releaseContent));
    }

    private sealed class BlockingImageStream : Stream
    {
        private readonly TaskCompletionSource _readStarted;
        private readonly TaskCompletionSource _releaseContent;
        private int _readCount;

        public BlockingImageStream(TaskCompletionSource readStarted, TaskCompletionSource releaseContent)
        {
            _readStarted = readStarted;
            _releaseContent = releaseContent;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count)
            => throw new NotSupportedException();

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            if (Interlocked.Exchange(ref _readCount, 1) != 0)
                return 0;

            _readStarted.TrySetResult();
            await _releaseContent.Task.WaitAsync(cancellationToken);

            var bytesToCopy = Math.Min(count, 4);
            Array.Copy(new byte[] { 1, 2, 3, 4 }, 0, buffer, offset, bytesToCopy);
            return bytesToCopy;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _readCount, 1) != 0)
                return 0;

            _readStarted.TrySetResult();
            await _releaseContent.Task.WaitAsync(cancellationToken);

            var bytes = new byte[] { 1, 2, 3, 4 };
            var bytesToCopy = Math.Min(buffer.Length, bytes.Length);
            bytes.AsSpan(0, bytesToCopy).CopyTo(buffer.Span);
            return bytesToCopy;
        }

        public override long Seek(long offset, SeekOrigin origin)
            => throw new NotSupportedException();

        public override void SetLength(long value)
            => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
            => throw new NotSupportedException();
    }

    private sealed class DelegateHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;

        public DelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        {
            _handler = handler;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => _handler(request, cancellationToken);
    }
}
