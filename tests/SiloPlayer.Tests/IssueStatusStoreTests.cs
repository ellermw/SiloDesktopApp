using System.Net;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Issues;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

/// <summary>
/// The shared "can this viewer report issues" answer (WebUI <c>useIssueStatus</c>: five minutes stale, no retry,
/// a forced read for the report dialog, and the issues queries removed on a profile change).
/// </summary>
public sealed class IssueStatusStoreTests
{
    private static (IssueHarness Harness, IssueStatusStore Store, IssueClock Clock) Create(Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        var harness = new IssueHarness();
        harness.Wire.Respond = respond;
        var clock = new IssueClock();
        return (harness, new IssueStatusStore(harness.Api, harness.Client, clock: clock), clock);
    }

    [Fact]
    public async Task OneReadAnswersEveryoneForFiveMinutesThenRevalidatesWithItsValidator()
    {
        var (h, store, clock) = Create(request => request.Headers.IfNoneMatch.Count > 0
            ? IssueWire.NotModified("\"st-1\"")
            : IssueWire.Json(IssueFixtures.StatusAvailable, etag: "\"st-1\""));
        using var _h = h; using var _s = store;
        var changed = 0;
        store.Changed += () => changed++;
        Assert.Null(store.Current);
        Assert.False(store.CanReport);

        var first = await store.GetAsync();
        clock.Advance(TimeSpan.FromMinutes(4));
        var second = await store.GetAsync();

        Assert.True(first.CanReport);
        Assert.True(second.CanReport);
        Assert.True(store.CanReport);
        Assert.Single(h.Wire.Calls);
        Assert.Equal(1, changed);

        clock.Advance(TimeSpan.FromMinutes(2));
        var third = await store.GetAsync();

        Assert.Equal(2, h.Wire.Calls.Count);
        Assert.Equal("\"st-1\"", h.Wire.Calls[1].IfNoneMatch);
        Assert.True(third.CanReport);
        Assert.Equal(1, changed); // a 304 is the same answer
    }

    [Fact]
    public async Task ConcurrentCallersShareOneRead()
    {
        var gate = new TaskCompletionSource();
        var (h, store, _) = Create(_ => IssueWire.Json(IssueFixtures.StatusAvailable));
        using var _h = h; using var _s = store;
        h.Wire.RespondAsync = async _ => { await gate.Task; return IssueWire.Json(IssueFixtures.StatusAvailable); };

        var reads = Enumerable.Range(0, 3).Select(_ => store.GetAsync()).Append(store.GetFreshAsync()).ToList();
        gate.SetResult();
        var answers = await Task.WhenAll(reads);

        Assert.Single(h.Wire.Calls);
        Assert.All(answers, status => Assert.True(status.CanReport));
    }

    [Fact]
    public async Task TheReportDialogsFreshReadAsksAgainAndPublishesAChange()
    {
        var json = IssueFixtures.StatusAvailable;
        var (h, store, _) = Create(_ => IssueWire.Json(json));
        using var _h = h; using var _s = store;
        var changed = 0;
        store.Changed += () => changed++;

        Assert.True((await store.GetAsync()).CanReport);
        json = IssueFixtures.StatusNotAllowed;
        var fresh = await store.GetFreshAsync();

        Assert.Equal(2, h.Wire.Calls.Count);
        Assert.False(fresh.CanReport);
        Assert.False(store.CanReport);
        Assert.Equal(2, changed);
    }

    [Fact]
    public async Task AnOlderServerWithoutStatusIsReportingOffAndIsRemembered()
    {
        var (h, store, _) = Create(_ => IssueWire.Problem(HttpStatusCode.NotFound, "not_found"));
        using var _h = h; using var _s = store;

        var status = await store.GetAsync();
        await store.GetAsync();

        Assert.Equal(IssueFeatureStatus.Unsupported, status.State);
        Assert.False(store.CanReport);
        Assert.NotNull(store.Current);
        Assert.Single(h.Wire.Calls);
    }

    [Fact]
    public async Task AFailedReadIsUnknownAtFirstAndKeepsTheLastAnswerAfterwards()
    {
        var fail = true;
        var (h, store, _) = Create(_ => fail
            ? IssueWire.Problem(HttpStatusCode.InternalServerError, "internal")
            : IssueWire.Json(IssueFixtures.StatusAvailable));
        using var _h = h; using var _s = store;

        await Assert.ThrowsAsync<ApiException>(() => store.GetAsync());
        Assert.Null(store.Current);
        Assert.False(store.CanReport);

        fail = false;
        Assert.True((await store.GetAsync()).CanReport);
        fail = true;
        await Assert.ThrowsAsync<ApiException>(() => store.GetFreshAsync());
        Assert.True(store.CanReport);
    }

    [Fact]
    public async Task AProfileSwitchForgetsTheAnswerAndReadsForTheNewProfile()
    {
        var (h, store, _) = Create(request => IssueWire.Json(
            request.Headers.GetValues("X-Profile-Id").Single() == "profile-a" ? IssueFixtures.StatusAvailable : IssueFixtures.StatusNotAllowed));
        using var _h = h; using var _s = store;

        Assert.True((await store.GetAsync()).CanReport);
        h.Client.SetProfile("profile-b");

        Assert.Null(store.Current);
        Assert.False(store.CanReport);
        Assert.False((await store.GetAsync()).CanReport);
        Assert.Equal(["profile-a", "profile-b"], h.Wire.Calls.Select(call => call.ProfileId));
        Assert.All(h.Wire.Calls, call => Assert.Null(call.IfNoneMatch));
    }

    [Fact]
    public async Task AnAnswerThatArrivesAfterAProfileSwitchIsNotKept()
    {
        var (h, store, _) = Create(_ => IssueWire.Json(IssueFixtures.StatusAvailable));
        using var _h = h; using var _s = store;
        h.Wire.Respond = _ =>
        {
            h.Client.SetProfile("profile-b");
            return IssueWire.Json(IssueFixtures.StatusAvailable);
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.GetAsync());
        Assert.Null(store.Current);
    }

    [Fact]
    public async Task AnAccessChangeRetiresTheAnswerAndSaysSo()
    {
        var (h, store, _) = Create(_ => IssueWire.Json(IssueFixtures.StatusAvailable));
        using var _h = h; using var _s = store;
        await store.GetAsync();
        var changed = 0;
        store.Changed += () => changed++;

        h.Client.InvalidateAccessContext();

        Assert.Equal(1, changed);
        Assert.Null(store.Current);
        await store.GetAsync();
        Assert.Equal(2, h.Wire.Calls.Count);
        Assert.True(store.CanReport);
    }

    [Fact]
    public async Task TransportCatchUpKeepsTheAnswer()
    {
        var (h, store, _) = Create(_ => IssueWire.Json(IssueFixtures.StatusAvailable));
        using var _h = h; using var _s = store;
        await store.GetAsync();
        var changed = 0;
        store.Changed += () => changed++;

        Assert.True(h.Client.TryInvalidateAccessContext(h.Client.CaptureContext(), out _, transportCatchUp: true));

        Assert.Equal(0, changed);
        Assert.True(store.CanReport);
        await store.GetAsync();
        Assert.Single(h.Wire.Calls);
    }

    [Fact]
    public async Task ResetForgetsTheAnswerAndTheNextReadAsksInFull()
    {
        var (h, store, _) = Create(_ => IssueWire.Json(IssueFixtures.StatusAvailable, etag: "\"st-1\""));
        using var _h = h; using var _s = store;
        await store.GetAsync();
        var changed = 0;
        store.Changed += () => changed++;

        store.Reset();

        Assert.Equal(1, changed);
        Assert.Null(store.Current);
        await store.GetAsync();
        Assert.Equal(2, h.Wire.Calls.Count);
        Assert.Null(h.Wire.Calls[1].IfNoneMatch);
    }

    [Fact]
    public async Task CurrentIsACopyCallersCannotChange()
    {
        var (h, store, _) = Create(_ => IssueWire.Json(IssueFixtures.StatusAvailable));
        using var _h = h; using var _s = store;
        var status = await store.GetAsync();
        status.Allowed = false;
        status.Categories.Clear();
        store.Current!.State = "disabled";

        Assert.True(store.CanReport);
        Assert.Equal(6, store.Current!.Categories.Count);
    }
}
