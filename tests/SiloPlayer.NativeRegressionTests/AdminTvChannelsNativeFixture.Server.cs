using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;

/// <summary>The made-up lineup the Channels page is driven against. It filters, orders, pages by cursor and counts as the server does.</summary>
internal static partial class AdminTvChannelsNativeFixture
{
    private sealed class Realtime : IAdminRealtimeChannel
    {
        public int Leases;
        public WebSocketState CurrentState => WebSocketState.Open;
        public event Action<string, JsonElement>? SnapshotReceived { add { } remove { } }
        public event Action<string, string, JsonElement>? EventReceived;
        public event Action<WebSocketState>? StateChanged { add { } remove { } }
        public IDisposable Subscribe(params string[] channels)
        {
            if (!channels.Contains("tv_admin") || !channels.Contains("tv")) return new Release(() => { });
            Leases++;
            return new Release(() => Leases--);
        }
        public bool TryGetLatestSnapshot(string channel, out JsonElement snapshot) { snapshot = default; return false; }
        public void RaiseLineup(bool enabled, bool collections = false)
        {
            if (Leases == 0) return;
            if (enabled) EventReceived?.Invoke("tv", collections ? "tv.collections_changed" : "tv.guide_changed",
                JsonSerializer.SerializeToElement(new { lineup_revision = Guid.NewGuid().ToString("N") }));
            else EventReceived?.Invoke("tv_admin", "tv.admin_lineup_changed", JsonSerializer.SerializeToElement<object?>(null));
        }
        private sealed class Release(Action done) : IDisposable { private Action? _done = done; public void Dispose() { _done?.Invoke(); _done = null; } }
    }

    private sealed class Channel
    {
        public required int Place { get; init; }
        public required string Name { get; set; }
        public string? Number { get; set; }
        public string? Callsign { get; init; }
        public string? Rating { get; init; }
        public string? Color { get; init; }
        public string? Logo { get; init; }
        /// <summary>The live source, or null for a virtual channel.</summary>
        public string? Source { get; init; }
        public string? Group { get; init; }
        public bool Enabled { get; set; } = true;
        public bool Present { get; init; } = true;
        public bool Overridden { get; init; }
        public bool HasRule { get; init; }
        public bool Built { get; init; }
        public string[] Collections { get; set; } = [];
        public string Id => "ch-" + Place;
        public bool IsShown => Enabled && Present && (Source == null ? HasRule : Source != "src-2");
    }

    private sealed class Server : HttpMessageHandler
    {
        private const string Tv = "/api/v2/admin/tv/";
        private static readonly string[] Places = ["Harbour", "Meadow", "Northgate", "Lakeside", "Old Town", "Riverside", "Summit", "Westfield"];
        private static readonly string[] Kinds = ["News", "Drama", "Kitchen", "Comedy", "Nature", "Classics", "Music", "Travel", "Science"];

        public List<Channel> Lineup = Fresh();
        public readonly ConcurrentQueue<string> Requests = new();
        public readonly ConcurrentQueue<(string Op, JsonObject? Body)> Writes = new();
        public readonly Dictionary<string, byte[]> Pictures = [];
        public bool HasTv = true, HasLivePart = true, Enabled = true, LiveEnabled = true, Failing, FailChannels, HasSwitched = true;
        public int Watching;
        /// <summary>The lists wait for this before they are answered.</summary>
        public TaskCompletionSource? Hold;
        /// <summary>Who is watching waits for this.</summary>
        public TaskCompletionSource? HoldStreams;
        public List<(string Id, string Name)> Collections = [("c1", "Kids"), ("c2", "News and weather from the whole country"), ("c3", "Sports"), ("c4", "Movies"), ("c5", "Local")];

        public static List<Channel> Fresh()
        {
            var lineup = new List<Channel>
            {
                new() { Place = 1, Name = "Harbour News", Number = "1", Callsign = "HBN", Rating = "TV-PG", Source = "src-1", Group = "News", Logo = "light", Collections = ["c2"] },
                new() { Place = 2, Name = "Northgate Sports and Outdoors International Extra", Number = "2", Callsign = "NSOI", Source = "src-1", Group = "Sports and outdoor recreation, all regions", Collections = ["c3", "c1", "c4", "c5", "c2"] },
                new() { Place = 3, Name = "Midnight Movies", Number = "3", Rating = "R", Color = "purple", HasRule = true, Built = true, Collections = ["c4"] },
                new() { Place = 4, Name = "Lakeside Weather", Number = "4", Source = "src-1", Group = "News", Logo = "dark", Collections = ["c5", "c2"] },
                new() { Place = 5, Name = "Old Town Radio", Number = "4", Source = "src-1", Overridden = true, Color = "teal" },
                new() { Place = 6, Name = "Attic Antenna One", Number = "5.1", Callsign = "ATT", Source = "src-2" },
                new() { Place = 7, Name = "Saturday Cartoons", Number = "7", Rating = "TV-Y", Color = "amber", HasRule = true, Built = true, Collections = ["c1"] },
                new() { Place = 8, Name = "Decade Hits", Number = "8", HasRule = true },
                new() { Place = 9, Name = "Empty Shelf", Number = "9" },
                new() { Place = 10, Name = "Riverside Shopping", Number = "10", Source = "src-1", Enabled = false },
                new() { Place = 11, Name = "Westfield Classics", Number = "11", Source = "src-1", Present = false, Group = "Classics" },
                new() { Place = 12, Name = "\u05E2\u05E8\u05D5\u05E5 \u05D4\u05E0\u05DE\u05DC", Number = "12", Source = "src-1", Group = "International" },
            };
            for (var place = 13; place <= 130; place++)
                lineup.Add(new()
                {
                    Place = place, Name = Places[place % Places.Length] + " " + Kinds[place % Kinds.Length], Number = place.ToString(), Callsign = place % 4 == 0 ? "K" + place : null,
                    Source = place % 5 == 0 ? null : "src-1", HasRule = place % 5 == 0, Built = place % 5 == 0, Group = place % 3 == 0 ? Kinds[place % Kinds.Length] : null,
                    Collections = place % 6 == 0 ? ["c5"] : [],
                });
            return lineup;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            var op = request.Method.Method + " " + path;
            var text = request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct);
            Requests.Enqueue(request.Method.Method + " " + request.RequestUri.PathAndQuery);
            if (path.StartsWith("/pictures/"))
            {
                var picture = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Pictures[path.Split('/')[^1]]) };
                picture.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
                return picture;
            }
            var body = text.TrimStart().StartsWith('{') ? JsonNode.Parse(text)!.AsObject() : null;
            if (request.Method != HttpMethod.Get) Writes.Enqueue((op, body));
            if (path == "/api/v2/admin/system/build") return Reply(new() { ["display"] = "fixture", ["available"] = true });
            if (path == "/api/v2/admin/server/status") return Reply(new() { ["restart_required"] = false });
            if (path.StartsWith(Tv) && !HasTv) return Problem(404, "not_found", "No such route.");
            var query = Query(request.RequestUri.Query);
            if (Hold is { } hold && op == "GET " + Tv + "channels") await hold.Task.WaitAsync(ct);
            if (HoldStreams is { } streams && path == Tv + "streams") await streams.Task.WaitAsync(ct);
            return op switch
            {
                "GET " + Tv + "settings" => Reply(new() { ["enabled"] = Enabled, ["live_enabled"] = LiveEnabled }),
                "GET " + Tv + "channels" => FailChannels ? Problem(503, "unavailable", "The lineup is being rebuilt.") : List(query),
                "POST " + Tv + "channels" => CreateChannel(body!),
                "GET " + Tv + "channel-ids" => Ids(query),
                "GET " + Tv + "channel-numbers" => Reply(new() { ["next_number"] = "131", ["used_by"] = new JsonArray() }),
                "GET " + Tv + "sources" => !HasLivePart ? Problem(501, "not_implemented", "Not in this build.") : Items(
                    [new() { ["id"] = "src-1", ["name"] = "Harbour playlist", ["enabled"] = true, ["status"] = Failing ? "failed" : "ok", ["consecutive_failures"] = Failing ? 4 : 0 },
                     new() { ["id"] = "src-2", ["name"] = "Attic antenna", ["enabled"] = false, ["status"] = "ok" }]),
                "GET " + Tv + "sources/src-1/groups" => Groups(query),
                "GET " + Tv + "sources/src-2/groups" => Items([]),
                "GET " + Tv + "collections" => Items([.. Collections.Select(row => Collection(row.Id, false))]),
                "POST " + Tv + "collections" => Create(body!),
                "GET " + Tv + "streams" => !HasLivePart ? Problem(501, "not_implemented", "Not in this build.") : Reply(new()
                {
                    ["viewers"] = new JsonArray([.. Enumerable.Range(0, Watching).Select(_ => (JsonNode)new JsonObject { ["channel_id"] = "ch-1", ["state"] = "ready" })]),
                }),
                "GET /api/v2/tv/on-now" => OnNow(query),
                "GET /api/v2/admin/logs/audit" => Items(HasSwitched && query.GetValueOrDefault("action") == "tv_channel.switched" ? [Switched()] : []),
                "PATCH " + Tv + "channels/bulk" => Bulk(body!),
                "POST " + Tv + "channels/switch" => Switch(body!),
                "POST " + Tv + "channels/numbers" => Numbers(body!),
                _ when request.Method == HttpMethod.Get && path.StartsWith(Tv + "collections/") => Reply(Collection(path.Split('/')[^1], true)),
                _ when request.Method == HttpMethod.Put && path.StartsWith(Tv + "collections/") => Replace(path.Split('/')[^2], body!),
                _ when request.Method == HttpMethod.Delete && path.StartsWith(Tv + "channels/") => Remove(path.Split('/')[^1]),
                _ when path.EndsWith("/duplicate") => Reply(new() { ["id"] = "copy-1", ["name"] = "Midnight Movies (copy)", ["etag"] = "\"c\"" }, 201),
                _ => Items([]),
            };
        }

        private static Dictionary<string, string> Query(string text) => text.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.Split('=', 2)).GroupBy(part => part[0]).ToDictionary(part => part.Key, part => string.Join(',', part.Select(value => Uri.UnescapeDataString(value[1]))));

        private static HttpResponseMessage Reply(JsonObject body, int status = 200)
        {
            var response = new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
            response.Headers.TryAddWithoutValidation("ETag", "\"fixture\"");
            return response;
        }

        private static HttpResponseMessage Problem(int status, string type, string detail) => new((HttpStatusCode)status)
        {
            Content = new StringContent(new JsonObject { ["type"] = "https://silo.test/docs/api/v2/problems/" + type, ["title"] = type, ["status"] = status, ["detail"] = detail }.ToJsonString(),
                Encoding.UTF8, "application/problem+json"),
        };

        private static HttpResponseMessage Items(IEnumerable<JsonObject> items, string? next = null)
        {
            var page = new JsonObject { ["has_more"] = next != null };
            if (next != null) page["next_cursor"] = next;
            return Reply(new() { ["items"] = Array(items), ["page"] = page });
        }

        private static JsonArray Array(IEnumerable<JsonObject> items)
        {
            var array = new JsonArray();
            foreach (var item in items) array.Add((JsonNode)item);
            return array;
        }

        private static JsonArray Strings(IEnumerable<string> values)
        {
            var array = new JsonArray();
            foreach (var value in values) array.Add((JsonNode?)JsonValue.Create(value));
            return array;
        }

        private bool Shares(Channel row) => row.Number != null && row.IsShown && Lineup.Any(other => other != row && other.IsShown && other.Number == row.Number);

        private HttpResponseMessage CreateChannel(JsonObject body)
        {
            var row = new Channel { Place = Lineup.Count + 1, Name = body["name"]!.GetValue<string>(), Number = (Lineup.Count + 1).ToString(),
                Enabled = body["enabled"]!.GetValue<bool>(), HasRule = body["schedule_rule"] != null };
            Lineup.Add(row);
            var json = Json(row);
            json["warnings"] = new JsonArray("schedule_not_built");
            return Reply(json, 201);
        }

        private JsonObject Json(Channel row)
        {
            var json = new JsonObject
            {
                ["id"] = row.Id, ["etag"] = $"\"{row.Id}\"", ["name"] = row.Name, ["mode"] = row.Source == null ? "scheduled" : "live", ["enabled"] = row.Enabled, ["tags"] = new JsonArray(),
                ["schedule"] = new JsonObject(), ["collection_ids"] = Strings(row.Collections), ["shares_number"] = Shares(row),
                ["created_at"] = "2026-12-01T10:00:00.000Z", ["updated_at"] = "2026-12-01T10:00:00.000Z",
            };
            if (row.Number != null) json["number"] = row.Number;
            if (row.Callsign != null) json["callsign"] = row.Callsign;
            if (row.Rating != null) json["content_rating"] = row.Rating;
            if (row.Color != null) json["color"] = row.Color;
            if (row.Logo != null) json["logo_url"] = "https://tv.fixture.invalid/pictures/" + row.Logo;
            if (row.HasRule) json["schedule_rule"] = new JsonObject { ["ordering"] = "shuffle" };
            if (row.Built) json["schedule"] = new JsonObject { ["built_at"] = "2026-12-24T08:00:00.000Z", ["candidate_count"] = 212, ["horizon_at"] = "2027-01-08T08:00:00.000Z" };
            if (row.Source != null)
            {
                var live = new JsonObject
                {
                    ["source"] = new JsonObject { ["id"] = row.Source, ["name"] = row.Source == "src-1" ? "Harbour playlist" : "Attic antenna", ["enabled"] = row.Source == "src-1" },
                    ["present"] = row.Present, ["number_overridden"] = row.Overridden,
                };
                if (row.Group != null) live["source_group"] = row.Group;
                json["live"] = live;
            }
            return json;
        }

        private List<Channel> Keeps(Func<string, string?> of) => Lineup.Where(row =>
            (of("q") is not { } q || row.Name.Contains(q, StringComparison.OrdinalIgnoreCase))
            && (of("available") == null || row.IsShown)
            && (of("enabled") is not { } on || row.Enabled == (on == "true"))
            && (of("kind") is not { } kind || kind == "live" == (row.Source != null))
            && (of("source_id") is not { } source || row.Source == source)
            && (of("source_group") is not { } group || row.Group == group)
            && (of("collection_id") is not { } collection || row.Collections.Contains(collection))
            && (of("uncollected") == null || row.Collections.Length == 0)
            && (of("has_rule") is not { } rule || row.Source == null && row.HasRule == (rule == "true"))
            && (of("source_enabled") == null || row.Source == "src-2")
            && (of("shares_number") == null || Shares(row))
            && (of("ids") is not { } ids || ids.Split(',').Contains(row.Id))).ToList();

        private HttpResponseMessage List(Dictionary<string, string> query)
        {
            var kept = Keeps(query.GetValueOrDefault);
            if (query.GetValueOrDefault("sort") == "name") kept = [.. kept.OrderBy(row => row.Name, StringComparer.OrdinalIgnoreCase)];
            var from = int.Parse(query.GetValueOrDefault("cursor", "0"));
            var limit = int.Parse(query["limit"]);
            var page = new JsonObject { ["has_more"] = from + limit < kept.Count };
            if (from + limit < kept.Count) page["next_cursor"] = (from + limit).ToString();
            return Reply(new()
            {
                ["items"] = Array(kept.Skip(from).Take(limit).Select(Json)), ["page"] = page,
                ["counts"] = new JsonObject
                {
                    ["matching"] = kept.Count, ["total"] = Lineup.Count, ["enabled"] = Lineup.Count(row => row.Enabled), ["available"] = Lineup.Count(row => row.IsShown),
                },
            });
        }

        private HttpResponseMessage Ids(Dictionary<string, string> query)
        {
            var kept = Keeps(query.GetValueOrDefault);
            return Reply(new() { ["ids"] = Strings(kept.Select(row => row.Id)), ["matching"] = kept.Count });
        }

        private static HttpResponseMessage Groups(Dictionary<string, string> query)
        {
            string[] all = ["News", "Sports and outdoor recreation, all regions", "Classics", "International", .. Enumerable.Range(1, 70).Select(at => $"Region {at:00}")];
            var kept = all.Where(name => name.Contains(query.GetValueOrDefault("q", ""), StringComparison.OrdinalIgnoreCase)).ToArray();
            var from = int.Parse(query.GetValueOrDefault("cursor", "0"));
            var limit = int.Parse(query["limit"]);
            return Items(kept.Skip(from).Take(limit).Select(name => new JsonObject { ["name"] = name }), from + limit < kept.Length ? (from + limit).ToString() : null);
        }

        private HttpResponseMessage OnNow(Dictionary<string, string> query)
        {
            var now = DateTimeOffset.UtcNow;
            string Time(double minutes) => now.AddMinutes(minutes).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'");
            var from = query.TryGetValue("from_number", out var number) ? Math.Max(0, Lineup.FindIndex(row => row.Number == number)) : 0;
            // One channel has nothing on, and one's title does not fit.
            return Items(Lineup.Skip(from).Where(row => row.IsShown && row.Place != 7).Take(100).Select(row => new JsonObject
            {
                ["channel"] = new JsonObject { ["id"] = row.Id, ["name"] = row.Name },
                ["now"] = new JsonObject
                {
                    ["program"] = new JsonObject
                    {
                        ["title"] = row.Place == 2 ? "The long way round the northern coast in winter" : "Program " + row.Place, ["start_at"] = Time(-(row.Place % 9 + 1) * 5), ["end_at"] = Time(30),
                    },
                },
            })) is { } answer ? WithServerTime(answer, Time(0)) : null!;
        }

        private static HttpResponseMessage WithServerTime(HttpResponseMessage answer, string time)
        {
            var json = JsonNode.Parse(answer.Content.ReadAsStringAsync().GetAwaiter().GetResult())!.AsObject();
            json["server_time"] = time;
            return Reply(json);
        }

        private static JsonObject Switched()
        {
            static JsonObject Change(string field, string after) => new() { ["field"] = field, ["before"] = "", ["after"] = after };
            return new()
            {
                ["id"] = "1", ["timestamp"] = "2026-12-24T09:30:00.000Z", ["action"] = "tv_channel.switched",
                ["changes"] = new JsonArray(Change("enabled", "true"), Change("changed", "118"), Change("failed", "2")),
            };
        }

        private HttpResponseMessage Bulk(JsonObject body)
        {
            var rows = new List<JsonObject>();
            foreach (var item in body["items"]!.AsArray())
            {
                var row = Lineup.Single(row => row.Id == item!["id"]!.GetValue<string>());
                row.Enabled = item!["enabled"]!.GetValue<bool>();
                rows.Add(Json(row));
            }
            return Items(rows);
        }

        private HttpResponseMessage Switch(JsonObject body)
        {
            var filter = body["filter"] as JsonObject;
            var kept = Keeps(key => filter?[key]?.ToString().ToLowerInvariant());
            var on = body["enabled"]!.GetValue<bool>();
            var todo = kept.Where(row => row.Enabled != on).ToList();
            foreach (var row in todo) row.Enabled = on;
            return Reply(new() { ["matched"] = kept.Count, ["changed"] = todo.Count, ["failed"] = 0, ["warnings"] = new JsonArray(), ["failures"] = new JsonArray() });
        }

        private HttpResponseMessage Numbers(JsonObject body)
        {
            JsonObject Change(Channel row, int to, bool placed) => new()
            {
                ["channel_id"] = row.Id, ["name"] = row.Name, ["from"] = row.Number, ["to"] = to.ToString(), ["placed"] = placed, ["followed_source"] = row.Source != null, ["follows_source"] = false,
            };
            if (body["restore"] != null) return Reply(new() { ["written"] = true, ["changes"] = new JsonArray() });
            var ids = body["channel_ids"]!.AsArray().Select(id => id!.GetValue<string>()).ToArray();
            var changes = new List<JsonObject>();
            for (var at = 0; at < ids.Length; at++) changes.Add(Change(Lineup.Single(row => row.Id == ids[at]), 20 + at, true));
            // Those after them make room.
            foreach (var row in Lineup.Where(row => row.Place is >= 20 and < 50 && !ids.Contains(row.Id))) changes.Add(Change(row, row.Place + ids.Length, false));
            var written = body["plan"] != null;
            var answer = new JsonObject { ["written"] = written, ["changes"] = Array(changes) };
            if (!written) answer["plan"] = "plan-1";
            return Reply(answer);
        }

        private JsonObject Collection(string id, bool channels) => new()
        {
            ["id"] = id, ["etag"] = $"\"{id}\"", ["name"] = Collections.Single(row => row.Id == id).Name,
            ["channel_ids"] = Strings(channels ? Lineup.Where(row => row.Collections.Contains(id)).Select(row => row.Id) : []),
        };

        private HttpResponseMessage Create(JsonObject body)
        {
            Collections = [.. Collections, ("c9", body["name"]!.GetValue<string>())];
            return Reply(Collection("c9", true), 201);
        }

        private HttpResponseMessage Replace(string id, JsonObject body)
        {
            var ids = body["channel_ids"]!.AsArray().Select(value => value!.GetValue<string>()).ToHashSet();
            foreach (var row in Lineup.Where(row => ids.Contains(row.Id) && !row.Collections.Contains(id))) row.Collections = [.. row.Collections, id];
            return Reply(Collection(id, true));
        }

        private HttpResponseMessage Remove(string id)
        {
            Lineup.RemoveAll(row => row.Id == id);
            return new(HttpStatusCode.NoContent);
        }
    }
}
