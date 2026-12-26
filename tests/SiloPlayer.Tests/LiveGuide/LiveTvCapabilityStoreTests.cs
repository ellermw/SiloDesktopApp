using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Tv;

namespace SiloPlayer.Tests.LiveGuide;

public sealed class LiveTvCapabilityStoreTests
{
    private const string On = """{"state":"available","allowed":true,"supported_modes":["scheduled","live"],"timeshift_window_seconds":0,"home_rows":true,"revision":"1"}""";
    private const string NotAllowed = """{"state":"available","allowed":false,"supported_modes":["scheduled"],"home_rows":false,"revision":"2"}""";
    private const string Off = """{"state":"disabled","allowed":false,"supported_modes":["scheduled"],"home_rows":false,"revision":"3"}""";

    private static TvHarness Create(string json) => new() { Respond = _ => TvHarness.Answer(json) };

    [Fact]
    public async Task LiveIsThereOnlyWhenItIsOnAndTheProfileMayUseIt()
    {
        foreach (var (json, available) in new[] { (On, true), (NotAllowed, false), (Off, false) })
        {
            using var h = Create(json);
            Assert.False(h.Capability.IsAvailable); // not before the server says so
            Assert.Equal(available, (await h.Capability.GetAsync()).IsAvailable);
            Assert.Equal(available, h.Capability.IsAvailable);
        }
    }

    [Fact]
    public async Task OneAnswerServesEveryoneForFiveMinutes()
    {
        using var h = Create(On);
        var changed = 0;
        h.Capability.Changed += () => changed++;
        await Task.WhenAll(h.Capability.GetAsync(), h.Capability.GetAsync());
        h.Advance(TimeSpan.FromMinutes(4));
        await h.Capability.GetAsync();
        Assert.Equal((1, 1), (h.Count("capabilities"), changed));
        h.Advance(TimeSpan.FromMinutes(2));
        await h.Capability.GetAsync();
        Assert.Equal((2, 1), (h.Count("capabilities"), changed)); // the same answer again is no change
    }

    [Fact]
    public async Task AServerWithoutLiveTvIsAskedOnceAndIsNoFailure()
    {
        using var h = new TvHarness();
        Assert.Equal(TvCapabilities.Unsupported, (await h.Capability.GetAsync()).State);
        await h.Capability.GetAsync();
        Assert.False(h.Capability.IsAvailable);
        Assert.Equal(1, h.Count("capabilities"));
    }

    [Fact]
    public async Task AnExpiredSharedDeadlineIsAFailureAndCanBeRetried()
    {
        using var h = new TvHarness();
        var gate = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Respond = _ => gate.Task;
        var read = h.Capability.GetAsync();
        h.Advance(31);
        gate.SetCanceled();
        await Assert.ThrowsAsync<TimeoutException>(() => read);
        h.Respond = _ => TvHarness.Answer(On);
        Assert.True((await h.Capability.GetFreshAsync()).IsAvailable);
    }

    [Fact]
    public async Task AFailedReadKeepsTheAnswerThereIs()
    {
        using var h = Create(On);
        await h.Capability.GetAsync();
        h.Respond = _ => Task.FromResult(TvHarness.Problem(500, "internal"));
        await Assert.ThrowsAsync<ApiException>(() => h.Capability.GetFreshAsync());
        Assert.True(h.Capability.IsAvailable);
    }

    [Fact]
    public async Task AnotherProfileStartsWithNothing()
    {
        using var h = Create(On);
        await h.Capability.GetAsync();
        h.Client.SetProfile("profile-2");
        Assert.Null(h.Capability.Current);
        h.Respond = _ => TvHarness.Answer(NotAllowed);
        Assert.False((await h.Capability.GetAsync()).IsAvailable);
        Assert.Equal(["profile-1", "profile-2"], h.Requests.Select(request => request.Profile));
    }

    [Fact]
    public async Task AChangeToldWhileAReadIsOutIsReadAfterIt()
    {
        using var h = new TvHarness();
        var first = new TaskCompletionSource<HttpResponseMessage>();
        var answers = new Queue<Task<HttpResponseMessage>>([first.Task, TvHarness.Answer(Off)]);
        h.Respond = _ => answers.Dequeue();
        var asked = h.Capability.GetAsync();
        // Turned off while the first answer was on its way: that answer may be from before.
        h.Capability.Refresh();
        first.SetResult(TvHarness.Json(On));
        Assert.False((await asked).IsAvailable);
        Assert.Equal(2, h.Count("capabilities"));
    }
}
