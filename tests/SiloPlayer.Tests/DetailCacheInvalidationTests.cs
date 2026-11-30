using CommunityToolkit.Mvvm.Messaging;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Models.MediaMaintenance;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;
using SiloPlayer.Messaging;
using SiloPlayer.Services;

namespace SiloPlayer.Tests;

/// <summary>
/// Card hover prefetches item detail into an app-wide cache. A card action or
/// a closed player must make the next detail open read fresh state even when
/// no detail page (and so no detail view model) is alive to invalidate it.
/// </summary>
public sealed class DetailCacheInvalidationTests
{
    [Fact]
    public void OlderStampsStayStaleWhenItemRevisionsAreCompacted()
    {
        var revision = new UserStateRevision();
        for (var i = 0; i < 10_000; i++) revision.Advance($"movie:{i}");

        var changed = (Dictionary<string, long>)typeof(UserStateRevision)
            .GetField("_changed", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(revision)!;
        Assert.InRange(changed.Count, 0, 4096);
        for (var i = 0; i < 10_000; i++)
            Assert.False(revision.IsCurrent(i, $"movie:{i}", null));
        Assert.True(revision.IsCurrent(revision.Current, "movie:0", null));
    }

    [Fact]
    public async Task MarkerMetadataChangeRetiresPrefetchedWatchSnapshot()
    {
        var (freshness, messenger, _) = CreateFreshness();
        var stale = await freshness.ReadAsync("episode:a", _ => Task.FromResult(new WatchDetailResponse { ContentId = "episode:a", Intro = new() { Start = 1, End = 10 } }), CancellationToken.None);
        messenger.Send(new MediaSurfaceChanged(MediaSurfaceChangeKind.ItemMetadataRefreshed, "episode:a"));
        Assert.False(freshness.IsCurrent(stale));
        var reads = 0;
        var current = await freshness.GetCurrentAsync(ct => ++reads == 1 ? Task.FromResult(stale)
            : freshness.ReadAsync("episode:a", _ => Task.FromResult(new WatchDetailResponse { ContentId = "episode:a", Intro = new() { Start = 20, End = 30 } }), ct), _ => { }, CancellationToken.None);
        Assert.Equal(2, reads);
        Assert.Equal(20, current.Intro?.Start);
    }
    [Theory]
    [InlineData("complete", 0)]
    [InlineData("quick", 1)]
    public async Task CardRefreshRetiresWarmReplacementAndRefreshDestinationWatchCaches(string mode, int newFiles)
    {
        var (freshness, messenger, revision) = CreateFreshness();
        var cache = new WatchDetailPrefetchCache<WatchDetailResponse>(8, TimeSpan.FromMinutes(2));
        var now = DateTimeOffset.UtcNow;
        var reads = new Dictionary<string, int>();
        var serverFileId = 1;
        Task<WatchDetailResponse> Get(string id, CancellationToken ct) => cache.GetOrAdd(id, "profile", () =>
            freshness.ReadAsync(id, _ =>
            {
                reads[id] = reads.GetValueOrDefault(id) + 1;
                return Task.FromResult(new WatchDetailResponse
                {
                    ContentId = id, Versions = [new() { FileId = serverFileId }]
                });
            }, ct), now, out _);
        var refresh = await Get("movie:refresh", CancellationToken.None);
        var destination = await Get("movie:destination", CancellationToken.None);
        var unrelated = await Get("movie:other", CancellationToken.None);
        serverFileId = 2;
        var result = new MaintenanceJobWaitResult(MaintenanceJobWaitOutcome.Succeeded, new MaintenanceJobStatus
        {
            ItemResult = new() { RefreshContentId = "movie:refresh", DetailContentId = "movie:destination", NewFiles = newFiles }
        });
        // Polling-only completion: no socket invalidation and no cache expiry.
        foreach (var change in MetadataRefreshFollow.ChangedItems(result, "movie:source", mode, "movie", null))
            messenger.Send(new MediaSurfaceChanged(MediaSurfaceChangeKind.ItemMetadataRefreshed, change.ContentId));

        Assert.False(freshness.IsCurrent(refresh));
        Assert.False(freshness.IsCurrent(destination));
        Assert.True(freshness.IsCurrent(unrelated));
        foreach (var id in new[] { "movie:refresh", "movie:destination" })
        {
            var fresh = await freshness.GetCurrentAsync(ct => Get(id, ct),
                detail => cache.Invalidate(detail.ContentId), CancellationToken.None);
            Assert.Equal(2, reads[id]);
            Assert.Equal(2, Assert.Single(fresh.Versions).FileId);
        }
        Assert.Equal(1, reads["movie:other"]);
        GC.KeepAlive(revision);
    }

    [Fact]
    public async Task PollingOnlyDetailRefreshRetiresWarmWatchWithoutASurfaceNotification()
    {
        var revision = new UserStateRevision();
        var freshness = new WatchDetailFreshness<WatchDetailResponse>(revision, TimeSpan.FromSeconds(1),
            detail => detail.ContentId, detail => detail.SeriesId);
        var cache = new WatchDetailPrefetchCache<WatchDetailResponse>(8, TimeSpan.FromMinutes(2));
        var now = DateTimeOffset.UtcNow;
        var reads = 0;
        var fileId = 1;
        Task<WatchDetailResponse> Get(CancellationToken ct) => cache.GetOrAdd("movie:source", "profile", () =>
            freshness.ReadAsync("movie:source", _ =>
            {
                reads++;
                return Task.FromResult(new WatchDetailResponse
                {
                    ContentId = "movie:source", Versions = [new() { FileId = fileId }]
                });
            }, ct), now, out _);
        var warm = await Get(CancellationToken.None);
        Assert.Same(warm, await Get(CancellationToken.None));
        fileId = 2;
        var result = new MaintenanceJobWaitResult(MaintenanceJobWaitOutcome.Succeeded);
        // The shared flow's playback invalidation, without the card caller's messenger publication.
        foreach (var id in MetadataRefreshFollow.InvalidatedIds(result, "movie:source", "movie", null))
        {
            revision.Advance(id);
            cache.Invalidate(id);
        }
        Assert.False(freshness.IsCurrent(warm));
        var current = await freshness.GetCurrentAsync(Get,
            detail => cache.Invalidate(detail.ContentId), CancellationToken.None);
        Assert.Equal(2, reads);
        Assert.Equal(2, Assert.Single(current.Versions).FileId);
    }

    [Theory]
    [InlineData(MediaSurfaceChangeKind.WatchedMarked)]
    [InlineData(MediaSurfaceChangeKind.WatchedCleared)]
    [InlineData(MediaSurfaceChangeKind.FavoriteAdded)]
    [InlineData(MediaSurfaceChangeKind.WatchlistRemoved)]
    [InlineData(MediaSurfaceChangeKind.RatingChanged)]
    public async Task CardMutationWithoutADetailPageRefetchesTheNextDetail(MediaSurfaceChangeKind kind)
    {
        var (cache, fetches) = CreateCache();
        var messenger = new WeakReferenceMessenger();
        DetailCacheInvalidation.Attach(cache, messenger);

        var hovered = await cache.GetAsync("episode-1", CancellationToken.None);
        messenger.Send(new MediaSurfaceChanged(kind, "episode-1", "series-1"));
        var opened = await cache.GetAsync("episode-1", CancellationToken.None);

        Assert.Equal(2, fetches.Count(id => id == "episode-1"));
        Assert.NotSame(hovered, opened);
    }

    [Fact]
    public async Task ClosingThePlayerRefreshesTheEpisodeAndItsPrefetchedSeries()
    {
        var (cache, fetches) = CreateCache();
        var messenger = new WeakReferenceMessenger();
        DetailCacheInvalidation.Attach(cache, messenger);

        await cache.GetAsync("episode-1", CancellationToken.None);
        await cache.GetAsync("series-1", CancellationToken.None);
        messenger.Send(new PlaybackProgressUpdated("episode-1", 1200, 1300, completed: true));
        await cache.GetAsync("episode-1", CancellationToken.None);
        await cache.GetAsync("series-1", CancellationToken.None);

        Assert.Equal(2, fetches.Count(id => id == "episode-1"));
        // The series' next-up and progress depend on the episode that just played.
        Assert.Equal(2, fetches.Count(id => id == "series-1"));
    }

    [Fact]
    public async Task AudiobookSaveRefreshesSiblingProgressWithoutDroppingMovies()
    {
        const string playedBook = "audiobook-a";
        const string sibling = "audiobook-b";
        const string movie = "movie-1";
        var progress = 0.25;
        var cache = new ItemDetailPrefetchCache((id, _) => Task.FromResult(new MediaItemDetail
        {
            ContentId = id,
            Audiobook = id == sibling ? new()
            {
                Series = new() { Entries = [new() { ContentId = playedBook, ProgressRatio = progress }] }
            } : null
        }));
        var messenger = new WeakReferenceMessenger();
        DetailCacheInvalidation.Attach(cache, messenger);
        var save = new TaskCompletionSource();
        Task<MediaItemDetail> OpenSibling() => cache.GetSnapshotAsync(sibling, null, CancellationToken.None);

        var prefetched = await OpenSibling();
        var warmMovie = await cache.GetAsync(movie, CancellationToken.None);
        messenger.Send(new PlaybackProgressUpdated(playedBook, 75, 100, completed: false) { Persisted = save.Task });
        var beforeSave = await OpenSibling();
        Assert.NotSame(prefetched, beforeSave);
        Assert.Equal(0.25, Assert.Single(beforeSave.Audiobook!.Series!.Entries).ProgressRatio);

        progress = 0.75;
        save.SetResult();
        await cache.WaitForProgressSettlementAsync(CancellationToken.None, playedBook);
        Assert.Equal(0.75, Assert.Single((await OpenSibling()).Audiobook!.Series!.Entries).ProgressRatio);
        Assert.Same(warmMovie, await cache.GetAsync(movie, CancellationToken.None));
    }

    [Fact]
    public async Task UnrelatedTrafficKeepsTheCacheWarm()
    {
        var (cache, fetches) = CreateCache();
        var messenger = new WeakReferenceMessenger();
        DetailCacheInvalidation.Attach(cache, messenger);

        await cache.PrefetchAsync("movie-1");
        messenger.Send(new MediaStateInvalidated(default, new HashSet<string> { "movie-2" },
            new HashSet<string>(), RefreshDetails: false));
        await cache.GetAsync("movie-1", CancellationToken.None);

        Assert.Single(fetches);
    }

    [Fact]
    public async Task RegistrationLivesAsLongAsTheCache()
    {
        var (cache, fetches) = CreateCache();
        var messenger = new WeakReferenceMessenger();
        DetailCacheInvalidation.Attach(cache, messenger);
        GC.Collect();
        GC.WaitForPendingFinalizers();

        await cache.GetAsync("movie-1", CancellationToken.None);
        messenger.Send(new MediaSurfaceChanged(MediaSurfaceChangeKind.WatchedMarked, "movie-1"));
        await cache.GetAsync("movie-1", CancellationToken.None);

        Assert.Equal(2, fetches.Count);
    }

    [Fact]
    public async Task DetailReadDuringASlowFinalSaveIsDroppedOnceTheSaveCompletes()
    {
        var (cache, fetches) = CreateCache();
        var messenger = new WeakReferenceMessenger();
        DetailCacheInvalidation.Attach(cache, messenger);
        // Synchronous completion runs the invalidation continuation inline.
        var finalSave = new TaskCompletionSource();

        await cache.GetAsync("episode-1", CancellationToken.None);
        messenger.Send(new PlaybackProgressUpdated("episode-1", 1200, 1300, completed: true) { Persisted = finalSave.Task });
        await cache.GetAsync("episode-1", CancellationToken.None); // opened while the write is in flight
        finalSave.SetResult();

        await cache.GetAsync("episode-1", CancellationToken.None);
        Assert.Equal(3, fetches.Count(id => id == "episode-1"));
    }

    [Fact]
    public async Task SharedDetailBarrierWaitsForNewSavesAndDoesNotRetainWriteFailures()
    {
        var (cache, _) = CreateCache();
        var messenger = new WeakReferenceMessenger();
        DetailCacheInvalidation.Attach(cache, messenger);
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var successful = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        messenger.Send(new PlaybackProgressUpdated("episode-1", 90, 100, false) { Persisted = failed.Task });
        var revision = cache.ProgressSaveRevision;
        var waiting = cache.WaitForProgressSettlementAsync(CancellationToken.None);
        messenger.Send(new PlaybackProgressUpdated("episode-2", 99, 100, true) { Persisted = successful.Task });
        failed.SetException(new HttpRequestException("Synthetic final-save failure."));
        Assert.False(waiting.IsCompleted);
        Assert.True(cache.ProgressSaveRevision > revision);
        successful.SetResult();
        await waiting.WaitAsync(TimeSpan.FromSeconds(5));
        await cache.WaitForProgressSettlementAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task DetailBarrierAndRevisionAreScopedToTheItemOrItsKnownSeries()
    {
        var (cache, _) = CreateCache();
        var messenger = new WeakReferenceMessenger();
        DetailCacheInvalidation.Attach(cache, messenger);
        var save = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var newer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource();
        try
        {
            var unrelatedRevision = cache.GetProgressSaveRevision("movie:other");
            messenger.Send(new PlaybackProgressUpdated("episode:a", 90, 100, false)
                { SeriesId = "series:show", Persisted = save.Task });
            await cache.WaitForProgressSettlementAsync(cancellation.Token, "movie:other").WaitAsync(TimeSpan.FromSeconds(1));
            Assert.Equal(unrelatedRevision, cache.GetProgressSaveRevision("movie:other"));
            var leaf = cache.WaitForProgressSettlementAsync(cancellation.Token, "episode:a");
            var series = cache.WaitForProgressSettlementAsync(cancellation.Token, "series:show");
            var season = cache.WaitForProgressSettlementAsync(cancellation.Token, "series:show-S02", "series:show");
            Assert.False(leaf.IsCompleted);
            Assert.False(series.IsCompleted);
            Assert.False(season.IsCompleted);
            var revision = cache.GetProgressSaveRevision("series:show-S02", "series:show");
            messenger.Send(new PlaybackProgressUpdated("episode:b", 99, 100, true)
                { SeriesId = "series:show", Persisted = newer.Task });
            Assert.True(cache.GetProgressSaveRevision("series:show-S02", "series:show") > revision);
            save.SetException(new HttpRequestException("Synthetic final-save failure."));
            await leaf.WaitAsync(TimeSpan.FromSeconds(1));
            Assert.False(series.IsCompleted);
            Assert.False(season.IsCompleted);
            newer.SetResult();
            await Task.WhenAll(series, season).WaitAsync(TimeSpan.FromSeconds(1));
        }
        finally
        {
            cancellation.Cancel();
            save.TrySetResult();
            newer.TrySetResult();
        }
    }

    [Fact]
    public void FinalSaveCompletingDuringTheFirstClearStillGetsTheSecondClear()
    {
        var finalSave = new TaskCompletionSource();
        var clears = 0;
        DetailCacheInvalidation.ClearNowAndAfter(finalSave.Task, () =>
        {
            if (++clears == 1) finalSave.SetResult(); // completes between clear and registration
        });
        Assert.Equal(2, clears);

        var alreadyDone = 0;
        DetailCacheInvalidation.ClearNowAndAfter(Task.CompletedTask, () => alreadyDone++);
        Assert.Equal(1, alreadyDone);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CardProgressResetAfterHoverDoesNotResumeFromThePrefetchedPosition(bool viaProgressMessage)
    {
        // Hover prefetched watch detail at 20:00; the card then reset progress.
        var (freshness, messenger, revision) = CreateFreshness();
        var server = new FakeWatch { Position = 1200 };
        var prefetched = await freshness.ReadAsync("episode:a", server.Read("episode:a"), CancellationToken.None);
        server.Position = 0;

        if (viaProgressMessage)
            messenger.Send(new PlaybackProgressUpdated("episode:a", 0, 5400, completed: false));
        else
            messenger.Send(new MediaSurfaceChanged(MediaSurfaceChangeKind.PlaybackProgress, "episode:a"));

        Assert.False(freshness.IsCurrent(prefetched));
        // Play consumes through the cache: the stale entry is evicted and read again.
        WatchDetailResponse? cached = prefetched;
        var played = await freshness.GetCurrentAsync(
            ct => cached is { } entry ? Task.FromResult(entry) : freshness.ReadAsync("episode:a", server.Read("episode:a"), ct),
            _ => cached = null, CancellationToken.None);
        Assert.Equal(0, played.UserData!.PositionSeconds);
        GC.KeepAlive(revision);
    }

    [Fact]
    public async Task SnapshotHeldByThePageIsRejectedAfterResetProgress()
    {
        // ItemDetailPage keeps its /watch response and passes it to PlayAsync.
        var (freshness, messenger, revision) = CreateFreshness();
        var server = new FakeWatch { Position = 1200 };
        var held = await freshness.ReadAsync("episode:a", server.Read("episode:a"), CancellationToken.None);
        Assert.True(freshness.IsCurrent(held));

        messenger.Send(new MediaSurfaceChanged(MediaSurfaceChangeKind.PlaybackProgress, "episode:a")); // Reset Progress

        Assert.False(freshness.IsCurrent(held)); // PlayCoreAsync refetches instead of resuming at 20:00
        Assert.False(freshness.IsCurrent(new WatchDetailResponse { ContentId = "episode:a" })); // unstamped is never trusted
        GC.KeepAlive(revision);
    }

    [Fact]
    public async Task SeasonOrSeriesMutationReachesItsEpisodesButNotOtherTitles()
    {
        var (freshness, messenger, revision) = CreateFreshness();
        var server = new FakeWatch { Position = 10 };
        var episode = await freshness.ReadAsync("episode:show-s01e01", server.Read("episode:show-s01e01", "series:show"), CancellationToken.None);
        var movie = await freshness.ReadAsync("movie:other", server.Read("movie:other"), CancellationToken.None);

        messenger.Send(new MediaSurfaceChanged(MediaSurfaceChangeKind.WatchedMarked, "series:show-S01", "series:show"));
        Assert.False(freshness.IsCurrent(episode));
        Assert.True(freshness.IsCurrent(movie));

        // Without a known parent, an episode cannot name this changed season
        // in its /watch scope, so earlier reads are conservatively retired.
        var refreshedEpisode = await freshness.ReadAsync("episode:show-s01e01",
            server.Read("episode:show-s01e01", "series:show"), CancellationToken.None);
        var stamp = revision.Current;
        messenger.Send(new MediaSurfaceChanged(MediaSurfaceChangeKind.WatchedMarked, "series:show-S01"));
        Assert.False(revision.IsCurrent(stamp, "series:show-S01", null));
        Assert.False(freshness.IsCurrent(refreshedEpisode));
        Assert.False(freshness.IsCurrent(movie));

        // A series-root mutation still reaches its episodes without a parent id.
        messenger.Send(new MediaSurfaceChanged(MediaSurfaceChangeKind.WatchedMarked, "series:show"));
        Assert.False(freshness.IsCurrent(refreshedEpisode));
        Assert.False(freshness.IsCurrent(movie));
        GC.KeepAlive(revision);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RemoteContainerWithoutKnownParentRetiresPotentialDescendantWatchReads(bool coalesced, bool explicitPlaybackScope)
    {
        var (freshness, messenger, revision) = CreateFreshness();
        var server = new FakeWatch { Position = 1200 };
        var held = await freshness.ReadAsync("episode:show-s01e01",
            server.Read("episode:show-s01e01", "series:show"), CancellationToken.None);
        var unrelated = await freshness.ReadAsync("movie:other", server.Read("movie:other"), CancellationToken.None);
        using var http = new HttpClient(new RejectingHandler());
        var client = new SiloPlayer.Core.Api.SiloApiClient(http);
        client.SetBaseUrl("https://container-scope.invalid");
        client.SetProfile("profile");
        var invalidation = new MediaStateInvalidated(client.CaptureContext(),
            new HashSet<string>(["series:show-S01"]), new HashSet<string>(), RefreshDetails: false,
            PlaybackStateContentIds: explicitPlaybackScope ? new HashSet<string>(["series:show-S01"]) : null);
        var before = revision.Current;
        messenger.Send(invalidation);
        Assert.False(revision.IsCurrent(before, "series:show-S01", null));
        Assert.False(freshness.IsCurrent(held));
        // Without a parent mapping the conservative scope is unknown.
        Assert.False(freshness.IsCurrent(unrelated));

        if (coalesced)
        {
            var refreshed = await freshness.ReadAsync("episode:show-s01e01",
                server.Read("episode:show-s01e01", "series:show"), CancellationToken.None);
            var stamp = revision.Current;
            messenger.Send(invalidation with { RefreshDetails = true });
            Assert.Equal(stamp, revision.Current);
            Assert.True(freshness.IsCurrent(refreshed));
            Assert.False(freshness.IsCurrent(held));
            Assert.False(freshness.IsCurrent(unrelated));
        }

        // Supplying the parent does retire descendants, but not other titles.
        held = await freshness.ReadAsync("episode:show-s01e01", server.Read("episode:show-s01e01", "series:show"), CancellationToken.None);
        unrelated = await freshness.ReadAsync("movie:other", server.Read("movie:other"), CancellationToken.None);
        messenger.Send(invalidation with { SeriesIds = new HashSet<string>(["series:show"]) });
        Assert.False(freshness.IsCurrent(held));
        Assert.True(freshness.IsCurrent(unrelated));
        GC.KeepAlive(revision);
    }

    [Fact]
    public async Task ReplayRightAfterCloseReadsTheServerOnlyAfterTheFinalSave()
    {
        var (freshness, _, revision) = CreateFreshness();
        var server = new FakeWatch { Position = 300 }; // before the closing session's final write
        var finalSave = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        freshness.TrackFinalSave("episode:a", finalSave.Task);

        var read = freshness.ReadAsync("episode:a", server.Read("episode:a"), CancellationToken.None);
        await Task.Delay(50);
        Assert.False(read.IsCompleted);
        server.Position = 1200; // the final write lands
        finalSave.SetResult();

        Assert.Equal(1200, (await read).UserData!.PositionSeconds);
        GC.KeepAlive(revision);
    }

    [Fact]
    public async Task SwitchingToTheNextItemDoesNotWaitForTheOutgoingStopOrDropItsSnapshot()
    {
        // Next Episode: A's stop is still pending; B was prefetched before the switch.
        // An hour-long barrier makes waiting on A's stop hang rather than merely
        // run slow, so no wall-clock bound is needed (those flake under load).
        var (freshness, messenger, revision) = CreateFreshness(TimeSpan.FromHours(1));
        var server = new FakeWatch { Position = 0 };
        var prefetchedB = await freshness.ReadAsync("episode:b", server.Read("episode:b"), CancellationToken.None);
        var stopA = new TaskCompletionSource(); // never completes during the test
        freshness.TrackFinalSave("episode:a", stopA.Task);
        messenger.Send(new PlaybackProgressUpdated("episode:a", 60, 1300, completed: false) { Persisted = stopA.Task });

        Assert.True(freshness.IsCurrent(prefetchedB));
        await freshness.ReadAsync("episode:b", server.Read("episode:b"), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        var replayA = freshness.ReadAsync("episode:a", server.Read("episode:a"), CancellationToken.None);
        await Task.Delay(50);
        Assert.False(replayA.IsCompleted); // only a replay of A waits for A's final write
        stopA.SetResult();
        await replayA.WaitAsync(TimeSpan.FromSeconds(5));
        GC.KeepAlive(revision);
    }

    [Fact]
    public async Task AStuckFinalSaveDelaysOnlyItsOwnReadUntilTheBarrier()
    {
        var revision = new UserStateRevision();
        var freshness = new WatchDetailFreshness<WatchDetailResponse>(revision, TimeSpan.FromMilliseconds(100),
            detail => detail.ContentId, detail => detail.SeriesId);
        freshness.TrackFinalSave("episode:a", new TaskCompletionSource().Task);
        var server = new FakeWatch();
        var started = System.Diagnostics.Stopwatch.StartNew();
        var detail = await freshness.ReadAsync("episode:a", server.Read("episode:a"), CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(started.ElapsedMilliseconds >= 90);
        Assert.True(freshness.IsCurrent(detail));
    }

    [Fact]
    public async Task ResultThatWentStaleDuringItsReadIsFetchedAgainBeforePlayback()
    {
        // The read begins at revision 0; Reset Progress lands while the old
        // position-300 response is still on the wire.
        var (freshness, messenger, revision) = CreateFreshness();
        var release = new TaskCompletionSource();
        var server = new FakeWatch { Position = 300 };
        var reads = 0;
        Task<WatchDetailResponse> Get(CancellationToken ct) => freshness.ReadAsync("episode:a", async token =>
        {
            if (++reads == 1) { var stale = server.Snapshot("episode:a"); await release.Task; return stale; }
            return server.Snapshot("episode:a");
        }, ct);

        var playback = freshness.GetCurrentAsync(Get, _ => { }, CancellationToken.None);
        messenger.Send(new MediaSurfaceChanged(MediaSurfaceChangeKind.PlaybackProgress, "episode:a"));
        server.Position = 0;
        release.SetResult();

        var detail = await playback.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, detail.UserData!.PositionSeconds);
        Assert.Equal(2, reads);
        GC.KeepAlive(revision);
    }

    [Fact]
    public async Task FinalSaveLandingDuringAReadAfterTheBarrierStillForcesARefetch()
    {
        // The bounded barrier expired; the save then completes while the
        // read's response is in flight, so that response is stale.
        var messenger = new WeakReferenceMessenger();
        var revision = DetailCacheInvalidation.AttachUserStateRevision(messenger);
        var freshness = new WatchDetailFreshness<WatchDetailResponse>(revision, TimeSpan.FromMilliseconds(50),
            detail => detail.ContentId, detail => detail.SeriesId);
        var finalSave = new TaskCompletionSource();
        freshness.TrackFinalSave("episode:a", finalSave.Task);
        messenger.Send(new PlaybackProgressUpdated("episode:a", 1200, 1300, completed: false) { Persisted = finalSave.Task });
        var server = new FakeWatch { Position = 300 };
        var release = new TaskCompletionSource();
        var inFlight = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        Task<WatchDetailResponse> Get(CancellationToken ct) => freshness.ReadAsync("episode:a", async token =>
        {
            if (++reads == 1) { var stale = server.Snapshot("episode:a"); inFlight.SetResult(); await release.Task; return stale; }
            return server.Snapshot("episode:a");
        }, ct);

        var playback = freshness.GetCurrentAsync(Get, _ => { }, CancellationToken.None);
        // The read callback runs only after the barrier, so this proves the
        // first read is past it and in flight (a fixed delay flakes under load).
        await inFlight.Task.WaitAsync(TimeSpan.FromSeconds(30));
        server.Position = 1200;
        finalSave.SetResult(); // advances the revision for episode:a
        release.SetResult();

        Assert.Equal(1200, (await playback.WaitAsync(TimeSpan.FromSeconds(5))).UserData!.PositionSeconds);
        Assert.Equal(2, reads);
        GC.KeepAlive(revision);
    }

    [Fact]
    public async Task SwitchingDirectlyToAnotherItemInvalidatesDetailsLikeClosing()
    {
        // PlayCoreAsync publishes the retiring session's progress with its stop task.
        var (cache, fetches) = CreateCache();
        var messenger = new WeakReferenceMessenger();
        DetailCacheInvalidation.Attach(cache, messenger);
        var retiring = new TaskCompletionSource();

        await cache.GetAsync("episode-1", CancellationToken.None);
        messenger.Send(new PlaybackProgressUpdated("episode-1", 60, 1300, completed: false) { Persisted = retiring.Task });
        await cache.GetAsync("episode-1", CancellationToken.None);
        retiring.SetResult();
        await cache.GetAsync("episode-1", CancellationToken.None);

        Assert.Equal(3, fetches.Count(id => id == "episode-1"));
    }

    [Fact]
    public async Task DetailNavigationAwaitingAPrefetchDoesNotApplyTheInvalidatedResponse()
    {
        // Hover prefetch → navigation awaits it → Favorite added while vm.Item
        // is still null → the pre-mutation response is released.
        const string id = "movie:detail-race-fixture";
        var first = new TaskCompletionSource<MediaItemDetail>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        var cache = new ItemDetailPrefetchCache((contentId, _) => Interlocked.Increment(ref reads) == 1
            ? first.Task
            : Task.FromResult(Detail(contentId, favorite: true)));
        var messenger = new WeakReferenceMessenger();
        DetailCacheInvalidation.Attach(cache, messenger);
        var client = new SiloPlayer.Core.Api.SiloApiClient(new HttpClient(new RejectingHandler()));
        client.SetBaseUrl("https://detail-race.invalid");
        var vm = new SiloPlayer.ViewModels.ItemDetailViewModel(new SiloPlayer.Core.Api.CatalogApi(client), cache);
        try
        {
            cache.Prefetch(id);
            var navigation = vm.LoadInLibraryAsync(id, null);
            await Task.Delay(20);
            Assert.Null(vm.Item);
            messenger.Send(new MediaSurfaceChanged(MediaSurfaceChangeKind.FavoriteAdded, id));
            first.SetResult(Detail(id, favorite: false));
            await navigation.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.True(vm.IsFavorite);
            Assert.True(vm.Item!.UserState!.IsFavorite);
            Assert.Equal(2, reads);
        }
        finally { WeakReferenceMessenger.Default.UnregisterAll(vm); }
    }

    [Fact]
    public async Task DetailReadThatKeepsRacingMutationsFailsRetryablyInsteadOfReturningStaleState()
    {
        var reads = 0;
        ItemDetailPrefetchCache? cache = null;
        cache = new ItemDetailPrefetchCache(async (contentId, _) =>
        {
            Interlocked.Increment(ref reads);
            await Task.Yield();
            cache!.Invalidate(contentId); // a mutation lands during every read
            return Detail(contentId, favorite: false);
        });

        var error = await Assert.ThrowsAsync<UserStateChangedException>(() => cache.GetAsync("movie:busy", CancellationToken.None));
        Assert.Equal("movie:busy", error.ContentId);
        Assert.Equal(3, reads);
    }

    [Fact]
    public async Task WatchRetryExhaustionFailsRetryablyInsteadOfReturningAStalePosition()
    {
        var (freshness, messenger, revision) = CreateFreshness();
        var server = new FakeWatch { Position = 300 };
        var reads = 0;
        var evictions = 0;
        Task<WatchDetailResponse> Get(CancellationToken ct) => freshness.ReadAsync("episode:a", async token =>
        {
            reads++;
            var response = server.Snapshot("episode:a");
            await Task.Yield();
            // The same item changes after every read.
            messenger.Send(new MediaSurfaceChanged(MediaSurfaceChangeKind.PlaybackProgress, "episode:a"));
            return response;
        }, ct);

        var error = await Assert.ThrowsAsync<UserStateChangedException>(
            () => freshness.GetCurrentAsync(Get, _ => evictions++, CancellationToken.None));
        Assert.Equal("episode:a", error.ContentId);
        Assert.Equal(3, reads);
        Assert.Equal(3, evictions); // the last stale result is not left in the cache either
        GC.KeepAlive(revision);
    }

    private static MediaItemDetail Detail(string contentId, bool favorite) => new()
    {
        ContentId = contentId,
        Type = "movie",
        Title = "Fixture",
        UserState = new MediaItemUserState { IsFavorite = favorite },
    };

    private sealed class RejectingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => throw new HttpRequestException("Network access is not available in this fixture.");
    }

    private static (WatchDetailFreshness<WatchDetailResponse> Freshness, WeakReferenceMessenger Messenger, UserStateRevision Revision) CreateFreshness(TimeSpan? finalSaveBarrier = null)
    {
        var messenger = new WeakReferenceMessenger();
        var revision = DetailCacheInvalidation.AttachUserStateRevision(messenger);
        var freshness = new WatchDetailFreshness<WatchDetailResponse>(revision, finalSaveBarrier ?? TimeSpan.FromSeconds(5),
            detail => detail.ContentId, detail => detail.SeriesId);
        return (freshness, messenger, revision);
    }

    private sealed class FakeWatch
    {
        public double Position { get; set; }
        public WatchDetailResponse Snapshot(string contentId, string? seriesId = null) => new()
        {
            ContentId = contentId,
            SeriesId = seriesId,
            UserData = new WatchUserData { PositionSeconds = Position },
        };
        public Func<CancellationToken, Task<WatchDetailResponse>> Read(string contentId, string? seriesId = null)
            => _ => Task.FromResult(Snapshot(contentId, seriesId));
    }

    private static (ItemDetailPrefetchCache Cache, List<string> Fetches) CreateCache()
    {
        var fetches = new List<string>();
        var cache = new ItemDetailPrefetchCache((id, _) =>
        {
            lock (fetches) fetches.Add(id);
            return Task.FromResult(new MediaItemDetail { ContentId = id });
        });
        return (cache, fetches);
    }
}
