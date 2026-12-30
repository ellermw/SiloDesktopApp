using System.Net;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Tests;

/// <summary>Who is watching live channels (official 8050e7785): what is asked for, when, and what stays. Synthetic server only.</summary>
public sealed class AdminLiveViewersStoreTests
{
    private const string Settings = "/api/v2/admin/tv/settings", Streams = "/api/v2/admin/tv/streams", Users = "/api/v2/admin/users";

    private sealed class Clock : IAdminScheduler
    {
        private readonly List<(DateTimeOffset Due, Action Callback, Handle Handle)> _timers = [];
        public DateTimeOffset UtcNow { get; private set; } = DateTimeOffset.Parse("2026-12-26T12:00:00Z");
        public IDisposable Schedule(TimeSpan delay, Action callback)
        {
            var handle = new Handle();
            lock (_timers) _timers.Add((UtcNow + delay, callback, handle));
            return handle;
        }
        public void Advance(double seconds)
        {
            UtcNow += TimeSpan.FromSeconds(seconds);
            (DateTimeOffset, Action Callback, Handle Handle)[] due;
            lock (_timers)
            {
                due = _timers.Where(timer => timer.Due <= UtcNow).ToArray();
                _timers.RemoveAll(timer => timer.Due <= UtcNow);
            }
            foreach (var timer in due) if (!timer.Handle.Cancelled) timer.Callback();
        }
        public int Pending { get { lock (_timers) return _timers.Count(timer => !timer.Handle.Cancelled); } }
        private sealed class Handle : IDisposable { public bool Cancelled; public void Dispose() => Cancelled = true; }
    }

    private sealed class Harness : IDisposable
    {
        public readonly AdminMonitorKit Kit = AdminMonitorKit.Create();
        public readonly AdminMonitorAuthority Authority;
        public readonly AdminTvAvailability Availability;
        public readonly Clock Clock = new();
        public readonly AdminLiveViewersStore Store;
        public bool Enabled = true, LiveEnabled = true;
        public HttpStatusCode SettingsStatus = HttpStatusCode.OK, StreamsStatus = HttpStatusCode.OK, UsersStatus = HttpStatusCode.OK;
        public string Body = Viewers("s1");

        public Harness(bool shell = false)
        {
            Kit.Http.Respond = (request, _) => Task.FromResult(request.RequestUri!.AbsolutePath switch
            {
                Settings when SettingsStatus == HttpStatusCode.OK => AdminMonitorKit.Json($$"""{"enabled":{{(Enabled ? "true" : "false")}},"live_enabled":{{(LiveEnabled ? "true" : "false")}}}"""),
                Settings => AdminMonitorKit.Json("""{"title":"No","status":500}""", SettingsStatus),
                Streams when StreamsStatus == HttpStatusCode.OK => AdminMonitorKit.Json(Body),
                Streams => AdminMonitorKit.Json("""{"title":"No","status":500}""", StreamsStatus),
                Users => AdminMonitorKit.Json("""{"items":[{"id":"7","username":"robin"}],"page":{"has_more":false}}""", UsersStatus),
                _ => AdminMonitorKit.Json("{}", HttpStatusCode.NotFound),
            });
            Authority = new AdminMonitorAuthority(Kit.Client, Kit.Auth);
            Availability = new AdminTvAvailability(Kit.Client, Authority);
            Store = new AdminLiveViewersStore(new AdminLiveViewersApi(Kit.Client, new AdminMonitorApi(Kit.Client)), Authority, shell ? Availability : null, Clock);
        }

        public int Count(string path) => Kit.Http.Requests.Count(request => request.Split(' ')[1].Split('?')[0] == path);

        /// <summary>Waits for a read to have been answered and its next one to be set.</summary>
        public async Task Until(Func<bool> condition)
        {
            for (var waited = 0; waited < 5000 && !condition(); waited += 5) await Task.Delay(5);
            Assert.True(condition());
        }

        public void Dispose()
        {
            Store.Dispose();
            Authority.Dispose();
            Kit.Dispose();
        }
    }

    private static string Viewers(params string[] ids) => """
        {"ingests":[{"id":"i1","playback":{"method":"copy","source":{"interlaced":false},"video":{"action":"copy"},"audio":{"action":"copy"},"reasons":[],"health":{"epochs":1,"redials":0}}}],
         "viewers":[VIEWERS],
         "resting":[],"first_to_stop":[],"scratch_bytes":0,"scratch_budget_bytes":0}
        """.Replace("VIEWERS", string.Join(",", ids.Select(id => """{"session_id":"ID","user_id":"7","profile_id":"p","channel_id":"c","channel_name":"News","channel_number":"4.1","ingest_id":"i1","state":"ready","paused":false,"started_at":"2026-12-26T11:00:00.000Z","watched_seconds":12.5}""".Replace("ID", id))));

    // Official #7174: two viewers of one channel can be given it in different forms, and each says its own.
    [Fact]
    public async Task AViewersOwnPlaybackCountsBeforeTheChannels()
    {
        using var h = new Harness();
        h.Body = Viewers("one", "two").Replace("\"session_id\":\"two\",", "\"session_id\":\"two\",\"delivery\":\"hls\",\"startup_ms\":2100,\"playback\":{\"method\":\"transcode\",\"video\":{\"action\":\"transcode\"}},");
        using var reads = h.Store.AcquireReads();
        await h.Store.EnsureAsync();
        await h.Until(() => h.Store.Current.Entries.Count == 2);
        Assert.Equal(["direct", "transcode"], h.Store.Current.Entries.Select(entry => entry.Method));
        Assert.Equal((null as string, "hls", 2100L), (h.Store.Current.Entries[0].Viewer.Delivery, h.Store.Current.Entries[1].Viewer.Delivery, h.Store.Current.Entries[1].Viewer.StartupMs));
    }

    [Fact]
    public async Task AStartingViewerDoesNotInheritAnotherViewersTranscode()
    {
        using var h = new Harness();
        h.Body = """
            {"ingests":[{"id":"i1","playback":{"method":"transcode"}}],
             "viewers":[{"session_id":"one","user_id":"7","ingest_id":"i1","state":"ready"},
                        {"session_id":"two","user_id":"7","ingest_id":"i1","state":"starting"}]}
            """;
        using var reads = h.Store.AcquireReads();
        await h.Until(() => h.Clock.Pending == 1);
        Assert.Equal(["transcode", "unknown"], h.Store.Current.Entries.Select(entry => entry.Method));
        Assert.Null(h.Store.Current.Entries[1].Playback);

        h.Body = h.Body.Replace("\"starting\"", "\"ready\",\"delivery\":\"direct\",\"playback\":{\"method\":\"copy\"}");
        await h.Store.RefreshAsync();
        Assert.Equal(["transcode", "direct"], h.Store.Current.Entries.Select(entry => entry.Method));
    }

    [Fact]
    public async Task NobodyAsksUntilSomethingShowsItAndTheLastToGoEndsIt()
    {
        using var h = new Harness();
        await h.Store.EnsureAsync();
        Assert.Empty(h.Kit.Http.Requests);
        Assert.False(h.Store.Current.Pending);

        var first = h.Store.AcquireReads();
        Assert.True(h.Store.Current.Pending);
        using (h.Store.AcquireReads()) await h.Store.EnsureAsync();
        await h.Until(() => h.Clock.Pending == 1);
        Assert.Equal((1, 1), (h.Count(Settings), h.Count(Streams)));
        Assert.True(h.Store.Current is { On: true, Complete: true, Entries.Count: 1 });

        first.Dispose();
        first.Dispose();
        Assert.Equal(0, h.Clock.Pending);
        h.Clock.Advance(600);
        Assert.Equal(1, h.Count(Streams));
        // What was read stays for the next one to show, which reads again.
        Assert.Single(h.Store.Current.Entries);
        using var again = h.Store.AcquireReads();
        await h.Until(() => h.Count(Streams) == 2);
    }

    [Theory]
    [InlineData(Settings)]
    [InlineData(Streams)]
    [InlineData(Users)]
    public async Task LeavingCancelsTheVisitAndAQuickReturnDoesNotJoinIt(string path)
    {
        using var h = new Harness();
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var respond = h.Kit.Http.Respond;
        h.Kit.Http.Respond = async (request, ct) =>
        {
            if (request.RequestUri!.AbsolutePath != path || !started.TrySetResult(ct)) return await respond(request, ct);
            await release.Task; // Even a transport that ignores cancellation must not publish or follow a cursor.
            return AdminMonitorKit.Json(path switch
            {
                Settings => """{"enabled":true,"live_enabled":true}""",
                Streams => Viewers("old"),
                _ => """{"items":[{"id":"7","username":"old"}],"page":{"has_more":true,"next_cursor":"old"}}""",
            });
        };
        using var first = h.Store.AcquireReads();
        var token = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var retired = h.Store.RefreshAsync();
        first.Dispose();
        using var next = h.Store.AcquireReads();
        try
        {
            Assert.True(token.IsCancellationRequested);
            await h.Until(() => h.Clock.Pending == 1 && h.Store.Current.Entries.Count == 1);
        }
        finally { release.TrySetResult(); }
        await retired;
        var entry = Assert.Single(h.Store.Current.Entries);
        Assert.Equal(("s1", "robin"), (entry.SessionId, entry.UserName));
        Assert.Equal(path == Settings ? 1 : 2, h.Count(Streams));
        Assert.Equal(path == Users ? 2 : 1, h.Count(Users));
        Assert.Equal(1, h.Clock.Pending);
    }

    [Fact]
    public async Task TimedOutNameDrainStaysSingleFlightAndCannotOverwriteTheNextVisit()
    {
        using var h = new Harness();
        var page = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var respond = h.Kit.Http.Respond;
        h.Kit.Http.Respond = async (request, ct) =>
        {
            if (request.RequestUri!.AbsolutePath != Users) return await respond(request, ct);
            if (h.Count(Users) == 1) return AdminMonitorKit.Json("""{"items":[{"id":"7","username":"old"}],"page":{"has_more":true,"next_cursor":"tail"}}""");
            if (!request.RequestUri.Query.Contains("cursor=tail")) return await respond(request, ct);
            page.TrySetResult(ct);
            await release.Task;
            return AdminMonitorKit.Json("""{"items":[],"page":{"has_more":false}}""");
        };
        using var first = h.Store.AcquireReads();
        var token = await page.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            await h.Until(() => h.Clock.Pending == 1);
            Assert.Equal("Unknown viewer", Assert.Single(h.Store.Current.Entries).UserName);
            h.Clock.Advance(60);
            await h.Until(() => h.Count(Streams) == 2 && h.Clock.Pending == 1);
            Assert.Equal(2, h.Count(Users)); // No second drain while the tail is outstanding.
            first.Dispose();
            Assert.True(token.IsCancellationRequested);
            using var next = h.Store.AcquireReads();
            await h.Until(() => h.Clock.Pending == 1 && h.Store.Current.Entries[0].UserName == "robin");
            release.SetResult();
            await h.Store.RefreshAsync();
            Assert.Equal("robin", Assert.Single(h.Store.Current.Entries).UserName);
            Assert.Equal(3, h.Count(Users));
        }
        finally { release.TrySetResult(); }
    }

    [Theory]
    [InlineData("/api/v2/tv/channel-logos/news?sig=a", "https://silo.test/api/v2/tv/channel-logos/news?sig=a")]
    [InlineData("/api/v2/tv/channel-logos/0017/ab?exp=1&sig=2", "https://silo.test/api/v2/tv/channel-logos/0017/ab?exp=1&sig=2")]
    [InlineData("https://silo.test/api/v2/tv/channel-logos/c/ab?exp=1&sig=a", "https://silo.test/api/v2/tv/channel-logos/c/ab?exp=1&sig=a")]
    [InlineData("/api/v2/artwork/logos/news.webp?sig=a%2Fb", "https://silo.test/api/v2/artwork/logos/news.webp?sig=a%2Fb")]
    [InlineData("https://other.test/api/v2/artwork/logos/news.webp", null)]
    [InlineData("//other.test/api/v2/tv/channel-logos/news", null)]
    [InlineData("https://silo.test:8443/api/v2/tv/channel-logos/news", null)]
    [InlineData("http://silo.test/api/v2/tv/channel-logos/news", null)]
    [InlineData("https://other.test/api/v2/tv/channel-logos/news", null)]
    [InlineData("/api/v2/admin/users?next=/api/v2/tv/channel-logos/news", null)]
    [InlineData("/api/v2/tv/channel-logos/..%2fsecret", null)]
    [InlineData("/api/v2/tv/channel-logos/c//ab", null)]
    [InlineData("/api/v2/tv/channel-logos/c/./ab", null)]
    [InlineData("/api/v2/tv/channel-logos/c/../ab", null)]
    [InlineData("/api/v2/artwork/logos/%2e%2e/ab", null)]
    [InlineData("/api/v2/tv/channel-logos/c%5Cab", null)]
    [InlineData(@"/api/v2/tv/channel-logos/c\ab", null)]
    public async Task OnlyServerLogosArePublishedAndTheirLifetimeEndsWithDemand(string url, string? expected)
    {
        using var h = new Harness { Body = Viewers("s").Replace("\"channel_id\"", $"\"channel_logo_url\":{System.Text.Json.JsonSerializer.Serialize(url)},\"channel_id\"") };
        using var reads = h.Store.AcquireReads();
        await h.Until(() => h.Clock.Pending == 1);
        var entry = Assert.Single(h.Store.Current.Entries);
        Assert.Equal(expected, entry.Viewer.ChannelLogoUrl);
        Assert.False(entry.LogoToken.IsCancellationRequested);
        reads.Dispose();
        Assert.True(entry.LogoToken.IsCancellationRequested);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.MethodNotAllowed)]
    [InlineData(HttpStatusCode.NotImplemented)]
    public async Task AnOlderServerIsAskedOnceAndChangesNothing(HttpStatusCode status)
    {
        using var h = new Harness { SettingsStatus = status };
        using var reads = h.Store.AcquireReads();
        await h.Until(() => !h.Store.Current.Pending);
        await h.Store.RefreshAsync();
        await h.Store.EnsureAsync();
        await h.Store.SettingsChangedAsync();
        h.Clock.Advance(3600);
        Assert.Equal(["GET " + Settings], h.Kit.Http.Requests);
        Assert.True(h.Store.Current is { On: false, Failed: false, Pending: false, Entries.Count: 0 });
    }

    [Fact]
    public async Task TheShellsOwnQuestionIsWaitedForSoAnOlderServerIsAskedOnce()
    {
        using var h = new Harness(shell: true) { SettingsStatus = HttpStatusCode.NotFound };
        using var reads = h.Store.AcquireReads();
        await Task.Delay(50);
        Assert.Empty(h.Kit.Http.Requests);
        Assert.True(h.Store.Current.Pending);
        using var lease = h.Authority.Capture();
        await h.Availability.ProbeAsync(lease);
        await h.Until(() => !h.Store.Current.Pending);
        h.Clock.Advance(3600);
        Assert.Equal(["GET " + Settings], h.Kit.Http.Requests);

        using var newer = new Harness(shell: true);
        using var others = newer.Store.AcquireReads();
        using var owner = newer.Authority.Capture();
        await newer.Availability.ProbeAsync(owner);
        await newer.Until(() => newer.Store.Current.Entries.Count == 1);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task WhileLiveIsOffTheSettingsAreReadEveryMinuteAndTheStreamsNever(bool enabled, bool liveEnabled)
    {
        using var h = new Harness { Enabled = enabled, LiveEnabled = liveEnabled };
        using var reads = h.Store.AcquireReads();
        await h.Until(() => h.Clock.Pending == 1);
        Assert.True(h.Store.Current is { On: false, Complete: true });
        // A page that opens a moment later has the answer already.
        await h.Store.EnsureAsync();
        h.Clock.Advance(59);
        Assert.Equal((1, 0), (h.Count(Settings), h.Count(Streams)));
        h.Enabled = h.LiveEnabled = true;
        h.Clock.Advance(1);
        await h.Until(() => h.Store.Current.Entries.Count == 1 && h.Clock.Pending == 1);
        Assert.Equal((2, 1), (h.Count(Settings), h.Count(Streams)));
    }

    [Fact]
    public async Task StreamsAreReadEveryHalfMinuteAndAMinuteAfterAFailureThatKeepsWhatWasRead()
    {
        using var h = new Harness();
        using var reads = h.Store.AcquireReads();
        await h.Until(() => h.Clock.Pending == 1);
        h.Clock.Advance(29);
        Assert.Equal(1, h.Count(Streams));
        h.Body = Viewers("s1", "s2");
        h.Clock.Advance(1);
        await h.Until(() => h.Store.Current.Entries.Count == 2 && h.Clock.Pending == 1);
        Assert.Equal((1, 2), (h.Count(Settings), h.Count(Streams)));

        h.StreamsStatus = HttpStatusCode.BadGateway;
        h.Clock.Advance(30);
        await h.Until(() => h.Store.Current.Failed && h.Clock.Pending == 1);
        Assert.Equal(2, h.Store.Current.Entries.Count);
        h.Clock.Advance(30);
        Assert.Equal(3, h.Count(Streams));

        // The minute is over. Live may have been turned off since, so the settings are asked first.
        h.StreamsStatus = HttpStatusCode.OK;
        h.LiveEnabled = false;
        h.Clock.Advance(30);
        await h.Until(() => !h.Store.Current.On && h.Clock.Pending == 1);
        Assert.Equal((2, 3), (h.Count(Settings), h.Count(Streams)));
        Assert.True(h.Store.Current is { Failed: false, Entries.Count: 0 });
    }

    [Fact]
    public async Task ServerBuiltWithoutLiveChannelsIsNoErrorAndIsNotAskedAgain()
    {
        using var h = new Harness { StreamsStatus = HttpStatusCode.NotImplemented };
        using var reads = h.Store.AcquireReads();
        await h.Until(() => !h.Store.Current.Pending);
        await h.Store.RefreshAsync();
        h.Clock.Advance(600);
        Assert.Equal(1, h.Count(Streams));
        Assert.True(h.Store.Current is { Failed: false, Complete: true, Entries.Count: 0 });
    }

    [Fact]
    public async Task UnreadableSettingsAreAFailureThatRetryMends()
    {
        using var h = new Harness { SettingsStatus = HttpStatusCode.InternalServerError };
        using var reads = h.Store.AcquireReads();
        await h.Until(() => h.Store.Current.Failed && h.Clock.Pending == 1);
        Assert.Equal(0, h.Count(Streams));
        h.SettingsStatus = HttpStatusCode.OK;
        await h.Store.RefreshAsync();
        Assert.True(h.Store.Current is { On: true, Complete: true, Entries.Count: 1 });
    }

    [Fact]
    public async Task LeavingTheSettingsPageAsksForThemAgain()
    {
        using var h = new Harness();
        using var reads = h.Store.AcquireReads();
        await h.Until(() => h.Clock.Pending == 1);
        h.Enabled = false;
        await h.Store.EnsureAsync();
        Assert.True(h.Store.Current.On); // Read a moment ago: not asked for again by a page alone.
        await h.Store.SettingsChangedAsync();
        Assert.True(h.Store.Current is { On: false, Entries.Count: 0 });
        h.Enabled = true;
        await h.Store.SettingsChangedAsync();
        Assert.True(h.Store.Current is { On: true, Entries.Count: 1 });
        h.Clock.Advance(15);
        var before = h.Count(Settings);
        await h.Store.EnsureAsync();
        Assert.Equal(before + 1, h.Count(Settings));
    }

    [Fact]
    public async Task SavedOffSupersedesAnOutstandingStreamsResponse()
    {
        using var h = new Harness();
        using var owner = h.Authority.Capture();
        using var reads = h.Store.AcquireReads();
        await h.Until(() => h.Clock.Pending == 1);
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var respond = h.Kit.Http.Respond;
        h.Kit.Http.Respond = async (request, ct) =>
        {
            if (request.RequestUri!.AbsolutePath == Streams)
            {
                started.TrySetResult(ct);
                await release.Task;
            }
            return await respond(request, ct);
        };
        var refresh = h.Store.RefreshAsync();
        var token = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        h.LiveEnabled = false;
        h.Store.SettingsAdopted(owner, false);
        release.SetResult();
        await refresh;
        Assert.True(token.IsCancellationRequested);
        Assert.True(h.Store.Current is { On: false, Entries.Count: 0 });
        h.Clock.Advance(60);
        await h.Until(() => h.Count(Settings) == 2 && h.Clock.Pending == 1);
        Assert.Equal(2, h.Count(Streams));
    }

    [Fact]
    public async Task AnotherAuthorityStartsFromNothing()
    {
        using var h = new Harness();
        using var reads = h.Store.AcquireReads();
        await h.Until(() => h.Store.Current.Entries.Count == 1);
        h.Kit.SetRole("user");
        Assert.True(h.Store.Current is { On: false, Pending: false, Entries.Count: 0 });
        Assert.Equal(0, h.Clock.Pending);
        var asked = h.Kit.Http.Requests.Count;
        h.Clock.Advance(600);
        Assert.Equal(asked, h.Kit.Http.Requests.Count);
        h.Kit.SetRole("admin");
        await h.Until(() => h.Store.Current.Entries.Count == 1);
        Assert.Equal(h.Authority.Epoch, h.Store.Current.Epoch);
    }

    [Fact]
    public async Task AnEntryJoinsTheViewerTheStreamAndTheAccount()
    {
        using var h = new Harness();
        h.Body = """
            {"ingests":[{"id":"i1","playback":{"method":"direct_stream","source":{"interlaced":false},"video":{"action":"copy"},"audio":{"action":"transcode"},"reasons":[{"code":"audio_codec","value":"ac3"}],"health":{"epochs":1,"redials":0}}},{"id":"i2"}],
             "viewers":[
              {"session_id":"a","user_id":"7","channel_name":"News","channel_number":"4.1","ingest_id":"i1","state":"ready","paused":false,"started_at":"2026-12-26T11:00:00.000Z","watched_seconds":60},
              {"session_id":"b","user_id":"8","ingest_id":"i2","state":"starting","paused":false,"started_at":"2026-12-26T11:00:00.000Z","watched_seconds":0},
              {"session_id":"gone","user_id":"7","channel_name":"News","state":"ended","paused":false,"started_at":"2026-12-26T11:00:00.000Z","watched_seconds":60}]}
            """;
        using var reads = h.Store.AcquireReads();
        await h.Until(() => h.Clock.Pending == 1);
        var entries = h.Store.Current.Entries;
        Assert.Equal([("a", "4.1 News", "robin", "direct_stream"), ("b", "Deleted channel", "Unknown viewer", "unknown")],
            entries.Select(entry => (entry.SessionId, entry.Channel, entry.UserName, entry.Method)));
        Assert.Equal("audio_codec", Assert.Single(entries[0].Playback!.Reasons!).Code);
        Assert.Null(entries[1].Playback);
        Assert.Equal(h.Clock.UtcNow, entries[0].ReadAt);

        // An account without a name is looked for again, but not with every read.
        h.Clock.Advance(30);
        await h.Until(() => h.Count(Streams) == 2 && h.Clock.Pending == 1);
        Assert.Equal(1, h.Count(Users));
        h.Clock.Advance(30);
        await h.Until(() => h.Count(Users) == 2);
    }

    [Fact]
    public async Task ViewersAreShownWhenTheirNamesCannotBeRead()
    {
        using var h = new Harness { UsersStatus = HttpStatusCode.InternalServerError };
        using var reads = h.Store.AcquireReads();
        await h.Until(() => h.Store.Current.Entries.Count == 1);
        Assert.True(h.Store.Current.Complete);
        Assert.Equal("Unknown viewer", h.Store.Current.Entries[0].UserName);
    }
}
