using System.Collections.Concurrent;
using System.Net;
using System.Text.Json.Nodes;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Tests;

/// <summary>Runs a test on one thread of its own, as a page runs its model: every answer comes back to it.</summary>
internal sealed class AdminTvSourcesPump : SynchronizationContext
{
    private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = new();

    public override void Post(SendOrPostCallback d, object? state) => _queue.Add((d, state));

    public static void Run(Func<Task> test)
    {
        var before = Current;
        var pump = new AdminTvSourcesPump();
        SetSynchronizationContext(pump);
        try
        {
            var run = test();
            while (!run.IsCompleted)
            {
                if (!pump._queue.TryTake(out var work, TimeSpan.FromSeconds(30))) throw new TimeoutException("The test did not go on.");
                work.Callback(work.State);
            }
            run.GetAwaiter().GetResult();
        }
        finally { SetSynchronizationContext(before); }
    }

    public static async Task UntilAsync(Func<bool> condition, string what)
    {
        for (var i = 0; i < 2000; i++)
        {
            if (condition()) return;
            await Task.Delay(2);
        }
        Assert.Fail("Waited too long for " + what);
    }

    /// <summary>Lets everything that can go on do so, to show that nothing more happens.</summary>
    public static async Task RestAsync()
    {
        for (var i = 0; i < 12; i++) await Task.Delay(2);
    }
}

/// <summary>A request of these pages: "PATCH /sources/s1", with what follows the question mark apart.</summary>
internal sealed record AdminTvSourcesCall(string Op, string Query, JsonObject? Body, string? IfMatch);

/// <summary>The administrator's source routes over a few made-up sources. A test answers a route its own way with <see cref="On"/>.</summary>
internal sealed class AdminTvSourcesServer
{
    private const string Root = "/api/v2/admin/tv";
    private readonly ConcurrentQueue<AdminTvSourcesCall> _calls = new();

    public JsonObject Settings { get; set; } = Parse("""{"enabled":true,"live_enabled":true,"import_dir":"/srv/tv","scratch_max_bytes":0,"timeshift_window_seconds":0}""");
    public List<JsonObject> Sources { get; set; } = [];
    public List<JsonObject> Guides { get; set; } = [];
    public JsonObject Streams { get; set; } = Parse("""{"ingests":[],"resting":[],"viewers":[],"first_to_stop":[],"scratch_bytes":0,"scratch_budget_bytes":0}""");
    public JsonObject Reach { get; set; } = Parse("""{"mode":"everyone","channels":3,"items":[],"page":{"has_more":false},"target":{"kind":"source","source_id":"s1"}}""");
    public ConcurrentDictionary<string, Func<AdminTvSourcesCall, Task<HttpResponseMessage>>> Routes { get; } = new();

    public IReadOnlyList<AdminTvSourcesCall> Calls(string op) => [.. _calls.Where(call => call.Op == op)];
    public IReadOnlyList<AdminTvSourcesCall> Writes => [.. _calls.Where(call => !call.Op.StartsWith("GET ", StringComparison.Ordinal))];

    public void On(string op, Func<AdminTvSourcesCall, HttpResponseMessage> answer) => Routes[op] = call => Task.FromResult(answer(call));
    public void On(string op, JsonObject answer) => On(op, _ => Json(answer));

    /// <summary>Holds a route's answer until the test gives it.</summary>
    public TaskCompletionSource<HttpResponseMessage> Hold(string op)
    {
        var held = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        Routes[op] = _ => held.Task;
        return held;
    }

    public async Task<HttpResponseMessage> RespondAsync(HttpRequestMessage request, CancellationToken ct)
    {
        // As over a network: an answer is never there at once.
        await Task.Yield();
        var path = request.RequestUri!.AbsolutePath;
        if (path.StartsWith(Root, StringComparison.Ordinal)) path = path[Root.Length..];
        var text = request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct);
        var call = new AdminTvSourcesCall(request.Method + " " + path, request.RequestUri.Query.TrimStart('?'), text.Length == 0 ? null : (JsonObject)JsonNode.Parse(text)!,
            request.Headers.TryGetValues("If-Match", out var values) ? values.Single() : null);
        _calls.Enqueue(call);
        return Routes.TryGetValue(call.Op, out var answer) ? await answer(call).WaitAsync(ct) : Answer(call);
    }

    private HttpResponseMessage Answer(AdminTvSourcesCall call)
    {
        var parts = call.Op.Split(' ', 2);
        var path = parts[1].Split('/', StringSplitOptions.RemoveEmptyEntries);
        return (parts[0], path) switch
        {
            ("GET", ["settings"]) => Json(Settings),
            ("GET", ["sources"]) => Items(Sources),
            ("GET", ["guide-sources"]) => Items(Guides),
            ("GET", ["sources", var id]) when Find(Sources, id) is { } source => Json(source),
            ("GET", ["guide-sources", var id]) when Find(Guides, id) is { } guide => Json(guide),
            ("GET", ["streams"]) => Json(Streams),
            ("GET", ["access", "reach"]) => Json(Reach),
            ("GET", ["api", "v2", "admin", "users"]) => Items([Parse("""{"id":"7","username":"ana"}"""), Parse("""{"id":"8","username":"ben"}""")]),
            ("GET", ["channels"]) => Json(Parse("""{"items":[],"page":{"has_more":false},"counts":{"matching":0,"total":0,"enabled":0,"available":0}}""")),
            ("GET", ["guide-sources", _, "channels"]) or ("GET", ["sources", _, "groups"]) => Items([]),
            ("POST", [_, "lookup"]) => Json(new()),
            _ => Problem(404, "not_found", "No such thing."),
        };
    }

    private static JsonObject? Find(List<JsonObject> rows, string id) => rows.FirstOrDefault(row => row["id"]!.GetValue<string>() == id);

    public static JsonObject Parse(string json) => (JsonObject)JsonNode.Parse(json)!;
    public static HttpResponseMessage Json(JsonObject json, int status = 200) => AdminMonitorKit.Json(json.ToJsonString(), (HttpStatusCode)status);
    public static HttpResponseMessage Items(IEnumerable<JsonObject> items, string? next = null)
    {
        var array = new JsonArray();
        foreach (var item in items) array.Add((JsonNode)item.DeepClone());
        var page = new JsonObject { ["has_more"] = next != null };
        if (next != null) page["next_cursor"] = next;
        return Json(new() { ["items"] = array, ["page"] = page });
    }

    public static HttpResponseMessage Problem(int status, string type, string detail, string? location = null, string? fieldDetail = null)
    {
        var problem = new JsonObject { ["type"] = "https://silo.test/docs/api/v2/problems/" + type, ["title"] = type, ["status"] = status, ["detail"] = detail };
        if (location != null) problem["errors"] = new JsonArray(new JsonObject { ["code"] = "invalid", ["location"] = location, ["detail"] = fieldDetail ?? "" });
        return Json(problem, status);
    }

    /// <summary>A playlist with six channels, all listed and two of them enabled, that is on. A null takes a member away.</summary>
    public static JsonObject Source(string id = "s1", params (string Name, JsonNode? Value)[] over) => With(Parse($$"""
        {"id":"{{id}}","etag":"\"{{id}}-1\"","name":"Harbour list","kind":"playlist","enabled":true,"config_present":true,"address_origin":"https://example.test",
         "stream_limit":2,"refresh_interval_seconds":3600,"number_mode":"source","number_start":1,"new_channels":"off","followed_groups":[],
         "remove_unlisted_after_days":7,"changes_heavily":false,"infer_program_kinds":true,"status":"ok","channel_count":6,"present_count":6,"enabled_count":2,
         "present_enabled_count":2,"mapped_count":4,"unmapped_count":2,"removal_due_count":0,"removal_stalled":false,
         "last_refresh_at":"2026-11-14T10:00:00.000Z","last_success_at":"2026-11-14T10:00:00.000Z","created_at":"2026-11-01T10:00:00.000Z","updated_at":"2026-11-14T10:00:00.000Z"}
        """), over);

    public static JsonObject Guide(string id = "g1", params (string Name, JsonNode? Value)[] over) => With(Parse($$"""
        {"id":"{{id}}","etag":"\"{{id}}-1\"","name":"Harbour guide","enabled":true,"config_present":true,"address_origin":"https://guide.test",
         "refresh_interval_seconds":43200,"status":"ok","channel_count":40,"program_count":1200,
         "last_refresh_at":"2026-11-14T10:00:00.000Z","last_success_at":"2026-11-14T10:00:00.000Z","created_at":"2026-11-01T10:00:00.000Z","updated_at":"2026-11-14T10:00:00.000Z"}
        """), over);

    public static JsonObject With(JsonObject json, params (string Name, JsonNode? Value)[] over)
    {
        foreach (var (name, value) in over)
            if (value == null) json.Remove(name);
            else json[name] = value;
        return json;
    }

    public static AdminTvSourceRecord Record(params (string Name, JsonNode? Value)[] over) => SiloApiClient.AdminTvSourcesParse<AdminTvSourceRecord>(Source("s1", over));
    public static AdminTvGuideSourceRecord GuideRecord(params (string Name, JsonNode? Value)[] over) => SiloApiClient.AdminTvSourcesParse<AdminTvGuideSourceRecord>(Guide("g1", over));

    public static JsonObject Job(string state, params (string Name, JsonNode? Value)[] over) => With(Parse($$"""
        {"id":"j1","kind":"source_refresh","target_id":"s1","state":"{{state}}","forced":false,"terminal":{{(state is "succeeded" or "failed" ? "true" : "false")}},"created_at":"2026-11-14T12:00:00.000Z"}
        """), over);

    public static JsonObject Group(string name, int channels, int enabled) =>
        new() { ["name"] = name, ["channel_count"] = channels, ["present_count"] = channels, ["enabled_count"] = enabled };

    /// <summary>One stream of the source, with this many people watching it.</summary>
    public static JsonObject Watching(int viewers, string ingest = "in-1", string channel = "ch-1", string source = "s1")
    {
        var watching = new JsonArray();
        for (var i = 0; i < viewers; i++)
            watching.Add((JsonNode)new JsonObject { ["session_id"] = "v" + i, ["ingest_id"] = ingest, ["channel_id"] = channel, ["channel_name"] = "News One", ["user_id"] = i == 0 ? "7" : "8", ["state"] = "ready",
                ["stream_kind"] = "reserved", ["stream_priority"] = 5 });
        return new()
        {
            ["ingests"] = new JsonArray(new JsonObject { ["id"] = ingest, ["channel_id"] = channel, ["source_id"] = source, ["state"] = "ready", ["height"] = 1080, ["interlaced"] = true,
                ["video_codec"] = "mpeg2video", ["audio_codec"] = "ac3", ["stops_first"] = false, ["transcoding"] = true, ["outputs"] = new JsonArray(), ["owner_id"] = "o" }),
            ["viewers"] = watching, ["resting"] = new JsonArray(), ["first_to_stop"] = new JsonArray(), ["scratch_bytes"] = 0, ["scratch_budget_bytes"] = 0,
        };
    }
}

/// <summary>What the pages stand on, over the made-up server and a clock the test moves.</summary>
internal sealed class AdminTvSourcesBench : IDisposable
{
    public AdminMonitorKit Kit { get; } = AdminMonitorKit.Create();
    public AdminTvSourcesServer Server { get; } = new();
    public DashboardManualTime Time { get; } = new();
    public AdminMonitorAuthority Authority { get; }
    public AdminTvSourcesApi Api { get; }
    public AdminTvSourcesStore Store { get; }
    public List<AdminTvSourcesToast> Toasts { get; } = [];
    private readonly List<IDisposable> _pages = [];

    public AdminTvSourcesBench()
    {
        Kit.Http.Respond = Server.RespondAsync;
        Authority = new(Kit.Client, Kit.Auth);
        Api = new(Kit.Client);
        Store = new(Api, Authority, Time);
    }

    private T Keep<T>(T page) where T : AdminTvSourcesModel
    {
        _pages.Add(page);
        page.Toast += Toasts.Add;
        return page;
    }

    public AdminTvSourcesController Page() => Keep(new AdminTvSourcesController(Api, Store, Authority, Time));
    public AdminTvSourceEditor Source() => Keep(new AdminTvSourceEditor(Api, Store, Authority, Time));
    public AdminTvGuideSourceEditor Guide() => Keep(new AdminTvGuideSourceEditor(Api, Store, Authority, Time));

    public async Task<AdminTvSourcesController> OpenAsync(AdminTvSourcesTab tab = AdminTvSourcesTab.Channels)
    {
        var page = Page();
        page.Open(tab);
        await AdminTvSourcesPump.UntilAsync(() => !page.IsOpening, "the lists");
        return page;
    }

    public async Task<AdminTvSourceEditor> OpenSourceAsync(string id = "s1", bool justAdded = false)
    {
        var page = Source();
        page.Open(id, justAdded);
        await AdminTvSourcesPump.UntilAsync(() => page.IsReady, "the source");
        return page;
    }

    public async Task<AdminTvGuideSourceEditor> OpenGuideAsync(string id = "g1", bool justAdded = false)
    {
        var page = Guide();
        page.Open(id, justAdded);
        await AdminTvSourcesPump.UntilAsync(() => page.IsReady, "the guide source");
        return page;
    }

    /// <summary>Moves the clock on until it happens: a wait begins only once what it waits for was asked.</summary>
    public async Task AdvanceUntilAsync(TimeSpan step, Func<bool> condition, string what, int steps = 40)
    {
        for (var i = 0; i < steps && !condition(); i++)
        {
            Time.Advance(step);
            await AdminTvSourcesPump.RestAsync();
        }
        await AdminTvSourcesPump.UntilAsync(condition, what);
    }

    public void Dispose()
    {
        foreach (var page in _pages) page.Dispose();
        Store.Dispose();
        Authority.Dispose();
        Kit.Dispose();
    }
}
