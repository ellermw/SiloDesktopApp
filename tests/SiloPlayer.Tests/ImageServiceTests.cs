using System.Net;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

public sealed class ImageServiceTests
{
    [Theory]
    [InlineData("poster", "http://silo.invalid:8096")]
    [InlineData("backdrop", "https://silo.invalid")]
    public async Task RootRelativeArtworkLoadsFromTheActiveServer(string kind, string server)
    {
        var cacheDir = CreateTempCacheDir();
        try
        {
            var requests = new List<string>();
            using var http = new HttpClient(new DelegateHandler((request, _) =>
            {
                requests.Add(request.RequestUri!.OriginalString);
                return Task.FromResult(ImageResponse());
            }));
            var client = new SiloApiClient(http);
            using var service = new ImageService(cacheDir, resolveServerUrl: client.ResolveServerUrl);
            client.SetBaseUrl(server);
            var path = $"/api/v2/artwork/{kind}s/a.jpg?exp=1&sig=a%2Fb%2Bc";
            if (kind == "poster")
            {
                var source = await service.GetImageDiskPathOrBytesAsync("movie", kind, path, http);
                Assert.True(File.Exists(source.Path) || source.Bytes is { Length: > 0 });
            }
            else
                Assert.NotNull(await service.GetImageAsync("movie", kind, path, http));

            Assert.Equal(server + path, Assert.Single(requests));
            Assert.NotNull(await service.GetImageDiskPathAsync("movie", kind, server + path, http));
            Assert.Single(requests);

            client.SetBaseUrl("https://second.invalid");
            Assert.NotNull(await service.GetImageAsync("movie", kind, path, http));
            Assert.Equal(new[] { server + path, "https://second.invalid" + path }, requests);
        }
        finally { DeleteTempCacheDir(cacheDir); }
    }

    [Fact]
    public async Task RelativeArtworkKeepsDeploymentPrefixAndIsolatesCachesOnOneHost()
    {
        var cacheDir = CreateTempCacheDir();
        try
        {
            const string host = "https://silo.invalid";
            const string poster = "/api/v2/artwork/posters/a.jpg?exp=1&sig=a%2Fb";
            const string renewed = "/api/v2/artwork/posters/a.jpg?exp=2&sig=b";
            const string missing = "/api/v2/artwork/backdrops/missing.jpg?exp=1&sig=c";
            var requests = new List<string>();
            using var http = new HttpClient(new DelegateHandler((request, _) =>
            {
                requests.Add(request.RequestUri!.OriginalString);
                return Task.FromResult(request.RequestUri.AbsolutePath.EndsWith("/missing.jpg", StringComparison.Ordinal)
                    ? new HttpResponseMessage(HttpStatusCode.NotFound) : ImageResponse());
            }));
            var client = new SiloApiClient(http);
            using var service = new ImageService(cacheDir, resolveServerUrl: client.ResolveServerUrl);
            foreach (var prefix in new[] { "/one", "/two" })
            {
                client.SetBaseUrl(host + prefix);
                Assert.Equal(host + "/static/logo.png", service.ArtworkAddress("/static/logo.png"));
                Assert.Equal(host + prefix + poster, service.ArtworkAddress(prefix + poster));
                Assert.NotNull(await service.GetImageAsync("movie", "poster", poster, http));
                Assert.NotNull(await service.GetImageAsync("movie", "poster", renewed, http));
                Assert.True(LibraryPosterBinding.HasSameArtworkUrl(prefix + poster, prefix + renewed));
                Assert.False(service.IsKnownUnavailable("movie", "backdrop", missing));
                Assert.Null(await service.GetImageAsync("movie", "backdrop", missing, http));
                Assert.True(service.IsKnownUnavailable("movie", "backdrop", missing));
            }
            Assert.Equal(new[] { host + "/one" + poster, host + "/one" + missing,
                host + "/two" + poster, host + "/two" + missing }, requests);
        }
        finally { DeleteTempCacheDir(cacheDir); }
    }

    [Fact]
    public async Task MissingRelativeArtworkIsScopedToItsServerAndExactLink()
    {
        var cacheDir = CreateTempCacheDir();
        try
        {
            const string path = "/api/v2/artwork/posters/a.jpg?sig=old";
            var requests = new List<string>();
            using var http = new HttpClient(new DelegateHandler((request, _) =>
            {
                requests.Add(request.RequestUri!.OriginalString);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }));
            var client = new SiloApiClient(http);
            using var service = new ImageService(cacheDir, resolveServerUrl: client.ResolveServerUrl);
            Assert.Null(await service.GetImageAsync("movie", "poster", path, http));
            Assert.False(service.IsKnownUnavailable("movie", "poster", path));
            client.SetBaseUrl("https://first.invalid");
            Assert.Null(await service.GetImageAsync("movie", "poster", path, http));
            Assert.True(service.IsKnownUnavailable("movie", "poster", path));
            Assert.True(service.IsKnownUnavailable("movie", "poster", client.BaseUrl + path));
            Assert.False(service.IsKnownUnavailable("movie", "poster", path + "2"));
            client.SetBaseUrl("https://second.invalid");
            Assert.False(service.IsKnownUnavailable("movie", "poster", path));
            Assert.Null(await service.GetImageDiskPathAsync("movie", "poster", path, http));
            Assert.Equal(new[] { "https://first.invalid" + path, "https://second.invalid" + path }, requests);
        }
        finally { DeleteTempCacheDir(cacheDir); }
    }

    [Fact]
    public async Task SignedAbsoluteArtworkBypassesResolutionAndInvalidPathsNeverDownload()
    {
        var cacheDir = CreateTempCacheDir();
        try
        {
            const string signed = "https://cdn.invalid/p%20a.jpg?sig=x%2By%2Fz%3D&v=3";
            var requests = new List<string>();
            using var http = new HttpClient(new DelegateHandler((request, _) =>
            {
                requests.Add(request.RequestUri!.OriginalString);
                return Task.FromResult(ImageResponse());
            }));
            var client = new SiloApiClient(http);
            client.SetBaseUrl("https://silo.invalid");
            using var service = new ImageService(cacheDir, resolveServerUrl: client.ResolveServerUrl);
            foreach (var path in new[] { "//other.invalid/a", @"/\other.invalid/a", "/api/v1/old" })
                Assert.Null(await service.GetImageAsync("movie", "poster", path, http));
            Assert.NotNull(await service.GetImageAsync("movie", "poster", signed, http));
            Assert.Equal(signed, Assert.Single(requests));
        }
        finally { DeleteTempCacheDir(cacheDir); }
    }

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
    [InlineData("/api/v2/artwork/posters/a.jpg?exp=1&sig=a", "/api/v2/artwork/posters/a.jpg?exp=2&sig=b", true)]
    [InlineData("/api/v2/artwork/posters/a.jpg?exp=1&sig=a&v=1", "/api/v2/artwork/posters/a.jpg?exp=2&sig=b&v=2", false)]
    [InlineData("/posters/a.jpg?exp=1&sig=a", "/posters/a.jpg?exp=2&sig=b", false)]
    public void ARenewedImageLinkIsTheSamePicture(string first, string second, bool same)
    {
        const string server = "https://silo.invalid";
        Assert.Equal(same, ImageService.NormalizeImageUrlForCache(server + first, server) == ImageService.NormalizeImageUrlForCache(server + second, server));
    }

    [Fact]
    public void RootRelativeArtworkKeepsItsIdentityAcrossRenewals()
    {
        const string path = "/api/v2/artwork/posters/a.jpg";
        Assert.True(LibraryPosterBinding.HasSameArtworkUrl(path + "?exp=1&sig=a", path + "?exp=2&sig=b"));
        Assert.False(LibraryPosterBinding.HasSameArtworkUrl(path + "?exp=1&sig=a&id=1", path + "?exp=2&sig=b&id=2"));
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

    [Theory]
    [InlineData("https://cdn.example.test/posters/movie-1.jpg?X-Amz-Date=20260430T000000Z&X-Amz-Expires=900&X-Amz-Signature=aaa",
        "https://cdn.example.test/posters/movie-1.jpg?X-Amz-Date=20260430T001500Z&X-Amz-Expires=900&X-Amz-Signature=bbb")]
    [InlineData("https://silo.invalid/api/v2/artwork/posters/a.jpg?exp=1&sig=a", "https://silo.invalid/api/v2/artwork/posters/a.jpg?exp=2&sig=b")]
    public async Task GetImageDiskPathAsync_ReusesPoster_WhenOnlySignedQueryChanges(string first, string renewed)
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

            var firstPath = await service.GetImageDiskPathAsync("movie-1", "poster", first, http);
            var secondPath = await service.GetImageDiskPathAsync("movie-1", "poster", renewed, http);

            Assert.NotNull(firstPath);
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
                "https://cdn.example.test/posters/movie-1.jpg?v=1&X-Amz-Signature=aaa",
                http);

            var secondPath = await service.GetImageDiskPathAsync(
                "movie-1",
                "poster",
                "https://cdn.example.test/posters/movie-1.jpg?v=2&X-Amz-Signature=bbb",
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
                "https://cdn.example.test/posters/movie-1.jpg?X-Amz-Signature=expired",
                http);
            var secondPath = await service.GetImageDiskPathAsync(
                "movie-1",
                "poster",
                "https://cdn.example.test/posters/movie-1.jpg?X-Amz-Signature=fresh",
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
                "https://cdn.example.test/posters/movie-1.jpg?X-Amz-Signature=expired",
                http);
            await expiredRequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var fresh = service.GetImageDiskPathAsync(
                "movie-1",
                "poster",
                "https://cdn.example.test/posters/movie-1.jpg?X-Amz-Signature=fresh",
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
