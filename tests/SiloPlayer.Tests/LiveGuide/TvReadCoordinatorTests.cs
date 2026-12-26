using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services.Tv;

namespace SiloPlayer.Tests.LiveGuide;

/// <summary>The rules of WebUI <c>hooks/queries/tv.test.tsx</c>: what each frame, answer and write reloads, and what never is.</summary>
public sealed class TvReadCoordinatorTests
{
    private static readonly TvReadOptions Fresh = new(TimeSpan.FromHours(1));

    /// <summary>A kept answer of each group, each watched, that counts how often it is read.</summary>
    private sealed class Probe(TvHarness h, TvReadGroup group, bool watched = true)
    {
        private sealed record Answer(int Number);
        public int Reads;
        public TaskCompletionSource? Gate;

        public TvRead<object> Read => h.Reads.Read<object>(group, "probe", Fresh, async ct =>
        {
            var number = Interlocked.Increment(ref Reads);
            if (Gate is { } gate) await gate.Task.WaitAsync(ct);
            return new Answer(number);
        });

        public Probe Start() { if (watched) Read.Watch(); else _ = Read.RefreshAsync(); return this; }
    }

    private static (TvHarness H, Probe Lists, Probe Blocks, Probe Channel, Probe Program) Connected()
    {
        var h = new TvHarness { Respond = request => TvHarness.Answer(request.Path.EndsWith("capabilities") ? """{"state":"available","allowed":true}""" : "{}") };
        h.Snapshot("rev-1");
        return (h, new Probe(h, TvReadGroup.Lineup).Start(), new Probe(h, TvReadGroup.OnNowBlocks).Start(),
            new Probe(h, TvReadGroup.OnNowChannel).Start(), new Probe(h, TvReadGroup.Programs).Start());
    }

    private static string Reads((TvHarness H, Probe Lists, Probe Blocks, Probe Channel, Probe Program) k)
        => $"{k.Lists.Reads} {k.Blocks.Reads} {k.Channel.Reads} {k.Program.Reads} {k.H.Count("capabilities")}";

    [Fact]
    public async Task TheFirstSnapshotReloadsNothing()
    {
        var k = Connected();
        using var _ = k.H;
        await k.H.Rest();
        Assert.Equal("1 1 1 1 0", Reads(k));
        Assert.Equal("rev-1", k.H.Reads.LineupRevision);
    }

    [Fact]
    public async Task AScheduleChangeReadsWhatFollowsTheScheduleWhateverTheRevision()
    {
        var k = Connected();
        using var _ = k.H;
        k.H.Event("tv.guide_changed", "rev-1");
        await k.H.Rest();
        Assert.Equal("1 2 2 2 1", Reads(k));
        // A snapshot after a reconnect does not say whether the schedule changed while the socket was away.
        k.H.Snapshot("rev-1");
        await k.H.Rest();
        Assert.Equal("1 3 3 3 2", Reads(k));
    }

    [Fact]
    public async Task ACollectionChangeCountsOnlyWhenTheRevisionDiffersOrIsNotSaid()
    {
        var k = Connected();
        using var _ = k.H;
        k.H.Event("tv.collections_changed", "rev-1");
        await k.H.Rest();
        Assert.Equal("1 1 1 1 0", Reads(k));

        // A new revision re-keys the blocks: they are read under it where they are shown, not here.
        k.H.Event("tv.collections_changed", "rev-2");
        await k.H.Rest();
        Assert.Equal("2 1 2 1 0", Reads(k));
        Assert.Equal("rev-2", k.H.Reads.LineupKey);

        // One that is not said re-keys nothing, so they are read again.
        k.H.Event("tv.collections_changed", null);
        await k.H.Rest();
        Assert.Equal("3 2 3 1 0", Reads(k));
    }

    [Fact]
    public async Task TheSameSocketSayingItAgainAndThePlayersEventChangeNothing()
    {
        var k = Connected();
        using var _ = k.H;
        // Another page subscribed to a channel of its own, and the server repeated every snapshot.
        k.H.Reads.Apply(TvFrameKind.Resubscribed, null, "rev-1");
        k.H.Reads.Apply(TvFrameKind.Resubscribed, null, null);
        k.H.Event("tv.session_ended", null);
        await k.H.Rest();
        Assert.Equal("1 1 1 1 0", Reads(k));
    }

    [Theory]
    [InlineData("""{"lineup_revision":"r"}""", "r")]
    [InlineData("""{"lineup_revision":null}""", null)]
    [InlineData("null", null)]
    [InlineData("""{"session_id":"s"}""", null)]
    public void AFrameSaysItsRevisionOrNone(string json, string? revision)
        => Assert.Equal(revision, TvReadCoordinator.RevisionOf(JsonDocument.Parse(json).RootElement));

    [Fact]
    public async Task AStreamOfEventsNeverCutsAReadShortAndIsAnsweredByOneMore()
    {
        using var h = new TvHarness();
        h.Snapshot();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocks = new Probe(h, TvReadGroup.OnNowBlocks) { Gate = gate }.Start();
        for (var i = 0; i < 6; i++) h.Event("tv.guide_changed", "rev-1");
        await h.Rest();
        Assert.Equal(1, blocks.Reads);
        blocks.Gate = null;
        gate.SetResult();
        await h.Until(() => blocks.Reads == 2);
        await h.Rest();
        Assert.Equal(2, blocks.Reads);
        Assert.NotNull(blocks.Read.State.Data);
    }

    [Theory]
    [InlineData(TvReadGroup.Programs)]
    [InlineData(TvReadGroup.Lineup)]
    public async Task AnInvalidationDuringAReadNeedsOnePostChangeAnswer(TvReadGroup group)
    {
        using var h = new TvHarness();
        h.Snapshot();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = new Probe(h, group) { Gate = gate }.Start();
        var joined = probe.Read.RefreshAsync();
        for (var i = 0; i < 3; i++) h.Event("tv.guide_changed", null);
        Assert.Equal(1, probe.Reads);
        Assert.True(probe.Read.State.IsInvalidated);
        gate.SetResult();
        await joined;
        Assert.Equal(2, probe.Reads);
        Assert.False(probe.Read.State.IsInvalidated);
    }

    [Fact]
    public async Task AReadNobodyWatchesIsWaitedForAndThenMarkedStale()
    {
        using var h = new TvHarness();
        h.Snapshot();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ahead = new Probe(h, TvReadGroup.GuideBlocks, watched: false) { Gate = gate }.Start();
        h.Event("tv.guide_changed", "rev-1");
        gate.SetResult();
        await h.Until(() => ahead.Read.State is { Data: not null, IsInvalidated: true });
        Assert.Equal(1, ahead.Reads);
        ahead.Gate = null;
        ahead.Read.Watch();
        Assert.Equal(2, ahead.Reads);
    }

    [Fact]
    public async Task AHiddenWindowReadsNothingAndIsPaidOnceOnItsReturn()
    {
        var k = Connected();
        using var _ = k.H;
        k.H.Reads.WindowShown = false;
        for (var i = 0; i < 6; i++)
        {
            k.H.Snapshot("rev-1");
            k.H.Event("tv.guide_changed", "rev-1");
        }
        k.H.Event("tv.collections_changed", "rev-2");
        await k.H.Rest();
        Assert.Equal("1 1 1 1", Reads(k)[..7]);

        k.H.Reads.WindowShown = true;
        await k.H.Rest();
        Assert.Equal("2 2 2", Reads(k)[..5]);
        k.H.Reads.WindowShown = false;
        k.H.Reads.WindowShown = true;
        await k.H.Rest();
        Assert.Equal("2 2 2", Reads(k)[..5]);
    }

    [Fact]
    public async Task ASearchTheServerRefusedIsNotReadAgainByAnEvent()
    {
        using var h = new TvHarness();
        h.Snapshot();
        var reads = 0;
        var read = h.Reads.Read<object>(TvReadGroup.OnNowBlocks, "refused", Fresh, _ =>
        {
            reads++;
            throw new ApiException("validation_failed", "No.", 422) { ProblemType = "validation_failed" };
        });
        read.Watch();
        h.Event("tv.guide_changed", "rev-1");
        await h.Rest();
        Assert.Equal(1, reads);
        Assert.True(TvProblems.IsSearchRefused(read.State.Error));
    }

    // ---- the revision rule ------------------------------------------------------------------------------------

    [Fact]
    public async Task AnAnswerOfAnOlderLineupIsReadAgainAndNeverKept()
    {
        using var h = new TvHarness();
        h.Snapshot("rev-1");
        var calls = 0;
        var answer = await h.Reads.OfLineupAsync(() =>
        {
            if (++calls > 1) return Task.FromResult("rev-2");
            // The lineup moves while the first read is on its way; it answers the old one.
            h.Event("tv.collections_changed", "rev-2");
            return Task.FromResult("rev-1");
        }, revision => revision);
        Assert.Equal((2, "rev-2", "rev-2"), (calls, answer, h.Reads.LineupRevision!));
    }

    [Fact]
    public async Task ALineupThatKeepsMovingFailsTheReadAfterThreeAnswers()
    {
        using var h = new TvHarness();
        h.Snapshot("rev-1");
        var calls = 0;
        await Assert.ThrowsAsync<TvLineupStaleException>(() => h.Reads.OfLineupAsync(() =>
        {
            calls++;
            h.Event("tv.collections_changed", $"rev-{calls + 1}");
            return Task.FromResult($"rev-{calls}");
        }, revision => revision));
        Assert.Equal((3, "rev-4"), (calls, h.Reads.LineupRevision!));
    }

    [Fact]
    public async Task AnExpiredCursorStartsTheWholeReadAgainTwiceAtMost()
    {
        using var h = new TvHarness();
        var calls = 0;
        await Assert.ThrowsAsync<ApiException>(() => h.Reads.OfLineupAsync<string>(() =>
        {
            calls++;
            throw new ApiException("invalid_cursor", "Cursor.", 400) { ProblemType = "invalid_cursor" };
        }, revision => revision));
        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task AnAnswerWithANewLineupReadsTheOtherListsAgainAndNotItself()
    {
        var k = Connected();
        using var _ = k.H;
        k.H.Respond = request => TvHarness.Answer(TvJson.Channels(k.H.Revision, 7));
        var count = k.H.Reads.Count(TvListFilter.Everything);
        using var watch = count.Watch();
        Assert.Equal(7, count.State.Data!.Total);

        k.H.Revision = "rev-9";
        await count.RefreshAsync();
        await k.H.Until(() => k.Lists.Reads == 2);
        await k.H.Rest();
        Assert.Equal(2, k.H.Count("channels"));
        Assert.Equal("rev-9", k.H.Reads.LineupKey);
    }

    // ---- one answer for everyone ------------------------------------------------------------------------------

    [Fact]
    public async Task EveryoneWhoAsksTheSameSharesOneReadAndTheAnswerIsKeptAMinute()
    {
        using var h = new TvHarness { Respond = _ => TvHarness.Answer(TvJson.Channels("rev-1", 3)) };
        var first = await h.Reads.Count(TvListFilter.Everything).GetAsync();
        Assert.Same(first, await h.Reads.Count(TvListFilter.Everything).GetAsync());
        await h.Reads.Count(new() { FavoritesOnly = true }).GetAsync();
        Assert.Equal(2, h.Count("channels"));
        h.Advance(61);
        // The same news keeps the same object, so a view that compares has nothing to do.
        Assert.Same(first, await h.Reads.Count(TvListFilter.Everything).GetAsync());
        Assert.Equal(3, h.Count("channels"));
        // Left alone long enough it is let go.
        h.Advance(TimeSpan.FromMinutes(6));
        h.Reads.Groups();
        Assert.Null(h.Reads.Count(TvListFilter.Everything).State.Data);
    }

    [Fact]
    public async Task AFailureThatMayPassIsTriedTwiceMoreAndAnyOtherOnce()
    {
        using var h = new TvHarness { Respond = _ => Task.FromResult(TvHarness.Problem(503, "unavailable")) };
        var count = h.Reads.Count(TvListFilter.Everything);
        using var watch = count.Watch();
        await h.Rest();
        h.Advance(1.1);
        await h.Until(() => h.Count("channels") == 2);
        await h.Rest();
        h.Advance(2.1);
        await h.Until(() => count.State is { IsFetching: false, Error: ApiException { StatusCode: 503 } });
        Assert.Equal(3, h.Count("channels"));

        h.Respond = _ => Task.FromResult(TvHarness.Problem(403, "forbidden"));
        await count.RefreshAsync();
        Assert.Equal(4, h.Count("channels"));
        Assert.Equal(403, Assert.IsType<ApiException>(count.State.Error).StatusCode);
    }

    [Fact]
    public async Task ALeftReadIsStoppedUnlessItIsToFinishForTheWayBack()
    {
        using var h = new TvHarness();
        var stopped = new List<bool>();
        TvRead<object> Read(string key, TaskCompletionSource gate) => h.Reads.Read<object>(TvReadGroup.Lineup, key, Fresh, async ct =>
        {
            try { await gate.Task.WaitAsync(ct); }
            finally { stopped.Add(ct.IsCancellationRequested); }
            return "answer";
        });
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Read("search", gate).Watch().Dispose();
        await h.Until(() => stopped.Count == 1);
        Assert.True(stopped[0]);
        Assert.False(Read("search", gate).State.IsFetching);

        Read("page", gate).Watch().Leave();
        gate.SetResult();
        await h.Until(() => Read("page", gate).State.Data != null);
        Assert.False(stopped[1]);
    }

    [Fact]
    public async Task AnotherProfileStartsWithNothingAndHearsNothingOfTheOneBefore()
    {
        using var h = new TvHarness { Respond = _ => TvHarness.Answer(TvJson.Channels("rev-1", 3)) };
        h.Snapshot("rev-1");
        h.Event("tv.collections_changed", "rev-2");
        h.Revision = "rev-2";
        h.Respond = _ => TvHarness.Answer(TvJson.Channels(h.Revision, 3));
        var before = h.Reads.Count(TvListFilter.Everything);
        before.Watch();
        var viewers = 0;
        h.Reads.ViewerChanged += () => viewers++;

        h.Client.SetProfile("profile-2");
        var after = h.Reads.Count(TvListFilter.Everything);
        Assert.NotSame(before, after);
        Assert.Null(after.State.Data);
        Assert.Equal((1, TvLineupRevision.FirstKey), (viewers, h.Reads.LineupKey));
        // The next snapshot is the first again.
        h.Snapshot("rev-2");
        await before.RefreshAsync();
        await h.Rest();
        Assert.Equal(1, h.Count("channels"));
    }

    [Fact]
    public async Task ChangedPermissionsReadEverythingAgainAndAReconnectAloneNothing()
    {
        var k = Connected();
        using var _ = k.H;
        Assert.True(k.H.Client.TryInvalidateAccessContext(k.H.Client.CaptureContext(), out var reconnected, transportCatchUp: true));
        await k.H.Rest();
        Assert.Equal("1 1 1 1", Reads(k)[..7]);
        k.H.Client.InvalidateAccessContext();
        await k.H.Rest();
        Assert.Equal("2 2 2 2", Reads(k)[..7]);
    }

    [Fact]
    public async Task ARefusalBecauseLiveIsOffAsksForTheCapabilityAgain()
    {
        var on = true;
        using var h = new TvHarness();
        h.Respond = request => Task.FromResult(!request.Path.EndsWith("capabilities") ? TvHarness.Problem(409, "capability_disabled")
            : TvHarness.Json(on ? """{"state":"available","allowed":true}""" : """{"state":"disabled","allowed":false}"""));
        await h.Capability.GetAsync();
        on = false;
        await Assert.ThrowsAsync<ApiException>(() => h.Reads.Collections().GetAsync());
        await h.Until(() => !h.Capability.IsAvailable);
        Assert.Equal((1, 2), (h.Count("collections"), h.Count("capabilities")));
    }

    // ---- writes -----------------------------------------------------------------------------------------------

    /// <summary>A lineup of one channel whose favorite write moves the revision, held in a count and in On Now.</summary>
    private static (TvHarness H, OnNowBlocks Blocks, ChannelPlayingFollower Channel) Starred(Func<TvRequest, Task<HttpResponseMessage>?> write)
    {
        var h = new TvHarness();
        var favorite = false;
        h.Respond = request =>
        {
            if (request.Method != HttpMethod.Get)
            {
                if (write(request) is { } answer) return answer;
                favorite = request.Method == HttpMethod.Put;
                h.Revision += "+";
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NoContent));
            }
            return TvHarness.Answer(request.Path.EndsWith("on-now")
                ? TvJson.OnNow(h.Revision, h.Time.GetUtcNow(), [TvJson.Item("ch-1", favorite: favorite)])
                : TvJson.Channels(h.Revision, 1));
        };
        h.Snapshot();
        h.Reads.Count(TvListFilter.Everything).Watch();
        var blocks = new OnNowBlocks(h.Reads, TvListFilter.Everything, h.Post);
        blocks.Show(0);
        var channel = new ChannelPlayingFollower(h.Reads, "ch-1", h.Post);
        h.Pump();
        return (h, blocks, channel);
    }

    [Fact]
    public async Task AStarTurnsAtOnceEverywhereAndTheListsAreReadOnceAfterTheWrite()
    {
        var gate = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var (h, blocks, channel) = Starred(_ => gate.Task);
        using var _ = h;
        var write = h.Reads.SetFavoriteAsync("ch-1", true);
        h.Pump();
        Assert.True(blocks.Current.Items![0].Channel.Favorite);
        Assert.True(channel.Current.Channel!.Favorite);
        Assert.Equal((1, 2), (h.Count("channels"), h.Count("on-now")));

        h.Revision = "rev-2";
        h.Respond = request => TvHarness.Answer(request.Path.EndsWith("on-now")
            ? TvJson.OnNow(h.Revision, h.Time.GetUtcNow(), [TvJson.Item("ch-1", favorite: true)]) : TvJson.Channels(h.Revision, 1));
        gate.SetResult(new(System.Net.HttpStatusCode.NoContent));
        await write;
        await h.Until(() => blocks.Current is { Stale: false, IsFetching: false } && h.Reads.LineupKey == "rev-2");
        await h.Rest();
        Assert.Equal(2, h.Count("channels"));

        // The server tells this profile about its own write a moment later.
        var reads = h.Requests.Count;
        h.Event("tv.collections_changed", "rev-2");
        await h.Rest();
        Assert.Equal(reads, h.Requests.Count);
        Assert.True(blocks.Current.Items![0].Channel.Favorite);
        Assert.Equal(HttpMethod.Put, h.Requests.Single(request => request.Method != HttpMethod.Get).Method);
    }

    [Fact]
    public async Task TwoRefusedStarsReturnToTheOriginalChoice()
    {
        var first = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var (h, blocks, channel) = Starred(request => request.Method == HttpMethod.Put ? first.Task : second.Task);
        using var _ = h;
        var mark = h.Reads.SetFavoriteAsync("ch-1", true);
        var unmark = h.Reads.SetFavoriteAsync("ch-1", false);
        h.Pump();
        Assert.False(channel.Current.Channel!.Favorite);
        Assert.DoesNotContain(h.Requests, request => request.Method == HttpMethod.Delete);
        first.SetResult(TvHarness.Problem(409, "conflict"));
        await Assert.ThrowsAsync<ApiException>(() => mark);
        await h.Until(() => h.Requests.Any(request => request.Method == HttpMethod.Delete));
        second.SetResult(TvHarness.Problem(409, "conflict"));
        await Assert.ThrowsAsync<ApiException>(() => unmark);
        h.Pump();
        Assert.False(channel.Current.Channel!.Favorite);
        Assert.False(blocks.Current.Items![0].Channel.Favorite);
        Assert.True(h.Count("on-now") > 2);
    }

    [Fact]
    public async Task AReadySecondStarCannotOvertakeTheFirst()
    {
        var first = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var (h, blocks, channel) = Starred(request => request.Method == HttpMethod.Put ? first.Task : null);
        using var _ = h;
        var mark = h.Reads.SetFavoriteAsync("ch-1", true);
        var unmark = h.Reads.SetFavoriteAsync("ch-1", false);
        Assert.DoesNotContain(h.Requests, request => request.Method == HttpMethod.Delete);
        first.SetResult(new(System.Net.HttpStatusCode.NoContent));
        await Task.WhenAll(mark, unmark);
        h.Pump();
        Assert.Equal([HttpMethod.Put, HttpMethod.Delete], h.Requests.Where(request => request.Method != HttpMethod.Get).Select(request => request.Method));
        Assert.False(channel.Current.Channel!.Favorite);
        Assert.False(blocks.Current.Items![0].Channel.Favorite);
    }

    [Fact]
    public async Task ARefusedStarTurnsBackAndReadsNothing()
    {
        var (h, blocks, channel) = Starred(_ => Task.FromResult(TvHarness.Problem(500, "internal")));
        using var _ = h;
        var reads = h.Requests.Count;
        await Assert.ThrowsAsync<ApiException>(() => h.Reads.SetFavoriteAsync("ch-1", true));
        h.Pump();
        Assert.False(blocks.Current.Items![0].Channel.Favorite);
        Assert.False(channel.Current.Channel!.Favorite);
        Assert.Equal(reads + 1, h.Requests.Count);
    }

    [Fact]
    public async Task AnEventThatComesWhileTheOwnWriteReloadsWaitsForIt()
    {
        var (h, _, _) = Starred(_ => null);
        using var __ = h;
        // The lists answer late after the write; what On Now says meanwhile is still of the lineup before.
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = h.Respond;
        h.Respond = async request =>
        {
            if (request.Method == HttpMethod.Get && request.Path.EndsWith("channels")) await gate.Task;
            else if (request.Method == HttpMethod.Get && !gate.Task.IsCompleted) return TvHarness.Json(TvJson.OnNow("rev-1", h.Time.GetUtcNow(), [TvJson.Item("ch-1")]));
            return await answer(request);
        };
        var write = h.Reads.SetCollectionHiddenAsync("col-1", true);
        await h.Until(() => h.Count("channels") == 2);
        h.Event("tv.collections_changed", h.Revision);
        Assert.Equal("rev-1", h.Reads.LineupRevision);
        gate.SetResult();
        await write;
        await h.Rest();
        Assert.Equal(h.Revision, h.Reads.LineupRevision);
        // The echo of the write found the lists already read.
        Assert.Equal(2, h.Count("channels"));
        Assert.Equal("/api/v2/tv/hidden-collections/col-1", h.Requests.Single(request => request.Method == HttpMethod.Put).Path);
    }
}
