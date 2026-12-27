using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json.Nodes;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Core.Services.Tv;

namespace SiloPlayer.Tests;

/// <summary>
/// A made-up server as the schedule section of a channel's page asks it: the preview of a rule, library collections, libraries, shows and their seasons.
/// </summary>
internal sealed class AdminTvScheduleServer
{
    public const string Preview = "preview", Count = "count", Collections = "collections", Libraries = "libraries", Shows = "shows", Title = "title", Seasons = "seasons";

    public ConcurrentQueue<(string Op, string Path, JsonObject? Body)> Calls { get; } = new();
    /// <summary>Answers an operation in place of the server; null lets the server answer.</summary>
    public ConcurrentDictionary<string, Func<JsonObject?, HttpResponseMessage?>> Answers { get; } = new();
    /// <summary>An operation waits for this before it is answered.</summary>
    public ConcurrentDictionary<string, Task> Held { get; } = new();

    public JsonArray CollectionList { get; } = JsonNode.Parse("""
        [{"id":"lc_1","title":"Staff picks","collection_type":"manual","query_definition":null,"source_config":null},
         {"id":"lc_2","title":"Best of the decade","collection_type":"mdblist","query_definition":null,"source_config":{}},
         {"id":"lc_3","title":"Unwatched films","collection_type":"smart","query_definition":{"media_scope":"movie","groups":[{"rules":[{"field":"watched"}]}]}},
         {"id":"lc_4","title":"New comedies","collection_type":"smart","query_definition":{"media_scope":"movie","groups":[]}},
         {"id":"lc_5","title":"Popular films","collection_type":"tmdb","query_definition":null,"source_config":{"mode":"tmdb_list"}}]
        """)!.AsArray();

    public JsonArray LibraryList { get; } = JsonNode.Parse("""
        [{"id":"1","name":"Films","type":"movies"},{"id":"2","name":"Shows","type":"series"},{"id":"3","name":"Audiobooks","type":"audiobooks"}]
        """)!.AsArray();

    /// <summary>A preview as the server answers one: a film, an episode and a run of short clips.</summary>
    public static JsonObject PreviewAnswer(string overrides = "{}")
    {
        var preview = JsonNode.Parse("""
            {"count_only":false,"title_count":8,"movie_count":7,"series_count":1,"episode_count":12,"candidate_count":19,"truncated":false,"airtime":[],"capped":false,
             "runtime_seconds":84240,"repeats_after_seconds":84240,"from":"2026-01-02T19:00:00Z","to":"2026-01-03T19:00:00Z","slots":[
              {"kind":"program","start_at":"2026-01-02T19:00:00Z","end_at":"2026-01-02T20:36:00Z","program_count":1,"media_item_id":"m1","media_type":"movie","title":"Night Harbor","year":1968,"content_rating":"R"},
              {"kind":"program","start_at":"2026-01-02T20:36:00Z","end_at":"2026-01-02T21:20:00Z","program_count":1,"media_item_id":"e1","media_type":"episode","title":"Cold Meridian","subtitle":"Pilot","season_number":1,"episode_number":1},
              {"kind":"block","start_at":"2026-01-02T21:20:00Z","end_at":"2026-01-02T21:50:00Z","program_count":14}]}
            """)!.AsObject();
        foreach (var (key, value) in JsonNode.Parse(overrides)!.AsObject()) preview[key] = value?.DeepClone();
        return preview;
    }

    public IEnumerable<JsonObject> BodiesOf(string op) => Calls.Where(call => call.Op == op).Select(call => call.Body!);
    public int CountOf(string op) => Calls.Count(call => call.Op == op);

    public static HttpResponseMessage Busy(int? after = null)
    {
        var response = AdminTvServer.Problem(503, "busy", "No room.");
        if (after != null) response.Headers.TryAddWithoutValidation("Retry-After", after.Value.ToString(CultureInfo.InvariantCulture));
        return response;
    }

    public async Task<HttpResponseMessage> RespondAsync(HttpRequestMessage request, CancellationToken ct)
    {
        // An answer never comes in the moment it is asked for.
        await Task.Yield();
        var path = request.RequestUri!.AbsolutePath;
        var body = request.Content == null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(ct)) as JsonObject;
        var op = path switch
        {
            "/api/v2/admin/tv/schedule-rule-preview" => body?["count_only"]?.GetValue<bool>() == true ? Count : Preview,
            "/api/v2/admin/collections" => Collections,
            "/api/v2/libraries" => Libraries,
            "/api/v2/catalog/query" => Shows,
            _ when path.StartsWith("/api/v2/catalog/items/", StringComparison.Ordinal) => Title,
            _ when path.EndsWith("/seasons", StringComparison.Ordinal) => Seasons,
            _ => path,
        };
        Calls.Enqueue((op, request.Method + " " + request.RequestUri.PathAndQuery, body));
        if (Held.TryGetValue(op, out var held)) await held.WaitAsync(ct);
        if (Answers.TryGetValue(op, out var answer) && answer(body) is { } given) return given;
        return op switch
        {
            Preview => AdminTvServer.Json(PreviewAnswer()),
            Count => AdminTvServer.Json(PreviewAnswer("""{"count_only":true,"title_count":9,"candidate_count":0,"slots":[]}""")),
            Collections => AdminTvServer.Json(new() { ["groups"] = new JsonArray(), ["items"] = CollectionList.DeepClone() }),
            Libraries => AdminTvServer.Json(new() { ["items"] = LibraryList.DeepClone() }),
            Shows => AdminTvServer.Json(new() { ["items"] = JsonNode.Parse("""[{"content_id":"series:a","title":"Quiet Harbor","year":2019,"type":"series"},{"content_id":"series:b","title":"Harbor Lights","type":"series"}]""") }),
            Title => AdminTvServer.Json(new() { ["content_id"] = "x", ["title"] = "Show " + Uri.UnescapeDataString(path[(path.LastIndexOf('/') + 1)..]) }),
            Seasons => AdminTvServer.Json(JsonNode.Parse("""{"items":[{"season_number":0},{"season_number":1},{"season_number":2},{"season_number":3}]}""")!.AsObject()),
            _ => AdminTvServer.Problem(404, "not_found", "No such route: " + path),
        };
    }
}

/// <summary>The section over the made-up server, on a clock a test moves.</summary>
internal sealed class AdminTvScheduleBench : IDisposable
{
    public const long FirstSeed = 99;
    public AdminMonitorKit Kit { get; } = AdminMonitorKit.Create();
    public AdminTvScheduleServer Server { get; }
    public DashboardManualTime Time { get; } = new();
    public AdminMonitorAuthority Authority { get; }
    public MonitorAuthorityLease Owner { get; }
    public AdminTvScheduleApi Api { get; }
    public AdminTvScheduleController Section { get; private set; } = null!;
    public int Changes { get; private set; }

    public AdminTvScheduleBench(AdminTvScheduleServer? server = null)
    {
        Server = server ?? new();
        Kit.Http.Respond = Server.RespondAsync;
        Authority = new(Kit.Client, Kit.Auth);
        Owner = Authority.Capture();
        Api = new(Kit.Client, Time);
    }

    public static LiveTimeText Times { get; } = new("UTC", "12h", CultureInfo.GetCultureInfo("en-US"));

    public static void Run(Func<AdminTvScheduleBench, Task> test, AdminTvScheduleServer? server = null) => AdminTvPump.Run(async () =>
    {
        using var bench = new AdminTvScheduleBench(server);
        await test(bench);
    });

    /// <summary>Opens the section and waits for what it is made from.</summary>
    public async Task<AdminTvScheduleController> OpenAsync(string? storedRule = null, string? channelId = null, bool airing = false, string? preset = null, bool settle = true)
    {
        Section?.Dispose();
        Section = new(Api, Owner, channelId ?? (storedRule == null ? null : "7"), storedRule == null ? null : JsonNode.Parse(storedRule)!.AsObject(), airing, preset, Times, Time, FirstSeed);
        Section.Changed += () => Changes++;
        Section.Start();
        if (settle) await AdminTvPage.UntilAsync(() => Section.Collections != null && Section.Libraries.Count > 0 && !Section.Preview.IsWorking, "the section to open");
        return Section;
    }

    /// <summary>Lets the pauses after an edit pass, and waits for the preview of it.</summary>
    public async Task PreviewAsync()
    {
        Time.Advance(AdminTvSchedulePreviewer.PreviewRest);
        await AdminTvPage.UntilAsync(() => !Section.Preview.IsWorking, "the preview");
    }

    public void Dispose()
    {
        Section?.Dispose();
        Owner.Dispose();
        Authority.Dispose();
        Kit.Dispose();
    }
}
