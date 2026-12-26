using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SiloPlayer.Core.Services.Admin;

/// <summary>The made-up sources, guides, streams and jobs the Sources pages are driven against. Writes change them as the server does.</summary>
internal static partial class AdminTvSourcesNativeFixture
{
    private sealed class Realtime : IAdminRealtimeChannel
    {
        public WebSocketState CurrentState => WebSocketState.Open;
        public event Action<string, JsonElement>? SnapshotReceived { add { } remove { } }
        public event Action<string, string, JsonElement>? EventReceived { add { } remove { } }
        public event Action<WebSocketState>? StateChanged { add { } remove { } }
        public IDisposable Subscribe(params string[] channels) => new Release();
        public bool TryGetLatestSnapshot(string channel, out JsonElement snapshot) { snapshot = default; return false; }
        private sealed class Release : IDisposable { public void Dispose() { } }
    }

    private sealed class Server : HttpMessageHandler
    {
        private const string Tv = "/api/v2/admin/tv";
        private static readonly string[] Places = ["Harbour", "Meadow", "Northgate", "Lakeside", "Old Town", "Riverside", "Summit", "Westfield"];
        private static readonly string[] Kinds = ["News", "Drama", "Kitchen", "Comedy", "Nature", "Classics", "Music", "Travel", "Science"];

        private readonly ConcurrentDictionary<string, TaskCompletionSource> _held = new();
        private readonly object _gate = new();
        private int _made;
        public readonly ConcurrentQueue<(string Op, JsonObject? Body, string? IfMatch)> Calls = new();
        public bool HasTv = true, NotInBuild, Enabled = true, LiveEnabled = true, JobRunning, HasTuners = true, Restricted = true;
        /// <summary>Reads that answer 503.</summary>
        public readonly HashSet<string> Failing = [];
        public List<JsonObject> Sources = [], Guides = [];
        public JsonObject Streams = NoStreams();
        public JsonArray Played = [];
        public JsonObject? JobResult;
        public int RemovalDue, Shared;

        public Server() => Reset();

        /// <summary>Two sources and one guide whose rows are of the usual height.</summary>
        public void Reset()
        {
            (HasTv, NotInBuild, Enabled, LiveEnabled, JobRunning, HasTuners, RemovalDue, Shared, JobResult) = (true, false, true, true, false, true, 0, 0, null);
            Failing.Clear();
            Calls.Clear();
            Restricted = true;
            foreach (var op in _held.Keys) Release(op);
            Sources = [Source("s1"), Source("s2", ("name", "Attic antenna"), ("kind", "tuner"), ("enabled", false), ("address_origin", "http://192.168.1.50"), ("stream_limit", 2),
                ("channel_count", 38), ("present_count", 38), ("enabled_count", 24), ("present_enabled_count", 24), ("mapped_count", 20)),
                Source("s5", ("name", "\u05E2\u05E8\u05D5\u05E6\u05D9 \u05D4\u05E0\u05DE\u05DC"), ("address_origin", null), ("address_file", "lists/home.m3u"), ("stream_limit", 1), ("channel_count", 12), ("present_count", 11), ("enabled_count", 1), ("mapped_count", 0))];
            Guides = [Guide("g1")];
            Streams = NoStreams();
            Played = [];
        }

        /// <summary>A source that fails, one that holds its refresh, and a guide that lost listings beside those that do well.</summary>
        public void Trouble()
        {
            Sources.Add(Source("s3", ("name", "Northern cable with a name that is far longer than most"), ("status", "failed"), ("status_code", "denied"), ("consecutive_failures", 4), ("failing_since", Ago(60 * 26)),
                ("last_success_at", Ago(60 * 27)), ("next_retry_at", Ago(-42)), ("address_origin", "https://lists.northern-cable-television.example.test:8443")));
            Sources.Add(Source("s4", ("name", "Island feeds"), ("status", "held"), ("status_code", "shrank"), ("channel_count", 420), ("present_count", 420),
                ("held", new JsonObject { ["absent"] = 390, ["listed"] = 33, ["new"] = 3, ["since"] = Ago(95) })));
            Guides.Add(Guide("g2", ("name", "Island guide"), ("channels_lost", 46), ("channels_gained", 12)));
            Guides.Add(Guide("g3", ("name", "Spare guide"), ("enabled", false), ("status", "never_refreshed"), ("address_origin", null), ("address_file", "lists/spare.xml"), ("channel_count", 0), ("program_count", 0),
                ("last_refresh_at", null), ("last_success_at", null)));
        }

        public void Watch()
        {
            static JsonObject Ingest(string id, string channel, string source, string state, bool transcoding, bool first, long height, string video, string audio) => new()
            {
                ["id"] = id, ["channel_id"] = channel, ["source_id"] = source, ["state"] = state, ["height"] = height, ["interlaced"] = height == 1080, ["video_codec"] = video, ["audio_codec"] = audio,
                ["stops_first"] = first, ["transcoding"] = transcoding, ["outputs"] = new JsonArray(), ["owner_id"] = "o",
            };
            static JsonObject Viewer(int at, string ingest, string channel, string name, string user, string kind, int priority) => new()
            {
                ["session_id"] = "v" + at, ["ingest_id"] = ingest, ["channel_id"] = channel, ["channel_name"] = name, ["user_id"] = user, ["state"] = "ready", ["stream_kind"] = kind, ["stream_priority"] = priority,
            };
            Streams = new()
            {
                ["ingests"] = new JsonArray(Ingest("in-1", "ch-1", "s1", "ready", true, false, 1080, "mpeg2video", "ac3"), Ingest("in-2", "ch-2", "s1", "reconnecting", false, true, 720, "h264", "aac"),
                    Ingest("in-3", "ch-3", "s2", "grace", false, false, 480, "mpeg2video", "mp2")),
                ["viewers"] = new JsonArray(Viewer(1, "in-1", "ch-1", "Harbour News", "7", "reserved", 5), Viewer(2, "in-1", "ch-1", "Harbour News", "8", "conditional", 1),
                    Viewer(3, "in-2", "ch-2", "Northgate Sports and Outdoors International Extra", "9", "conditional", 1)),
                ["resting"] = new JsonArray(new JsonObject { ["channel_id"] = "ch-9", ["source_id"] = "s1", ["reason"] = "repeating_clip", ["until"] = Ago(-7) }),
                ["first_to_stop"] = new JsonArray(), ["scratch_bytes"] = 1610612736L, ["scratch_budget_bytes"] = 21474836480L,
            };
        }

        public void Play()
        {
            Played = [];
            for (var at = 0; at < 60; at++)
                Played.Add((JsonNode)new JsonObject
                {
                    ["channel_id"] = "ch-" + at, ["channel_name"] = at == 1 ? "Northgate Sports and Outdoors International Extra" : Places[at % 8] + " " + Kinds[at % 9], ["channel_number"] = (at + 1).ToString(),
                    ["source_name"] = at % 3 == 0 ? "Attic antenna" : "Harbour playlist", ["counted_sessions"] = at == 3 ? 0 : 12, ["counted_watched_seconds"] = 40000 - at * 300, ["stall_count"] = Math.Max(0, 14 - at * 3),
                    ["stalled_ms"] = Math.Max(0, 48000 - at * 9000), ["gap_seconds"] = at < 3 ? 12.4 - at : null, ["automatic_delay_seconds"] = 6, ["fixed_delay_seconds"] = at == 1 ? 12 : null,
                });
        }

        public static JsonObject NoStreams() => new()
        {
            ["ingests"] = new JsonArray(), ["viewers"] = new JsonArray(), ["resting"] = new JsonArray(), ["first_to_stop"] = new JsonArray(), ["scratch_bytes"] = 0, ["scratch_budget_bytes"] = 0,
        };

        public static string Ago(double minutes) => DateTimeOffset.UtcNow.AddMinutes(-minutes).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'");

        private static JsonObject With(JsonObject json, (string Name, JsonNode? Value)[] over)
        {
            foreach (var (name, value) in over) if (value == null) json.Remove(name); else json[name] = value;
            return json;
        }

        public static JsonObject Source(string id, params (string Name, JsonNode? Value)[] over) => With(new()
        {
            ["id"] = id, ["etag"] = $"\"{id}-1\"", ["name"] = "Harbour playlist", ["kind"] = "playlist", ["enabled"] = true, ["config_present"] = true, ["address_origin"] = "https://lists.example.test",
            ["stream_limit"] = 4, ["refresh_interval_seconds"] = 21600, ["number_mode"] = "source", ["number_start"] = 1, ["new_channels"] = "off", ["followed_groups"] = new JsonArray(),
            ["remove_unlisted_after_days"] = 7, ["changes_heavily"] = false, ["infer_program_kinds"] = true, ["status"] = "ok", ["channel_count"] = 1214, ["present_count"] = 1214, ["enabled_count"] = 186,
            ["present_enabled_count"] = 186, ["mapped_count"] = 160, ["unmapped_count"] = 1054, ["removal_due_count"] = 0, ["removal_stalled"] = false,
            ["last_refresh_at"] = Ago(75), ["last_success_at"] = Ago(75), ["created_at"] = Ago(90000), ["updated_at"] = Ago(75),
        }, over);

        public static JsonObject Guide(string id, params (string Name, JsonNode? Value)[] over) => With(new()
        {
            ["id"] = id, ["etag"] = $"\"{id}-1\"", ["name"] = "Harbour guide", ["enabled"] = true, ["config_present"] = true, ["address_origin"] = "https://guide.example.test",
            ["refresh_interval_seconds"] = 43200, ["status"] = "ok", ["channel_count"] = 312, ["program_count"] = 41250,
            ["last_refresh_at"] = Ago(130), ["last_success_at"] = Ago(130), ["created_at"] = Ago(90000), ["updated_at"] = Ago(130),
        }, over);

        public JsonObject Of(string id) => Sources.Concat(Guides).Single(row => row["id"]!.GetValue<string>() == id);

        /// <summary>The source as somebody else has left it.</summary>
        public void Touch(string id, params (string Name, JsonNode? Value)[] over)
        {
            lock (_gate)
            {
                var row = With(Of(id), over);
                row["etag"] = $"\"{id}-{++_made + 1}\"";
                row["updated_at"] = Ago(0);
            }
        }

        public void Hold(string op) => _held[op] = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Release(string op) { if (_held.TryRemove(op, out var held)) held.TrySetResult(); }
        public int Count(string op) => Calls.Count(call => call.Op == op);
        public (string Op, JsonObject? Body, string? IfMatch) Last(string op) => Calls.Last(call => call.Op == op);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            await Task.Yield();
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/v2/admin/system/build") return Reply(new() { ["display"] = "fixture", ["available"] = true });
            if (path == "/api/v2/admin/server/status") return Reply(new() { ["restart_required"] = false });
            if (path == "/api/v2/admin/users") return Items([new() { ["id"] = "7", ["username"] = "ana" }, new() { ["id"] = "8", ["username"] = "ben" }, new() { ["id"] = "9", ["username"] = "carmen" }]);
            if (!path.StartsWith(Tv + "/", StringComparison.Ordinal)) return Problem(404, "not_found", "No such route.");
            if (!HasTv) return Problem(404, "not_found", "No such route.");
            var op = request.Method.Method + " " + path[Tv.Length..];
            var text = request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct);
            var body = text.TrimStart().StartsWith('{') ? JsonNode.Parse(text)!.AsObject() : null;
            var validator = request.Headers.TryGetValues("If-Match", out var values) ? values.Single() : null;
            Calls.Enqueue((op + (request.RequestUri.Query.Contains("force=true") ? "?force=true" : ""), body, validator));
            if (_held.TryGetValue(op, out var hold)) await hold.Task.WaitAsync(ct);
            if (Failing.Contains(op)) return Problem(503, "unavailable", "The server is being restarted.");
            if (NotInBuild && op != "GET /settings") return Problem(501, "not_implemented", "Not in this build.");
            var query = Query(request.RequestUri.Query);
            var parts = path[(Tv.Length + 1)..].Split('/');
            // The test changes what is stored from its own thread.
            lock (_gate) return Answer(request.Method.Method, parts, query, body, validator);
        }

        private HttpResponseMessage Answer(string method, string[] parts, Dictionary<string, string> query, JsonObject? body, string? validator)
        {
            return (method, parts) switch
            {
                ("GET", ["settings"]) => Reply(new() { ["enabled"] = Enabled, ["live_enabled"] = LiveEnabled, ["import_dir"] = "/srv/silo/tv", ["scratch_max_bytes"] = 0, ["timeshift_window_seconds"] = 0 }),
                ("GET", ["sources"]) => Items(Sources),
                ("GET", ["guide-sources"]) => Items(Guides),
                ("POST", ["sources" or "guide-sources"]) => Create(parts[0] == "sources", body!),
                ("POST", ["sources", "tuner", "discover"]) => Items(HasTuners ? [new() { ["device_id"] = "20EF34AB", ["model"] = "Example Tuner Quatro", ["tuner_count"] = 4 },
                    new() { ["device_id"] = "104FA2C1", ["model"] = "Example Tuner Duo", ["tuner_count"] = 2, ["source_id"] = "s2" }] : []),
                ("POST", ["sources", "test"]) => Reply(Tested()),
                ("POST", [_, "lookup"]) => Reply(body!["url"]!.GetValue<string>().Contains("example.test/known") ? new JsonObject { ["id"] = "s1" } : new JsonObject()),
                ("GET", ["sources" or "guide-sources", var id]) => Sources.Concat(Guides).Any(row => row["id"]!.GetValue<string>() == id) ? Reply(Copy(Of(id))) : Problem(404, "not_found", "No such source."),
                ("PATCH", ["sources" or "guide-sources", var id]) => Patch(id, body!, validator),
                ("DELETE", ["sources" or "guide-sources", var id]) => Remove(id),
                ("POST", ["sources" or "guide-sources", var id, "refresh"]) => Refresh(id),
                ("POST", ["sources", _, "test"]) => Reply(Tested()),
                ("GET", ["sources", _, "removal-due"]) => Reply(new() { ["removal_due_count"] = RemovalDue }),
                ("GET", ["sources", _, "groups"]) => Groups(query),
                ("POST", ["sources", _, "groups", "lookup"]) => Reply(new() { ["groups"] = new JsonArray([.. body!["groups"]!.AsArray().Select(name => (JsonNode)Group(name!.GetValue<string>()))]) }),
                ("GET", ["guide-sources", _, "channels"]) => GuideChannels(query),
                ("GET", ["jobs", _]) => Reply(Job(JobRunning ? "running" : JobResult?["failure"] != null ? "failed" : "succeeded")),
                ("GET", ["streams"]) => Reply(Copy(Streams)),
                ("POST", ["streams", var id, "stop"]) => Stop(id),
                ("GET", ["live", "performance"]) => Reply(new() { ["channels"] = Played.DeepClone() }),
                ("PUT", ["channels", var id, "delay"]) => Delay(id, body!),
                ("GET", ["channels"]) => Reply(new() { ["items"] = new JsonArray(), ["page"] = new JsonObject { ["has_more"] = false }, ["counts"] = new JsonObject { ["matching"] = Shared, ["total"] = 0, ["enabled"] = 0, ["available"] = 0 } }),
                ("GET", ["channels", var id]) => id == "ch-3" ? Reply(new() { ["id"] = id, ["name"] = "Riverside Shopping" }) : Problem(404, "not_found", "No such channel."),
                ("GET", ["collections"]) => Items([new() { ["id"] = "c1", ["name"] = "Kids" }]),
                ("GET", ["access", "reach"]) => Reach(),
                _ => Problem(404, "not_found", "No such route."),
            };
        }

        private static JsonObject Copy(JsonObject json) => (JsonObject)json.DeepClone();

        private static Dictionary<string, string> Query(string text) => text.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.Split('=', 2)).ToDictionary(part => part[0], part => Uri.UnescapeDataString(part[1]));

        private static HttpResponseMessage Reply(JsonObject body, int status = 200) => new((HttpStatusCode)status) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };

        private static HttpResponseMessage Problem(int status, string type, string detail) => new((HttpStatusCode)status)
        {
            Content = new StringContent(new JsonObject { ["type"] = "https://silo.test/docs/api/v2/problems/" + type, ["title"] = type, ["status"] = status, ["detail"] = detail }.ToJsonString(),
                Encoding.UTF8, "application/problem+json"),
        };

        private static HttpResponseMessage Items(IEnumerable<JsonObject> items, string? next = null)
        {
            var page = new JsonObject { ["has_more"] = next != null };
            if (next != null) page["next_cursor"] = next;
            return Reply(new() { ["items"] = new JsonArray([.. items.Select(item => (JsonNode)Copy(item))]), ["page"] = page });
        }

        private static JsonObject Tested() => new()
        {
            ["ok"] = true, ["channel_count"] = 1214, ["capacity"] = 4,
            ["rejected"] = new JsonArray(new JsonObject { ["reason"] = "stored_file", ["count"] = 8200 }, new JsonObject { ["reason"] = "duplicate", ["count"] = 3 }),
        };

        private HttpResponseMessage Create(bool channels, JsonObject body)
        {
            var id = "new-" + ++_made;
            var row = channels
                ? Source(id, ("kind", body["kind"]!.GetValue<string>()), ("channel_count", 0), ("present_count", 0), ("enabled_count", 0), ("present_enabled_count", 0), ("mapped_count", 0), ("status", "never_refreshed"), ("last_refresh_at", null), ("last_success_at", null))
                : Guide(id, ("channel_count", 0), ("program_count", 0), ("status", "never_refreshed"), ("last_refresh_at", null), ("last_success_at", null));
            row["name"] = body["name"]!.GetValue<string>();
            row["enabled"] = body["enabled"]!.GetValue<bool>();
            row["updated_at"] = Ago(0);
            (channels ? Sources : Guides).Add(row);
            return Reply(Copy(row), 201);
        }

        private HttpResponseMessage Patch(string id, JsonObject body, string? validator)
        {
            var row = Of(id);
            if (validator != row["etag"]!.GetValue<string>()) return Problem(412, "precondition_failed", "The source changed.");
            foreach (var (name, value) in body)
                if (name is not ("playlist" or "tuner" or "url" or "file")) row[name] = value?.DeepClone();
                else { row["address_origin"] = "https://moved.example.test"; row.Remove("address_file"); row["status"] = "never_refreshed"; }
            Touch(id);
            var answer = Copy(row);
            if (body.ContainsKey("followed_groups")) answer["turned_on"] = 42;
            return Reply(answer);
        }

        private HttpResponseMessage Remove(string id)
        {
            Sources.RemoveAll(row => row["id"]!.GetValue<string>() == id);
            Guides.RemoveAll(row => row["id"]!.GetValue<string>() == id);
            return new(HttpStatusCode.NoContent);
        }

        private string _jobOf = "s1";
        private HttpResponseMessage Refresh(string id)
        {
            _jobOf = id;
            JobRunning = true;
            JobResult = null;
            return Reply(Job("queued"), 202);
        }

        private JsonObject Job(string state)
        {
            var guide = Guides.Any(row => row["id"]!.GetValue<string>() == _jobOf);
            var job = new JsonObject { ["id"] = "j1", ["kind"] = guide ? "guide_refresh" : "source_refresh", ["target_id"] = _jobOf, ["state"] = state, ["forced"] = false, ["created_at"] = Ago(0) };
            if (state is "succeeded" or "failed")
                foreach (var (name, value) in JobResult ?? (guide ? new JsonObject { ["publish"] = new JsonObject { ["channels"] = 312, ["programs"] = 41980, ["capped"] = 0 } }
                    : new JsonObject { ["refresh"] = new JsonObject { ["added"] = 6, ["updated"] = 31, ["unchanged"] = 1183, ["absent"] = 2, ["removed"] = 0 } })) job[name] = value?.DeepClone();
            return job;
        }

        /// <summary>The refresh ends: the source was read, and holds this now.</summary>
        public void FinishJob(params (string Name, JsonNode? Value)[] over)
        {
            Touch(_jobOf, [("status", "ok"), ("last_refresh_at", Ago(0)), ("last_success_at", Ago(0)), .. over]);
            JobRunning = false;
        }

        private static JsonObject Group(string name)
        {
            var at = name.Length == 0 ? 3 : name.Sum(letter => (int)letter) % 90 + 4;
            return new() { ["name"] = name, ["channel_count"] = at, ["present_count"] = at, ["enabled_count"] = at / 3 };
        }

        private static HttpResponseMessage Groups(Dictionary<string, string> query)
        {
            string[] all = ["", "News", "Sports and outdoor recreation from every region of the country, in two languages", "Movies", "Kids", .. Enumerable.Range(1, 70).Select(at => $"Region {at:00}")];
            return Page([.. all.Where(name => name.Contains(query.GetValueOrDefault("q", ""), StringComparison.OrdinalIgnoreCase))], query, Group);
        }

        private static HttpResponseMessage GuideChannels(Dictionary<string, string> query) =>
            Page([.. Enumerable.Range(0, 312).Select(at => Places[at % 8] + " " + Kinds[at % 9] + " " + at).Where(name => name.Contains(query.GetValueOrDefault("q", ""), StringComparison.OrdinalIgnoreCase))], query,
                name => new() { ["key"] = name.ToLowerInvariant().Replace(' ', '.') + ".example.test", ["display_names"] = new JsonArray(name, name + " HD") });

        private static HttpResponseMessage Page(string[] all, Dictionary<string, string> query, Func<string, JsonObject> make)
        {
            var from = int.Parse(query.GetValueOrDefault("cursor", "0"));
            var limit = int.Parse(query["limit"]);
            return Items(all.Skip(from).Take(limit).Select(make), from + limit < all.Length ? (from + limit).ToString() : null);
        }

        private HttpResponseMessage Stop(string id)
        {
            var left = Streams["ingests"]!.AsArray().Where(row => row!["id"]!.GetValue<string>() != id).Select(row => row!.DeepClone()).ToArray();
            var viewers = Streams["viewers"]!.AsArray().Where(row => row!["ingest_id"]!.GetValue<string>() != id).Select(row => row!.DeepClone()).ToArray();
            Streams["ingests"] = new JsonArray(left);
            Streams["viewers"] = new JsonArray(viewers);
            return new(HttpStatusCode.NoContent);
        }

        private HttpResponseMessage Delay(string id, JsonObject body)
        {
            foreach (var row in Played) if (row!["channel_id"]!.GetValue<string>() == id) row["fixed_delay_seconds"] = body["fixed_delay_seconds"]?.DeepClone();
            return new(HttpStatusCode.NoContent);
        }

        private HttpResponseMessage Reach()
        {
            if (!Restricted)
                return Reply(new() { ["mode"] = "everyone", ["channels"] = 186, ["items"] = new JsonArray(), ["page"] = new JsonObject { ["has_more"] = false }, ["target"] = new JsonObject { ["kind"] = "source", ["source_id"] = "s1" } });
            static JsonObject Who(string kind, string name, string? user, bool whole, params JsonNode[] via)
            {
                var subject = new JsonObject { ["kind"] = kind, ["name"] = name, ["child"] = kind == "profile" };
                if (user != null) subject["user_name"] = user;
                return new() { ["subject"] = subject, ["whole"] = whole, ["via"] = new JsonArray(via) };
            }
            return Reply(new()
            {
                ["mode"] = "selected", ["channels"] = 186, ["page"] = new JsonObject { ["has_more"] = false }, ["target"] = new JsonObject { ["kind"] = "source", ["source_id"] = "s1" },
                ["items"] = new JsonArray(Who("group", "Family", null, true, new JsonObject { ["kind"] = "all" }), Who("user", "ana", null, true, new JsonObject { ["kind"] = "source", ["source_id"] = "s1" }),
                    Who("profile", "Mia", "ben", false, new JsonObject { ["kind"] = "collection", ["collection_id"] = "c1" }, new JsonObject { ["kind"] = "source_group", ["source_id"] = "s1", ["group"] = "Kids" })),
            });
        }
    }
}
