using System.Collections.Concurrent;
using System.Net;
using System.Text.Json.Nodes;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Tests;

/// <summary>Runs a test on one thread of its own, as the page runs its controller: every answer comes back to it.</summary>
internal sealed class AdminTvPump : SynchronizationContext
{
    private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = new();

    public override void Post(SendOrPostCallback d, object? state) => _queue.Add((d, state));

    public static void Run(Func<Task> test)
    {
        var before = Current;
        var pump = new AdminTvPump();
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
}

/// <summary>A channel of the made-up lineup, as the server stores it.</summary>
internal sealed class AdminTvRow
{
    public required string Id { get; init; }
    public required string Name { get; set; }
    public string? Number { get; set; }
    public bool Enabled { get; set; } = true;
    public string Etag { get; set; } = "";
    public string? SourceId { get; set; }
    public bool SourceEnabled { get; set; } = true;
    public bool Present { get; set; } = true;
    public bool HasRule { get; set; }
    public List<string> Collections { get; } = [];

    public bool IsShown => Enabled && (SourceId == null || SourceEnabled);

    public JsonObject ToJson()
    {
        var json = new JsonObject
        {
            ["id"] = Id, ["etag"] = Etag, ["name"] = Name, ["mode"] = SourceId == null ? "scheduled" : "live", ["enabled"] = Enabled,
            ["tags"] = new JsonArray(), ["schedule"] = new JsonObject(), ["guide_min_duration_seconds"] = 0,
            ["created_at"] = "2026-12-01T10:00:00.000Z", ["updated_at"] = "2026-12-01T10:00:00.000Z",
            ["collection_ids"] = Strings(Collections),
        };
        if (Number != null) json["number"] = Number;
        if (HasRule) json["schedule_rule"] = new JsonObject { ["ordering"] = "shuffle" };
        if (SourceId != null)
            json["live"] = new JsonObject
            {
                ["source"] = new JsonObject { ["id"] = SourceId, ["name"] = "Made-up list", ["enabled"] = SourceEnabled, ["number_mode"] = "source" },
                ["present"] = Present, ["name_overridden"] = false, ["number_overridden"] = false,
            };
        return json;
    }

    public static JsonArray Strings(IEnumerable<string> values)
    {
        var array = new JsonArray();
        foreach (var value in values) array.Add((JsonNode?)JsonValue.Create(value));
        return array;
    }
}

/// <summary>
/// The administrator's TV routes over a made-up lineup, as the server answers them (WebUI <c>adminChannelServer.test-support.ts</c>): it filters,
/// orders, pages by cursor and counts on every page. A cursor belongs to the filters and the order that made it and is refused with others.
/// </summary>
internal sealed class AdminTvServer
{
    private const string Tv = "/api/v2/admin/tv";
    public List<AdminTvRow> Lineup { get; } = [];
    public List<(string Id, string Name)> Collections { get; set; } = [("3", "Kids")];
    public Dictionary<string, List<string>> CollectionChannels { get; } = new() { ["3"] = [] };
    public ConcurrentQueue<Dictionary<string, List<string>>> Reads { get; } = new();
    public ConcurrentQueue<(string Op, JsonObject? Body)> Writes { get; } = new();
    public ConcurrentQueue<string> IfMatch { get; } = new();
    public bool LiveEnabled { get; set; } = true;
    public bool HasLivePart { get; set; } = true;
    public List<string> Watched { get; set; } = [];
    public Task? HeldStreams { get; set; }
    public Task? HeldChannels { get; set; }
    public JsonArray OnNow { get; set; } = [];
    public bool OnNowMore { get; set; }
    public JsonObject? LastSwitch { get; set; }
    public List<(string Reason, string? Source, int Count)> SwitchFails { get; set; } = [];
    public int DeleteFails { get; set; }
    public string Plan { get; set; } = "p1";
    public JsonArray? Changes { get; set; }
    /// <summary>Answers a request before the server does; null lets the server answer.</summary>
    public Func<string, JsonObject?, HttpResponseMessage?> Intercept { get; set; } = (_, _) => null;

    public Dictionary<string, List<string>> LastRead => Reads.Last();

    /// <summary>120 live channels of one source, every other one off, then 10 virtual ones, the last four with nothing to play.</summary>
    public static AdminTvServer WithLineup()
    {
        var server = new AdminTvServer();
        for (var i = 1; i <= 120; i++)
        {
            var row = new AdminTvRow { Id = $"live-{i}", Name = $"Harbour {i:000}", Number = i.ToString(), Enabled = i % 2 == 0, Etag = $"\"l{i}\"", SourceId = "src-1" };
            if (i <= 5) row.Collections.Add("3");
            server.Lineup.Add(row);
        }
        for (var i = 1; i <= 10; i++)
            server.Lineup.Add(new() { Id = $"sched-{i}", Name = $"Meadow {i}", Number = (899 + i).ToString(), Etag = $"\"s{i}\"", HasRule = i <= 6 });
        return server;
    }

    public AdminTvRow Row(string id) => Lineup.Single(row => row.Id == id);

    public async Task<HttpResponseMessage> RespondAsync(HttpRequestMessage request, CancellationToken ct)
    {
        // An answer never comes in the moment it is asked for.
        await Task.Yield();
        var path = request.RequestUri!.AbsolutePath;
        var op = $"{request.Method} {path}";
        var text = request.Content == null ? null : await request.Content.ReadAsStringAsync(ct);
        var body = string.IsNullOrEmpty(text) ? null : JsonNode.Parse(text) as JsonObject;
        if (request.Method != HttpMethod.Get)
        {
            Writes.Enqueue((op, body));
            if (request.Headers.TryGetValues("If-Match", out var match)) IfMatch.Enqueue(match.Single());
        }
        if (Intercept(op, body) is { } answer) return answer;
        var query = Query(request.RequestUri.Query);
        if (op == $"GET {Tv}/channels")
        {
            Reads.Enqueue(query);
            if (HeldChannels is { } held) await held.WaitAsync(ct);
            return Channels(query);
        }
        if (op == $"GET {Tv}/streams" && HeldStreams is { } streams) await streams.WaitAsync(ct);
        return op switch
        {
            $"GET {Tv}/settings" => Json(new() { ["enabled"] = true, ["live_enabled"] = LiveEnabled }),
            $"GET {Tv}/channel-ids" => Ids(query),
            $"GET {Tv}/channel-numbers" => Json(new() { ["next_number"] = "910", ["used_by"] = new JsonArray() }),
            $"GET {Tv}/sources" => HasLivePart
                ? Items([new() { ["id"] = "src-1", ["name"] = "Made-up list", ["enabled"] = true, ["status"] = "ok" }]) : Problem(501, "not_implemented", "Not in this build."),
            $"GET {Tv}/sources/src-1/groups" => Items([new() { ["name"] = "" }, new() { ["name"] = "News" }]),
            $"GET {Tv}/collections" => Items([.. Collections.Select(row => Collection(row.Id, row.Name, false))]),
            $"POST {Tv}/collections" => Created(body!),
            $"GET {Tv}/streams" => HasLivePart ? Json(new() { ["viewers"] = Array(Watched.Select(id => new JsonObject { ["channel_id"] = id, ["state"] = "ready" })) }) : Problem(501, "not_implemented", ""),
            "GET /api/v2/tv/on-now" => Json(new() { ["server_time"] = "2026-12-25T12:30:00.000Z", ["items"] = OnNow.DeepClone(), ["page"] = new JsonObject { ["has_more"] = OnNowMore } }),
            "GET /api/v2/admin/logs/audit" => Items(LastSwitch == null ? [] : [(JsonObject)LastSwitch.DeepClone()]),
            $"PATCH {Tv}/channels/bulk" => Bulk(body!),
            $"POST {Tv}/channels/switch" => Switch(body!),
            $"POST {Tv}/channels/delete" => Delete(body!),
            $"POST {Tv}/channels/numbers" => Numbers(body!),
            _ when op.StartsWith($"DELETE {Tv}/channels/") => DeleteOne(path[(path.LastIndexOf('/') + 1)..], IfMatch.Last()),
            _ when op.EndsWith("/duplicate") => Json(new() { ["id"] = "copy-1", ["name"] = "Meadow 1 (copy)", ["etag"] = "\"c\"", ["warnings"] = new JsonArray() }, 201),
            _ when op.StartsWith($"PUT {Tv}/collections/") => Replace(path.Split('/')[^2], body!),
            _ when op.StartsWith($"GET {Tv}/collections/") => Json(Collection(path[(path.LastIndexOf('/') + 1)..], Collections.Single(row => path.EndsWith("/" + row.Id)).Name, true)),
            _ => Problem(404, "not_found", "No such route: " + op),
        };
    }

    public static HttpResponseMessage Problem(int status, string type, string detail, string? code = null)
    {
        var problem = new JsonObject { ["type"] = "https://silo.test/docs/api/v2/problems/" + type, ["title"] = type, ["status"] = status, ["detail"] = detail };
        if (code != null) problem["errors"] = new JsonArray(new JsonObject { ["code"] = code, ["location"] = "body", ["detail"] = "" });
        return Json(problem, status);
    }

    public static HttpResponseMessage Json(JsonObject json, int status = 200) => AdminMonitorKit.Json(json.ToJsonString(), (HttpStatusCode)status);

    private static JsonArray Array(IEnumerable<JsonObject> items)
    {
        var array = new JsonArray();
        foreach (var item in items) array.Add((JsonNode)item);
        return array;
    }

    private static HttpResponseMessage Items(IEnumerable<JsonObject> items) => Json(new() { ["items"] = Array(items), ["page"] = new JsonObject { ["has_more"] = false } });

    private static Dictionary<string, List<string>> Query(string text)
    {
        var query = new Dictionary<string, List<string>>();
        foreach (var part in text.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var at = part.IndexOf('=');
            var key = Uri.UnescapeDataString(part[..at]);
            if (!query.TryGetValue(key, out var values)) query[key] = values = [];
            values.Add(Uri.UnescapeDataString(part[(at + 1)..]));
        }
        return query;
    }

    private List<AdminTvRow> Keeps(Func<string, string?> of, IReadOnlyList<string>? ids = null)
    {
        bool Shares(AdminTvRow row) => row.Number != null && row.IsShown && Lineup.Any(other => other != row && other.IsShown && other.Number == row.Number);
        return Lineup.Where(row =>
            (of("q") is not { } q || row.Name.Contains(q, StringComparison.OrdinalIgnoreCase) || row.Number?.StartsWith(q, StringComparison.Ordinal) == true)
            && (of("enabled") is not { } enabled || row.Enabled == (enabled == "true"))
            && (of("kind") is not { } kind || (kind == "live") == (row.SourceId != null))
            && (of("source_id") is not { } source || row.SourceId == source)
            && (of("collection_id") is not { } collection || row.Collections.Contains(collection))
            && (of("uncollected") == null || row.Collections.Count == 0)
            && (of("has_rule") is not { } rule || (row.SourceId == null && row.HasRule == (rule == "true")))
            && (of("source_enabled") is not { } on || (row.SourceId != null && row.SourceEnabled == (on == "true")))
            && (of("available") == null || row.IsShown)
            && (of("shares_number") == null || Shares(row))
            && (ids == null || ids.Contains(row.Id))).ToList();
    }

    private static string? One(Dictionary<string, List<string>> query, string key) => query.TryGetValue(key, out var values) ? values[0] : null;

    private HttpResponseMessage Channels(Dictionary<string, List<string>> query)
    {
        if (One(query, "q") is { } q && System.Text.Encoding.UTF8.GetByteCount(q) > 200) return Problem(422, "validation_failed", "q is too long");
        var kept = Keeps(key => One(query, key), query.GetValueOrDefault("ids"));
        if (One(query, "sort") == "name") kept = [.. kept.OrderBy(row => row.Name, StringComparer.OrdinalIgnoreCase)];
        else if (One(query, "sort") == "number") kept = [.. kept.OrderBy(row => int.TryParse(row.Number, out var number) ? number : int.MaxValue)];
        var limit = int.Parse(One(query, "limit")!);
        var scope = string.Join('&', query.Where(pair => pair.Key is not ("limit" or "cursor")).OrderBy(pair => pair.Key).Select(pair => pair.Key + "=" + string.Join(',', pair.Value)));
        var from = 0;
        if (One(query, "cursor") is { } cursor)
        {
            var parts = cursor.Split('#');
            if (parts[0] != scope) return Problem(400, "invalid_cursor", "The cursor belongs to another list.");
            from = int.Parse(parts[1]);
        }
        var more = from + limit < kept.Count;
        var page = new JsonObject { ["has_more"] = more };
        if (more) page["next_cursor"] = $"{scope}#{from + limit}";
        return Json(new()
        {
            ["items"] = Array(kept.Skip(from).Take(limit).Select(row => row.ToJson())),
            ["page"] = page,
            ["counts"] = new JsonObject
            {
                ["matching"] = kept.Count, ["total"] = Lineup.Count, ["enabled"] = Lineup.Count(row => row.Enabled), ["available"] = Lineup.Count(row => row.IsShown),
            },
        });
    }

    private HttpResponseMessage Ids(Dictionary<string, List<string>> query)
    {
        var kept = Keeps(key => One(query, key));
        return Json(new() { ["ids"] = AdminTvRow.Strings(kept.Select(row => row.Id)), ["matching"] = kept.Count });
    }

    private List<AdminTvRow> WholeOf(JsonObject body)
    {
        Assert.True(body["all"]?.GetValue<bool>() == true ^ body["filter"] is JsonObject { Count: > 0 }, "Exactly one of filter and all is sent.");
        var filter = body["filter"] as JsonObject;
        return Keeps(key => filter?[key] is JsonValue value ? value.ToString() is "True" ? "true" : value.ToJsonString().Trim('"') : null);
    }

    private static HttpResponseMessage CountChanged() => Problem(409, "conflict", "The list changed since it was shown.", "count_changed");

    private HttpResponseMessage Switch(JsonObject body)
    {
        var kept = WholeOf(body);
        if (body["expected_matched"]!.GetValue<int>() != kept.Count) return CountChanged();
        var on = body["enabled"]!.GetValue<bool>();
        var todo = kept.Where(row => row.Enabled != on).ToList();
        var failed = SwitchFails.Sum(failure => failure.Count);
        foreach (var row in todo.Take(todo.Count - failed)) row.Enabled = on;
        return Json(new()
        {
            ["matched"] = kept.Count, ["changed"] = todo.Count - failed, ["failed"] = failed, ["warnings"] = new JsonArray(),
            ["failures"] = Array(SwitchFails.Select(failure =>
            {
                var json = new JsonObject { ["kind"] = failure.Source == null ? "scheduled" : "live", ["count"] = failure.Count, ["reason"] = failure.Reason };
                if (failure.Source != null) json["source_id"] = failure.Source;
                return json;
            })),
        });
    }

    private HttpResponseMessage Delete(JsonObject body)
    {
        var kept = WholeOf(body);
        if (body["expected_matched"]!.GetValue<int>() != kept.Count) return CountChanged();
        var gone = kept.Take(kept.Count - DeleteFails).ToList();
        Lineup.RemoveAll(gone.Contains);
        return Json(new() { ["matched"] = kept.Count, ["deleted"] = gone.Count, ["failed"] = DeleteFails });
    }

    private HttpResponseMessage DeleteOne(string id, string etag)
    {
        var row = Lineup.SingleOrDefault(row => row.Id == id);
        if (row == null) return Problem(404, "not_found", "No such channel.");
        if (row.Etag != etag) return Problem(412, "precondition_failed", "It changed.");
        Lineup.Remove(row);
        return new(HttpStatusCode.NoContent);
    }

    private HttpResponseMessage Bulk(JsonObject body)
    {
        var items = body["items"]!.AsArray().Select(item => item!.AsObject()).ToList();
        if (items.Any(item => Row(item["id"]!.GetValue<string>()).Etag != item["etag"]!.GetValue<string>())) return Problem(412, "precondition_failed", "One changed.");
        foreach (var item in items) Row(item["id"]!.GetValue<string>()).Enabled = item["enabled"]!.GetValue<bool>();
        return Items(items.Select(item => { var json = Row(item["id"]!.GetValue<string>()).ToJson(); json["warnings"] = new JsonArray("schedule_not_built"); return json; }));
    }

    private HttpResponseMessage Numbers(JsonObject body)
    {
        if (body["restore"] != null) return Json(new() { ["written"] = true, ["changes"] = new JsonArray() });
        var plan = body["plan"]?.GetValue<string>();
        if (plan != null && plan != Plan) return Problem(409, "conflict", "changed", "numbers_changed");
        var changes = Changes ?? new JsonArray(Change("live-2", "Harbour 002", "2", "9", true), Change("live-9", "Harbour 009", "9", "10", false));
        var json = new JsonObject { ["written"] = plan != null, ["changes"] = changes.DeepClone() };
        if (plan == null) json["plan"] = Plan;
        return Json(json);
    }

    public static JsonObject Change(string id, string name, string from, string to, bool placed) => new()
    {
        ["channel_id"] = id, ["name"] = name, ["from"] = from, ["to"] = to, ["placed"] = placed, ["followed_source"] = true, ["follows_source"] = !placed,
    };

    private JsonObject Collection(string id, string name, bool channels) => new()
    {
        ["id"] = id, ["etag"] = $"\"col-{id}-{CollectionChannels.GetValueOrDefault(id)?.Count ?? 0}\"", ["name"] = name,
        ["channel_ids"] = AdminTvRow.Strings(channels ? CollectionChannels.GetValueOrDefault(id) ?? [] : []),
    };

    private HttpResponseMessage Created(JsonObject body)
    {
        Collections = [.. Collections, ("77", body["name"]!.GetValue<string>())];
        CollectionChannels["77"] = [];
        return Json(Collection("77", body["name"]!.GetValue<string>(), true), 201);
    }

    private HttpResponseMessage Replace(string id, JsonObject body)
    {
        CollectionChannels[id] = [.. body["channel_ids"]!.AsArray().Select(value => value!.GetValue<string>())];
        return Json(Collection(id, Collections.Single(row => row.Id == id).Name, true));
    }
}

/// <summary>The Channels page's controller over the made-up server, on a clock a test moves.</summary>
internal sealed class AdminTvPage : IDisposable
{
    public AdminMonitorKit Kit { get; } = AdminMonitorKit.Create();
    public AdminTvServer Server { get; }
    public DashboardManualTime Time { get; } = new();
    public AdminMonitorAuthority Authority { get; }
    public AdminTvChannelsController Controller { get; }
    public List<AdminTvListToast> Toasts { get; } = [];
    public AdminTvListChange Seen { get; set; }

    public AdminTvPage(AdminTvServer? server = null)
    {
        Server = server ?? AdminTvServer.WithLineup();
        Kit.Http.Respond = Server.RespondAsync;
        Authority = new(Kit.Client, Kit.Auth);
        Controller = new(new AdminTvChannelsApi(Kit.Client), Authority, Time);
        Controller.Toast += Toasts.Add;
        Controller.Changed += change => Seen |= change;
    }

    public AdminTvListChannel Shown(string id) => Controller.Rows.Single(row => row.Id == id);
    public IEnumerable<(string Op, JsonObject? Body)> WritesOf(string end) => Server.Writes.Where(write => write.Op.EndsWith(end, StringComparison.Ordinal));

    /// <summary>Opens the page on every channel and waits for the first page.</summary>
    public async Task OpenAllAsync()
    {
        Controller.Open(new() { State = AdminTvChannelState.All });
        await SettleAsync();
    }

    public Task SettleAsync() => UntilAsync(() => Controller is { Settled: true, IsFirstLoad: false, Working: false } && Controller.Settings != null && Controller.Collections != null
        && Controller.NextNumber != null, "the page to settle");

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
        for (var i = 0; i < 10; i++) await Task.Delay(2);
    }

    public void Dispose()
    {
        Controller.Dispose();
        Authority.Dispose();
        Kit.Dispose();
    }
}
