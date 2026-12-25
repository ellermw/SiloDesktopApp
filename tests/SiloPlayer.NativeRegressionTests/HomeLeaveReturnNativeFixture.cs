using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using CommunityToolkit.Mvvm.Messaging;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Services;
using SiloPlayer.Messaging;
using SiloPlayer.ViewModels;

/// <summary>
/// Executes "leave Home while it is loading, then come back" against the real
/// <see cref="HomeViewModel"/> and a fixture server that records every request
/// (path, time, whether the client aborted it before the answer) and can hold
/// chosen responses open. Leaving and arriving make exactly the calls
/// HomePage makes: <c>OnNavigatedFrom</c> calls <c>SetActive(false)</c>; arrival
/// calls <c>SetActive(true)</c> and then runs <c>LoadCommand</c>.
/// </summary>
internal static class HomeLeaveReturnNativeFixture
{
    private const int ItemsPerRow = 6;

    internal static async Task RunAsync()
    {
        var failures = new List<string>();

        async Task Case(string name, int rows, Func<Rig, Task<string>> body)
        {
            using var rig = new Rig(rows);
            try
            {
                var numbers = await body(rig);
                Program.Log($"PASS: home-leave-return {name}: {numbers}");
            }
            catch (Exception ex)
            {
                failures.Add($"{name}: {ex.Message}");
                Program.Log($"FAIL: home-leave-return {name}: {ex.Message}");
                Program.Log(rig.Wire.Table());
            }
        }

        await Case("1 leave during the layout read", 12, LeaveDuringLayoutAsync);
        await Case("2 leave in the middle of the row batch", 14, LeaveInMiddleOfBatchAsync);
        await Case("3 leave a loaded Home and return inside the cache window", 12, ReturnWithinCacheAsync);
        await Case("4 two quick round trips while rows are held", 14, QuickRoundTripsAsync);
        await Case("5 multipart progress waits for the settled whole-item row", 2, MultipartProgressAsync);

        if (failures.Count > 0) throw new InvalidOperationException(string.Join("\n", failures));
    }

    private static async Task<string> MultipartProgressAsync(Rig rig)
    {
        rig.Wire.MultipartRow = true;
        rig.Wire.Position = 120;
        await rig.Arrive().WaitAsync(TimeSpan.FromSeconds(5));
        await Until(rig.AllLoaded, "the Continue Watching row to load", rig.Describe, 10000);
        var rowId = rig.RowIds[0];
        var layoutBatch = typeof(HomeViewModel).GetField("_layoutSectionBatch", BindingFlags.Instance | BindingFlags.NonPublic)!;
        if (layoutBatch.GetValue(rig.Vm) is ValueTuple<int, Task> batch)
            await batch.Item2.WaitAsync(TimeSpan.FromSeconds(5));
        var cacheTimestamp = typeof(HomeViewModel).GetField("_lastLoadedAt", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var refreshInProgress = typeof(HomeViewModel).GetField("_realtimeRefreshInProgress", BindingFlags.Instance | BindingFlags.NonPublic)!;
        DateTime CacheAgeFrom() => (DateTime)cacheTimestamp.GetValue(rig.Vm)!;
        var initialCacheTimestamp = CacheAgeFrom();
        var card = rig.Row(rowId)!.Items[0];
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            rig.Vm.Receive(new PlaybackProgressUpdated(card.ContentId, 30, 100, false)
                { RefreshServerProgress = true, Persisted = settled.Task });
            await Task.Delay(100);
            Require(card.PositionSeconds == 120 && card.DurationSeconds == 200,
                () => "The pending multipart save patched the item card with a file position.");
            rig.Wire.Position = 130;
            settled.SetResult();
            await Until(() => rig.Row(rowId)?.Items[0].PositionSeconds == 130 && !(bool)refreshInProgress.GetValue(rig.Vm)!,
                "the server's whole-item position to appear", rig.Describe, 10000);
            Require(rig.Row(rowId)!.Items[0].DurationSeconds == 200,
                () => "The refreshed item card lost the whole-item duration.");
            Require(CacheAgeFrom() == DateTime.MinValue, () => "An earlier part renewed the full Home cache.");
            rig.Vm.Receive(new PlaybackProgressUpdated(card.ContentId, 100, 100, false)
                { RefreshServerProgress = true, CanCompleteMultipartItem = true });
            await Until(() => CacheAgeFrom() > initialCacheTimestamp, "a final part to renew the full Home cache", rig.Describe);
            return "the whole-item row refreshed after settlement and the Home cache renewed only after a possible completion";
        }
        finally { settled.TrySetResult(); }
    }

    // Case 1: the layout response is held, Home is left, the response is released.
    private static async Task<string> LeaveDuringLayoutAsync(Rig rig)
    {
        var wire = rig.Wire;
        wire.HoldLayout = true;
        var firstVisit = rig.Arrive();
        await Until(() => wire.Count("layout") == 1, "the layout request to reach the server", rig.Describe);
        rig.Leave();
        // Whether the client drops the held read is a fact to report, not assume.
        var layoutAbortedOnLeave = await Observe(() => wire.Requests("layout").All(r => r.Aborted), 1000);
        wire.ReleaseAll();
        await firstVisit.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(1500);

        var itemsWhileAway = wire.Count("items");
        Require(itemsWhileAway == 0, () => $"{itemsWhileAway} section-items request(s) started while Home was away, 1.5 s after the layout was released.");
        Require(string.IsNullOrEmpty(rig.Vm.ErrorMessage), () => $"Leaving during the layout read set the error message '{rig.Vm.ErrorMessage}'.");
        Require(rig.Failed().Count == 0, () => $"Rows marked failed after leaving: {string.Join(",", rig.Failed())}.");
        var mountedWhileAway = rig.Rows().Count;
        var layoutAfterLeave = wire.Count("layout");

        await rig.Arrive().WaitAsync(TimeSpan.FromSeconds(5));
        await Until(rig.AllLoaded, "every row to load after returning", rig.Describe, 10000);
        await Task.Delay(300);
        var layoutTotal = wire.Count("layout");
        var layoutResumed = !layoutAbortedOnLeave && layoutAfterLeave == 1 && mountedWhileAway > 0;
        Require(layoutTotal >= 2 || layoutResumed,
            () => $"Returning neither requested the layout again nor resumed it (layout requests={layoutTotal}, aborted on leave={layoutAbortedOnLeave}, rows mounted while away={mountedWhileAway}).");
        foreach (var id in rig.RowIds)
        {
            var reads = wire.Requests("items").Where(r => r.RowId == id).ToArray();
            Require(reads.Length == 1 && reads[0].Answered, () => $"Row {id} was requested {reads.Length} time(s) ({string.Join("/", reads.Select(r => r.State))}); expected exactly one answered request.");
        }
        Require(string.IsNullOrEmpty(rig.Vm.ErrorMessage) && rig.Failed().Count == 0, () => "An error or failed row appeared after returning. " + rig.Describe());

        return $"layout requests={layoutTotal} (aborted on leave={layoutAbortedOnLeave}, rows mounted while away={mountedWhileAway}), "
            + $"items started while away=0, items requests after return={wire.Count("items")}, rows loaded={rig.Loaded().Count}/{rig.RowIds.Count}";
    }

    // Case 2: hold every row, finish three, leave with five open.
    private static async Task<string> LeaveInMiddleOfBatchAsync(Rig rig)
    {
        var wire = rig.Wire;
        wire.HoldItems = true;
        await rig.Arrive().WaitAsync(TimeSpan.FromSeconds(5));
        await Until(() => wire.OpenItems().Length == 5, "five row requests to be open at once", rig.Describe);
        var firstFive = wire.OpenItems().OrderBy(r => r.Seq).Select(r => r.RowId!).ToArray();
        var startedBeforeRelease = wire.Count("items");

        var finished = firstFive.Take(3).ToArray();
        wire.ReleaseWhere(r => r.Kind == "items" && finished.Contains(r.RowId));
        await Until(() => finished.All(rig.IsLoaded), "the three released rows to show their items", rig.Describe);
        // A finished row frees a slot, so three more rows start and five are open again.
        await Until(() => wire.OpenItems().Length == 5 && wire.Count("items") == 8,
            "five open requests and eight started after three rows finished", () => rig.Describe() + " | " + wire.Counts());
        var openAtLeave = wire.OpenItems();
        var startedAtLeave = wire.Count("items");
        var openIds = openAtLeave.Select(r => r.RowId!).ToArray();
        var before = finished.ToDictionary(id => id, id => rig.Row(id)!);
        var itemsBefore = finished.ToDictionary(id => id, id => rig.Row(id)!.Items.Count);

        rig.Leave();
        await Until(() => openAtLeave.All(r => r.Aborted), "every open request to be aborted by the client",
            () => "open at leave: " + string.Join(", ", openAtLeave.Select(r => $"{r.RowId}={r.State}")), 3000);
        Require(openAtLeave.All(r => !r.Answered), () => "A request that was open at leave was answered instead of aborted.");
        await Task.Delay(1500);
        var startedAfter = wire.Count("items");
        Require(startedAfter == startedAtLeave, () => $"{startedAfter - startedAtLeave} new row request(s) started while Home was away (started at leave {startedAtLeave}, 1.5 s later {startedAfter}).");
        RequireFinishedIntact(rig, finished, before, itemsBefore, "while away");
        var unfinished = rig.RowIds.Except(finished).ToArray();
        var completedWhileAway = unfinished.Where(id => rig.Row(id)?.LoadCompleted == true).ToArray();
        Require(completedWhileAway.Length == 0, () => $"Rows that never finished were marked completed while away: {string.Join(",", completedWhileAway)}.");
        Require(rig.Failed().Count == 0, () => $"Rows marked failed after leaving: {string.Join(",", rig.Failed())}.");
        Require(string.IsNullOrEmpty(rig.Vm.ErrorMessage), () => $"Leaving mid-batch set the error message '{rig.Vm.ErrorMessage}'.");

        wire.HoldItems = false;
        var mark = wire.Total;
        await rig.Arrive().WaitAsync(TimeSpan.FromSeconds(5));
        await Until(rig.AllLoaded, "every row to load after returning", () => rig.Describe() + " | " + wire.Counts(), 10000);
        await Task.Delay(500);
        var after = wire.Since(mark);
        var itemsAfter = after.Where(r => r.Kind == "items").ToArray();
        var requestedIds = itemsAfter.Select(r => r.RowId!).OrderBy(x => x).ToArray();
        Require(requestedIds.SequenceEqual(unfinished.OrderBy(x => x)),
            () => $"Return requested rows [{string.Join(",", requestedIds)}] but exactly the unfinished rows [{string.Join(",", unfinished)}] were expected.");
        foreach (var id in unfinished)
            Require(itemsAfter.Count(r => r.RowId == id) == 1, () => $"Row {id} was requested {itemsAfter.Count(r => r.RowId == id)} times after returning.");
        Require(!itemsAfter.Any(r => finished.Contains(r.RowId)), () => "A row that had already finished was requested again.");
        RequireFinishedIntact(rig, finished, before, itemsBefore, "after returning");
        Require(rig.Failed().Count == 0 && string.IsNullOrEmpty(rig.Vm.ErrorMessage), () => "An error or failed row appeared after returning. " + rig.Describe());

        return $"before leaving: started={startedAtLeave} ({startedBeforeRelease} before the release), finished rows={finished.Length}, open={openAtLeave.Length} [{string.Join(",", openIds)}]; "
            + $"after leaving: aborted={openAtLeave.Count(r => r.Aborted)}/{openAtLeave.Length}, new row requests in 1.5 s=0; "
            + $"after return: items requests={itemsAfter.Length} for {unfinished.Length} unfinished rows (finished rows requested={itemsAfter.Count(r => finished.Contains(r.RowId))}), "
            + $"layout requests on return={after.Count(r => r.Kind == "layout")}, other={after.Count(r => r.Kind == "other")}, rows loaded={rig.Loaded().Count}/{rig.RowIds.Count}, finished rows are the same instances";
    }

    // Case 3: a fully loaded Home, left and re-entered inside the five-minute cache window.
    private static async Task<string> ReturnWithinCacheAsync(Rig rig)
    {
        var wire = rig.Wire;
        await rig.Arrive().WaitAsync(TimeSpan.FromSeconds(5));
        await Until(rig.AllLoaded, "every row to load on the first visit", rig.Describe, 10000);
        await Task.Delay(500);
        var firstVisitRequests = wire.Total;
        var rows = rig.Rows().ToDictionary(r => r.Id, r => r);
        var firstItems = rows.ToDictionary(p => p.Key, p => p.Value.Items.FirstOrDefault());
        var counts = rows.ToDictionary(p => p.Key, p => p.Value.Items.Count);

        rig.Leave();
        await Task.Delay(200);
        await rig.Arrive().WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(1000);
        var onReturn = wire.Total - firstVisitRequests;
        Require(onReturn == 0, () => $"Returning inside the cache window made {onReturn} request(s): " + string.Join("; ", wire.Since(firstVisitRequests).Select(r => r.Describe())));
        Require(rig.Rows().Count == rows.Count && rig.Rows().All(r => rows.TryGetValue(r.Id, out var kept) && ReferenceEquals(kept, r)),
            () => "A row object was replaced by returning inside the cache window.");
        Require(rig.Rows().All(r => r.Items.Count == counts[r.Id] && ReferenceEquals(r.Items.FirstOrDefault(), firstItems[r.Id]) && r.LoadCompleted && !r.LoadFailed),
            () => "A row's items changed by returning inside the cache window.");
        return $"first visit requests={firstVisitRequests} (layout={wire.Count("layout")}, items={wire.Count("items")}), requests on return={onReturn}, rows unchanged={rows.Count}/{rows.Count} (same instances and items)";
    }

    // Case 4: two round trips inside a second while rows are held, then everything is released.
    private static async Task<string> QuickRoundTripsAsync(Rig rig)
    {
        var wire = rig.Wire;
        wire.HoldItems = true;
        await rig.Arrive().WaitAsync(TimeSpan.FromSeconds(5));
        await Until(() => wire.OpenItems().Length == 5, "five row requests to be open at once", rig.Describe);
        var startedBefore = wire.Count("items");

        var clock = Stopwatch.StartNew();
        rig.Leave();
        await rig.Arrive().WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(100);
        rig.Leave();
        await rig.Arrive().WaitAsync(TimeSpan.FromSeconds(5));
        var elapsed = clock.ElapsedMilliseconds;
        Require(elapsed < 1000, () => $"The two round trips took {elapsed} ms, not inside one second.");

        wire.ReleaseAll();
        await Until(rig.AllLoaded, "every row to load after the release", () => rig.Describe() + " | " + wire.Counts(), 10000);
        await Task.Delay(700);

        var ids = rig.Rows().Select(r => r.Id).ToArray();
        Require(ids.Length == rig.RowIds.Count && ids.Distinct().Count() == ids.Length && ids.OrderBy(x => x).SequenceEqual(rig.RowIds),
            () => $"Rows duplicated or missing: {ids.Length} mounted, {ids.Distinct().Count()} distinct, expected {rig.RowIds.Count}.");
        Require(rig.Rows().All(r => r.LoadCompleted && !r.LoadFailed && r.Items.Count == ItemsPerRow), () => "A row is stuck loading or empty. " + rig.Describe());
        Require(string.IsNullOrEmpty(rig.Vm.ErrorMessage), () => $"The error message '{rig.Vm.ErrorMessage}' is set.");
        var stillOpen = wire.Requests().Where(r => r.IsOpen).ToArray();
        Require(stillOpen.Length == 0, () => $"{stillOpen.Length} request(s) are still open: {string.Join("; ", stillOpen.Select(r => r.Describe()))}");
        foreach (var id in rig.RowIds)
        {
            var answered = wire.Requests("items").Count(r => r.RowId == id && r.Answered);
            Require(answered == 1, () => $"Row {id} was answered {answered} times; expected exactly once.");
        }
        var items = wire.Requests("items");
        return $"items requests started={items.Length} (open before the trips: {startedBefore} started), aborted={items.Count(r => r.Aborted)}, answered={items.Count(r => r.Answered)}, "
            + $"still open={stillOpen.Length}, layout requests={wire.Count("layout")}, trips took {elapsed} ms, rows loaded={rig.Loaded().Count}/{rig.RowIds.Count} each answered once";
    }

    private static void RequireFinishedIntact(Rig rig, string[] finished, Dictionary<string, HomeSectionWithItems> before, Dictionary<string, int> itemsBefore, string when)
    {
        foreach (var id in finished)
        {
            var now = rig.Row(id);
            Require(now != null && ReferenceEquals(now, before[id]), () => $"Finished row {id} is not the same object {when}.");
            Require(now!.LoadCompleted && !now.LoadFailed && now.Items.Count == itemsBefore[id] && now.Items.Count == ItemsPerRow,
                () => $"Finished row {id} lost its items {when} (items {now.Items.Count}, completed {now.LoadCompleted}, failed {now.LoadFailed}).");
        }
    }

    private static void Require(bool condition, Func<string> message)
    {
        if (!condition) throw new InvalidOperationException(message());
    }

    private static async Task Until(Func<bool> condition, string what, Func<string>? state = null, int timeoutMs = 8000)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.ElapsedMilliseconds > timeoutMs)
                throw new TimeoutException($"Timed out after {timeoutMs} ms waiting for {what}." + (state == null ? "" : " State: " + state()));
            await Task.Delay(15);
        }
    }

    private static async Task<bool> Observe(Func<bool> condition, int timeoutMs)
    {
        var clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < timeoutMs)
        {
            if (condition()) return true;
            await Task.Delay(15);
        }
        return condition();
    }

    private sealed class Rig : IDisposable
    {
        public readonly Wire Wire;
        public readonly HomeViewModel Vm;
        public readonly IReadOnlyList<string> RowIds;
        private readonly HttpClient _http;
        private readonly AuthService _auth;

        public Rig(int rows)
        {
            RowIds = Enumerable.Range(1, rows).Select(i => $"row{i:00}").ToArray();
            Wire = new Wire(RowIds);
            _http = new HttpClient(Wire);
            var client = new SiloApiClient(_http);
            client.SetBaseUrl("https://home-leave-return.invalid");
            _auth = new AuthService(client, new AuthApi(client));
            _auth.SelectProfile("alpha");
            Vm = new HomeViewModel(new HomeApi(client), _auth);
        }

        /// <summary>What HomePage does on arrival: SetActive(true), then the load command.</summary>
        public Task Arrive()
        {
            Vm.SetActive(true);
            return Vm.LoadCommand.ExecuteAsync(null);
        }

        /// <summary>What HomePage.OnNavigatedFrom does to the view model.</summary>
        public void Leave() => Vm.SetActive(false);

        public List<HomeSectionWithItems> Rows() => Vm.FeaturedSections.Concat(Vm.Sections).ToList();
        public HomeSectionWithItems? Row(string id) => Rows().FirstOrDefault(r => r.Id == id);
        public bool IsLoaded(string id) => Row(id) is { LoadCompleted: true, LoadFailed: false } row && row.Items.Count == ItemsPerRow;
        public List<string> Loaded() => RowIds.Where(IsLoaded).ToList();
        public List<string> Failed() => Rows().Where(r => r.LoadFailed).Select(r => r.Id).ToList();
        public bool AllLoaded() => Rows().Count == RowIds.Count && RowIds.All(IsLoaded);

        public string Describe()
        {
            var pending = RowIds.Where(id => !IsLoaded(id)).ToArray();
            return $"rows mounted={Rows().Count}/{RowIds.Count}, loaded={RowIds.Count - pending.Length}, not loaded=[{string.Join(",", pending)}], "
                + $"failed=[{string.Join(",", Failed())}], error='{Vm.ErrorMessage}', open items={Wire.OpenItems().Length}, items started={Wire.Count("items")}, layout={Wire.Count("layout")}";
        }

        public void Dispose()
        {
            Wire.ReleaseAll();
            Vm.SetActive(false);
            WeakReferenceMessenger.Default.UnregisterAll(Vm);
            _auth.Dispose();
            _http.Dispose();
        }
    }

    private sealed class Req
    {
        public int Seq;
        public string Kind = "";
        public string Path = "";
        public string? RowId;
        public long StartMs;
        public long EndMs = -1;
        public volatile bool Aborted;
        public volatile bool Answered;
        public bool Held;
        public readonly TaskCompletionSource Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool IsOpen => !Aborted && !Answered;
        public string State => Aborted ? "aborted" : Answered ? "answered" : "open";
        public string Describe() => $"#{Seq} {Kind}{(RowId == null ? "" : " " + RowId)} +{StartMs}ms {State}";
    }

    private sealed class Wire : HttpMessageHandler
    {
        private readonly IReadOnlyList<string> _rowIds;
        private readonly object _gate = new();
        private readonly List<Req> _log = [];
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        public volatile bool HoldLayout, HoldItems;
        public bool MultipartRow;
        public volatile int Position;

        public Wire(IReadOnlyList<string> rowIds) => _rowIds = rowIds;

        private string SectionType(string? id) => !MultipartRow ? "recently_added"
            : id == _rowIds[0] ? "continue_watching" : "ratings";

        public Req[] Requests() { lock (_gate) return _log.ToArray(); }
        public Req[] Requests(string kind) => Requests().Where(r => r.Kind == kind).ToArray();
        public Req[] Since(int mark) => Requests().Skip(mark).ToArray();
        public int Total => Requests().Length;
        public int Count(string kind) => Requests(kind).Length;
        public Req[] OpenItems() => Requests("items").Where(r => r.IsOpen).ToArray();
        public string Counts()
        {
            var all = Requests();
            return $"requests={all.Length} layout={all.Count(r => r.Kind == "layout")} items={all.Count(r => r.Kind == "items")} "
                + $"open={all.Count(r => r.IsOpen)} aborted={all.Count(r => r.Aborted)} answered={all.Count(r => r.Answered)}";
        }

        public void ReleaseWhere(Func<Req, bool> match)
        {
            foreach (var request in Requests().Where(r => r.IsOpen && r.Held && match(r))) request.Gate.TrySetResult();
        }

        public void ReleaseAll()
        {
            HoldLayout = false; HoldItems = false;
            ReleaseWhere(_ => true);
        }

        public string Table()
        {
            var text = new StringBuilder("request table (" + Counts() + "):");
            foreach (var request in Requests())
                text.Append($"\n  #{request.Seq,-3} {request.Kind,-6} {request.RowId ?? "-",-6} start +{request.StartMs,5} ms  end {(request.EndMs < 0 ? "   -" : "+" + request.EndMs),-7} {request.State,-8}{(request.Held ? " held" : "")}  {request.Path}");
            return text.ToString();
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            var kind = path.EndsWith("/layout", StringComparison.Ordinal) ? "layout"
                : path.Contains("/home/sections/", StringComparison.Ordinal) && path.EndsWith("/items", StringComparison.Ordinal) ? "items" : "other";
            var entry = new Req { Kind = kind, Path = path + request.RequestUri.Query, StartMs = _clock.ElapsedMilliseconds };
            if (kind == "items") entry.RowId = path.Split('/')[5];
            lock (_gate) { _log.Add(entry); entry.Seq = _log.Count; }
            try
            {
                if (request.Method != HttpMethod.Get) { entry.Answered = true; return new(HttpStatusCode.NoContent); }
                if ((kind == "layout" && HoldLayout) || (kind == "items" && HoldItems))
                {
                    entry.Held = true;
                    await entry.Gate.Task.WaitAsync(ct);
                }
                ct.ThrowIfCancellationRequested();
                HttpResponseMessage response;
                if (kind == "layout")
                    response = Json(JsonSerializer.Serialize(new
                    {
                        sections = _rowIds.Select(id => new { id, title = "Row " + id,
                            section_type = SectionType(id), item_limit = 10 }),
                    }));
                else if (kind == "items")
                    response = Json(JsonSerializer.Serialize(new
                    {
                        id = entry.RowId, title = "Row " + entry.RowId,
                        section_type = SectionType(entry.RowId), item_limit = 10,
                        total_count = ItemsPerRow, has_more = false,
                        items = Enumerable.Range(1, ItemsPerRow).Select(i => new
                        {
                            content_id = $"{entry.RowId}-{i}", title = $"{entry.RowId} card {i}", type = "movie",
                            position_seconds = MultipartRow ? Position : 0, duration_seconds = MultipartRow ? 200 : 0,
                        }),
                    }));
                else response = new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
                entry.Answered = true;
                return response;
            }
            catch (OperationCanceledException)
            {
                entry.Aborted = !entry.Answered;
                throw;
            }
            finally { entry.EndMs = _clock.ElapsedMilliseconds; }
        }

        private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
