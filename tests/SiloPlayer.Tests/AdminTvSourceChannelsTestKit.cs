using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Tests;

/// <summary>A channel of the made-up source, as the server stores it.</summary>
internal sealed class AdminTvSourceChannelsRow
{
    public required string Id { get; init; }
    public required string Name { get; set; }
    public string? Number { get; set; }
    public string? SourceNumber { get; set; }
    public bool Enabled { get; set; }
    public bool Present { get; set; } = true;
    public string? Group { get; set; }
    public string Match { get; set; } = "none";
    public string? GuideSource { get; set; }
    public string? Key { get; set; }
    public long Placeholder { get; set; } = 3600;
    public string? Kind { get; set; }
    public string? Logo { get; set; }
    public int Version { get; set; } = 1;

    public string Etag => $"\"{Id}-{Version}\"";
    public bool HasGuide => Match is "override" or "guide_id" or "name";

    public JsonObject ToJson(bool logo = true)
    {
        var guide = new JsonObject { ["match"] = Match, ["placeholder_seconds"] = Placeholder };
        if (GuideSource != null) guide["guide_source_id"] = GuideSource;
        if (Key != null) guide["channel_key"] = Key;
        var json = new JsonObject
        {
            ["channel_id"] = Id, ["etag"] = Etag, ["name"] = Name, ["enabled"] = Enabled, ["present"] = Present, ["name_overridden"] = false, ["number_overridden"] = false,
            ["source_name"] = "Source " + Name, ["guide"] = guide,
        };
        if (Number != null) json["number"] = Number;
        if (SourceNumber != null) json["source_number"] = SourceNumber;
        if (Group != null) json["source_group"] = Group;
        if (Kind != null) json["program_kind"] = Kind;
        if (logo && Logo != null) json["logo_url"] = Logo;
        return json;
    }
}

/// <summary>
/// The routes of one source's channels, as the server answers them (WebUI <c>serveChannels</c>): it filters, searches and pages them, counts them on
/// the source and its groups, switches them, and matches them to guides.
/// </summary>
internal sealed class AdminTvSourceChannelsServer
{
    private const string Tv = "/api/v2/admin/tv";
    private const string Src = Tv + "/sources/s1";

    public List<AdminTvSourceChannelsRow> List { get; } = [];
    public List<JsonObject> Guides { get; } = [];
    /// <summary>The most rows the server gives a page: <c>limit</c> is a ceiling.</summary>
    public int PageRows { get; set; } = int.MaxValue;
    public int GroupRows { get; set; } = int.MaxValue;
    public bool SourceEnabled { get; set; } = true;
    public string LastRefresh { get; set; } = "2026-12-20T10:00:00.000Z";
    public bool LiveEnabled { get; set; } = true;
    public List<string> Watched { get; } = [];
    public List<(string Id, string Name)> Collections { get; } = [];
    public Dictionary<string, List<string>> CollectionChannels { get; } = [];
    public JsonArray Suggestions { get; set; } = [];
    public bool SuggestionsPartial { get; set; }
    /// <summary>What each guide names, by its id.</summary>
    public Dictionary<string, List<(string Key, string Name)>> GuideChannels { get; } = [];
    public int GuideRows { get; set; } = int.MaxValue;
    public int Sharing { get; set; }

    public ConcurrentQueue<Dictionary<string, string>> Reads { get; } = new();
    public ConcurrentQueue<string> Asked { get; } = new();
    public ConcurrentQueue<(string Op, JsonObject? Body, string? IfMatch)> Writes { get; } = new();
    /// <summary>Answers a request before the server does; null lets the server answer.</summary>
    public Func<string, JsonObject?, Task<HttpResponseMessage?>> Intercept { get; set; } = (_, _) => Task.FromResult<HttpResponseMessage?>(null);

    public static AdminTvSourceChannelsServer With(int channels, Action<AdminTvSourceChannelsRow, int>? each = null)
    {
        var server = new AdminTvSourceChannelsServer();
        for (var index = 1; index <= channels; index++) server.Add(index, each);
        return server;
    }

    /// <summary>631 channels, every other one of News and of Sports.</summary>
    public static AdminTvSourceChannelsServer Many(bool enabled = false) => With(631, (row, index) =>
    {
        row.Group = index % 2 == 1 ? "News" : "Sports";
        row.Enabled = enabled;
    });

    public AdminTvSourceChannelsRow Add(int index, Action<AdminTvSourceChannelsRow, int>? each = null)
    {
        var row = new AdminTvSourceChannelsRow { Id = $"ch-{index}", Name = $"Channel {index}", Number = index.ToString() };
        each?.Invoke(row, index);
        List.Add(row);
        return row;
    }

    public AdminTvSourceChannelsRow Row(string id) => List.Single(row => row.Id == id);
    public IEnumerable<(string Op, JsonObject? Body, string? IfMatch)> WritesOf(string end) => Writes.Where(write => write.Op.EndsWith(end, StringComparison.Ordinal));

    public static JsonObject Guide(string id = "g1", string name = "Example guide", string status = "ok", bool enabled = true) => new()
    {
        ["id"] = id, ["etag"] = $"\"{id}\"", ["name"] = name, ["enabled"] = enabled, ["config_present"] = true, ["status"] = status, ["channel_count"] = 2, ["program_count"] = 40,
    };

    public JsonObject Source() => new()
    {
        ["id"] = "s1", ["etag"] = "\"s1\"", ["kind"] = "playlist", ["name"] = "Example provider", ["enabled"] = SourceEnabled, ["number_mode"] = "source", ["status"] = "ok",
        ["channel_count"] = List.Count, ["enabled_count"] = List.Count(row => row.Enabled), ["mapped_count"] = List.Count(row => row.HasGuide),
        ["unmapped_count"] = List.Count(row => !row.HasGuide), ["last_refresh_at"] = LastRefresh, ["last_success_at"] = LastRefresh,
    };

    public async Task<HttpResponseMessage> RespondAsync(HttpRequestMessage request, CancellationToken ct)
    {
        // An answer never comes in the moment it is asked for.
        await Task.Yield();
        var path = request.RequestUri!.AbsolutePath;
        var op = $"{request.Method} {path}";
        var text = request.Content == null ? null : await request.Content.ReadAsStringAsync(ct);
        var body = string.IsNullOrEmpty(text) ? null : JsonNode.Parse(text) as JsonObject;
        var match = request.Headers.TryGetValues("If-Match", out var values) ? values.Single() : null;
        var query = Query(request.RequestUri.Query);
        Asked.Enqueue(op);
        if (request.Method != HttpMethod.Get) Writes.Enqueue((op, body, match));
        if (op == $"GET {Src}/channels") Reads.Enqueue(query);
        if (await Intercept(op, body) is { } answer) return answer;
        ct.ThrowIfCancellationRequested();
        return op switch
        {
            $"GET {Src}/channels" => Channels(query),
            $"POST {Src}/channels/switch" => Switch(body!),
            $"GET {Src}/groups" => Groups(query),
            $"POST {Src}/groups/lookup" => AdminTvServer.Json(new() { ["groups"] = Array(GroupNames().Where(name => name == body!["groups"]![0]!.GetValue<string>()).Select(name => new JsonObject { ["name"] = name })) }),
            $"GET {Tv}/settings" => AdminTvServer.Json(new() { ["enabled"] = true, ["live_enabled"] = LiveEnabled }),
            $"GET {Tv}/streams" => AdminTvServer.Json(new() { ["viewers"] = Array(Watched.Select(id => new JsonObject { ["channel_id"] = id, ["state"] = "ready" })) }),
            $"GET {Tv}/channels" => AdminTvServer.Json(new()
            {
                ["items"] = new JsonArray(), ["counts"] = new JsonObject { ["matching"] = Sharing, ["total"] = 0, ["enabled"] = 0, ["available"] = 0 },
            }),
            $"PATCH {Tv}/channels/bulk" => Edit(body!["items"]![0]!.AsObject()),
            $"GET {Tv}/collections" => Items(Collections.Select(row => Collection(row.Id, false))),
            $"POST {Tv}/collections" => Create(body!),
            _ when op.StartsWith($"GET {Tv}/collections/") => AdminTvServer.Json(Collection(path.Split('/')[^1], true)),
            _ when op.StartsWith($"PUT {Tv}/collections/") => Replace(path.Split('/')[^2], body!),
            _ when op.EndsWith("/guide-suggestions") => AdminTvServer.Json(new() { ["items"] = Suggestions.DeepClone(), ["partial"] = SuggestionsPartial }),
            _ when op.StartsWith($"PUT {Tv}/channels/") && op.EndsWith("/guide") => SetGuide(Row(path.Split('/')[^2]), body!, match),
            _ when op.StartsWith($"GET {Tv}/guide-sources/") => GuidePage(path.Split('/')[^2], query),
            _ when op.StartsWith($"POST {Tv}/guide-sources/") => AdminTvServer.Json(new() { ["id"] = "job-" + path.Split('/')[^2], ["state"] = "succeeded" }, 202),
            _ => AdminTvServer.Problem(404, "not_found", "No such route: " + op),
        };
    }

    private static JsonArray Array(IEnumerable<JsonObject> items)
    {
        var array = new JsonArray();
        foreach (var item in items) array.Add((JsonNode)item);
        return array;
    }

    private static HttpResponseMessage Items(IEnumerable<JsonObject> items) => AdminTvServer.Json(new() { ["items"] = Array(items), ["page"] = new JsonObject { ["has_more"] = false } });

    private static Dictionary<string, string> Query(string text) => text.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
        // A parameter can come more than once (ids); no route looks at more than the first.
        .Select(part => part.Split('=', 2)).DistinctBy(part => part[0]).ToDictionary(part => Uri.UnescapeDataString(part[0]), part => Uri.UnescapeDataString(part[1]));

    private static HttpResponseMessage Paged(IReadOnlyList<JsonObject> kept, Dictionary<string, string> query, int rows, bool counts = false)
    {
        var from = int.Parse(query.GetValueOrDefault("cursor", "0"));
        var to = from + Math.Min(int.Parse(query["limit"]), rows);
        var page = new JsonObject { ["has_more"] = to < kept.Count };
        if (to < kept.Count) page["next_cursor"] = to.ToString();
        var json = new JsonObject { ["items"] = Array(kept.Skip(from).Take(to - from)), ["page"] = page };
        if (counts && !query.ContainsKey("cursor")) json["matching"] = kept.Count;
        return AdminTvServer.Json(json);
    }

    private List<AdminTvSourceChannelsRow> Keeps(Func<string, string?> of) => List.Where(row =>
        (of("channel_id") is not { } id || row.Id == id)
        && (of("group") is not { } group || row.Group == group)
        && (of("enabled") is not { } enabled || row.Enabled == (enabled == "true"))
        && (of("present") is not { } present || row.Present == (present == "true"))
        && (of("matched") is not { } matched || row.HasGuide == (matched == "true"))
        && (of("match") is not { } match || row.Match == match)
        && (of("q") is not { } q || row.Name.Contains(q, StringComparison.OrdinalIgnoreCase))).ToList();

    private HttpResponseMessage Channels(Dictionary<string, string> query) =>
        Paged([.. Keeps(key => query.GetValueOrDefault(key)).Select(row => row.ToJson())], query, PageRows, counts: true);

    private IEnumerable<string> GroupNames() => List.Select(row => row.Group ?? "").Distinct().Order(StringComparer.Ordinal);

    private HttpResponseMessage Groups(Dictionary<string, string> query) =>
        Paged([.. GroupNames().Where(name => name.Contains(query.GetValueOrDefault("q", ""), StringComparison.OrdinalIgnoreCase)).Select(name => new JsonObject { ["name"] = name })], query, GroupRows);

    private HttpResponseMessage Switch(JsonObject body)
    {
        List<AdminTvSourceChannelsRow> kept;
        if (body["channel_ids"] is JsonArray ids)
        {
            Assert.Null(body["expected_matched"]);
            var named = ids.Select(id => id!.GetValue<string>()).ToHashSet();
            kept = List.Where(row => named.Contains(row.Id)).ToList();
        }
        else
        {
            var filter = body["filter"] as JsonObject;
            Assert.True(body["all"]?.GetValue<bool>() == true ^ filter is { Count: > 0 }, "Exactly one of filter and all is sent.");
            kept = Keeps(key => filter?[key]?.ToJsonString().Trim('"'));
            if (body["expected_matched"]!.GetValue<int>() != kept.Count) return AdminTvServer.Problem(409, "conflict", "The list changed since it was shown.", "count_changed");
        }
        var on = body["enabled"]!.GetValue<bool>();
        var changed = kept.Where(row => row.Enabled != on).ToList();
        foreach (var row in changed) { row.Enabled = on; row.Version++; }
        return AdminTvServer.Json(new() { ["matched"] = kept.Count, ["changed"] = changed.Count });
    }

    private HttpResponseMessage Edit(JsonObject item)
    {
        var row = Row(item["id"]!.GetValue<string>());
        if (item["etag"]!.GetValue<string>() != row.Etag) return AdminTvServer.Problem(412, "precondition_failed", "It changed.");
        if (item.ContainsKey("name")) row.Name = item["name"]!.GetValue<string>();
        if (item.ContainsKey("number")) row.Number = item["number"]?.GetValue<string>();
        if (item.ContainsKey("program_kind")) row.Kind = item["program_kind"]?.GetValue<string>();
        row.Version++;
        return Items([new() { ["id"] = row.Id, ["etag"] = row.Etag, ["warnings"] = new JsonArray() }]);
    }

    private static HttpResponseMessage SetGuide(AdminTvSourceChannelsRow row, JsonObject body, string? match)
    {
        if (match != row.Etag) return AdminTvServer.Problem(412, "precondition_failed", "It changed.");
        var way = body["match"]!.GetValue<string>();
        row.Match = way == "auto" ? "none" : way;
        row.GuideSource = body["guide_source_id"]?.GetValue<string>();
        row.Key = body["channel_key"]?.GetValue<string>();
        if (body["placeholder_seconds"] is { } seconds) row.Placeholder = seconds.GetValue<long>();
        row.Version++;
        return AdminTvServer.Json(row.ToJson(logo: false));
    }

    private HttpResponseMessage GuidePage(string id, Dictionary<string, string> query) =>
        Paged([.. GuideChannels.GetValueOrDefault(id, []).Where(channel => channel.Name.Contains(query.GetValueOrDefault("q", ""), StringComparison.OrdinalIgnoreCase))
            .Select(channel => new JsonObject { ["key"] = channel.Key, ["display_names"] = new JsonArray(channel.Name) })], query, GuideRows);

    private JsonObject Collection(string id, bool channels) => new()
    {
        ["id"] = id, ["etag"] = $"\"col-{id}-{CollectionChannels.GetValueOrDefault(id)?.Count ?? 0}\"", ["name"] = Collections.Single(row => row.Id == id).Name,
        ["channel_ids"] = AdminTvRow.Strings(channels ? CollectionChannels.GetValueOrDefault(id) ?? [] : []),
    };

    private HttpResponseMessage Create(JsonObject body)
    {
        Collections.Add(("77", body["name"]!.GetValue<string>()));
        CollectionChannels["77"] = [];
        return AdminTvServer.Json(Collection("77", true), 201);
    }

    private HttpResponseMessage Replace(string id, JsonObject body)
    {
        CollectionChannels[id] = [.. body["channel_ids"]!.AsArray().Select(value => value!.GetValue<string>())];
        return AdminTvServer.Json(Collection(id, true));
    }
}

/// <summary>The section's controller over the made-up server, in a page that reads its source again when it is asked to.</summary>
internal sealed class AdminTvSourceChannelsBench : IDisposable
{
    public AdminMonitorKit Kit { get; } = AdminMonitorKit.Create();
    public AdminTvSourceChannelsServer Server { get; }
    public DashboardManualTime Time { get; } = new();
    public AdminMonitorAuthority Authority { get; }
    public MonitorAuthorityLease Lease { get; }
    public AdminTvSourceChannelsApi Api { get; }
    public AdminTvSourceChannelsController Controller { get; }
    public List<AdminTvListToast> Toasts { get; } = [];
    /// <summary>How often the section asked the page to read the source again.</summary>
    public int SourceAsked { get; private set; }

    public AdminTvSourceChannelsBench(AdminTvSourceChannelsServer? server = null)
    {
        Server = server ?? AdminTvSourceChannelsServer.With(3);
        Kit.Http.Respond = Server.RespondAsync;
        Authority = new(Kit.Client, Kit.Auth);
        Lease = Authority.Capture();
        Api = new(Kit.Client);
        Controller = new(Api, Lease, "s1", () =>
        {
            SourceAsked++;
            Controller?.Show(Server.Source(), [.. Server.Guides]);
        }, Time);
        Controller.Toast += Toasts.Add;
    }

    /// <summary>Runs a test on one thread of its own, as the page runs its section.</summary>
    public static void Run(Func<AdminTvSourceChannelsBench, Task> test, AdminTvSourceChannelsServer? server = null) => AdminTvPump.Run(async () =>
    {
        using var bench = new AdminTvSourceChannelsBench(server);
        await test(bench);
    });

    public void Show() => Controller.Show(Server.Source(), [.. Server.Guides]);

    public async Task OpenAsync()
    {
        Show();
        await SettleAsync();
    }

    public Task SettleAsync() => AdminTvPage.UntilAsync(() => Controller is { IsOpening: false, Settled: true, Working: false }, "the section to settle");

    /// <summary>Waits for one more read of the list than before.</summary>
    public async Task ReadAsync(Action act)
    {
        var before = Server.Reads.Count;
        act();
        await AdminTvPage.UntilAsync(() => Server.Reads.Count > before, "the list to be read");
        await SettleAsync();
    }

    public AdminTvSourceChannel Shown(string id) => Controller.Rows.Single(row => row.ChannelId == id);
    public string LastRead => string.Join('&', Server.Reads.Last().Select(pair => pair.Key + "=" + pair.Value));
    public IReadOnlyList<string> Said => [.. Toasts.Select(toast => toast.Kind + ": " + toast.Message)];

    public static void Same(string expected, JsonNode? actual) => Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), actual), actual?.ToJsonString());

    public void Dispose()
    {
        Controller.Dispose();
        Lease.Dispose();
        Authority.Dispose();
        Kit.Dispose();
    }
}
