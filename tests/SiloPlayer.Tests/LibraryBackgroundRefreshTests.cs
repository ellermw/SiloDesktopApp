using System.Collections.Concurrent;
using System.ComponentModel;
using CommunityToolkit.Mvvm.Messaging;
using System.Net;
using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Services;
using SiloPlayer.ViewModels;

namespace SiloPlayer.Tests;

/// <summary>
/// The server closes the event channel every five minutes. Each reconnect bumps the
/// request generation ("Transport catch-up"), which used to remount the library and
/// restart its catalog from item 0. These tests reproduce that catch-up and prove the
/// loaded grid survives while server-side changes are merged in place.
/// </summary>
public sealed class LibraryBackgroundRefreshTests
{
    private static (Catalog Wire, LibraryViewModel Model, List<int> Totals) Scrolled(int start = 500, string sort = "title")
    {
        var wire = new Catalog();
        var model = new LibraryViewModel(new CatalogApi(wire.Client)) { Library = new Library { Id = 1, Type = "movie" }, SelectedSort = sort };
        var totals = new List<int>();
        model.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(LibraryViewModel.TotalCount)) lock (totals) totals.Add(model.TotalCount); };
        model.LoadCommand.ExecuteAsync(null).GetAwaiter().GetResult();
        // Scroll: the user is far down a large library with several windows loaded.
        model.LoadWindowAsync(start - 100, 100).GetAwaiter().GetResult();
        model.LoadWindowAsync(start, 100).GetAwaiter().GetResult();
        lock (totals) totals.Clear();
        return (wire, model, totals);
    }

    // The event channel's catch-up after every reconnect (EventChannelClient.PublishAccessInvalidation).
    private static void Reconnect(Catalog wire) => Assert.True(wire.Client.TryInvalidateAccessContext(wire.Client.CaptureContext(), out _, transportCatchUp: true));

    [Fact]
    public async Task ContentRefreshKeepsAuthorizedRowsUntilTheNewSnapshotLandsAndPreservesDrafts()
    {
        var (wire, model, totals) = Scrolled();
        using (wire)
        {
            await wire.Idle();
            model.SelectedYearMin = "draft-year";
            wire.Titles.Insert(450, ("new-title", "Brand New"));
            wire.Titles.RemoveAll(title => title.Id == "item-520");
            wire.Titles[511] = ("item-510", "Renamed");
            wire.HoldWindowAt = 500;
            var refresh = model.RefreshInPlaceAsync(500, 60, kind: LibraryViewModel.CatalogRefreshKind.ContentChanged);
            try
            {
                await wire.ChunkStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
                Assert.True(model.IsCatalogRefreshInProgress);
                Assert.Equal("item-500", model.GetRenderableWindowItem(500)?.ContentId);
                Assert.Equal("item-0", model.GetRenderableWindowItem(0)?.ContentId);
            }
            finally { wire.ReleaseChunk.TrySetResult(); }
            Assert.Equal(LibraryViewModel.CatalogRefreshResult.Completed, await refresh);
            Assert.False(model.IsCatalogRefreshInProgress);
            await wire.Idle();
            Assert.Equal("item-499", model.GetRenderableWindowItem(500)?.ContentId);
            Assert.Equal("new-title", model.GetWindowItem(450)?.ContentId);
            Assert.Equal("Renamed", model.GetWindowItem(511)?.Title);
            Assert.Equal("item-521", model.GetWindowItem(521)?.ContentId);
            Assert.Equal("draft-year", model.SelectedYearMin);
            Assert.DoesNotContain(0, totals);
        }
    }

    [Fact]
    public async Task ContentInsertionPublishesBothSidesOfAPageBoundaryTogether()
    {
        var (wire, model, _) = Scrolled();
        using (wire)
        {
            await wire.Idle();
            var survivor = model.GetRenderableWindowItem(499);
            Assert.NotNull(survivor);
            wire.Titles.Insert(400, ("new", "New"));
            wire.HoldWindowAt = 500;
            wire.HoldSecondWindowAt = 520;
            var refresh = model.RefreshInPlaceAsync(400, 120, kind: LibraryViewModel.CatalogRefreshKind.ContentChanged);
            try
            {
                await wire.ChunkStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
                Assert.Same(survivor, model.GetRenderableWindowItem(499));
                Assert.Equal("item-400", model.GetRenderableWindowItem(400)?.ContentId);
                wire.ReleaseChunk.TrySetResult();
                await wire.SecondChunkStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
                Assert.Same(survivor, model.GetRenderableWindowItem(500));
                Assert.Equal("new", model.GetRenderableWindowItem(400)?.ContentId);
            }
            finally { wire.ReleaseChunk.TrySetResult(); wire.ReleaseSecondChunk.TrySetResult(); }
            Assert.Equal(LibraryViewModel.CatalogRefreshResult.Completed, await refresh);
            Assert.Same(survivor, model.GetRenderableWindowItem(500));
        }
    }

    [Theory]
    [InlineData(900)]
    [InlineData(999)]
    public async Task TerminalViewportHidesRemovedTailBeforeDistantWindowsLand(int removed)
    {
        var (wire, model, _) = Scrolled(900);
        using (wire)
        {
            await wire.Idle();
            Assert.Equal("item-999", model.GetRenderableWindowItem(999)?.ContentId);
            wire.Titles.RemoveAt(removed);
            wire.HoldWindowAt = 0;
            var refresh = model.RefreshInPlaceAsync(900, 100, kind: LibraryViewModel.CatalogRefreshKind.ContentChanged);
            try
            {
                await wire.ChunkStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
                Assert.Equal(wire.Titles[998].Id, model.GetRenderableWindowItem(998)?.ContentId);
                Assert.Null(model.GetRenderableWindowItem(999));
            }
            finally { wire.ReleaseChunk.TrySetResult(); }
            Assert.Equal(LibraryViewModel.CatalogRefreshResult.Completed, await refresh);
            Assert.Null(model.GetWindowItem(999));
        }
    }

    [Theory]
    [InlineData(3, 1)]
    [InlineData(100, 1)]
    [InlineData(99, 2)]
    public async Task TerminalInsertionPublishesTheSurvivorWithItsNewExtentBeforeTheCount(int size, int insertions)
    {
        using var wire = new Catalog();
        wire.Titles.RemoveRange(size, wire.Titles.Count - size);
        var model = new LibraryViewModel(new CatalogApi(wire.Client))
            { Library = new Library { Id = 1, Type = "movie" }, SelectedSort = "added_at" };
        await model.LoadCommand.ExecuteAsync(null);
        await wire.Idle();
        var survivor = model.GetRenderableWindowItem(size - 1);
        Assert.NotNull(survivor);
        if (insertions == 2) wire.Titles.Insert(0, ("other", "Other"));
        wire.Titles.Insert(0, ("new", "New"));
        var last = size + insertions - 1;
        wire.HoldCount = true;
        var publications = new List<bool>();
        model.WindowLoaded += () =>
        {
            if (model.GetRenderableWindowItem(0)?.ContentId == "new")
                publications.Add(model.TotalCount == last + 1 && ReferenceEquals(survivor, model.GetRenderableWindowItem(last)));
        };
        try
        {
            Assert.Equal(LibraryViewModel.CatalogRefreshResult.Completed,
                await model.RefreshInPlaceAsync(0, size, kind: LibraryViewModel.CatalogRefreshKind.ContentChanged));
            await wire.CountStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.NotEmpty(publications);
            Assert.All(publications, kept => Assert.True(kept));
            Assert.Same(survivor, model.GetWindowItem(last));
        }
        finally { wire.ReleaseCount.TrySetResult(); }
        await wire.Idle();
        Assert.Same(survivor, model.GetRenderableWindowItem(last));
    }

    [Fact]
    public async Task JoiningTailExtendsThePendingHeldReadBeforePublishing()
    {
        var (wire, model, _) = Scrolled(900);
        using (wire)
        {
            await wire.Idle();
            var survivor = model.GetWindowItem(999);
            Assert.NotNull(survivor);
            wire.Titles.Insert(0, ("new", "New"));
            wire.HoldWindowAt = 900;
            wire.HoldCount = true;
            var refresh = model.RefreshInPlaceAsync(800, 100, kind: LibraryViewModel.CatalogRefreshKind.ContentChanged);
            try
            {
                await wire.ChunkStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
                var joined = model.RefreshInPlaceAsync(900, 100, kind: LibraryViewModel.CatalogRefreshKind.ContentChanged);
                wire.ReleaseChunk.TrySetResult();
                Assert.Equal(LibraryViewModel.CatalogRefreshResult.Completed, await refresh);
                Assert.Equal(LibraryViewModel.CatalogRefreshResult.Completed, await joined);
                await wire.CountStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
                Assert.Equal(1001, model.TotalCount);
                Assert.Same(survivor, model.GetRenderableWindowItem(1000));
                Assert.Same(survivor, model.GetWindowItem(1000));
            }
            finally { wire.ReleaseChunk.TrySetResult(); wire.ReleaseCount.TrySetResult(); }
            await wire.Idle();
        }
    }

    [Fact]
    public async Task TerminalContinuationRetriesFromTheFirstPageWhenSnapshotChanges()
    {
        using var wire = new Catalog();
        wire.Titles.RemoveRange(100, 900);
        var model = new LibraryViewModel(new CatalogApi(wire.Client))
            { Library = new Library { Id = 1, Type = "movie" }, SelectedSort = "added_at" };
        await model.LoadCommand.ExecuteAsync(null);
        await wire.Idle();
        var before = wire.Requests.Count;
        wire.Titles.Insert(0, ("new", "New"));
        wire.ChangeSnapshotAt = 100;
        wire.SnapshotChangesRemaining = 1;
        Assert.Equal(LibraryViewModel.CatalogRefreshResult.Completed,
            await model.RefreshInPlaceAsync(0, 100, kind: LibraryViewModel.CatalogRefreshKind.ContentChanged));
        var reads = wire.Requests.Skip(before).Where(r => r.ContainsKey("skip_total")).ToArray();
        Assert.Equal(new[] { "0", "100", "0", "100" }, reads.Select(r => r["seek"]));
        Assert.NotEqual(wire.SnapshotOf(reads[0]), wire.SnapshotOf(reads[1]));
        Assert.Equal(wire.SnapshotOf(reads[2]), wire.SnapshotOf(reads[3]));
        Assert.Equal("item-99", model.GetRenderableWindowItem(100)?.ContentId);
        await wire.Idle();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedRefreshRestoresTheHeldExtentAfterPublishingGrowth(bool retry)
    {
        var (wire, model, totals) = Scrolled(900);
        using (wire)
        {
            await wire.Idle();
            var last = model.GetWindowItem(999);
            wire.Titles.Insert(0, ("new", "New"));
            if (retry) { wire.ChangeSnapshotAt = 800; wire.SnapshotChangesRemaining = 1; }
            wire.FailWindowAt = 0;
            Assert.Equal(LibraryViewModel.CatalogRefreshResult.Failed,
                await model.RefreshInPlaceAsync(900, 100, kind: LibraryViewModel.CatalogRefreshKind.ContentChanged));
            Assert.Contains(1001, totals);
            Assert.Equal(0, wire.SnapshotChangesRemaining);
            Assert.Equal(1000, model.TotalCount);
            Assert.Equal(1000, model.Items.Count);
            Assert.Same(last, model.GetRenderableWindowItem(999));
            Assert.Null(model.GetRenderableWindowItem(1000));
        }
    }

    [Fact]
    public async Task ForegroundRecoveryOwnsTheCountAfterAnUnheldTailJoin()
    {
        var (wire, model, _) = Scrolled(sort: "added_at");
        using (wire)
        {
            await wire.Idle();
            wire.Titles.Insert(0, ("new", "New"));
            wire.HoldWindowAt = 500;
            wire.FailWindowAt = 0;
            var refresh = model.RefreshInPlaceAsync(500, 100, kind: LibraryViewModel.CatalogRefreshKind.ContentChanged);
            try
            {
                await wire.ChunkStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
                var joined = model.RefreshInPlaceAsync(900, 100, kind: LibraryViewModel.CatalogRefreshKind.ContentChanged);
                wire.ReleaseChunk.TrySetResult();
                Assert.Equal(LibraryViewModel.CatalogRefreshResult.Failed, await joined);
                Assert.Equal(LibraryViewModel.CatalogRefreshResult.Failed, await refresh);
                Assert.Equal("item-999", model.GetRenderableWindowItem(1000)?.ContentId);
                wire.FailWindowAt = null;
                await model.LoadWindowAsync(900, 101);
                await wire.Idle();
                Assert.Equal(1001, model.DisplayTotalCount);
                model.SuspendCatalogLoads();
                Assert.Equal(1001, model.TotalCount);
                Assert.Equal(1001, model.Items.Count);
                Assert.Equal("item-999", model.GetWindowItem(1000)?.ContentId);
            }
            finally { wire.ReleaseChunk.TrySetResult(); }
        }
    }

    [Fact]
    public async Task TransportHandbackDropsGrowthWhenTheConfirmedViewportLeftTheTail()
    {
        var (wire, model, _) = Scrolled(900);
        using (wire)
        {
            await wire.Idle();
            wire.Titles.Insert(0, ("new", "New"));
            wire.HoldWindowAt = 800;
            wire.FailWindowAt = 0;
            var refresh = model.RefreshInPlaceAsync(900, 100, kind: LibraryViewModel.CatalogRefreshKind.ContentChanged);
            try
            {
                await wire.ChunkStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
                Assert.Equal(1001, model.TotalCount);
                var joined = model.RefreshInPlaceAsync(400, 100);
                wire.ReleaseChunk.TrySetResult();
                Assert.Equal(LibraryViewModel.CatalogRefreshResult.Failed, await joined);
                Assert.Equal(LibraryViewModel.CatalogRefreshResult.Failed, await refresh);
                Assert.Equal("item-399", model.GetRenderableWindowItem(400)?.ContentId);
                Assert.Equal(1000, model.TotalCount);
                Assert.Equal(1000, model.Items.Count);
            }
            finally { wire.ReleaseChunk.TrySetResult(); }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReturningOrExpandingTheTailPublishesTheSurvivorBeforeTheCount(bool retry)
    {
        var (wire, model, _) = Scrolled(900);
        using (wire)
        {
            await wire.Idle();
            var survivor = model.GetWindowItem(999);
            Assert.NotNull(survivor);
            wire.Titles.Insert(0, ("new", "New"));
            wire.HoldWindowAt = retry ? 800 : 950;
            if (retry) { wire.ChangeSnapshotAt = 800; wire.SnapshotChangesRemaining = 1; }
            wire.HoldSecondWindowAt = 0;
            wire.HoldCount = true;
            Task<LibraryViewModel.CatalogRefreshResult> Read(int start, int count) =>
                model.RefreshInPlaceAsync(start, count, kind: LibraryViewModel.CatalogRefreshKind.ContentChanged);
            var refresh = Read(950, 50);
            try
            {
                await wire.ChunkStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
                if (retry)
                {
                    Assert.Same(survivor, model.GetRenderableWindowItem(1000));
                    wire.Titles.Insert(0, ("another", "Another"));
                }
                else _ = Read(400, 50);
                var joined = Read(950, retry ? 51 : 50);
                wire.ReleaseChunk.TrySetResult();
                await wire.SecondChunkStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
                var last = retry ? 1001 : 1000;
                Assert.Equal(last + 1, model.TotalCount);
                Assert.Same(survivor, model.GetRenderableWindowItem(last));
                wire.ReleaseSecondChunk.TrySetResult();
                Assert.Equal(LibraryViewModel.CatalogRefreshResult.Completed, await joined);
                Assert.Equal(LibraryViewModel.CatalogRefreshResult.Completed, await refresh);
                await wire.CountStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
                Assert.Same(survivor, model.GetWindowItem(last));
            }
            finally { wire.ReleaseChunk.TrySetResult(); wire.ReleaseSecondChunk.TrySetResult(); wire.ReleaseCount.TrySetResult(); }
            await wire.Idle();
        }
    }

    [Fact]
    public async Task SuspendingDuringTerminalGrowthRestoresTheHeldExtent()
    {
        var (wire, model, _) = Scrolled(900);
        using (wire)
        {
            await wire.Idle();
            wire.Titles.Insert(0, ("new", "New"));
            wire.HoldWindowAt = 0;
            var refresh = model.RefreshInPlaceAsync(900, 100, kind: LibraryViewModel.CatalogRefreshKind.ContentChanged);
            try
            {
                await wire.ChunkStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
                Assert.Equal(1001, model.TotalCount);
                model.SuspendCatalogLoads();
                Assert.Equal(1000, model.TotalCount);
                Assert.Equal(1000, model.Items.Count);
                Assert.Equal("item-999", model.GetRenderableWindowItem(999)?.ContentId);
            }
            finally { wire.ReleaseChunk.TrySetResult(); }
            Assert.Equal(LibraryViewModel.CatalogRefreshResult.Deferred, await refresh);
        }
    }

    [Fact]
    public async Task MalformedRowsDoNotAbortTheRefreshOrShiftNeighboringTitles()
    {
        var (wire, model, _) = Scrolled();
        using (wire)
        {
            await wire.Idle();
            var unchanged = model.GetWindowItem(510)!;
            model.GetWindowItem(511)!.ContentId = null!;
            wire.Titles[511] = (null!, "Missing ID");
            wire.Titles[512] = ("item-512", "Changed");
            wire.NullCollections = true;
            Assert.Equal(LibraryViewModel.CatalogRefreshResult.Completed,
                await model.RefreshInPlaceAsync(500, 60, kind: LibraryViewModel.CatalogRefreshKind.ContentChanged));
            Assert.Same(unchanged, model.GetRenderableWindowItem(510));
            Assert.Null(model.GetRenderableWindowItem(511));
            var changed = model.GetRenderableWindowItem(512)!;
            Assert.Equal("Changed", changed.Title);
            Assert.Empty(changed.Genres);
            Assert.Empty(changed.Networks);
            Assert.Empty(changed.Studios);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AContentRefreshKeepsEveryUnchangedItemAndReplacesOnlyTheChangedOnes(bool inserted)
    {
        var (wire, model, _) = Scrolled();
        using (wire)
        {
            await wire.Idle();
            var before = Enumerable.Range(400, 200).ToDictionary(index => "item-" + index, index => model.GetWindowItem(index)!);
            wire.Titles[510] = ("item-510", "Renamed");
            if (inserted) wire.Titles.Insert(450, ("new-title", "Brand New"));
            var published = new List<bool>();
            void Rendered()
            {
                for (var index = 500; index < 560; index++)
                    if (model.GetRenderableWindowItem(index) is { } item && item.ContentId != "item-510")
                        published.Add(ReferenceEquals(item, before[item.ContentId]));
            }
            model.WindowLoaded += Rendered;
            Assert.Equal(LibraryViewModel.CatalogRefreshResult.Completed,
                await model.RefreshInPlaceAsync(500, 60, kind: LibraryViewModel.CatalogRefreshKind.ContentChanged));
            model.WindowLoaded -= Rendered;
            Assert.NotEmpty(published);
            Assert.All(published, kept => Assert.True(kept)); // Neither the early viewport nor the merge shows a copy.
            var shift = inserted ? 1 : 0;
            for (var index = 451; index < 599; index++)
            {
                var item = model.GetWindowItem(index)!;
                Assert.Equal("item-" + (index - shift), item.ContentId);
                if (item.ContentId == "item-510")
                {
                    Assert.NotSame(before["item-510"], item);
                    Assert.Equal("Renamed", item.Title);
                }
                else Assert.Same(before[item.ContentId], item);
            }
            if (inserted) Assert.Equal("new-title", model.GetWindowItem(450)?.ContentId);
        }
    }

    [Theory]
    [InlineData("watched", 500)]
    [InlineData("watched", 560)]
    [InlineData("favorite", 500)]
    [InlineData("favorite", 560)]
    [InlineData("progress", 500)]
    [InlineData("progress", 560)]
    public async Task ContentRefreshRejectsPreMutationViewportAndHeldWindowSnapshots(string mutation, int pausedAt)
    {
        var (wire, model, _) = Scrolled();
        using (wire)
        {
            await wire.Idle();
            wire.HoldWindowAt = pausedAt;
            int requestStart;
            lock (wire.Requests) requestStart = wire.Requests.Count;
            var refresh = model.RefreshInPlaceAsync(500, 60, kind: LibraryViewModel.CatalogRefreshKind.ContentChanged);
            await wire.ChunkStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var renderedAfterMutation = new ConcurrentQueue<bool>();
            bool IsNewState(SiloPlayer.Core.Models.Home.MediaItem item) => mutation switch
            {
                "watched" => item.UserState?.Played == true,
                "favorite" => item.UserState?.IsFavorite == true,
                _ => item.PositionSeconds == 80
            };
            void RecordRender()
            {
                if (model.GetRenderableWindowItem(500) is { } item) renderedAfterMutation.Enqueue(IsNewState(item));
            }
            try
            {
                wire.Played = mutation == "watched";
                wire.Favorite = mutation == "favorite";
                wire.PositionSeconds = mutation == "progress" ? 80 : 0;
                model.UpdateCachedItems("item-500", item => mutation switch
                {
                    "watched" => MediaItemStateUpdater.SetWatched(item, true),
                    "favorite" => MediaItemStateUpdater.SetFavorite(item, true),
                    _ => MediaItemStateUpdater.SetPlaybackProgress(item, 80, 100, false, DateTime.UtcNow)
                });
                model.WindowLoaded += RecordRender;
                Assert.True(IsNewState(model.GetRenderableWindowItem(500)!));
                wire.ReleaseChunk.SetResult();
                Assert.Equal(LibraryViewModel.CatalogRefreshResult.Completed, await refresh);
            }
            finally
            {
                wire.ReleaseChunk.TrySetResult();
                model.WindowLoaded -= RecordRender;
            }
            Assert.True(IsNewState(model.GetWindowItem(500)!));
            Assert.True(IsNewState(model.GetRenderableWindowItem(500)!));
            var rendered = renderedAfterMutation.ToArray();
            Assert.NotEmpty(rendered);
            Assert.All(rendered, state => Assert.True(state));
            var reads = wire.Requests.Skip(requestStart).Where(read => read.ContainsKey("skip_total")).ToList();
            var freshStarts = reads.Where(read => !read.ContainsKey("cursor")).ToList();
            Assert.Equal(2, freshStarts.Count);
            Assert.NotEqual(wire.SnapshotOf(freshStarts[0]), wire.SnapshotOf(freshStarts[1]));
        }
    }

    [Theory]
    [InlineData("settle")]
    [InlineData("navigation")]
    [InlineData("profile")]
    public async Task ContentRefreshWaitsForFinalProgressPersistenceUnderItsOwner(string completion)
    {
        var (wire, model, _) = Scrolled();
        using (wire)
        {
            await wire.Idle();
            var persisted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            model.TrackPendingProgressSave(persisted.Task);
            model.UpdateCachedItems("item-500", item => MediaItemStateUpdater.SetPlaybackProgress(item, 80, 100, false, DateTime.UtcNow));
            var requests = wire.Requests.Count;
            var refresh = model.RefreshInPlaceAsync(500, 60, kind: LibraryViewModel.CatalogRefreshKind.ContentChanged);
            Assert.False(refresh.IsCompleted);
            Assert.Equal(requests, wire.Requests.Count);
            Assert.Equal(80, model.GetRenderableWindowItem(500)!.PositionSeconds);
            if (completion == "navigation") model.SuspendCatalogLoads();
            if (completion == "profile") wire.Client.SetProfile("replacement");
            wire.PositionSeconds = 80;
            persisted.SetResult();
            Assert.Equal(completion == "settle" ? LibraryViewModel.CatalogRefreshResult.Completed : LibraryViewModel.CatalogRefreshResult.Deferred,
                await refresh);
            if (completion == "settle") Assert.Equal(80, model.GetWindowItem(500)!.PositionSeconds);
            else Assert.Equal(requests, wire.Requests.Count);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetainedRefreshUsesAppLifetimeProgressBarrierWithoutALibraryRecipient(bool duringRead)
    {
        using var wire = new Catalog();
        var cache = new ItemDetailPrefetchCache((string _, CancellationToken _) =>
            Task.FromResult(new SiloPlayer.Core.Models.Catalog.MediaItemDetail()));
        var messenger = new CommunityToolkit.Mvvm.Messaging.WeakReferenceMessenger();
        SiloPlayer.Services.DetailCacheInvalidation.Attach(cache, messenger);
        var model = new LibraryViewModel(new CatalogApi(wire.Client), cache)
        { Library = new Library { Id = 1, Type = "movie" } };
        await model.LoadCommand.ExecuteAsync(null);
        await model.LoadWindowAsync(500, 60);
        await wire.Idle();
        var persisted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void FinalSave() => messenger.Send(new SiloPlayer.Messaging.PlaybackProgressUpdated(
            "item-500", 80, 100, false) { Persisted = persisted.Task });
        if (!duringRead) FinalSave();
        else wire.HoldWindowAt = 500;
        var before = wire.Requests.Count;
        var refresh = model.RefreshInPlaceAsync(500, 60, kind: LibraryViewModel.CatalogRefreshKind.ContentChanged);
        if (duringRead)
        {
            await wire.ChunkStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            FinalSave(); // No LibraryPage recipient calls TrackPendingProgressSave.
            wire.ReleaseChunk.SetResult();
        }
        else Assert.Equal(before, wire.Requests.Count);
        Assert.False(refresh.IsCompleted);
        wire.PositionSeconds = 80;
        persisted.SetResult();
        Assert.Equal(LibraryViewModel.CatalogRefreshResult.Completed, await refresh);
        Assert.Equal(80, model.GetWindowItem(500)!.PositionSeconds);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ContentRefreshCannotRetainRowsAcrossAccessOrProfileLoss(bool profile)
    {
        var (wire, model, _) = Scrolled();
        using (wire)
        {
            await wire.Idle();
            wire.HoldWindowAt = 500;
            var refresh = model.RefreshInPlaceAsync(500, 60, kind: LibraryViewModel.CatalogRefreshKind.ContentChanged);
            try
            {
                await wire.ChunkStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
                Assert.NotNull(model.GetRenderableWindowItem(500));
                if (profile) wire.Client.SetProfile("another-profile");
                else wire.Client.InvalidateAccessContext();
                Assert.Null(model.GetRenderableWindowItem(500));
            }
            finally { wire.ReleaseChunk.TrySetResult(); }
            Assert.Equal(LibraryViewModel.CatalogRefreshResult.Deferred, await refresh);
            Assert.Null(model.GetRenderableWindowItem(500));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ContentRefreshFailureOrChurnHandsBackWithoutRetryingOrHidingAuthorizedRows(bool churn)
    {
        var (wire, model, _) = Scrolled();
        using (wire)
        {
            await wire.Idle();
            wire.OmitWindowTotals = true;
            wire.Titles.Insert(450, ("new-title", "Brand New"));
            if (churn) { wire.ChangeSnapshotAt = 560; wire.SnapshotChangesRemaining = 20; }
            else wire.FailWindowAt = 560;
            var reads = wire.Requests.Count;
            var result = await model.RefreshInPlaceAsync(500, 60, kind: LibraryViewModel.CatalogRefreshKind.ContentChanged);
            Assert.Equal(churn ? LibraryViewModel.CatalogRefreshResult.Deferred : LibraryViewModel.CatalogRefreshResult.Failed, result);
            Assert.False(model.RequiresCatalogConfirmation);
            Assert.False(model.RequiresCatalogRefresh);
            Assert.Null(model.ErrorMessage);
            Assert.Equal("item-500", model.GetRenderableWindowItem(500)?.ContentId);
            Assert.Equal("item-0", model.GetRenderableWindowItem(0)?.ContentId);
            await wire.Idle();
            // Neither an exact count nor a refresh-window retry owns the recovery.
            Assert.All(wire.Requests.Skip(reads), read => Assert.True(read.ContainsKey("skip_total")));
            Assert.InRange(wire.Requests.Skip(reads).Count(read => read.ContainsKey("skip_total")), 2, 4);
            var stopped = wire.Requests.Count;
            // Even a cached foreground range must establish a fresh snapshot,
            // rather than splice fresh positions into retained old-snapshot rows.
            await model.LoadWindowAsync(500, 60);
            var ids = Enumerable.Range(499, 62).Select(index => model.GetRenderableWindowItem(index)?.ContentId).ToArray();
            Assert.DoesNotContain(ids, id => id is null);
            Assert.Equal(ids.Length, ids.Distinct().Count());
            Assert.Equal("item-498", ids[0]);
            Assert.Equal("item-499", ids[1]);
            Assert.Equal("item-559", ids[^1]);
            Assert.Null(model.GetWindowItem(0));
            await wire.Idle();
            var target = Assert.Single(wire.Requests.Skip(stopped).Where(read => read.ContainsKey("skip_total")));
            Assert.False(target.ContainsKey("cursor"));
            var count = Assert.Single(wire.Requests.Skip(stopped).Where(read => !read.ContainsKey("skip_total")));
            Assert.Equal(wire.SnapshotOf(target), count["cursor"]);
            stopped = wire.Requests.Count;
            await model.LoadWindowAsync(500, 60);
            await wire.Idle();
            Assert.Equal(stopped, wire.Requests.Count);
        }
    }

    [Theory]
    [InlineData("exact")]
    [InlineData("estimated")]
    [InlineData("failed")]
    public async Task EmptyRecoverySeekAfterShrinkCountsItsSnapshotAndReloadsWithinTheNewExtent(string countOutcome)
    {
        var exact = countOutcome == "exact";
        var remaining = exact ? 300 : 450;
        var (wire, model, _) = Scrolled(sort: exact ? "title" : "year");
        using (wire)
        {
            await model.EnsureLetterIndexAsync();
            await wire.Idle();
            wire.OmitWindowTotals = true;
            wire.Titles.RemoveRange(remaining, 1000 - remaining);
            wire.FailWindowAt = 560;
            wire.HoldCount = true;
            wire.EstimateCount = countOutcome == "estimated";
            wire.FailCount = countOutcome == "failed";
            var counted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            model.WindowLoaded += () =>
            {
                if (exact ? model.TotalCount == 300 && model.DisplayTotalCount == 300
                    : model.TotalCount == 480 && model.ExactCountFailed) counted.TrySetResult();
            };

            try
            {
                Assert.Equal(LibraryViewModel.CatalogRefreshResult.Failed,
                    await model.RefreshInPlaceAsync(500, 60, kind: LibraryViewModel.CatalogRefreshKind.ContentChanged));
                var reads = wire.Requests.Count;
                await model.EnsureRangeLoadedAsync(500, 559);
                await wire.CountStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
                Assert.Equal(-1, model.WindowStartIndex);
                Assert.Equal(1000, model.TotalCount);
                var recovery = wire.Requests.Skip(reads).ToArray();
                Assert.Equal(2, recovery.Length);
                Assert.Equal("480", recovery[0]["seek"]);
                Assert.True(recovery[0].ContainsKey("skip_total"));
                Assert.False(recovery[0].ContainsKey("cursor"));
                Assert.False(recovery[1].ContainsKey("skip_total"));
                Assert.Equal(wire.SnapshotOf(recovery[0]), recovery[1]["cursor"]);

                wire.ReleaseCount.TrySetResult();
                await counted.Task.WaitAsync(TimeSpan.FromSeconds(3));
                await model.EnsureRangeLoadedAsync(500, 559);
                Assert.Equal(remaining, model.TotalCount);
                Assert.Equal($"item-{remaining - 1}", model.GetRenderableWindowItem(remaining - 1)?.ContentId);
                Assert.Equal(exact ? "240" : "420", wire.Requests[^1]["seek"]);
                Assert.Equal(wire.SnapshotOf(recovery[0]), wire.Requests[^1]["cursor"]);
            }
            finally { wire.ReleaseCount.TrySetResult(); }
        }
    }

    [Fact]
    public async Task EmptySeekShrinksTheRunwayWhenTheCountHasAlreadySettledAsEstimated()
    {
        using var wire = new Catalog { OmitWindowTotals = true, EstimateCount = true };
        wire.Titles.RemoveRange(120, 880);
        var model = new LibraryViewModel(new CatalogApi(wire.Client))
        {
            Library = new Library { Id = 1, Type = "movie" }, SelectedSort = "year",
        };
        var countFailed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        model.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(model.IsExactCountLoading) && !model.IsExactCountLoading && model.ExactCountFailed)
                countFailed.TrySetResult();
        };

        await model.LoadCommand.ExecuteAsync(null);
        await countFailed.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(400, model.TotalCount);
        await model.LoadWindowAsync(130, 1);
        Assert.Equal(-1, model.WindowStartIndex);
        Assert.Equal(120, model.TotalCount);
        await model.EnsureRangeLoadedAsync(130, 130);
        Assert.Equal("item-119", model.GetRenderableWindowItem(119)?.ContentId);
        Assert.Equal(1, wire.CountReads);
    }

    [Theory]
    [InlineData(0, false)] // Covered by a cached window.
    [InlineData(240, false)] // Would otherwise read from the old snapshot.
    [InlineData(0, true)] // A failed recovery must leave the cached card renderable.
    public async Task ContentRecoveryWithoutAnActiveWindowReadsAFreshSnapshot(int start, bool failFirst)
    {
        var (wire, model, totals) = Scrolled();
        using (wire)
        {
            await model.EnsureLetterIndexAsync();
            await wire.Idle();
            wire.Titles.RemoveRange(300, 700);
            wire.LetterPosition = 150;
            wire.OmitWindowTotals = true;
            Assert.Equal(LibraryViewModel.CatalogRefreshResult.Completed,
                await model.RefreshInPlaceAsync(500, 60, kind: LibraryViewModel.CatalogRefreshKind.ContentChanged));
            await wire.Idle();
            Assert.Equal(-1, model.WindowStartIndex);
            Assert.Equal(300, model.TotalCount);
            var cached = model.GetWindowItem(0);
            Assert.Equal("item-0", cached?.ContentId);
            Assert.Null(model.GetWindowItem(240));
            wire.Titles[start] = ("replacement", "New scan result");

            var reads = wire.Requests.Count;
            Assert.Equal(LibraryViewModel.CatalogRefreshResult.NotLoaded,
                await model.RefreshInPlaceAsync(start, 60, kind: LibraryViewModel.CatalogRefreshKind.ContentChanged));
            wire.HoldWindowAt = start;
            if (failFirst) wire.FailWindowAt = start;
            var recoveryTask = model.RecoverCatalogViewportAsync(start, 60);
            try
            {
                await wire.ChunkStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
                Assert.Same(cached, model.GetRenderableWindowItem(0));
            }
            finally { wire.ReleaseChunk.TrySetResult(); }

            var result = await recoveryTask;
            if (failFirst)
            {
                Assert.Equal(LibraryViewModel.CatalogRefreshResult.Failed, result);
                Assert.Same(cached, model.GetRenderableWindowItem(0));
                Assert.True(model.HasRenderableContent);
                Assert.False(Assert.Single(wire.Requests.Skip(reads)).ContainsKey("cursor"));
                wire.FailWindowAt = null;
                reads = wire.Requests.Count;
                result = await model.RecoverCatalogViewportAsync(start, 60);
            }
            Assert.Equal(LibraryViewModel.CatalogRefreshResult.Completed, result);
            await wire.Idle();

            Assert.DoesNotContain(0, totals);
            Assert.Equal(300, model.TotalCount);
            Assert.Equal("replacement", model.GetRenderableWindowItem(start)?.ContentId);
            if (start != 0) Assert.Null(model.GetRenderableWindowItem(0));
            var recovery = wire.Requests.Skip(reads).ToArray();
            Assert.Equal(2, recovery.Length);
            Assert.Equal(start.ToString(), recovery[0]["seek"]);
            Assert.True(recovery[0].ContainsKey("skip_total"));
            Assert.False(recovery[0].ContainsKey("cursor"));
            Assert.False(recovery[1].ContainsKey("skip_total"));
            Assert.Equal(wire.SnapshotOf(recovery[0]), recovery[1]["cursor"]);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetainedRefreshHandbackReplacesAnAlreadyExactCountAndAllowsJumpsPastTheOldExtent(bool churn)
    {
        var (wire, model, _) = Scrolled();
        using (wire)
        {
            await model.EnsureLetterIndexAsync();
            await wire.Idle();
            Assert.Equal(1000, model.TotalCount);
            Assert.Equal(1000, model.DisplayTotalCount);
            wire.OmitWindowTotals = true;
            wire.Titles.InsertRange(450, Enumerable.Range(0, 10).Select(index => ("added-" + index, "A added " + index)));
            wire.LetterPosition = 1009;
            if (churn) { wire.ChangeSnapshotAt = 560; wire.SnapshotChangesRemaining = 20; }
            else wire.FailWindowAt = 560;

            // Include the page's one failed/churned retry, not just its first batch.
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var counts = wire.CountReads;
                var result = await model.RefreshInPlaceAsync(500, 60, kind: LibraryViewModel.CatalogRefreshKind.ContentChanged);
                Assert.Equal(churn ? LibraryViewModel.CatalogRefreshResult.Deferred : LibraryViewModel.CatalogRefreshResult.Failed, result);
                await wire.Idle();
                Assert.Equal(counts, wire.CountReads);
                Assert.Equal(1000, model.TotalCount);
            }

            // A title arrives after the handback, before foreground browsing
            // establishes a new snapshot. An early exact count would cut it off.
            wire.Titles.Add(("new-tail", "New tail"));
            var recoveryReads = wire.Requests.Count;
            var counted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            model.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(model.DisplayTotalCount) && model.DisplayTotalCount == 1011)
                    counted.TrySetResult();
            };
            await model.LoadWindowAsync(960, 40);
            await counted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var recovery = wire.Requests.Skip(recoveryReads).ToArray();
            Assert.Equal(2, recovery.Length);
            Assert.True(recovery[0].ContainsKey("skip_total"));
            Assert.False(recovery[0].ContainsKey("cursor"));
            Assert.False(recovery[1].ContainsKey("skip_total"));
            Assert.Equal(wire.SnapshotOf(recovery[0]), recovery[1]["cursor"]);
            Assert.Equal(1011, model.TotalCount);
            Assert.Equal("new-tail", model.GetRenderableWindowItem(model.TotalCount - 1)?.ContentId);

            var landed = -1;
            model.LetterJumpRequested += position => landed = position;
            await model.JumpToLetterCommand.ExecuteAsync("M").WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(1009, landed);
            Assert.Equal("item-999", model.GetRenderableWindowItem(landed)?.ContentId);
            Assert.Null(model.LetterJumpError);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SuspendingRetainedRefreshHandbackKeepsOldRowsDisplayOnlyUntilAFreshWindowLands(bool churn)
    {
        var (wire, model, _) = Scrolled();
        using (wire)
        {
            await wire.Idle();
            wire.Titles.Insert(450, ("new-title", "Brand New"));
            if (churn) { wire.ChangeSnapshotAt = 560; wire.SnapshotChangesRemaining = 20; }
            else wire.FailWindowAt = 560;
            var result = await model.RefreshInPlaceAsync(500, 60, kind: LibraryViewModel.CatalogRefreshKind.ContentChanged);
            Assert.Equal(churn ? LibraryViewModel.CatalogRefreshResult.Deferred : LibraryViewModel.CatalogRefreshResult.Failed, result);
            await wire.Idle();

            model.SuspendCatalogLoads();
            Assert.Equal("item-599", model.GetRenderableWindowItem(599)?.ContentId);
            Assert.Empty(await model.PrefetchAroundAsync(600, 659, forward: true));
            var reads = wire.Requests.Count;
            await model.LoadWindowAsync(600, 60);
            var target = Assert.Single(wire.Requests.Skip(reads).Where(read => read.ContainsKey("skip_total")));
            Assert.False(target.ContainsKey("cursor"));
            Assert.Null(model.GetRenderableWindowItem(599));
            Assert.Null(model.GetWindowItem(0));

            // Fill back across the old seam using only the newly established snapshot.
            await model.LoadWindowAsync(540, 120);
            var ids = Enumerable.Range(540, 120).Select(index => model.GetRenderableWindowItem(index)?.ContentId).ToArray();
            Assert.Equal(wire.Titles.Skip(540).Take(120).Select(title => title.Id), ids);
            Assert.Equal(ids.Length, ids.Distinct().Count());
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task LetterJumpAfterRetainedRefreshHandbackUsesFreshSnapshot(bool churn, bool remove)
    {
        using var wire = new Catalog();
        for (var index = 0; index < wire.Titles.Count; index++)
            wire.Titles[index] = ("item-" + index, (index < 500 ? "A " : "M ") + index);
        var model = new LibraryViewModel(new CatalogApi(wire.Client)) { Library = new Library { Id = 1, Type = "movie" } };
        await model.LoadCommand.ExecuteAsync(null);
        await model.EnsureLetterIndexAsync();
        await model.LoadWindowAsync(400, 100);
        await model.LoadWindowAsync(500, 100);
        await wire.Idle();
        if (churn) { wire.ChangeSnapshotAt = 560; wire.SnapshotChangesRemaining = 20; }
        else wire.FailWindowAt = 560;

        var result = await model.RefreshInPlaceAsync(500, 60, kind: LibraryViewModel.CatalogRefreshKind.ContentChanged);

        Assert.Equal(churn ? LibraryViewModel.CatalogRefreshResult.Deferred : LibraryViewModel.CatalogRefreshResult.Failed, result);
        Assert.False(model.RequiresCatalogRefresh);
        Assert.Equal("item-500", model.GetRenderableWindowItem(500)?.ContentId);
        if (remove) wire.Titles.RemoveRange(100, 10);
        else wire.Titles.InsertRange(100, Enumerable.Range(0, 10).Select(index => ("added-" + index, "A added " + index)));
        wire.LetterPosition = remove ? 490 : 510;
        var landed = -1;
        model.LetterJumpRequested += position => landed = position;
        var reads = wire.Requests.Count;

        await model.JumpToLetterCommand.ExecuteAsync("M").WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Equal(wire.LetterPosition, landed);
        Assert.Equal("item-500", model.GetRenderableWindowItem(landed)?.ContentId);
        Assert.Equal("M 500", model.GetRenderableWindowItem(landed)?.Title);
        Assert.Null(model.GetWindowItem(0));
        var target = Assert.Single(wire.Requests.Skip(reads).Where(read => read.ContainsKey("skip_total")));
        Assert.False(target.ContainsKey("cursor"));
        Assert.Null(model.LetterJumpError);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetainedRefreshHandbackRestartsCanceledLettersAndCount(bool churn)
    {
        // A skip-total response must omit its count so the optional count read
        // actually starts and can be canceled by the retained refresh.
        using var wire = new Catalog { HoldLetters = true, HoldCount = true, OmitWindowTotals = true };
        var model = new LibraryViewModel(new CatalogApi(wire.Client)) { Library = new Library { Id = 1, Type = "movie" } };
        try
        {
            await model.LoadCommand.ExecuteAsync(null);
            await wire.LettersStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await wire.CountStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await model.LoadWindowAsync(400, 100);
            await model.LoadWindowAsync(500, 100);
            Assert.True(model.IsLetterIndexLoading);
            Assert.Null(model.LetterIndex);
            wire.HoldLetters = wire.HoldCount = false;
            if (churn) { wire.ChangeSnapshotAt = 560; wire.SnapshotChangesRemaining = 20; }
            else wire.FailWindowAt = 560;

            // The HTTP handler becoming idle does not mean the view model
            // has finished deserializing and publishing the replacement reads.
            var lettersFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            model.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(model.IsLetterIndexLoading) && !model.IsLetterIndexLoading &&
                    Volatile.Read(ref wire.LetterReads) == 2)
                    lettersFinished.TrySetResult();
            };
            var result = await model.RefreshInPlaceAsync(500, 60, kind: LibraryViewModel.CatalogRefreshKind.ContentChanged);

            Assert.Equal(churn ? LibraryViewModel.CatalogRefreshResult.Deferred : LibraryViewModel.CatalogRefreshResult.Failed, result);
            await lettersFinished.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(2, wire.LetterReads);
            Assert.Equal(1, wire.CountReads);
            Assert.NotNull(model.LetterIndex);
            Assert.False(model.IsLetterIndexLoading);
            Assert.False(model.LetterIndexFailed);
            var reads = wire.Requests.Count;
            var countSettled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            model.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(model.IsExactCountLoading) && !model.IsExactCountLoading && wire.CountReads == 2)
                    countSettled.TrySetResult();
            };
            await model.LoadWindowAsync(500, 60);
            await countSettled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(2, wire.CountReads);
            var recovery = wire.Requests.Skip(reads).ToArray();
            Assert.Equal(2, recovery.Length);
            Assert.True(recovery[0].ContainsKey("skip_total"));
            Assert.Equal(wire.SnapshotOf(recovery[0]), recovery[1]["cursor"]);
            Assert.Equal(1000, model.DisplayTotalCount);
            Assert.Equal("item-500", model.GetRenderableWindowItem(500)?.ContentId);
        }
        finally
        {
            wire.ReleaseLetters.TrySetResult();
            wire.ReleaseCount.TrySetResult();
        }
    }

    [Theory]
    [InlineData("completed")]
    [InlineData("failed")]
    [InlineData("churned")]
    [InlineData("interrupted")]
    public async Task ContentRefreshRestartsRequestedFilterFacets(string outcome)
    {
        var (wire, model, _) = Scrolled();
        using (wire)
        {
            await wire.Idle();
            wire.HoldFilters = true;
            var filters = model.EnsureFiltersLoadedAsync();
            try
            {
                await wire.FiltersStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
                Assert.DoesNotContain("Drama", model.Genres);
                wire.HoldFilters = false;
                if (outcome == "failed") wire.FailWindowAt = 560;
                if (outcome == "churned") { wire.ChangeSnapshotAt = 560; wire.SnapshotChangesRemaining = 20; }
                if (outcome == "interrupted") { wire.HoldWindowAt = 500; wire.LetterPosition = 700; }

                var refresh = model.RefreshInPlaceAsync(500, 60, kind: LibraryViewModel.CatalogRefreshKind.ContentChanged);
                if (outcome == "interrupted")
                {
                    await wire.ChunkStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
                    await model.JumpToLetterCommand.ExecuteAsync("M").WaitAsync(TimeSpan.FromSeconds(3));
                    wire.ReleaseChunk.TrySetResult();
                }
                var result = await refresh.WaitAsync(TimeSpan.FromSeconds(3));
                Assert.Equal(outcome switch
                {
                    "completed" => LibraryViewModel.CatalogRefreshResult.Completed,
                    "failed" => LibraryViewModel.CatalogRefreshResult.Failed,
                    _ => LibraryViewModel.CatalogRefreshResult.Deferred,
                }, result);
                await filters.WaitAsync(TimeSpan.FromSeconds(3));
                await wire.Idle();
                Assert.Equal(2, wire.FilterReads);
                // The restarted read is applied after its response returns, so wait for the
                // model's own load instead of a fixed pause. A read that was dropped rather
                // than applied would start a third one here and fail the count below.
                await model.EnsureFiltersLoadedAsync().WaitAsync(TimeSpan.FromSeconds(3));
                Assert.Equal(2, wire.FilterReads);
                Assert.Contains("Drama", model.Genres);
                Assert.Contains("Studio", model.Studios);
            }
            finally
            {
                wire.ReleaseFilters.TrySetResult();
                wire.ReleaseChunk.TrySetResult();
            }
        }
    }

    [Fact]
    public async Task InterruptedRetainedRefreshRestartsCountAfterFreshCardsWhenLetterReadFails()
    {
        // Exact totals on card windows would bypass the held count entirely.
        using var wire = new Catalog { HoldCount = true, OmitWindowTotals = true };
        var model = new LibraryViewModel(new CatalogApi(wire.Client)) { Library = new Library { Id = 1, Type = "movie" } };
        try
        {
            await model.LoadCommand.ExecuteAsync(null);
            await model.EnsureLetterIndexAsync();
            await wire.CountStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await model.LoadWindowAsync(400, 100);
            await model.LoadWindowAsync(500, 100);
            wire.HoldWindowAt = 500;
            var refresh = model.RefreshInPlaceAsync(500, 60, kind: LibraryViewModel.CatalogRefreshKind.ContentChanged);
            await wire.ChunkStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            wire.HoldCount = false;
            wire.FailLetters = true;

            await model.JumpToLetterCommand.ExecuteAsync("M").WaitAsync(TimeSpan.FromSeconds(3));
            wire.ReleaseChunk.TrySetResult();
            Assert.Equal(LibraryViewModel.CatalogRefreshResult.Deferred, await refresh);

            await wire.Idle();
            Assert.NotNull(model.LetterJumpError);
            Assert.Equal(1, wire.CountReads);
            Assert.Equal("item-500", model.GetRenderableWindowItem(500)?.ContentId);
            var reads = wire.Requests.Count;
            await model.LoadWindowAsync(500, 60);
            await wire.Idle();
            Assert.Equal(2, wire.CountReads);
            var recovery = wire.Requests.Skip(reads).ToArray();
            Assert.Equal(2, recovery.Length);
            Assert.True(recovery[0].ContainsKey("skip_total"));
            Assert.Equal(wire.SnapshotOf(recovery[0]), recovery[1]["cursor"]);
            Assert.Equal(1000, model.DisplayTotalCount);
            Assert.Equal("item-500", model.GetRenderableWindowItem(500)?.ContentId);
        }
        finally
        {
            wire.ReleaseChunk.TrySetResult();
            wire.ReleaseCount.TrySetResult();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LetterJumpDuringHealthyRefreshRetainsViewportAndLoadsTarget(bool failTarget)
    {
        var (wire, model, totals) = Scrolled();
        using (wire)
        {
            await wire.Idle();
            wire.LetterPosition = 700;
            await model.EnsureLetterIndexAsync();
            wire.HoldWindowAt = 500;
            var refresh = model.RefreshInPlaceAsync(500, 60, kind: LibraryViewModel.CatalogRefreshKind.ContentChanged);
            await wire.ChunkStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            if (failTarget) wire.FailWindowAt = 660;
            var jump = model.JumpToLetterCommand.ExecuteAsync("M");
            try
            {
                await jump.WaitAsync(TimeSpan.FromSeconds(3));
                Assert.Equal(1000, model.TotalCount);
                Assert.DoesNotContain(0, totals);
                Assert.NotNull(model.LetterIndex);
                if (failTarget)
                {
                    Assert.Equal("item-500", model.GetRenderableWindowItem(500)?.ContentId);
                    Assert.NotNull(model.LetterJumpError);
                }
                else
                    Assert.Equal("item-700", model.GetRenderableWindowItem(700)?.ContentId);
            }
            finally { wire.ReleaseChunk.TrySetResult(); }
            Assert.Equal(LibraryViewModel.CatalogRefreshResult.Deferred, await refresh);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LetterJumpDuringHealthyRefreshUsesFreshRowsWhenTitlesBeforeTheLetterMove(bool remove)
    {
        using var wire = new Catalog();
        for (var index = 0; index < wire.Titles.Count; index++)
            wire.Titles[index] = ("item-" + index, (index < 500 ? "A " : "M ") + index);
        var model = new LibraryViewModel(new CatalogApi(wire.Client)) { Library = new Library { Id = 1, Type = "movie" } };
        await model.LoadCommand.ExecuteAsync(null);
        await model.EnsureLetterIndexAsync();
        await model.LoadWindowAsync(400, 100);
        await model.LoadWindowAsync(500, 100);
        await wire.Idle();
        if (remove) wire.Titles.RemoveRange(100, 10);
        else wire.Titles.InsertRange(100, Enumerable.Range(0, 10).Select(index => ("added-" + index, "A added " + index)));
        wire.LetterPosition = remove ? 490 : 510;
        wire.HoldWindowAt = 500;
        var landed = -1;
        model.LetterJumpRequested += position => landed = position;
        var refresh = model.RefreshInPlaceAsync(500, 60, kind: LibraryViewModel.CatalogRefreshKind.ContentChanged);
        try
        {
            await wire.ChunkStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var reads = wire.Requests.Count;
            await model.JumpToLetterCommand.ExecuteAsync("M").WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(wire.LetterPosition, landed);
            Assert.Equal("item-500", model.GetRenderableWindowItem(landed)?.ContentId);
            Assert.Equal("M 500", model.GetRenderableWindowItem(landed)?.Title);
            Assert.Null(model.GetWindowItem(0)); // Old-snapshot held rows are no longer authoritative.
            var target = wire.Requests.Skip(reads).First(read => read.ContainsKey("skip_total"));
            Assert.False(target.ContainsKey("cursor"));
            await model.LoadWindowAsync(100, 60);
            Assert.Equal(wire.Titles[100].Id, model.GetRenderableWindowItem(100)?.ContentId);
        }
        finally { wire.ReleaseChunk.TrySetResult(); }
        Assert.Equal(LibraryViewModel.CatalogRefreshResult.Deferred, await refresh);
    }

    [Fact]
    public async Task LetterIndexFailureDuringHealthyRefreshKeepsRailAndOldViewport()
    {
        var (wire, model, totals) = Scrolled();
        using (wire)
        {
            await wire.Idle();
            await model.EnsureLetterIndexAsync();
            var rail = model.LetterIndex;
            wire.HoldWindowAt = 500;
            var refresh = model.RefreshInPlaceAsync(500, 60, kind: LibraryViewModel.CatalogRefreshKind.ContentChanged);
            await wire.ChunkStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            wire.FailLetters = true;
            try
            {
                await model.JumpToLetterCommand.ExecuteAsync("M").WaitAsync(TimeSpan.FromSeconds(3));
                Assert.Same(rail, model.LetterIndex);
                Assert.Equal("item-500", model.GetRenderableWindowItem(500)?.ContentId);
                Assert.Equal(1000, model.TotalCount);
                Assert.DoesNotContain(0, totals);
                Assert.NotNull(model.LetterJumpError);
            }
            finally { wire.ReleaseChunk.TrySetResult(); }
            Assert.Equal(LibraryViewModel.CatalogRefreshResult.Deferred, await refresh);
        }
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedContentRefreshHandsJoinedForegroundViewportBack(bool churn)
    {
        var (wire, model, _) = Scrolled();
        using (wire)
        {
            await wire.Idle();
            wire.HoldWindowAt = 500;
            wire.HoldSecondWindowAt = 780;
            if (churn) { wire.ChangeSnapshotAt = 560; wire.SnapshotChangesRemaining = 20; }
            else wire.FailWindowAt = 560;
            var refresh = model.RefreshInPlaceAsync(500, 60, kind: LibraryViewModel.CatalogRefreshKind.ContentChanged);
            await wire.ChunkStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var foreground = model.LoadWindowAsync(800, 60);
            wire.ReleaseChunk.TrySetResult();
            Assert.Equal(churn ? LibraryViewModel.CatalogRefreshResult.Deferred : LibraryViewModel.CatalogRefreshResult.Failed, await refresh);
            try
            {
                await wire.SecondChunkStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
                Assert.Equal("item-800", model.GetRenderableWindowItem(800)?.ContentId);
            }
            finally { wire.ReleaseSecondChunk.TrySetResult(); }
            await foreground.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal("item-800", model.GetRenderableWindowItem(800)?.ContentId);
            Assert.Null(model.ErrorMessage);
            var stopped = wire.Requests.Count;
            await wire.Idle();
            Assert.Equal(stopped, wire.Requests.Count);
        }
    }
    [Fact]
    public async Task SuspendingAContentRefreshCancelsTheQueryAndLateCompletionCannotOverwriteTheRevisit()
    {
        var (wire, model, _) = Scrolled();
        using (wire)
        {
            await wire.Idle();
            wire.HoldWindowAt = 500;
            var old = model.RefreshInPlaceAsync(500, 60, kind: LibraryViewModel.CatalogRefreshKind.ContentChanged);
            await wire.ChunkStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            model.SuspendCatalogLoads();
            Assert.True(wire.HeldWindowCancelled);
            Assert.False(model.RequiresCatalogConfirmation);
            Assert.False(model.RequiresCatalogRefresh);
            Assert.Null(model.ErrorMessage);
            Assert.Equal("item-500", model.GetRenderableWindowItem(500)?.ContentId);
            wire.HoldWindowAt = null;
            wire.Titles[500] = ("replacement", "Replacement");
            Assert.Equal(LibraryViewModel.CatalogRefreshResult.Completed,
                await model.RefreshInPlaceAsync(500, 60, kind: LibraryViewModel.CatalogRefreshKind.ContentChanged));
            wire.ReleaseChunk.TrySetResult();
            Assert.Equal(LibraryViewModel.CatalogRefreshResult.Deferred, await old);
            Assert.Equal("replacement", model.GetRenderableWindowItem(500)?.ContentId);
        }
    }

    [Fact]
    public async Task ContentRefreshCannotBlessTransportUnconfirmedRows()
    {
        var (wire, model, _) = Scrolled();
        using (wire)
        {
            await wire.Idle();
            Reconnect(wire);
            wire.HoldWindowAt = 500;
            var refresh = model.RefreshInPlaceAsync(500, 60, kind: LibraryViewModel.CatalogRefreshKind.ContentChanged);
            try
            {
                await wire.ChunkStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
                Assert.True(model.RequiresCatalogConfirmation);
                Assert.Null(model.GetRenderableWindowItem(500));
                Assert.Null(model.GetRenderableWindowItem(0));
            }
            finally { wire.ReleaseChunk.TrySetResult(); }
            Assert.Equal(LibraryViewModel.CatalogRefreshResult.Completed, await refresh);
        }
    }

    [Fact]
    public async Task ForegroundReadJoinsContentRefreshButExplicitCatchUpQuarantinesItsUnconfirmedRows()
    {
        var (wire, model, _) = Scrolled();
        using (wire)
        {
            await wire.Idle();
            wire.HoldWindowAt = 500;
            var refresh = model.RefreshInPlaceAsync(500, 60, kind: LibraryViewModel.CatalogRefreshKind.ContentChanged);
            try
            {
                await wire.ChunkStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
                var visible = model.LoadWindowAsync(500, 60);
                Assert.NotNull(model.GetRenderableWindowItem(500));
                var catchUp = model.RefreshInPlaceAsync(500, 60);
                Assert.True(model.RequiresCatalogConfirmation);
                Assert.Null(model.GetRenderableWindowItem(500));
                wire.ReleaseChunk.TrySetResult();
                Assert.Equal(LibraryViewModel.CatalogRefreshResult.Completed, await catchUp);
                await visible;
            }
            finally { wire.ReleaseChunk.TrySetResult(); }
            Assert.Equal(LibraryViewModel.CatalogRefreshResult.Completed, await refresh);
        }
    }

    [Fact]
    public async Task AccessLossRetiresTheQueryBeforeLetterDeferral()
    {
        var (wire, model, _) = Scrolled();
        using (wire)
        {
            await model.EnsureLetterIndexAsync();
            wire.HoldWindowAt = 480; // The 60-row letter target at 500 uses its aligned window.
            var jump = model.JumpToLetterCommand.ExecuteAsync("M");
            try
            {
                await wire.ChunkStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
                Assert.True(model.IsLetterJumpInProgress);
                wire.Client.InvalidateAccessContext();
                Assert.Equal(LibraryViewModel.CatalogRefreshResult.NotLoaded,
                    await model.RefreshInPlaceAsync(500, 60, kind: LibraryViewModel.CatalogRefreshKind.ContentChanged));
                Assert.True(wire.HeldWindowCancelled);
                Assert.False(model.IsLetterJumpInProgress);
                Assert.Null(model.GetWindowItem(0));
                Assert.Null(model.GetWindowItem(500));
            }
            finally { wire.ReleaseChunk.TrySetResult(); }
            await jump;
            Assert.Null(model.GetRenderableWindowItem(500));
        }
    }

    [Fact]
    public async Task ReconnectCatchUpMergesAddedRemovedAndChangedTitlesWithoutResettingTheGrid()
    {
        var (wire, model, totals) = Scrolled();
        using (wire)
        {
            Assert.Equal(1000, model.TotalCount);
            var windowStart = model.WindowStartIndex;
            wire.Titles.Insert(450, ("new-title", "Brand New"));        // added while disconnected
            wire.Titles.RemoveAll(title => title.Id == "item-520");      // removed
            var changed = wire.Titles.FindIndex(title => title.Id == "item-510");
            wire.Titles[changed] = ("item-510", "Renamed");               // metadata changed
            var requests = wire.Requests.Count;

            Reconnect(wire);
            Assert.Equal(LibraryViewModel.CatalogRefreshResult.Completed, await model.RefreshInPlaceAsync(500, 60));
            await wire.Idle();

            // The extent never collapsed, so the canvas height and scroll offset stand.
            Assert.DoesNotContain(0, totals);
            Assert.Equal(1000, model.TotalCount);
            Assert.True(model.WindowStartIndex >= 0 && model.WindowStartIndex <= 500);
            Assert.Equal(windowStart, model.WindowStartIndex);
            // Changes are merged into the same positions.
            Assert.Equal("new-title", model.GetWindowItem(450)?.ContentId);
            Assert.Equal("item-499", model.GetWindowItem(500)?.ContentId);
            Assert.Equal("Renamed", model.GetWindowItem(511)?.Title);
            Assert.Equal("item-521", model.GetWindowItem(521)?.ContentId);
            Assert.DoesNotContain(Enumerable.Range(400, 200).Select(model.GetWindowItem), item => item?.ContentId == "item-520");
            // Every loaded window is still held: scrolling back needs no request.
            Assert.All(new[] { 0, 99, 400, 599 }, index => Assert.NotNull(model.GetWindowItem(index)));
            // The visible range is reread first, fresh (no pre-reconnect cursor), and
            // the other windows share its snapshot; nothing restarted from item 0 as a load.
            var refresh = wire.Requests.Skip(requests).Where(request => request.ContainsKey("skip_total")).ToList();
            Assert.Equal("500", refresh[0]["seek"]);
            Assert.False(refresh[0].ContainsKey("cursor"));
            Assert.All(refresh.Skip(1), request => Assert.Equal(wire.SnapshotOf(refresh[0]), wire.SnapshotOf(request)));
        }
    }

    [Fact]
    public async Task ScrollingAfterAReconnectKeepsTheLoadedGridInsteadOfStartingOver()
    {
        var (wire, model, totals) = Scrolled();
        using (wire)
        {
            await model.EnsureLetterIndexAsync();
            var letterReads = wire.LetterReads;
            wire.HoldLetters = true;
            wire.LetterPosition = 501;
            wire.Titles.Insert(450, ("new-title", "Brand New"));
            var requests = wire.Requests.Count;
            var counted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            model.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(model.DisplayTotalCount) && model.DisplayTotalCount == 1001)
                    counted.TrySetResult();
            };
            Reconnect(wire);
            Task rail;
            try
            {
                // No shell catch-up has run. Scrolling must refresh the held rows
                // and start its own rail read, even if the HTTP request is delayed.
                await model.LoadWindowAsync(700, 60);
                await wire.LettersStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                rail = model.EnsureLetterIndexAsync();
                Assert.False(rail.IsCompleted);
            }
            finally { wire.ReleaseLetters.TrySetResult(); }
            await rail.WaitAsync(TimeSpan.FromSeconds(5));
            await counted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(letterReads + 1, wire.LetterReads);
            Assert.DoesNotContain(0, totals);
            Assert.Equal(1001, model.TotalCount);
            Assert.Equal("item-499", model.GetWindowItem(500)?.ContentId);
            Assert.Equal("item-699", model.GetWindowItem(700)?.ContentId);
            Assert.Equal(501, model.LetterIndex!.Letters.Single(letter => letter.Letter == "M").Position);
            var reads = wire.Requests.Skip(requests).Where(request => request.ContainsKey("skip_total")).ToList();
            Assert.Equal("700", reads[0]["seek"]);
            Assert.False(reads[0].ContainsKey("cursor"));
            Assert.All(reads.Skip(1), read => Assert.Equal(wire.SnapshotOf(reads[0]), wire.SnapshotOf(read)));
        }
    }

    [Fact]
    public async Task OptionalLoadersLeaveCatchUpPriorityToTheActualViewport()
    {
        using var wire = new Catalog();
        wire.Titles.AddRange(Enumerable.Range(1000, 1200).Select(index => ("item-" + index, "Item " + index)));
        var model = new LibraryViewModel(new CatalogApi(wire.Client)) { Library = new Library { Id = 1, Type = "movie" } };
        await model.LoadCommand.ExecuteAsync(null);
        await model.LoadWindowAsync(0, 1200);
        await model.EnsureLetterIndexAsync();
        await wire.Idle();
        var letterIndex = model.LetterIndex;
        var requests = wire.Requests.Count;
        Reconnect(wire);

        // Tab activation/return asks for the optional rail before filling the viewport.
        await model.EnsureLetterIndexAsync().WaitAsync(TimeSpan.FromSeconds(3));
        await model.LoadMoreCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(requests, wire.Requests.Count);
        Assert.Same(letterIndex, model.LetterIndex);
        Assert.True(model.RequiresCatalogRefresh);
        Assert.Equal(0, model.WindowStartIndex);

        wire.HoldWindowAt = 1160;
        var viewport = model.LoadWindowAsync(1100, 60);
        try
        {
            await wire.ChunkStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal("1100", wire.Requests[requests]["seek"]);
            Assert.False(viewport.IsCompleted);
            Assert.NotNull(model.GetRenderableWindowItem(1100));
            Assert.NotNull(model.GetRenderableWindowItem(1159));
            Assert.Null(model.GetRenderableWindowItem(0));
        }
        finally { wire.ReleaseChunk.TrySetResult(); }
        await viewport;
        Assert.False(model.RequiresCatalogRefresh);
    }

    [Theory]
    [InlineData(620, 100)]
    [InlineData(720, 200)]
    [InlineData(820, 300)]
    [InlineData(500, 330)] // The nearest held range is read only after the whole viewport.
    public async Task LargeViewportChunksBecomeRenderableBeforeDistantHeldRows(int heldRead, int confirmedCount)
    {
        var (wire, model, _) = Scrolled();
        using (wire)
        {
            await wire.Idle();
            wire.Titles.Insert(450, ("new-title", "Brand New"));
            wire.HoldWindowAt = heldRead;
            var requests = wire.Requests.Count;
            Reconnect(wire);
            var refresh = model.RefreshInPlaceAsync(520, 330);
            try
            {
                await wire.ChunkStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
                Assert.False(refresh.IsCompleted);
                Assert.True(model.RequiresCatalogRefresh);
                Assert.All(Enumerable.Range(520, confirmedCount), index =>
                    Assert.Equal(wire.Titles[index].Id, model.GetRenderableWindowItem(index)?.ContentId));
                Assert.All(Enumerable.Range(520 + confirmedCount, 330 - confirmedCount), index =>
                    Assert.Null(model.GetRenderableWindowItem(index)));
                Assert.Null(model.GetRenderableWindowItem(0));
                Assert.Equal("item-520", model.GetWindowItem(520)?.ContentId); // Held rows are not committed yet.
                var reads = wire.Requests.Skip(requests).ToList();
                var confirmedChunks = (confirmedCount + 99) / 100;
                Assert.Equal(Enumerable.Range(0, confirmedChunks).Select(page => (520 + page * 100).ToString()),
                    reads.Take(confirmedChunks).Select(read => read["seek"]));
                Assert.False(reads[0].ContainsKey("cursor"));
                Assert.All(reads.Skip(1), read => Assert.Equal(wire.SnapshotOf(reads[0]), wire.SnapshotOf(read)));
            }
            finally { wire.ReleaseChunk.TrySetResult(); }
            Assert.Equal(LibraryViewModel.CatalogRefreshResult.Completed, await refresh.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.All(Enumerable.Range(520, 330), index =>
                Assert.Equal(wire.Titles[index].Id, model.GetRenderableWindowItem(index)?.ContentId));
            Assert.False(model.RequiresCatalogRefresh);
        }
    }

    [Fact]
    public async Task RepeatedFiveMinuteReconnectsNeverRestartTheCatalog()
    {
        var (wire, model, totals) = Scrolled();
        using (wire)
        {
            for (var reconnect = 0; reconnect < 6; reconnect++)
            {
                Reconnect(wire);
                Assert.Equal(LibraryViewModel.CatalogRefreshResult.Completed, await model.RefreshInPlaceAsync(500, 60));
                await model.LoadWindowAsync(500, 60);
            }
            await wire.Idle();
            Assert.DoesNotContain(0, totals);
            Assert.Equal("item-500", model.GetWindowItem(500)?.ContentId);
            Assert.NotNull(model.GetWindowItem(0));
        }
    }

    [Fact]
    public async Task LetterRailSurvivesTheCatchUpAndIsOnlyReplacedWhenPositionsMoved()
    {
        var (wire, model, _) = Scrolled();
        using (wire)
        {
            await model.EnsureLetterIndexAsync();
            var index = model.LetterIndex;
            Assert.NotNull(index);
            var changes = new List<CatalogLettersResponse?>();
            model.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(LibraryViewModel.LetterIndex)) changes.Add(model.LetterIndex); };
            var letterReads = wire.LetterReads;

            Reconnect(wire);
            await model.RefreshInPlaceAsync(500, 60);
            await wire.Idle();
            Assert.True(wire.LetterReads > letterReads);
            Assert.Same(index, model.LetterIndex);
            Assert.Empty(changes);
            Assert.False(model.IsLetterIndexLoading);

            wire.LetterPosition = 510;
            Reconnect(wire);
            await model.RefreshInPlaceAsync(500, 60);
            await wire.Idle();
            Assert.NotSame(index, model.LetterIndex);
            Assert.Equal(510, model.LetterIndex!.Letters.Single(letter => letter.Letter == "M").Position);
            Assert.DoesNotContain(null, changes);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SkipTotalChunksCannotCollapseTheRetainedExtentBeforeTheCountArrives(bool omitTotals)
    {
        var (wire, model, totals) = Scrolled();
        using (wire)
        {
            await wire.Idle();
            wire.OmitWindowTotals = omitTotals;
            wire.ZeroWindowTotal = !omitTotals;
            wire.HoldCount = true;
            Reconnect(wire);
            Assert.True(model.RequiresCatalogRefresh);
            try
            {
                Assert.Equal(LibraryViewModel.CatalogRefreshResult.Completed, await model.RefreshInPlaceAsync(500, 60));
                await wire.CountStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
                Assert.False(model.RequiresCatalogRefresh);
                Assert.Equal(1000, model.TotalCount);
                Assert.Equal(1000, model.DisplayTotalCount);
                Assert.DoesNotContain(0, totals);
                Assert.All(new[] { 0, 99, 400, 599 }, index => Assert.NotNull(model.GetWindowItem(index)));
            }
            finally { wire.ReleaseCount.TrySetResult(); }
            await wire.Idle();
            Assert.Equal(1000, model.TotalCount);
        }
    }

    [Fact]
    public async Task FailedCatchUpRetiresUnconfirmedCardsWithoutCollapsingTheExtent()
    {
        var (wire, model, totals) = Scrolled();
        using (wire)
        {
            wire.Fail = true;
            Reconnect(wire);
            Assert.Equal(LibraryViewModel.CatalogRefreshResult.Failed, await model.RefreshInPlaceAsync(500, 60));
            Assert.DoesNotContain(0, totals);
            Assert.Equal(1000, model.TotalCount);
            Assert.Equal(1000, model.DisplayTotalCount);
            Assert.Null(model.GetWindowItem(500));
            Assert.Null(model.GetWindowItem(0));
            Assert.Contains("Failed to refresh catalog:", model.ErrorMessage);
            Assert.True(model.ErrorFromRefresh); // the notice says the library could not be refreshed
            Assert.False(model.HasRenderableContent);
            Assert.False(model.RequiresCatalogRefresh);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AccessRevokedWhileDisconnectedCannotLeaveOldRowsExposed(bool failRefresh)
    {
        var (wire, model, _) = Scrolled();
        using (wire)
        {
            wire.Titles.Clear(); // No access_changed frame or 4001 close was received.
            wire.Fail = failRefresh;
            Reconnect(wire);
            Assert.True(model.RequiresCatalogRefresh);
            Assert.Null(model.GetRenderableWindowItem(500));
            // The count is an independent background read. HTTP idleness does
            // not mean its continuation has published the count under suite load.
            var counted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            System.ComponentModel.PropertyChangedEventHandler onCount = (_, args) =>
            {
                if (args.PropertyName == nameof(model.TotalCount) && model.TotalCount == 0) counted.TrySetResult();
            };
            model.PropertyChanged += onCount;
            var result = await model.RefreshInPlaceAsync(500, 60);
            try { if (!failRefresh) await counted.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
            finally { model.PropertyChanged -= onCount; }
            await wire.Idle();
            Assert.Equal(failRefresh ? LibraryViewModel.CatalogRefreshResult.Failed :
                LibraryViewModel.CatalogRefreshResult.Completed, result);
            Assert.Null(model.GetWindowItem(0));
            Assert.Null(model.GetWindowItem(500));
            if (failRefresh) Assert.NotNull(model.ErrorMessage);
            else Assert.Equal(0, model.TotalCount);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task AccessInvalidationRereadsHeldRowsEvenIfTransportReconnectsAfterward(bool conditional, bool reconnectAfterAccess)
    {
        var (wire, model, _) = Scrolled();
        using (wire)
        {
            await model.EnsureLetterIndexAsync();
            Assert.NotNull(model.LetterIndex);
            var requests = wire.Requests.Count;
            wire.Titles.Clear(); // The profile no longer has access to any title.
            if (conditional) Assert.True(wire.Client.TryInvalidateAccessContext(wire.Client.CaptureContext(), out _));
            else wire.Client.InvalidateAccessContext();
            if (reconnectAfterAccess) Reconnect(wire);

            await model.LoadWindowAsync(500, 60);
            await wire.Idle();

            Assert.True(wire.Requests.Count > requests);
            Assert.False(wire.Requests[requests].ContainsKey("cursor"));
            Assert.Null(model.GetWindowItem(500));
            Assert.Null(model.GetWindowItem(0));
            Assert.Null(model.LetterIndex);
            Assert.Equal(0, model.TotalCount);
            Assert.Equal(0, model.DisplayTotalCount);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LaterChunkFailureRetiresOldRowsAndDoesNotGateUncachedScrolling(bool timeout)
    {
        var (wire, model, _) = Scrolled();
        using (wire)
        {
            var held = Enumerable.Range(0, 1000).Where(index => model.GetWindowItem(index) is not null).ToArray();
            wire.Titles.Insert(450, ("new-title", "Brand New"));
            wire.FailWindowAt = 560;
            wire.TimeoutWindow = timeout;
            Reconnect(wire);

            Assert.Equal(LibraryViewModel.CatalogRefreshResult.Failed, await model.RefreshInPlaceAsync(500, 60));
            // Unconfirmed held rows retire, but the independently confirmed viewport survives.
            Assert.All(held, index => Assert.Null(model.GetWindowItem(index)));
            Assert.Equal("item-499", model.GetRenderableWindowItem(500)?.ContentId);
            Assert.Null(model.GetRenderableWindowItem(0));
            Assert.NotNull(model.ErrorMessage);
            Assert.True(model.HasRenderableContent); // the page keeps its grid and says the refresh failed
            Assert.Equal(1000, model.TotalCount);
            var reads = wire.Requests.Count;
            Assert.Empty(await model.PrefetchAroundAsync(700, 759, true));
            Assert.Equal(reads, wire.Requests.Count); // no speculative snapshot before the foreground retry
            // The failed held offset remains broken, but no longer gates a new viewport.
            await model.LoadWindowAsync(700, 60);
            await wire.Idle();
            Assert.Equal(560, wire.FailWindowAt);
            Assert.Equal("item-699", model.GetWindowItem(700)?.ContentId);
            Assert.Null(model.GetWindowItem(500));
            Assert.Null(model.GetWindowItem(0));
            Assert.Null(model.ErrorMessage);
            Assert.Equal(1001, model.TotalCount);
            Assert.False(wire.Requests[reads].ContainsKey("cursor"));
            Assert.DoesNotContain(wire.Requests.Skip(reads), read => read.ContainsKey("skip_total") && read.GetValueOrDefault("seek") == "560");
        }
    }

    [Fact]
    public async Task CancelledWaiterKeepsTheSharedRefreshAndJoinedViewportAlive()
    {
        var (wire, model, _) = Scrolled();
        using (wire)
        using (var stop = new CancellationTokenSource())
        {
            var item = model.GetWindowItem(500);
            wire.Titles.Insert(450, ("new-title", "Brand New"));
            wire.HoldWindowAt = 560;
            Reconnect(wire);
            var refresh = model.RefreshInPlaceAsync(500, 60, stop.Token);
            await wire.ChunkStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Same(item, model.GetWindowItem(500));
            Assert.True(model.RequiresCatalogRefresh); // ordinary reads still await the atomic held-set merge
            Assert.Equal("item-499", model.GetRenderableWindowItem(500)?.ContentId);
            Assert.Null(model.GetRenderableWindowItem(0)); // unconfirmed held windows stay hidden
            var viewport = model.LoadWindowAsync(700, 60);
            try
            {
                stop.Cancel();
                Assert.Equal(LibraryViewModel.CatalogRefreshResult.Deferred, await refresh.WaitAsync(TimeSpan.FromSeconds(3)));
                Assert.False(viewport.IsCompleted);
                Assert.Same(item, model.GetWindowItem(500));
                Assert.True(model.RequiresCatalogRefresh);
            }
            finally { wire.ReleaseChunk.TrySetResult(); }

            await viewport;
            Assert.Equal("item-499", model.GetWindowItem(500)?.ContentId);
            Assert.Equal("item-699", model.GetWindowItem(700)?.ContentId);
            Assert.False(model.RequiresCatalogRefresh);
        }
    }

    [Fact]
    public async Task ScrollingToAnUnheldRangeDuringCatchUpRendersItBeforeDistantHeldRows()
    {
        var (wire, model, _) = Scrolled();
        using (wire)
        {
            await wire.Idle();
            wire.Titles.Insert(450, ("new-title", "Brand New"));
            wire.HoldWindowAt = 560;       // the nearest held chunk, read right after the viewport
            wire.HoldSecondWindowAt = 400; // a farther held chunk
            var requests = wire.Requests.Count;
            Reconnect(wire);
            var refresh = model.RefreshInPlaceAsync(500, 60);
            Task? viewport = null;
            try
            {
                await wire.ChunkStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
                // The user scrolls to a range outside the held set before the catch-up finishes.
                viewport = model.LoadWindowAsync(800, 60);
                Assert.Null(model.GetRenderableWindowItem(800));
            }
            finally { wire.ReleaseChunk.TrySetResult(); }
            try
            {
                await wire.SecondChunkStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
                Assert.False(refresh.IsCompleted);
                Assert.False(viewport!.IsCompleted);
                Assert.True(model.RequiresCatalogRefresh);
                Assert.All(Enumerable.Range(800, 60), index =>
                    Assert.Equal(wire.Titles[index].Id, model.GetRenderableWindowItem(index)?.ContentId));
                var reads = wire.Requests.Skip(requests).Where(read => read.ContainsKey("skip_total")).ToList();
                Assert.Equal(new[] { "500", "560", "800", "400" }, reads.Select(read => read["seek"]));
                Assert.False(reads[0].ContainsKey("cursor"));
                Assert.All(reads.Skip(1), read => Assert.Equal(wire.SnapshotOf(reads[0]), wire.SnapshotOf(read)));
            }
            finally { wire.ReleaseSecondChunk.TrySetResult(); }
            Assert.Equal(LibraryViewModel.CatalogRefreshResult.Completed, await refresh.WaitAsync(TimeSpan.FromSeconds(3)));
            await viewport!.WaitAsync(TimeSpan.FromSeconds(3));
            await wire.Idle();
            Assert.Equal("item-799", model.GetWindowItem(800)?.ContentId);
            Assert.Equal("item-499", model.GetWindowItem(500)?.ContentId);
            Assert.False(model.RequiresCatalogRefresh);
        }
    }

    [Fact]
    public async Task CancelledArtworkReadAheadCannotAbortCatchUpForAJoinedVisibleRange()
    {
        var (wire, model, _) = Scrolled();
        using (wire)
        using (var stop = new CancellationTokenSource())
        {
            wire.Titles.Insert(450, ("new-title", "Brand New"));
            Reconnect(wire);
            // Read-ahead itself starts the pending catch-up after the reconnect.
            wire.HoldWindowAt = 560;
            var readAhead = model.PrefetchAroundAsync(500, 559, true, stop.Token);
            await wire.ChunkStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var viewport = model.LoadWindowAsync(700, 60);
            try
            {
                stop.Cancel(); // the next scroll retires only the speculative caller
                Assert.Empty(await readAhead.WaitAsync(TimeSpan.FromSeconds(3)));
                Assert.False(viewport.IsCompleted);
                Assert.True(model.RequiresCatalogRefresh);
            }
            finally { wire.ReleaseChunk.TrySetResult(); }
            await viewport;
            Assert.Equal("item-699", model.GetRenderableWindowItem(700)?.ContentId);
            Assert.Equal("item-499", model.GetWindowItem(500)?.ContentId);
            Assert.False(model.RequiresCatalogRefresh);
        }
    }

    [Fact]
    public async Task CatchUpRefreshesTheEntireActiveAndReadAheadSetBeyondTheOldBudget()
    {
        using var wire = new Catalog();
        wire.Titles.AddRange(Enumerable.Range(1000, 1200).Select(index => ("item-" + index, "Item " + index)));
        var model = new LibraryViewModel(new CatalogApi(wire.Client)) { Library = new Library { Id = 1, Type = "movie" } };
        await model.LoadCommand.ExecuteAsync(null);
        await model.LoadWindowAsync(0, 1200);
        // Read-ahead caches distant windows without replacing the 1200-row active window.
        await model.PrefetchAroundAsync(1600, 1659, true);
        await model.PrefetchAroundAsync(1800, 1859, true);
        var held = Enumerable.Range(0, 2200).Where(index => model.GetWindowItem(index) is not null).ToArray();
        Assert.True(held.Length > 1200);
        var chunks = model.PlanRefreshChunks(520, 60);
        var covered = chunks.SelectMany(chunk => Enumerable.Range(chunk.Start, chunk.Count)).ToHashSet();
        Assert.All(held, index => Assert.Contains(index, covered));
        Assert.InRange(chunks.Sum(chunk => chunk.Count), held.Length, LibraryViewModel.MaxRefreshedItems);

        wire.Titles.Insert(50, ("new-title", "Brand New"));
        Reconnect(wire);
        Assert.Equal(LibraryViewModel.CatalogRefreshResult.Completed, await model.RefreshInPlaceAsync(520, 60));
        await wire.Idle();
        Assert.All(held, index => Assert.Equal(wire.Titles[index].Id, model.GetWindowItem(index)?.ContentId));
        Assert.Equal(held.Length, held.Select(index => model.GetWindowItem(index)!.ContentId).Distinct().Count());
        Assert.Equal(2201, model.TotalCount);
    }

    [Fact]
    public async Task CatchUpRetiresSparsePagesThatWereNotInTheHeldWindowPlan()
    {
        var (wire, model, _) = Scrolled();
        using (wire)
        {
            await model.LoadMoreCommand.ExecuteAsync(null);
            Assert.True(model.Items.IsPageLoaded(0));
            wire.Titles.Insert(0, ("new-title", "Brand New"));
            Reconnect(wire);
            Assert.Equal(LibraryViewModel.CatalogRefreshResult.Completed, await model.RefreshInPlaceAsync(500, 60));
            Assert.False(model.Items.IsPageLoaded(0));
            await model.LoadMoreCommand.ExecuteAsync(null);
            Assert.Equal("new-title", model.Items[0]?.ContentId);
        }
    }

    [Fact]
    public async Task UserSortChangeAndProfileSwitchStillStartOver()
    {
        var (wire, model, totals) = Scrolled();
        using (wire)
        {
            model.SelectedSort = "year";
            await model.ApplyFilterCommand.ExecuteAsync(null);
            Assert.Contains(0, totals);
            Assert.Null(model.GetWindowItem(500));

            await model.LoadWindowAsync(500, 100);
            lock (totals) totals.Clear();
            wire.Client.SetProfile("someone-else");
            Assert.Equal(LibraryViewModel.CatalogRefreshResult.NotLoaded, await model.RefreshInPlaceAsync(500, 60));
            await model.LoadWindowAsync(500, 60);
            // Another profile's catalog is never merged into this one's positions.
            Assert.Contains(0, totals);
            Assert.Null(model.GetWindowItem(500));
        }
    }

    [Fact]
    public async Task CatchUpNeverEvictsAWindowItRefreshes()
    {
        using var wire = new Catalog();
        var model = new LibraryViewModel(new CatalogApi(wire.Client)) { Library = new Library { Id = 1, Type = "movie" } };
        await model.LoadCommand.ExecuteAsync(null);
        // A steady scroll leaves eight adjacent cached windows, the cache's limit.
        for (var start = 100; start < 800; start += 100) await model.LoadWindowAsync(start, 100);
        var held = Enumerable.Range(0, 1000).Where(index => model.GetWindowItem(index) is not null).ToArray();
        Assert.Equal(800, held.Length);

        Reconnect(wire);
        // The viewport splits a window, so later reads span two cached windows each.
        Assert.Equal(LibraryViewModel.CatalogRefreshResult.Completed, await model.RefreshInPlaceAsync(520, 60));
        await wire.Idle();
        Assert.All(held, index => Assert.NotNull(model.GetWindowItem(index)));
    }

    [Fact]
    public async Task PartiallyHeldViewportCannotEvictFreshRowsAtThe1200RowCacheCap()
    {
        using var wire = new Catalog();
        wire.Titles.AddRange(Enumerable.Range(1000, 2000).Select(index => ("item-" + index, "Item " + index)));
        var model = new LibraryViewModel(new CatalogApi(wire.Client)) { Library = new Library { Id = 1, Type = "movie" } };
        await model.LoadCommand.ExecuteAsync(null);
        await wire.Idle();
        for (var start = 0; start < 1000; start += 200) await model.LoadWindowAsync(start, 200);
        await model.LoadWindowAsync(2000, 100);
        await model.LoadWindowAsync(2300, 100); // 1200 cached rows; oldest is outside the active window
        var held = Enumerable.Range(0, 3000).Where(index => model.GetWindowItem(index) is not null).ToArray();
        Assert.Equal(1200, held.Length);
        Assert.NotNull(model.GetWindowItem(0));
        Assert.Null(model.GetWindowItem(1000));
        wire.Titles.Insert(0, ("new-title", "Brand New"));

        Reconnect(wire);
        Assert.Equal(LibraryViewModel.CatalogRefreshResult.Completed, await model.RefreshInPlaceAsync(990, 60));
        await wire.Idle();
        Assert.All(held, index => Assert.Equal(wire.Titles[index].Id, model.GetWindowItem(index)?.ContentId));
        Assert.Equal(wire.Titles[1049].Id, model.GetRenderableWindowItem(1049)?.ContentId);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task SnapshotChurnRetriesThenHandsBackToOrdinaryReadsWithoutBlankingTheViewportOrShowingAnError(int changes)
    {
        var (wire, model, totals) = Scrolled();
        using (wire)
        {
            var held = Enumerable.Range(0, 1000).Where(index => model.GetWindowItem(index) is not null).ToArray();
            wire.Titles.Insert(450, ("new-title", "Brand New"));
            wire.ChangeSnapshotAt = 560;
            wire.SnapshotChangesRemaining = changes;
            // A completed retry starts independent exact-count and letter-index reads.
            // Hold both initially, then release only the rail to prove its fresh
            // total cannot change the retained extent before the exact count settles.
            wire.HoldCount = wire.HoldLetters = true;
            var requests = wire.Requests.Count;
            Reconnect(wire);
            try
            {
                Assert.Equal(changes == 1 ? LibraryViewModel.CatalogRefreshResult.Completed : LibraryViewModel.CatalogRefreshResult.Deferred,
                    await model.RefreshInPlaceAsync(500, 60));
                var freshViewportReads = wire.Requests.Skip(requests)
                    .Where(read => read.ContainsKey("skip_total") && read.GetValueOrDefault("seek") == "500").ToList();
                Assert.Equal(2, freshViewportReads.Count);
                Assert.All(freshViewportReads, read => Assert.False(read.ContainsKey("cursor")));
                Assert.Null(model.ErrorMessage);
                if (changes == 1)
                {
                    // Let the independent rail reread publish its larger total
                    // before checking that only the held exact count owns the extent.
                    wire.ReleaseLetters.TrySetResult();
                    await model.EnsureLetterIndexAsync().WaitAsync(TimeSpan.FromSeconds(3));
                    Assert.Equal(1001, model.LetterIndex!.Total);
                }
                Assert.DoesNotContain(0, totals);
                Assert.Equal(1000, model.TotalCount);
            }
            finally
            {
                wire.ReleaseCount.TrySetResult();
                wire.ReleaseLetters.TrySetResult();
            }
            if (changes == 1)
            {
                Assert.All(held, index => Assert.NotNull(model.GetWindowItem(index)));
                Assert.Equal("item-499", model.GetWindowItem(500)?.ContentId);
            }
            else
            {
                // Continued churn no longer gates ordinary reads or blanks the grid:
                // the viewport read under the new context stays renderable, and only
                // the unconfirmed held rows retire.
                Assert.False(model.RequiresCatalogRefresh);
                Assert.All(Enumerable.Range(500, 60), index =>
                    Assert.Equal(wire.Titles[index].Id, model.GetRenderableWindowItem(index)?.ContentId));
                Assert.All(held.Where(index => index < 500 || index >= 560), index =>
                    Assert.Null(model.GetRenderableWindowItem(index)));
                // An ordinary foreground read establishes the fresh snapshot.
                await model.LoadWindowAsync(500, 60);
                Assert.Equal("item-499", model.GetWindowItem(500)?.ContentId);
                Assert.False(model.RequiresCatalogRefresh);
            }
            await wire.Idle();
            Assert.Equal(1001, model.TotalCount);
        }
    }

    [Fact]
    public void ReadsAreBoundedAndStartAtTheViewport()
    {
        var (wire, model, _) = Scrolled();
        using (wire)
        {
            var chunks = model.PlanRefreshChunks(520, 40);
            Assert.Equal((520, 40), chunks[0]);
            Assert.True(chunks.Sum(chunk => chunk.Count) <= LibraryViewModel.MaxRefreshedItems);
            Assert.All(chunks, chunk => Assert.InRange(chunk.Count, 1, 100));
            // Every held row is covered exactly once.
            var covered = chunks.SelectMany(chunk => Enumerable.Range(chunk.Start, chunk.Count)).ToList();
            Assert.Equal(covered.Count, covered.Distinct().Count());
            Assert.All(new[] { 0, 99, 400, 599 }, index => Assert.Contains(index, covered));
        }
    }

    [Theory]
    [InlineData(112)]
    [InlineData(330)]
    public void LargeViewportIsPlannedInFullBeforeOtherHeldRanges(int visibleCount)
    {
        var (wire, model, _) = Scrolled();
        using (wire)
        {
            var held = Enumerable.Range(0, model.TotalCount).Where(index => model.GetWindowItem(index) is not null).ToArray();
            var chunks = model.PlanRefreshChunks(520, visibleCount);
            var viewportChunks = (visibleCount + 99) / 100;
            Assert.Equal(Enumerable.Range(0, viewportChunks)
                    .Select(page => (520 + page * 100, Math.Min(100, visibleCount - page * 100))),
                chunks.Take(viewportChunks));
            Assert.All(chunks, chunk => Assert.InRange(chunk.Count, 1, 100));
            var covered = chunks.SelectMany(chunk => Enumerable.Range(chunk.Start, chunk.Count)).ToList();
            Assert.Equal(covered.Count, covered.Distinct().Count());
            Assert.All(held.Concat(Enumerable.Range(520, visibleCount)), index => Assert.Contains(index, covered));
            Assert.InRange(covered.Count, held.Length, LibraryViewModel.MaxRefreshedItems);
        }
    }

    [Fact]
    public void ShellCatchUpKeepsAHealthyLibraryInsteadOfRemountingIt()
    {
        var source = File.ReadAllText(Path.Combine(TestRepository.Root, "src", "SiloPlayer", "MainWindow.xaml.cs")).ReplaceLineEndings("\n");
        var catchUp = source[source.IndexOf("private void OnReadCatchUpRequested(", StringComparison.Ordinal)..];
        catchUp = catchUp[..catchUp.IndexOf("private void OnAccountAuthorityChanged(", StringComparison.Ordinal)];
        var library = catchUp[catchUp.IndexOf("if (ContentFrame.Content is LibraryPage library)", StringComparison.Ordinal)..];
        Assert.Contains("_pendingDetailCatchUpRequiresRemount |= !library.CanPreserveOnReconnect;", library);
        Assert.True(library.IndexOf("return;", StringComparison.Ordinal) < library.IndexOf("_pendingAccessRefresh = true;", StringComparison.Ordinal));

        var apply = source[source.IndexOf("private void ApplyPendingAccessRefresh(", StringComparison.Ordinal)..];
        apply = apply[..apply.IndexOf("public void ShowMainNavigation(", StringComparison.Ordinal)];
        Assert.Contains("ContentFrame.Content is LibraryPage retainedLibrary && retainedLibrary.CanPreserveOnReconnect", apply);
        Assert.Contains("catchUpLibrary.CatchUpAfterReconnectAsync()", apply);
        Assert.Contains("if (!preserveDetail && ContentFrame.Content is not BoxSetPage)", apply);

        var page = File.ReadAllText(Path.Combine(TestRepository.Root, "src", "SiloPlayer", "Views", "LibraryPage.CatchUp.cs"));
        Assert.Contains("ViewModel.RefreshInPlaceAsync(", page);
        Assert.DoesNotContain("RefreshCurrentEntry", page);
        Assert.DoesNotContain("ClearVirtualCards", page);
        Assert.DoesNotContain("QueueLibraryOffset(0)", page);
    }

    [Fact]
    public void UnconfirmedCardsAreHiddenBeforePlaybackCanDeferCatchUpAndReboundBeforeExposure()
    {
        var root = Path.Combine(TestRepository.Root, "src", "SiloPlayer");
        var shell = File.ReadAllText(Path.Combine(root, "MainWindow.xaml.cs"));
        var catchUp = shell[shell.IndexOf("private void OnReadCatchUpRequested(", StringComparison.Ordinal)..];
        var library = catchUp[catchUp.IndexOf("if (ContentFrame.Content is LibraryPage library)", StringComparison.Ordinal)..];
        library = library[..library.IndexOf("return;", StringComparison.Ordinal)];
        Assert.True(library.IndexOf("library.HideUnconfirmedCatalogRows();", StringComparison.Ordinal) <
            library.IndexOf("ApplyPendingAccessRefresh();", StringComparison.Ordinal));
        Assert.Contains("library.HideUnconfirmedCatalogRows();", library);

        var page = File.ReadAllText(Path.Combine(root, "Views", "LibraryPage.xaml.cs"));
        Assert.Contains("if (ViewModel.RequiresCatalogConfirmation) HideUnconfirmedCatalogRows();", page);
        var render = page[page.IndexOf("private void RenderVirtualGrid(", StringComparison.Ordinal)..];
        render = render[..render.IndexOf("private void EnsureVirtualCardSlots(", StringComparison.Ordinal)];
        Assert.Contains("if (ViewModel.RequiresCatalogConfirmation)", render);
        var pendingGate = render[render.IndexOf("if (ViewModel.RequiresCatalogConfirmation)", StringComparison.Ordinal)..];
        pendingGate = pendingGate[..pendingGate.IndexOf("var layout =", StringComparison.Ordinal)];
        Assert.DoesNotContain("return;", pendingGate); // the first confirmed chunk must paint before the held-set merge
        Assert.Contains("ViewModel.GetRenderableWindowItem(index)", render);
        Assert.True(render.IndexOf("HideUnconfirmedCatalogRows();", StringComparison.Ordinal) <
            render.IndexOf("range.StartIndex == _lastRenderedStartIndex", StringComparison.Ordinal));
        Assert.Contains("else if (_catalogCardsAwaitingConfirmation)", render);
        Assert.True(render.IndexOf("card.Bind(item, ViewModel.SelectedSort);", StringComparison.Ordinal) <
            render.IndexOf("card.Visibility = Visibility.Visible;", StringComparison.Ordinal));

        var refresh = File.ReadAllText(Path.Combine(root, "Views", "LibraryPage.CatchUp.cs"));
        var hide = refresh[refresh.IndexOf("public void HideUnconfirmedCatalogRows()", StringComparison.Ordinal)..];
        hide = hide[..hide.IndexOf("public async Task CatchUpAfterReconnectAsync()", StringComparison.Ordinal)];
        Assert.Contains("card.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;", hide);
        Assert.DoesNotContain("VirtualGridCanvas.Height", hide);
        Assert.DoesNotContain("ClearVirtualCards", hide);
    }

    /// <summary>A snapshot-consistent catalog: a fresh read freezes the current titles; cursors keep reading that frozen copy.</summary>
    private sealed class Catalog : HttpMessageHandler
    {
        internal readonly SiloApiClient Client;
        internal readonly List<(string Id, string Title)> Titles = Enumerable.Range(0, 1000).Select(index => ("item-" + index, "Item " + index)).ToList();
        private readonly List<Dictionary<string, string>> _requests = [];
        private readonly Dictionary<string, List<(string Id, string Title)>> _snapshots = [];
        private readonly Dictionary<string, (bool Played, bool Favorite, double Position)> _viewerSnapshots = [];
        internal IReadOnlyList<Dictionary<string, string>> Requests
        {
            get { lock (_snapshots) return _requests.ToArray(); }
        }
        internal bool Played, Favorite, NullCollections;
        internal double PositionSeconds;
        private int _inFlight;
        internal int LetterReads, CountReads, FilterReads, LetterPosition = 500;
        internal bool Fail, FailLetters, OmitWindowTotals, ZeroWindowTotal, HoldCount, HoldLetters, HoldFilters, TimeoutWindow, HeldWindowCancelled;
        internal bool EstimateCount, FailCount;
        internal readonly TaskCompletionSource FiltersStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource ReleaseFilters = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource LettersStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource ReleaseLetters = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource CountStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource ReleaseCount = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int? FailWindowAt, HoldWindowAt, HoldSecondWindowAt, ChangeSnapshotAt;
        internal int SnapshotChangesRemaining;
        internal readonly TaskCompletionSource ChunkStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource ReleaseChunk = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource SecondChunkStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource ReleaseSecondChunk = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Catalog() { Client = new SiloApiClient(new HttpClient(this)); Client.SetBaseUrl("https://background-refresh.invalid"); }

        internal string? SnapshotOf(Dictionary<string, string> request) => request.GetValueOrDefault("window");

        internal async Task Idle()
        {
            for (var spin = 0; spin < 200 && Volatile.Read(ref _inFlight) > 0; spin++) await Task.Delay(10);
            await Task.Delay(20);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref _inFlight);
            try
            {
                await Task.Yield();
                var path = request.RequestUri!.AbsolutePath;
                if (path.EndsWith("/search/capabilities")) return Reply(new { letter_index = true });
                if (path.EndsWith("/catalog/filters"))
                {
                    Interlocked.Increment(ref FilterReads);
                    if (HoldFilters)
                    {
                        FiltersStarted.TrySetResult();
                        await ReleaseFilters.Task.WaitAsync(ct);
                    }
                    return Reply(new { genres = new[] { "Drama" }, studios = new[] { "Studio" } });
                }
                if (path.EndsWith("/catalog/letters"))
                {
                    Interlocked.Increment(ref LetterReads);
                    if (HoldLetters)
                    {
                        LettersStarted.TrySetResult();
                        await ReleaseLetters.Task.WaitAsync(ct);
                    }
                    if (FailLetters) return new(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{\"error\":\"fixture\"}") };
                    var position = LetterPosition;
                    return Reply(new
                    {
                        total = Titles.Count,
                        letters = new[] { new { letter = "A", count = position, position = 0 }, new { letter = "M", count = Titles.Count - position, position } },
                        runs = new[] { new { letter = "A", position = 0 }, new { letter = "M", position } },
                    });
                }
                var query = request.RequestUri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries).Select(value => value.Split('=', 2))
                    .ToDictionary(value => Uri.UnescapeDataString(value[0]), value => value.Length > 1 ? Uri.UnescapeDataString(value[1]) : "");
                if (Fail) return new(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{\"error\":\"fixture\",\"message\":\"retry\"}") };
                var limit = int.Parse(query["limit"]);
                string snapshot; int offset;
                List<(string Id, string Title)> frozen;
                (bool Played, bool Favorite, double Position) state;
                lock (_snapshots)
                {
                    if (query.TryGetValue("cursor", out var cursor) && cursor.StartsWith("next|", StringComparison.Ordinal))
                    {
                        var parts = cursor.Split('|');
                        snapshot = parts[1]; offset = int.Parse(parts[2]);
                    }
                    else
                    {
                        offset = int.Parse(query["seek"]);
                        if (query.TryGetValue("cursor", out var window) && _snapshots.ContainsKey(window)) snapshot = window;
                        else
                        {
                            snapshot = "snap-" + _snapshots.Count;
                            _snapshots[snapshot] = Titles.ToList();
                            _viewerSnapshots[snapshot] = (Played, Favorite, PositionSeconds);
                        }
                    }
                    if (query.ContainsKey("skip_total") && offset == ChangeSnapshotAt && SnapshotChangesRemaining > 0)
                    {
                        SnapshotChangesRemaining--;
                        snapshot = "snap-" + _snapshots.Count;
                        _snapshots[snapshot] = Titles.ToList();
                        _viewerSnapshots[snapshot] = (Played, Favorite, PositionSeconds);
                    }
                    query["window"] = snapshot;
                    _requests.Add(query);
                    frozen = _snapshots[snapshot];
                    state = _viewerSnapshots[snapshot];
                }
                if (!query.ContainsKey("skip_total"))
                {
                    Interlocked.Increment(ref CountReads);
                    if (HoldCount)
                    {
                        CountStarted.TrySetResult();
                        await ReleaseCount.Task.WaitAsync(ct);
                    }
                    if (FailCount) return new(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{\"error\":\"fixture\"}") };
                }
                if (query.ContainsKey("skip_total") && offset == HoldWindowAt)
                {
                    using var cancellation = ct.Register(() => HeldWindowCancelled = true);
                    ChunkStarted.TrySetResult();
                    await ReleaseChunk.Task;
                }
                if (query.ContainsKey("skip_total") && offset == HoldSecondWindowAt)
                {
                    SecondChunkStarted.TrySetResult();
                    await ReleaseSecondChunk.Task;
                }
                if (query.ContainsKey("skip_total") && offset == FailWindowAt)
                {
                    if (TimeoutWindow) throw new TaskCanceledException("Synthetic timeout without caller cancellation.");
                    return new(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{\"error\":\"fixture\",\"message\":\"retry\"}") };
                }
                var page = frozen.Skip(offset).Take(limit).ToList();
                var more = offset + page.Count < frozen.Count;
                var body = new Dictionary<string, object?>
                {
                    ["items"] = page.Select(title => new
                    {
                        content_id = title.Id, title = title.Title, type = "movie", position_seconds = state.Position,
                        genres = NullCollections ? null : Array.Empty<string>(), studios = NullCollections ? null : Array.Empty<string>(),
                        networks = NullCollections ? null : Array.Empty<string>(),
                        user_state = new { played = state.Played, is_favorite = state.Favorite }
                    }),
                    ["window_cursor"] = snapshot,
                    ["page"] = new { has_more = more, next_cursor = more ? $"next|{snapshot}|{offset + page.Count}" : null },
                };
                if (!query.ContainsKey("skip_total") || !OmitWindowTotals)
                {
                    body["total"] = query.ContainsKey("skip_total") && ZeroWindowTotal ? 0 : frozen.Count;
                    body["total_exact"] = query.ContainsKey("skip_total") || !EstimateCount;
                }
                return Reply(body);
            }
            finally { Interlocked.Decrement(ref _inFlight); }
        }

        private static HttpResponseMessage Reply(object body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body)) };
    }
}
