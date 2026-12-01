using System.Net;
using SiloPlayer.Core.Api;
using SiloPlayer.ViewModels;

namespace SiloPlayer.Tests;

public sealed class SearchProgressionTests
{
    [Fact]
    public async Task DuplicateSearchKeepsCatalogWindowAndLoadMoreState()
    {
        using var wire = new Wire();
        var vm = wire.ViewModel(); vm.Query = "fixture"; vm.MediaScope = "audiobook"; vm.MediaType = "audiobook";
        await vm.SearchCommand.ExecuteAsync(null);
        await vm.SearchCommand.ExecuteAsync(null);
        await vm.LoadMoreAsync();
        Assert.Equal(new[] { "first", "second" }, vm.Results.Select(r => r.ContentId));
        Assert.Equal(2, wire.Paths.Count(p => p.StartsWith("/api/v2/catalog?")));
        Assert.Contains(wire.Paths, p => p.Contains("seek=1") && p.Contains("cursor=window"));
    }

    [Fact]
    public async Task SlowPeopleArriveIndependentlyWithoutHoldingPrimarySearch()
    {
        using var wire = new Wire { DelayPeople = true };
        var vm = wire.ViewModel(); vm.Query = "fixture"; vm.MediaScope = "audiobook";
        await vm.SearchCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Single(vm.Results); Assert.False(vm.IsLoading); Assert.Empty(vm.PeopleResults);
        wire.People.SetResult(new(HttpStatusCode.OK) { Content = new StringContent("{\"items\":[{\"id\":\"person:one\",\"name\":\"Fixture Person\"}]}") });
        await Until(() => vm.PeopleResults.Count == 1);
        Assert.Equal("person:one", vm.PeopleResults[0].Id);
    }

    [Fact]
    public async Task PeopleReadCancelledByLeavingIsReadAgainWhenTheRetainedSearchResumes()
    {
        using var wire = new Wire { DelayPeople = true };
        var vm = wire.ViewModel(); vm.Query = "fixture"; vm.MediaScope = "audiobook";
        await vm.SearchCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(vm.IsPeopleSearching);
        vm.CancelPendingSearch(); // leaving the page
        wire.DelayPeople = false;
        vm.BeginSearchVisit();
        await vm.ResumeRetainedSearchAsync();
        await Until(() => !vm.IsPeopleSearching);
        Assert.Single(vm.Results);
        Assert.Single(wire.Paths.Where(p => p.StartsWith("/api/v2/catalog?")));
    }

    [Fact]
    public async Task AdvancedGroupsKeepTheirBooleanStructureAcrossCatalogPages()
    {
        using var wire = new Wire(); var vm = wire.ViewModel(); vm.Query = "fixture"; vm.MediaScope = "audiobook";
        vm.AdvancedQuery.Match = "any";
        vm.AdvancedQuery.Groups.Add(new() { Match = "all", Rules = [new() { Field = "year", Op = "between", Value = new[] { 2020, 2026 } }, new() { Field = "hdr", Op = "is", Value = false }] });
        vm.AdvancedQuery.Groups.Add(new() { Match = "any", Rules = [new() { Field = "original_language", Op = "in", Value = new[] { "en", "de" } }] });
        await vm.SearchCommand.ExecuteAsync(null); await vm.LoadMoreAsync();
        var pages = wire.Paths.Where(p => p.StartsWith("/api/v2/catalog?")).ToList();
        Assert.Equal(2, pages.Count);
        foreach (var page in pages)
        {
            var decoded = Uri.UnescapeDataString(page); Assert.Contains("&match=any", decoded);
            Assert.Contains("\"match\":\"all\"", decoded); Assert.Contains("\"value\":[2020,2026]", decoded); Assert.Contains("\"value\":false", decoded);
        }
        vm.AdvancedQuery.Groups[0].Rules[0].Value = new[] { 2010, 2019 };
        await vm.SearchCommand.ExecuteAsync(null); Assert.Equal(3, wire.Paths.Count(p => p.StartsWith("/api/v2/catalog?")));
    }

    [Fact]
    public async Task PeopleSearchRequiresViewerScopeCapabilityAndUsesSelectedScope()
    {
        using var wire = new Wire(); var vm = wire.ViewModel(); vm.Query = "fixture"; vm.MediaScope = "audiobook";
        await vm.SearchCommand.ExecuteAsync(null); await Until(() => wire.Paths.Any(p => p.Contains("media_scope=audiobook")));
        wire.PeopleScoped = false; wire.Paths.Clear(); vm.Query = "different"; await vm.SearchCommand.ExecuteAsync(null);
        await Task.Delay(20);
        Assert.DoesNotContain(wire.Paths, p => p.StartsWith("/api/v2/catalog/people"));
    }

    [Fact]
    public async Task RequestPagesRespectScopeAndDoNotReplaceOrRefetchCatalogResults()
    {
        using var wire = new Wire();
        var vm = wire.ViewModel(); vm.Query = "fixture"; vm.MediaType = "movie";
        await vm.SearchCommand.ExecuteAsync(null);
        await Until(() => vm.OutsideLibraryResults.Count > 0);
        await vm.SetOutsidePageAsync(2);
        Assert.Single(vm.Results); Assert.Equal("first", vm.Results[0].ContentId);
        Assert.Equal(2, vm.OutsidePage);
        Assert.Contains(wire.Paths, p => p.Contains("media_type=movie") && p.Contains("page=2"));
        Assert.Single(wire.Paths.Where(p => p.StartsWith("/api/v2/catalog?")));
    }

    [Fact]
    public async Task LiveTypingReadsPeopleAndDiscoveryOnlyForTheSettledQuery()
    {
        using var wire = new Wire();
        // Advance virtual time explicitly so a delayed test continuation cannot settle a prefix.
        var clock = new TypingClock();
        var delays = new List<(Task Delay, CancellationToken Token)>();
        var vm = wire.ViewModel((duration, token) =>
        {
            var delay = Task.Delay(duration, clock, token);
            delays.Add((delay, token));
            return delay;
        });
        bool People(string path) => path.StartsWith("/api/v2/catalog/people?", StringComparison.Ordinal);
        bool Discovery(string path) => path.StartsWith("/api/v2/requests/search?", StringComparison.Ordinal);
        try
        {
            for (var i = 1; i <= 9; i++)
            {
                vm.Query = "stargazer"[..i];
                await vm.SearchCommand.ExecuteAsync(true);
                Assert.Equal(i, delays.Count);
                Assert.Equal(i, wire.Paths.Count(p => p.StartsWith("/api/v2/catalog?")));
                Assert.DoesNotContain(wire.Paths, p => People(p) || Discovery(p));
                if (i < 9) clock.Advance(150);
            }

            Assert.All(delays.Take(8), delay => Assert.True(delay.Token.IsCancellationRequested));
            Assert.False(delays[^1].Token.IsCancellationRequested);
            clock.Advance(199);
            Assert.False(delays[^1].Delay.IsCompleted);
            Assert.DoesNotContain(wire.Paths, p => People(p) || Discovery(p));
            clock.Advance(1);
            await Until(() => !vm.IsPeopleSearching && vm.OutsideSettled);

            Assert.Equal(9, wire.Paths.Count(p => p.StartsWith("/api/v2/catalog?")));
            var people = Assert.Single(wire.Paths.Where(People));
            var discovery = Assert.Single(wire.Paths.Where(Discovery));
            Assert.Contains("q=stargazer", people.Split('?', 2)[1].Split('&'));
            Assert.Contains("q=stargazer", discovery.Split('?', 2)[1].Split('&'));
        }
        finally { vm.CancelPendingSearch(); }
    }

    private static async Task Until(Func<bool> condition)
    { var deadline = DateTime.UtcNow.AddSeconds(10); while (!condition()) { if (DateTime.UtcNow > deadline) throw new TimeoutException(); await Task.Delay(10); } }

    private sealed class TypingClock : TimeProvider
    {
        private long _nowMs;
        private readonly List<Timer> _timers = [];

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Assert.Equal(TimeSpan.FromMilliseconds(200), dueTime);
            Assert.Equal(Timeout.InfiniteTimeSpan, period);
            var timer = new Timer(_nowMs + (long)dueTime.TotalMilliseconds, callback, state);
            _timers.Add(timer);
            return timer;
        }

        internal void Advance(int milliseconds)
        {
            _nowMs += milliseconds;
            foreach (var timer in _timers.Where(timer => timer.DueMs <= _nowMs).ToArray())
            {
                _timers.Remove(timer);
                timer.Fire();
            }
        }

        private sealed class Timer(long dueMs, TimerCallback callback, object? state) : ITimer
        {
            private TimerCallback? _callback = callback;
            internal long DueMs { get; } = dueMs;
            internal void Fire() => Interlocked.Exchange(ref _callback, null)?.Invoke(state);
            public void Dispose() => Interlocked.Exchange(ref _callback, null);
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
        }
    }

    private sealed class RequestLog : IEnumerable<string>
    {
        private readonly List<string> _paths = [];
        public void Add(string path) { lock (_paths) _paths.Add(path); }
        public void Clear() { lock (_paths) _paths.Clear(); }
        public IEnumerator<string> GetEnumerator() { lock (_paths) return _paths.ToList().GetEnumerator(); }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class Wire : HttpMessageHandler
    {
        // The view model issues catalog, capability and people requests
        // concurrently; an unsynchronized List can corrupt or throw inside the
        // handler and fault the people request under full-suite load.
        public readonly RequestLog Paths = new();
        public bool DelayPeople;
        public bool PeopleScoped = true;
        public TaskCompletionSource<HttpResponseMessage> People = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public SearchViewModel ViewModel(Func<TimeSpan, CancellationToken, Task>? delayCompanionSearch = null)
        {
            var client = new SiloApiClient(new HttpClient(this)); client.SetBaseUrl("https://search-fixture.invalid");
            return new(new CatalogApi(client), new PeopleApi(client), new RequestsApi(client), new SettingsApi(client),
                detailPrefetchCache: null, delayCompanionSearch: delayCompanionSearch ?? Task.Delay);
        }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.PathAndQuery; Paths.Add(path);
            if (path.StartsWith("/api/v2/catalog/people") && DelayPeople) return People.Task;
            var json = path.StartsWith("/api/v2/catalog?") ? path.Contains("seek=1")
                ? "{\"items\":[{\"content_id\":\"second\"}],\"page\":{\"has_more\":false}}"
                : "{\"items\":[{\"content_id\":\"first\"}],\"window_cursor\":\"window\",\"page\":{\"has_more\":true}}"
                : path.StartsWith("/api/v2/catalog/search/capabilities") ? $"{{\"people_media_scope\":{PeopleScoped.ToString().ToLowerInvariant()}}}"
                : path.StartsWith("/api/v2/requests/status") ? "{\"requests_enabled\":true}"
                : path.StartsWith("/api/v2/requests/search") ? "{\"page\":2,\"total_pages\":3,\"total_results\":42,\"results\":[{\"media_type\":\"movie\",\"tmdb_id\":42,\"availability\":\"missing\"}]}"
                : "{\"items\":[]}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
        }
    }
}
