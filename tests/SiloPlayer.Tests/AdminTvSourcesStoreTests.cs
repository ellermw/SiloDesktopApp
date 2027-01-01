using System.Text.Json.Nodes;
using SiloPlayer.Core.Services.Admin;
using static SiloPlayer.Tests.AdminTvSourcesPump;

namespace SiloPlayer.Tests;

/// <summary>The shared lists, and the mark in the sidebar that is made of them.</summary>
public sealed class AdminTvSourcesStoreTests
{
    private const string GetSources = "GET /sources";
    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);

    [Fact]
    public void EveryoneSharesOneReadAndOneAnswer() => Run(async () =>
    {
        using var bench = new AdminTvSourcesBench();
        bench.Server.Sources = [AdminTvSourcesServer.Source()];
        using var first = bench.Store.Sources.Follow(_ => null);
        using var second = bench.Store.Sources.Follow(_ => null);
        await bench.Store.Sources.ReadAsync();
        Assert.Single(bench.Store.Sources.Value!);
        // Read a moment ago: whoever shows it now takes that.
        using var third = bench.Store.Sources.Follow(_ => null);
        await RestAsync();
        Assert.Single(bench.Server.Calls(GetSources));
        bench.Time.Advance(TimeSpan.FromSeconds(16));
        using var later = bench.Store.Sources.Follow(_ => null);
        await UntilAsync(() => bench.Server.Calls(GetSources).Count == 2, "an answer that is too old to be read again");
    });

    [Fact]
    public void ItIsReadAgainWhileItIsShownAndNotWhileTheWindowIsAway() => Run(async () =>
    {
        using var bench = new AdminTvSourcesBench();
        var follow = bench.Store.Sources.Follow(_ => AdminTvSourcesStore.ListEvery);
        await bench.Store.Sources.ReadAsync();
        await bench.AdvanceUntilAsync(TimeSpan.FromSeconds(31), () => bench.Server.Calls(GetSources).Count == 2, "the next read");
        follow.Paused = true;
        bench.Time.Advance(Minute * 5);
        await RestAsync();
        Assert.Equal(2, bench.Server.Calls(GetSources).Count);
        // What was due meanwhile is read at once.
        follow.Paused = false;
        await UntilAsync(() => bench.Server.Calls(GetSources).Count == 3 && !bench.Store.Sources.IsReading, "the read that was due");
        follow.Dispose();
        bench.Time.Advance(Minute * 5);
        await RestAsync();
        Assert.Equal(3, bench.Server.Calls(GetSources).Count);
    });

    [Fact]
    public void AReadFromBeforeAWriteIsNotTheAnswerAfterIt() => Run(async () =>
    {
        using var bench = new AdminTvSourcesBench();
        var held = bench.Server.Hold(GetSources);
        using var follow = bench.Store.Sources.Follow(_ => null);
        var waiting = bench.Store.Sources.ReadAsync();
        await UntilAsync(() => bench.Server.Calls(GetSources).Count == 1, "the first read");
        bench.Server.Sources = [AdminTvSourcesServer.Source("s2")];
        bench.Server.Routes.Clear();
        bench.Store.Invalidate();
        held.SetResult(AdminTvSourcesServer.Items([AdminTvSourcesServer.Source()]));
        // Whoever waited for the first is answered by the second.
        await waiting;
        Assert.Equal("s2", Assert.Single(bench.Store.Sources.Value!).Id);
    });

    [Fact]
    public void AFailedReadKeepsTheAnswerBeforeItAndAMissingRouteIsNotAskedAgain() => Run(async () =>
    {
        using var bench = new AdminTvSourcesBench();
        bench.Server.Sources = [AdminTvSourcesServer.Source()];
        using var page = await bench.OpenAsync();
        bench.Server.On(GetSources, _ => AdminTvSourcesServer.Problem(500, "internal", "Broken."));
        await page.RetrySourcesAsync();
        await UntilAsync(() => page.SourcesFailed, "the failure");
        Assert.Single(page.Sources!);
        Assert.False(page.IsNotInBuild);

        bench.Server.On(GetSources, _ => AdminTvSourcesServer.Problem(501, "not_implemented", "Not here."));
        await page.RetrySourcesAsync();
        await UntilAsync(() => page.IsNotInBuild, "the answer of a build without live channels");
        Assert.Null(page.OffersAdd);
        var asked = bench.Server.Calls(GetSources).Count;
        bench.Time.Advance(Minute * 5);
        await RestAsync();
        Assert.Equal(asked, bench.Server.Calls(GetSources).Count);
    });

    [Fact]
    public void NothingIsLeftOfAnAdministratorWhoWentAway() => Run(async () =>
    {
        using var bench = new AdminTvSourcesBench();
        bench.Server.Sources = [AdminTvSourcesServer.Source()];
        using var page = await bench.OpenAsync();
        var retired = 0;
        page.Retired += () => retired++;
        bench.Kit.SetRole("user");
        await UntilAsync(() => retired == 1, "the page to hear of it");
        Assert.Null(bench.Store.Sources.Value);
        Assert.Null(page.Sources);
        Assert.Null(page.Owner);
        bench.Kit.SetRole("admin");
        page.Open();
        await UntilAsync(() => page.Sources is { Count: 1 }, "the lists after the administrator is back");
    });

    // --- The mark --------------------------------------------------------------------

    private static JsonObject Failing(string id) => AdminTvSourcesServer.Source(id, ("status", "failed"), ("status_code", "denied"), ("consecutive_failures", 3), ("failing_since", "2026-11-13T09:00:00Z"));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SavingLiveSettingsUpdatesAnExistingAttentionSubscriber(bool failFirstReread) => Run(async () =>
    {
        using var bench = new AdminTvSourcesBench();
        bench.Server.Sources = [Failing("s1")];
        HttpResponseMessage Settings()
        {
            var response = AdminTvSourcesServer.Json(bench.Server.Settings);
            response.Headers.TryAddWithoutValidation("ETag", bench.Server.Settings["live_enabled"]!.GetValue<bool>() ? "\"on\"" : "\"off\"");
            return response;
        }
        bench.Server.On("GET /settings", _ => Settings());
        bench.Server.On("PATCH /settings", call =>
        {
            bench.Server.Settings["live_enabled"] = call.Body!["live_enabled"]!.DeepClone();
            return Settings();
        });
        using var attention = new AdminTvSourceAttention(bench.Store);
        attention.Changed += () => { };
        await UntilAsync(() => attention.Current != null, "the mark");
        using var settings = new AdminLiveTvSettingsController(new(bench.Kit.Client), new(bench.Kit.Client), new(), bench.Authority,
            sourcesChanged: bench.Store.Settings.Invalidate);
        await settings.OpenAsync();
        settings.SetLiveEnabled(false);
        if (failFirstReread) bench.Server.On("GET /settings", _ => AdminTvSourcesServer.Problem(503, "unavailable", "Later."));
        await settings.SaveAsync();
        if (failFirstReread)
        {
            await UntilAsync(() => bench.Store.Settings.Error != null, "the failed settings reread");
            Assert.False(bench.Server.Settings["live_enabled"]!.GetValue<bool>());
            bench.Server.On("GET /settings", _ => Settings());
            bench.Time.Advance(AdminTvSourcesStore.RetryEvery);
        }
        await UntilAsync(() => bench.Store.LiveOn == false && attention.Current == null, "the mark to clear");
        Assert.Empty(attention.Items);
        settings.SetLiveEnabled(true);
        await settings.SaveAsync();
        await UntilAsync(() => attention.Current != null, "the mark to return without a timer or another subscriber");
    });

    [Fact]
    public void TheMarkCountsWhatNeedsTheAdministratorAndTheNoticeNamesIt() => Run(async () =>
    {
        using var bench = new AdminTvSourcesBench();
        bench.Server.Sources = [Failing("s1"), AdminTvSourcesServer.Source("s2")];
        bench.Server.Guides = [AdminTvSourcesServer.Guide("g1", ("channels_lost", 8))];
        using var attention = new AdminTvSourceAttention(bench.Store);
        Assert.Equal(AdminRoute.TvSources, attention.Route);
        var changes = 0;
        void Changed() => Interlocked.Increment(ref changes);
        attention.Changed += Changed;
        await UntilAsync(() => attention.Items.Count == 2 && Volatile.Read(ref changes) > 0, "what needs attention");
        Assert.True(attention.Current is { Kind: AdminNavBadgeKind.Attention, Count: 2, AccessibleLabel: "2 sources need attention" });
        var failing = attention.Items[0];
        Assert.True(failing is { Label: "Harbour list", State: "warn", Href: "/admin/live/sources/s1", ActionPage: null });
        Assert.StartsWith("Failing since ", failing.StateText);
        Assert.Equal("Source refused the request. Check the address and credentials.", failing.Detail);
        Assert.True(attention.Items[1] is { Href: "/admin/live/guide-sources/g1", StateText: "Missing from guide" });

        // Once a minute, and nothing is said while nothing moved.
        await RestAsync();
        var said = Volatile.Read(ref changes);
        await bench.AdvanceUntilAsync(TimeSpan.FromSeconds(61), () => bench.Server.Calls(GetSources).Count >= 2, "the read of the next minute");
        await UntilAsync(() => !bench.Store.Sources.IsReading && !bench.Store.Guides.IsReading, "its answer");
        Assert.Equal(said, Volatile.Read(ref changes));
        attention.Changed -= Changed;
        var asked = bench.Server.Calls(GetSources).Count;
        bench.Time.Advance(Minute * 5);
        await RestAsync();
        Assert.Equal(asked, bench.Server.Calls(GetSources).Count);
    });

    [Fact]
    public void NothingIsReadWhileLiveChannelsAreOff() => Run(async () =>
    {
        using var bench = new AdminTvSourcesBench();
        bench.Server.Sources = [Failing("s1")];
        bench.Server.Settings = AdminTvSourcesServer.Parse("""{"enabled":true,"live_enabled":false}""");
        using var attention = new AdminTvSourceAttention(bench.Store);
        attention.Changed += () => { };
        await UntilAsync(() => bench.Store.Settings.Answered, "the settings");
        await RestAsync();
        Assert.Empty(attention.Items);
        Assert.Null(attention.Current);
        Assert.Empty(bench.Server.Calls(GetSources));
        // Turned on elsewhere: the settings are read again once a minute until then.
        bench.Server.Settings = AdminTvSourcesServer.Parse("""{"enabled":true,"live_enabled":true}""");
        await bench.AdvanceUntilAsync(TimeSpan.FromSeconds(61), () => attention.Items.Count == 1, "the source that fails");
    });

    [Fact]
    public void AnOlderServerIsAskedOnce() => Run(async () =>
    {
        using var bench = new AdminTvSourcesBench();
        bench.Server.On("GET /settings", _ => AdminTvSourcesServer.Problem(404, "not_found", "No."));
        using var attention = new AdminTvSourceAttention(bench.Store);
        attention.Changed += () => { };
        await UntilAsync(() => bench.Store.Settings.Answered, "the settings");
        bench.Time.Advance(Minute * 10);
        await RestAsync();
        Assert.Single(bench.Server.Calls("GET /settings"));
        Assert.Empty(bench.Server.Calls(GetSources));
    });
}
