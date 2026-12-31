using System.Collections.Concurrent;
using System.Net;
using System.Text.Json.Nodes;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Tests;

/// <summary>What the page of a channel asked for, by a short name for the operation.</summary>
internal sealed record AdminTvChannelCall(string Op, JsonObject? Body, string? IfMatch, string Query)
{
    public bool Writes => !Op.StartsWith("GET", StringComparison.Ordinal);
}

/// <summary>
/// One channel of a made-up server, as its administration routes answer it (WebUI <c>AdminTvChannelEditor.test.tsx</c>): each write answers the channel
/// under the next validator, with the writes before it. The names of the operations leave out <c>/api/v2/admin/tv</c> and the channel's own id.
/// </summary>
internal sealed class AdminTvChannelServer
{
    public const string Read = "GET channel", Create = "POST channels", Patch = "PATCH channel", Rule = "PUT channel/schedule-rule",
        Memberships = "PUT channel/collections", Logo = "PUT channel/logo", NoLogo = "DELETE channel/logo", ScreenLogo = "PUT channel/on-screen-logo",
        NoScreenLogo = "DELETE channel/on-screen-logo", Delete = "DELETE channel", Numbers = "GET channel-numbers", CollectionList = "GET collections",
        Settings = "GET settings", Streams = "GET streams", Station = "GET station", Ratings = "GET ratings", OnAir = "GET channel/on-air";

    private int _version = 1;

    public AdminTvChannelServer(JsonObject? channel = null) => Channel = channel;

    /// <summary>The channel as it is stored now; a test that sets it acts as another administrator.</summary>
    public JsonObject? Channel { get; set; }
    public ConcurrentQueue<AdminTvChannelCall> Calls { get; } = new();
    /// <summary>Answers an operation in place of the server; null lets the server answer.</summary>
    public ConcurrentDictionary<string, Func<HttpResponseMessage?>> Answers { get; } = new();
    /// <summary>An operation waits for this before it is answered.</summary>
    public ConcurrentDictionary<string, Task> Held { get; } = new();
    public List<(string Id, string Name, string Number)> Others { get; } = [];
    public List<JsonObject> Collections { get; } = [];
    public string[] RuleWarnings { get; set; } = [];
    public bool LiveEnabled { get; set; } = true;
    public int Viewers { get; set; }
    public string? GuideMatch { get; set; }

    public static JsonObject Record(string json = "{}")
    {
        var channel = JsonNode.Parse("""
            {"id":"7","name":"Movie Night","number":"12","mode":"scheduled","enabled":true,"guide_min_duration_seconds":300,"etag":"\"c1\"","tags":[],
             "collection_ids":[],"schedule":{},"created_at":"2026-12-01T00:00:00.000Z","updated_at":"2026-12-01T00:00:00.000Z"}
            """)!.AsObject();
        Merge(channel, JsonNode.Parse(json)!.AsObject());
        return channel;
    }

    /// <summary>A live channel of a made-up source, named and numbered by an administrator.</summary>
    public static JsonObject Live(string json = "{}", string live = "{}")
    {
        var channel = Record("""{"id":"live-1","name":"World News","number":"40","mode":"live"}""");
        var origin = JsonNode.Parse("""
            {"source":{"id":"src-1","name":"Made-up list","enabled":true,"number_mode":"source"},"present":true,"source_name":"News","source_number":"7",
             "name_overridden":true,"number_overridden":true}
            """)!.AsObject();
        Merge(origin, JsonNode.Parse(live)!.AsObject());
        channel["live"] = origin;
        Merge(channel, JsonNode.Parse(json)!.AsObject());
        return channel;
    }

    public static JsonObject Collection(string id = "3", string name = "Kids", string json = "{}")
    {
        var collection = new JsonObject { ["id"] = id, ["name"] = name, ["etag"] = "\"k\"", ["channel_count"] = 2, ["default_visible"] = false, ["groups"] = new JsonArray() };
        Merge(collection, JsonNode.Parse(json)!.AsObject());
        return collection;
    }

    /// <summary>A null member takes the member away, as the server leaves out what is not set.</summary>
    public static void Merge(JsonObject into, JsonObject from)
    {
        foreach (var (key, value) in from)
            if (value == null) into.Remove(key); else into[key] = value.DeepClone();
    }

    public void Refuse(string op, int status, string type, string detail, string? field = null, string? fieldDetail = null) => Answers[op] = () =>
    {
        var problem = new JsonObject { ["type"] = "https://silo.test/docs/api/v2/problems/" + type, ["title"] = type, ["status"] = status, ["detail"] = detail };
        if (field != null) problem["errors"] = new JsonArray(new JsonObject { ["code"] = "invalid", ["location"] = field, ["detail"] = fieldDetail ?? detail });
        return AdminTvServer.Json(problem, status);
    };

    public IEnumerable<AdminTvChannelCall> Of(string op) => Calls.Where(call => call.Op == op);
    public string[] Writes => [.. Calls.Where(call => call.Writes).Select(call => call.Op)];

    public async Task<HttpResponseMessage> RespondAsync(HttpRequestMessage request, CancellationToken ct)
    {
        // An answer never comes in the moment it is asked for.
        await Task.Yield();
        var op = Name(request);
        var body = request.Content?.Headers.ContentType?.MediaType == "application/json" ? JsonNode.Parse(await request.Content.ReadAsStringAsync(ct)) as JsonObject : null;
        Calls.Enqueue(new(op, body, request.Headers.TryGetValues("If-Match", out var match) ? match.Single() : null, Uri.UnescapeDataString(request.RequestUri!.Query)));
        if (Held.TryGetValue(op, out var held)) await held.WaitAsync(ct);
        if (op is Logo or ScreenLogo or NoLogo or NoScreenLogo && match?.Single() != Channel!["etag"]!.GetValue<string>())
            return AdminTvServer.Problem(412, "precondition_failed", "Changed.");
        if (Answers.TryGetValue(op, out var answer) && answer() is { } given) return given;
        if (op.StartsWith("GET collections/", StringComparison.Ordinal) || op.StartsWith("PUT collections/", StringComparison.Ordinal))
        {
            var id = op.Split('/')[1];
            var collection = Collections.Single(item => item["id"]!.GetValue<string>() == id);
            if (request.Method == HttpMethod.Get) return Answer(collection);
            if (op != $"PUT collections/{id}/channels") return AdminTvServer.Problem(404, "not_found", "No such route: " + op);
            if (match?.Single() != collection["etag"]!.GetValue<string>()) return AdminTvServer.Problem(412, "precondition_failed", "Changed.");
            var ids = body!["channel_ids"]!.AsArray();
            collection["channel_ids"] = ids.DeepClone();
            collection["etag"] = $"\"k{Calls.Count}\"";
            var memberships = Channel!["collection_ids"]!.AsArray();
            var existing = memberships.FirstOrDefault(item => item!.GetValue<string>() == id);
            if (ids.Any(item => item!.GetValue<string>() == Channel!["id"]!.GetValue<string>()))
            {
                if (existing == null) memberships.Add(id);
            }
            else if (existing != null) memberships.Remove(existing);
            return Answer(collection);
        }
        switch (op)
        {
            case Read: return Channel == null ? AdminTvServer.Problem(404, "not_found", "No such channel.") : Answer(Channel);
            case Create:
                Channel = Record("""{"id":"9","number":null}""");
                Store(body!);
                return Answer(With(Channel, "warnings", new JsonArray("schedule_not_built")), header: false);
            case Patch:
                Store(body!);
                return Answer(With(Channel!, "warnings", new JsonArray()));
            case Rule:
                var savedRule = body!.DeepClone().AsObject();
                savedRule.Remove("replace_program_id");
                Store(new() { ["schedule_rule"] = savedRule });
                return Answer(new() { ["channel"] = Channel!.DeepClone(), ["warnings"] = AdminTvRow.Strings(RuleWarnings) }, Channel["etag"]!.GetValue<string>());
            case Memberships:
                Channel!["collection_ids"] = body!["collection_ids"]!.DeepClone();
                return Answer(Channel);
            case Logo: Store(new() { ["logo_url"] = "/logos/stored?sig=1" }); return Answer(Channel!);
            case ScreenLogo: Store(new() { ["on_screen_logo_url"] = "/on-screen/stored?sig=1" }); return Answer(Channel!);
            case NoLogo: Store(new() { ["logo_url"] = null }); return new(HttpStatusCode.NoContent);
            case NoScreenLogo: Store(new() { ["on_screen_logo_url"] = null }); return new(HttpStatusCode.NoContent);
            case Delete: Channel = null; return new(HttpStatusCode.NoContent);
            case Numbers: return Answer(NumberUse(Calls.Last(call => call.Op == Numbers).Query), header: false);
            case CollectionList: return Items(Collections);
            case Ratings: return Answer(new() { ["content_ratings"] = new JsonArray("TV-MA", "PG", "Unrated", "TV-Y") }, header: false);
            case Settings: return Answer(new() { ["enabled"] = true, ["live_enabled"] = LiveEnabled }, header: false);
            case Streams: return Answer(new() { ["viewers"] = List(Enumerable.Range(0, Viewers).Select(_ => new JsonObject { ["channel_id"] = "live-1", ["state"] = "ready" })) }, header: false);
            case Station: return Items(GuideMatch == null ? [] : [new() { ["channel_id"] = "live-1", ["guide"] = new JsonObject { ["match"] = GuideMatch, ["placeholder_seconds"] = 0 } }]);
            default: return AdminTvServer.Problem(404, "not_found", "No such route: " + op);
        }
    }

    private void Store(JsonObject members)
    {
        Merge(Channel!, members);
        Channel!["etag"] = $"\"c{++_version}\"";
    }

    private JsonObject NumberUse(string query)
    {
        // As the server answers: one past the highest whole number, and who has the one asked for.
        var asked = query.StartsWith("?number=", StringComparison.Ordinal) ? query[8..] : null;
        var all = Others.Append((Channel?["id"]?.GetValue<string>() ?? "", Channel?["name"]?.GetValue<string>() ?? "", Channel?["number"]?.GetValue<string>() ?? "")).ToArray();
        var use = new JsonObject
        {
            ["next_number"] = (all.Max(other => int.TryParse(other.Item3, out var number) ? number : 0) + 1).ToString(),
            ["used_by"] = List(all.Where(other => asked != null && other.Item3 == asked).Select(other => new JsonObject { ["id"] = other.Item1, ["name"] = other.Item2 })),
        };
        if (asked != null) use["number"] = asked;
        return use;
    }

    private static JsonObject With(JsonObject channel, string member, JsonNode value)
    {
        var copy = channel.DeepClone().AsObject();
        copy[member] = value;
        return copy;
    }

    private static JsonArray List(IEnumerable<JsonObject> items)
    {
        var array = new JsonArray();
        foreach (var item in items) array.Add(item.DeepClone());
        return array;
    }

    private static HttpResponseMessage Items(IEnumerable<JsonObject> items) => Answer(new() { ["items"] = List(items), ["page"] = new JsonObject { ["has_more"] = false } }, header: false);

    private static HttpResponseMessage Answer(JsonObject json, string? etag = null, bool header = true)
    {
        var response = AdminTvServer.Json(json);
        if (header) response.Headers.TryAddWithoutValidation("ETag", etag ?? json["etag"]!.GetValue<string>());
        return response;
    }

    private static string Name(HttpRequestMessage request)
    {
        var path = request.RequestUri!.AbsolutePath;
        if (path == "/api/v2/catalog/filters") return Ratings;
        var parts = path["/api/v2/admin/tv/".Length..].Split('/');
        var name = parts switch
        {
            ["channels", _] => "channel",
            ["channels", _, var part] => "channel/" + part,
            ["sources", _, "channels"] => "station",
            _ => string.Join('/', parts),
        };
        return request.Method + " " + name;
    }
}

/// <summary>What a virtual channel plays, in place of the schedule section of the page.</summary>
internal sealed class AdminTvScheduleStub(AdminTvScheduleStart start) : IAdminTvScheduleDraft
{
    public Task? PendingLibraries => null;
    public bool AllLibrariesGone { get; set; }
    private string? _stored = start.StoredRule?.ToJsonString();
    private string? _draft = start.StoredRule?.ToJsonString();

    public AdminTvScheduleStart Start { get; } = start;
    public event Action? Changed;
    public bool Dirty => _draft != _stored;
    public bool Touched => _draft != null;
    public bool SelectsNothing => _draft == null;
    public bool OrderUnavailable { get; set; }
    public bool Disposed { get; private set; }
    public bool Busy { get; private set; }
    public bool? Airing { get; private set; } = start.Airing;
    public int Adopted { get; private set; }
    public IReadOnlyDictionary<string, string> Refusals { get; private set; } = new Dictionary<string, string>();

    public void Choose(string? rule)
    {
        _draft = rule == null ? null : JsonNode.Parse(rule)!.ToJsonString();
        Changed?.Invoke();
    }

    public JsonObject? WriteBody() => _draft == null ? null : JsonNode.Parse(_draft)!.AsObject();
    public void Adopt(string channelId, JsonObject? storedRule, bool airing) { _stored = _draft = storedRule?.ToJsonString(); Airing = airing; Adopted++; }
    public void Discard() => _draft = _stored;
    public AdminTvScheduleRebased Rebase(JsonObject? latestRule, bool airing)
    {
        var (before, latest, dirty) = (_stored, latestRule?.ToJsonString(), Dirty);
        _stored = latest;
        if (!dirty) _draft = latest;
        string[] rules = ["Rules"];
        return new(!dirty && before != latest ? rules : [], dirty && _draft != latest ? rules : [], dirty && _draft != latest && before != latest ? rules : []);
    }
    public void ShowRefusals(IReadOnlyDictionary<string, string> refusals) => Refusals = refusals;
    public void SetBusy(bool busy) => Busy = busy;
    public void Dispose() => Disposed = true;
}

/// <summary>The page of a channel over the made-up server, on a clock a test moves.</summary>
internal sealed class AdminTvChannelBench : IDisposable
{
    public AdminMonitorKit Kit { get; } = AdminMonitorKit.Create();
    public AdminTvChannelServer Server { get; }
    public DashboardManualTime Time { get; } = new();
    public AdminMonitorAuthority Authority { get; }
    public AdminTvChannelPageApi Api { get; }
    public AdminTvChannelPageController Page { get; }
    public AdminTvScheduleStub? Schedule { get; private set; }
    public List<AdminTvListToast> Toasts { get; } = [];
    public List<AdminTvChannelFocus> Focused { get; } = [];
    public List<string> Moves { get; } = [];

    public AdminTvChannelBench(AdminTvChannelServer server, bool withSchedule = false)
    {
        Server = server;
        Kit.Http.Respond = Server.RespondAsync;
        Authority = new(Kit.Client, Kit.Auth);
        Api = new(Kit.Client);
        Page = new(Api, Authority, Time);
        if (withSchedule) Page.CreateSchedule = start => Schedule = new(start);
        Page.Toast += Toasts.Add;
        Page.FocusAsked += Focused.Add;
        Page.Moved += Moves.Add;
    }

    public static void Run(AdminTvChannelServer server, Func<AdminTvChannelBench, Task> test, bool withSchedule = false) => AdminTvPump.Run(async () =>
    {
        using var bench = new AdminTvChannelBench(server, withSchedule);
        await test(bench);
    });

    /// <summary>Opens the server's channel, or a new one when it has none, and waits for what stands beside it.</summary>
    public async Task OpenAsync()
    {
        Page.Open(Server.Channel?["id"]!.GetValue<string>());
        await UntilAsync(() => Page.IsSettled, "the page to open");
    }

    /// <summary>Lets the pause after typing a number pass, and waits for the answer.</summary>
    public async Task NumbersAsync()
    {
        var before = Server.Of(AdminTvChannelServer.Numbers).Count();
        Time.Advance(TimeSpan.FromMilliseconds(300));
        await UntilAsync(() => Server.Of(AdminTvChannelServer.Numbers).Count() > before && !Page.IsAskingNumber, "the numbers");
    }

    public static AdminTvImageFile Image(string name = "logo.png", long? size = null) => new(name, "image/png", size ?? 3, size == null ? [1, 2, 3] : []);

    public static Task UntilAsync(Func<bool> condition, string what) => AdminTvPage.UntilAsync(condition, what);

    public void Dispose()
    {
        Page.Dispose();
        Authority.Dispose();
        Kit.Dispose();
    }
}
