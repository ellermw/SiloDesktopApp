using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SiloPlayer.Core.Services.Admin;

/// <summary>The made-up source whose channels the section is driven against. It filters, pages by cursor, counts, switches and matches as the server does.</summary>
internal static partial class AdminTvSourceChannelsNativeFixture
{
    private sealed class Realtime : IAdminRealtimeChannel
    {
        public WebSocketState CurrentState => WebSocketState.Open;
        public event Action<string, JsonElement>? SnapshotReceived { add { } remove { } }
        public event Action<string, string, JsonElement>? EventReceived;
        public event Action<WebSocketState>? StateChanged { add { } remove { } }
        public int Handlers => EventReceived?.GetInvocationList().Length ?? 0;
        public int Active { get; private set; }
        public IDisposable Subscribe(params string[] channels)
        {
            Check(channels is ["tv_admin", "tv"], "the source section subscribes to both TV channels");
            Active++;
            return new Release(this);
        }
        public bool TryGetLatestSnapshot(string channel, out JsonElement snapshot) { snapshot = default; return false; }
        private sealed class Release(Realtime owner) : IDisposable { public void Dispose() => owner.Active--; }
    }

    private sealed class Channel
    {
        public required int Place { get; init; }
        public required string Name { get; set; }
        public string? Number { get; set; }
        public string? SourceNumber { get; init; }
        public string? Group { get; init; }
        public string? Logo { get; init; }
        public string? Kind { get; set; }
        public bool Enabled { get; set; } = true;
        public bool Present { get; set; } = true;
        public long? RemovalInSeconds { get; init; }
        public (string Video, string Audio)? Unplayable { get; init; }
        public string Match { get; set; } = "none";
        public string? GuideSource { get; set; }
        public string? Key { get; set; }
        public long Placeholder { get; set; } = 3600;
        public int Version { get; set; } = 1;

        public string Id => "ch-" + Place;
        public string Etag => $"\"{Id}-{Version}\"";
        public bool HasGuide => Match is "override" or "guide_id" or "name";
    }

    private sealed class Server : HttpMessageHandler
    {
        private const string Tv = "/api/v2/admin/tv";
        private const string Src = Tv + "/sources/s1";
        private static readonly string[] Places = ["Harbour", "Meadow", "Northgate", "Lakeside", "Old Town", "Riverside", "Summit", "Westfield"];
        private static readonly string[] Kinds = ["News", "Drama", "Kitchen", "Comedy", "Nature", "Classics", "Music", "Travel", "Science"];

        public List<Channel> List = Fresh();
        public List<JsonObject> Guides = [Guide()];
        public readonly ConcurrentQueue<(string Op, JsonObject? Body, string? IfMatch)> Writes = new();
        public readonly Dictionary<string, byte[]> Pictures = [];
        public bool SourceEnabled = true, HasGroups = true, FailChannels, FailGroups;
        /// <summary>Who is watching which channel.</summary>
        public List<string> Watched = [];
        public List<(string Id, string Name)> Collections = [("c1", "Kids"), ("c2", "News and weather from the whole country"), ("c3", "Sports")];
        /// <summary>The next whole switch finds another number of channels than was shown.</summary>
        public bool CountChanges;
        /// <summary>The next write of a channel finds it changed; then it is as this says.</summary>
        public Action<Channel>? ChangedElsewhere;
        /// <summary>The state a guide refresh ends with; null while it runs.</summary>
        public string? RefreshEnds = "succeeded";
        // Each of these answers waits for its own hold.
        public TaskCompletionSource? HoldChannels, HoldStreams, HoldSuggestions, HoldSearch, HoldEdit;

        public static TaskCompletionSource Hold() => new(TaskCreationOptions.RunContinuationsAsynchronously);

        public static JsonObject Guide(string id = "g1", string name = "Example guide", string status = "ok", bool enabled = true, bool read = true)
        {
            var guide = new JsonObject
            {
                ["id"] = id, ["etag"] = $"\"{id}\"", ["name"] = name, ["enabled"] = enabled, ["config_present"] = true, ["status"] = status, ["channel_count"] = 400, ["program_count"] = 90000,
            };
            if (read) guide["last_success_at"] = "2026-12-25T08:00:00.000Z";
            if (status == "failed") guide["consecutive_failures"] = 4;
            return guide;
        }

        public static List<Channel> Fresh()
        {
            var list = new List<Channel>
            {
                new() { Place = 1, Name = "Harbour News", Number = "1", SourceNumber = "1", Group = "News", Logo = "light", Match = "guide_id", GuideSource = "g1", Key = "harbour.news" },
                new()
                {
                    Place = 2, Name = "Northgate Sports and Outdoors International Extra with a long tail", Number = "2.1", SourceNumber = "102", Group = "Sports and outdoor recreation, all regions",
                    Match = "override", GuideSource = "g1", Key = "northgate.sports.and.outdoors.international.extra.example",
                },
                new() { Place = 3, Name = "Lakeside Weather", Number = "3", SourceNumber = "3", Group = "News", Logo = "dark" },
                new() { Place = 4, Name = "Old Town Radio", Number = "4", SourceNumber = "4", Group = "Music", Match = "shared_guide_id", Enabled = false },
                new() { Place = 5, Name = "Westfield Classics", Number = "5", Group = "Classics", Match = "name", GuideSource = "g1", Key = "westfield.classics", Present = false, RemovalInSeconds = 400_000 },
                new() { Place = 6, Name = "Attic Antenna One", Number = "6", Match = "off", Present = false, Enabled = false },
                new() { Place = 7, Name = "Summit Cinema UHD", Number = "7", Group = "Movies", Match = "guide_id", GuideSource = "g1", Key = "summit.cinema", Unplayable = ("hevc", "ac4"), Enabled = false },
                new() { Place = 8, Name = "\u05E2\u05E8\u05D5\u05E5 \u05D4\u05E0\u05DE\u05DC", Number = "8", Group = "International", Match = "name", GuideSource = "g1", Key = "namal.tv" },
                new() { Place = 9, Name = "Meadow Kitchen" },
            };
            for (var place = 10; place <= 130; place++)
                list.Add(new()
                {
                    Place = place, Name = Places[place % Places.Length] + " " + Kinds[place % Kinds.Length], Number = place.ToString(), SourceNumber = place.ToString(), Enabled = place % 4 != 0,
                    Group = place % 3 == 0 ? Kinds[place % Kinds.Length] : "News", Match = place % 5 == 0 ? "none" : "guide_id", GuideSource = place % 5 == 0 ? null : "g1",
                    Key = place % 5 == 0 ? null : "station." + place,
                });
            return list;
        }

        public Channel Row(int place) => List.Single(row => row.Place == place);

        public JsonObject Source() => new()
        {
            ["id"] = "s1", ["etag"] = "\"s1\"", ["kind"] = "playlist", ["name"] = "Harbour playlist", ["enabled"] = SourceEnabled, ["number_mode"] = "source", ["status"] = "ok",
            ["config_present"] = true, ["refresh_interval_seconds"] = 21600, ["remove_unlisted_after_days"] = 7,
            ["present_count"] = List.Count(row => row.Present), ["present_enabled_count"] = List.Count(row => row.Present && row.Enabled),
            ["channel_count"] = List.Count, ["enabled_count"] = List.Count(row => row.Enabled), ["mapped_count"] = List.Count(row => row.HasGuide),
            ["unmapped_count"] = List.Count(row => !row.HasGuide), ["last_refresh_at"] = "2026-12-24T08:00:00.000Z", ["last_success_at"] = "2026-12-24T08:00:00.000Z",
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            var op = request.Method.Method + " " + path;
            var text = request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct);
            if (path.StartsWith("/pictures/"))
            {
                var picture = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Pictures[path.Split('/')[^1]]) };
                picture.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
                return picture;
            }
            var body = text.TrimStart().StartsWith('{') ? JsonNode.Parse(text)!.AsObject() : null;
            var match = request.Headers.TryGetValues("If-Match", out var values) ? values.Single() : null;
            if (request.Method != HttpMethod.Get) Writes.Enqueue((op, body, match));
            var query = Query(request.RequestUri.Query);
            var hold = op == $"GET {Src}/channels" ? HoldChannels : op == $"GET {Tv}/streams" ? HoldStreams : op.EndsWith("/guide-suggestions") ? HoldSuggestions
                : op.StartsWith($"GET {Tv}/guide-sources/") ? HoldSearch : op == $"PATCH {Tv}/channels/bulk" ? HoldEdit : null;
            if (hold != null) await hold.Task.WaitAsync(ct);
            return op switch
            {
                $"GET {Tv}/sources" => Items([Source()]),
                $"GET {Src}" => Reply(Source()),
                $"GET {Tv}/access/reach" => Reply(new()
                {
                    ["mode"] = "everyone", ["channels"] = List.Count(row => row.Enabled), ["target"] = new JsonObject { ["kind"] = "source", ["source_id"] = "s1" },
                    ["items"] = new JsonArray(), ["page"] = new JsonObject { ["has_more"] = false },
                }),
                $"GET {Tv}/guide-sources" => Items(Guides.Select(guide => guide.DeepClone().AsObject())),
                $"GET {Src}/channels" => FailChannels ? Problem(503, "unavailable", "The source is being read.")
                    : Paged([.. Keeps(query.GetValueOrDefault).Select(row => Json(row))], query, counts: true),
                $"POST {Src}/channels/switch" => Switch(body!),
                $"GET {Src}/groups" => FailGroups ? Problem(503, "unavailable", "The source is being read.") : Paged([.. Groups()
                    .Where(name => name.Contains(query.GetValueOrDefault("q", ""), StringComparison.OrdinalIgnoreCase)).Select(name => new JsonObject { ["name"] = name })], query),
                $"POST {Src}/groups/lookup" => Reply(new() { ["groups"] = Array(Groups().Where(name => name == body!["groups"]![0]!.GetValue<string>()).Select(name => new JsonObject { ["name"] = name })) }),
                $"GET {Tv}/settings" => Reply(new() { ["enabled"] = true, ["live_enabled"] = true }),
                $"GET {Tv}/streams" => Reply(new() { ["viewers"] = Array(Watched.Select(id => new JsonObject { ["channel_id"] = id, ["state"] = "ready" })) }),
                $"GET {Tv}/channels" => Reply(new()
                {
                    ["items"] = new JsonArray(), ["page"] = new JsonObject { ["has_more"] = false },
                    ["counts"] = new JsonObject { ["matching"] = 0, ["total"] = 130, ["enabled"] = 100, ["available"] = 100 },
                }),
                $"PATCH {Tv}/channels/bulk" => Edit(body!["items"]![0]!.AsObject()),
                $"GET {Tv}/collections" => Items([.. Collections.Select(row => Collection(row.Id))]),
                $"POST {Tv}/collections" => Create(body!),
                _ when op.StartsWith($"GET {Tv}/collections/") => Reply(Collection(path.Split('/')[^1])),
                _ when op.StartsWith($"PUT {Tv}/collections/") => Reply(Collection(path.Split('/')[^2])),
                _ when op.EndsWith("/guide-suggestions") => Suggestions(path.Split('/')[^2]),
                _ when op.StartsWith($"PUT {Tv}/channels/") && op.EndsWith("/guide") => SetGuide(List.Single(row => row.Id == path.Split('/')[^2]), body!, match),
                _ when op.StartsWith($"GET {Tv}/guide-sources/") => GuidePage(path.Split('/')[^2], query),
                _ when op.StartsWith($"POST {Tv}/guide-sources/") || op.StartsWith($"GET {Tv}/jobs/") => Reply(new() { ["id"] = "job-1", ["state"] = RefreshEnds ?? "running" }),
                _ => Problem(404, "not_found", "No such route: " + op),
            };
        }

        private static Dictionary<string, string> Query(string text) => text.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.Split('=', 2)).DistinctBy(part => part[0]).ToDictionary(part => Uri.UnescapeDataString(part[0]), part => Uri.UnescapeDataString(part[1]));

        private static HttpResponseMessage Reply(JsonObject body, int status = 200) =>
            new((HttpStatusCode)status) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };

        private static HttpResponseMessage Problem(int status, string type, string detail, string? code = null)
        {
            var body = new JsonObject { ["type"] = "https://silo.test/docs/api/v2/problems/" + type, ["title"] = type, ["status"] = status, ["detail"] = detail };
            if (code != null) body["errors"] = new JsonArray(new JsonObject { ["detail"] = detail, ["location"] = "body", ["code"] = code });
            return new((HttpStatusCode)status) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/problem+json") };
        }

        private static JsonArray Array(IEnumerable<JsonObject> items)
        {
            var array = new JsonArray();
            foreach (var item in items) array.Add((JsonNode)item);
            return array;
        }

        private static HttpResponseMessage Items(IEnumerable<JsonObject> items) => Reply(new() { ["items"] = Array(items), ["page"] = new JsonObject { ["has_more"] = false } });

        private static HttpResponseMessage Paged(IReadOnlyList<JsonObject> kept, Dictionary<string, string> query, bool counts = false)
        {
            var from = int.Parse(query.GetValueOrDefault("cursor", "0"));
            var to = from + int.Parse(query["limit"]);
            var page = new JsonObject { ["has_more"] = to < kept.Count };
            if (to < kept.Count) page["next_cursor"] = to.ToString();
            var json = new JsonObject { ["items"] = Array(kept.Skip(from).Take(to - from)), ["page"] = page };
            if (counts && from == 0) json["matching"] = kept.Count;
            return Reply(json);
        }

        private static JsonObject Json(Channel row, bool logo = true)
        {
            var guide = new JsonObject { ["match"] = row.Match, ["placeholder_seconds"] = row.Placeholder };
            if (row.GuideSource != null) guide["guide_source_id"] = row.GuideSource;
            if (row.Key != null) guide["channel_key"] = row.Key;
            var json = new JsonObject
            {
                ["channel_id"] = row.Id, ["etag"] = row.Etag, ["name"] = row.Name, ["enabled"] = row.Enabled, ["present"] = row.Present, ["name_overridden"] = false,
                ["number_overridden"] = false, ["source_name"] = row.Name.ToUpperInvariant() + " HD", ["guide"] = guide,
            };
            if (row.Number != null) json["number"] = row.Number;
            if (row.SourceNumber != null) json["source_number"] = row.SourceNumber;
            if (row.Group != null) json["source_group"] = row.Group;
            if (row.Kind != null) json["program_kind"] = row.Kind;
            if (row.RemovalInSeconds is { } left) json["removal_in_seconds"] = left;
            if (row.Unplayable is { } codecs)
            {
                json["unsupported_reason"] = "codec";
                json["unsupported_since"] = "2026-12-24T09:30:00.000Z";
                json["video_codec"] = codecs.Video;
                json["audio_codec"] = codecs.Audio;
            }
            if (logo && row.Logo != null) json["logo_url"] = "https://tv.fixture.invalid/pictures/" + row.Logo;
            return json;
        }

        private List<Channel> Keeps(Func<string, string?> of) => List.Where(row =>
            (of("channel_id") is not { } id || row.Id == id)
            && (of("group") is not { } group || row.Group == group)
            && (of("enabled") is not { } enabled || row.Enabled == (enabled == "true"))
            && (of("present") is not { } present || row.Present == (present == "true"))
            && (of("playable") is not { } playable || row.Unplayable == null == (playable == "true"))
            && (of("matched") is not { } matched || row.HasGuide == (matched == "true"))
            && (of("match") is not { } match || row.Match == match)
            && (of("q") is not { } q || row.Name.Contains(q, StringComparison.OrdinalIgnoreCase))).ToList();

        private IEnumerable<string> Groups() => !HasGroups ? [] :
            [.. List.Select(row => row.Group).OfType<string>().Distinct().Order(StringComparer.Ordinal), .. Enumerable.Range(1, 140).Select(at => $"Region {at:000}")];

        private HttpResponseMessage Switch(JsonObject body)
        {
            List<Channel> kept;
            if (body["channel_ids"] is JsonArray ids)
            {
                var named = ids.Select(id => id!.GetValue<string>()).ToHashSet();
                kept = List.Where(row => named.Contains(row.Id)).ToList();
            }
            else
            {
                if (CountChanges)
                {
                    CountChanges = false;
                    List.RemoveAt(List.Count - 1);
                    return Problem(409, "conflict", "The list changed since it was shown.", "count_changed");
                }
                var filter = body["filter"] as JsonObject;
                kept = Keeps(key => filter?[key]?.ToJsonString().Trim('"'));
            }
            var on = body["enabled"]!.GetValue<bool>();
            var changed = kept.Where(row => row.Enabled != on).ToList();
            foreach (var row in changed) (row.Enabled, row.Version) = (on, row.Version + 1);
            return Reply(new() { ["matched"] = kept.Count, ["changed"] = changed.Count });
        }

        /// <summary>The channel was changed by somebody else before this write.</summary>
        private bool Changed(Channel row, string? etag)
        {
            if (ChangedElsewhere is { } change)
            {
                ChangedElsewhere = null;
                change(row);
                row.Version++;
            }
            return etag != row.Etag;
        }

        private HttpResponseMessage Edit(JsonObject item)
        {
            var row = List.Single(row => row.Id == item["id"]!.GetValue<string>());
            if (Changed(row, item["etag"]!.GetValue<string>())) return Problem(412, "precondition_failed", "It changed.");
            if (item.ContainsKey("name")) row.Name = item["name"]!.GetValue<string>();
            if (item.ContainsKey("number")) row.Number = item["number"]?.GetValue<string>();
            if (item.ContainsKey("program_kind")) row.Kind = item["program_kind"]?.GetValue<string>();
            row.Version++;
            return Items([new() { ["id"] = row.Id, ["etag"] = row.Etag, ["warnings"] = new JsonArray() }]);
        }

        private HttpResponseMessage SetGuide(Channel row, JsonObject body, string? etag)
        {
            if (Changed(row, etag)) return Problem(412, "precondition_failed", "It changed.");
            var way = body["match"]!.GetValue<string>();
            row.Match = way == "auto" ? "none" : way;
            row.GuideSource = body["guide_source_id"]?.GetValue<string>();
            row.Key = body["channel_key"]?.GetValue<string>();
            if (body["placeholder_seconds"] is { } seconds) row.Placeholder = seconds.GetValue<long>();
            row.Version++;
            return Reply(Json(row, logo: false));
        }

        private HttpResponseMessage Suggestions(string id)
        {
            JsonObject One(string guide, string key, string name, string reason) =>
                new() { ["guide_source_id"] = guide, ["channel_key"] = key, ["display_names"] = new JsonArray(name), ["reason"] = reason };
            if (id == "ch-9") return Reply(new() { ["items"] = new JsonArray(), ["partial"] = true });
            var other = Guides.Count > 1 ? "g2" : "g1";
            var found = new List<JsonObject>
            {
                One("g1", "lakeside.weather", "Lakeside Weather", "guide_id"),
                One(other, "lakeside.weather.hd", "Lakeside Weather", "same_name"),
                One("g1", "lakeside.weather.international.with.a.long.key", "Lakeside Weather International, around the clock and round the coast", "similar"),
                One(other, "lakeside.news", "Lakeside News", "similar"),
            };
            if (id == "ch-4") found.Add(One("g1", "old.town.shared", "Old Town Radio", "shared_guide_id"));
            return Reply(new() { ["items"] = Array(found), ["partial"] = false });
        }

        private static HttpResponseMessage GuidePage(string id, Dictionary<string, string> query)
        {
            var kept = Enumerable.Range(1, 140).Select(at => (Key: $"{id}.lake.{at:000}", Name: $"Lake {(id == "g1" ? "View" : "Shore")} {at}"))
                .Where(row => row.Name.Contains(query.GetValueOrDefault("q", ""), StringComparison.OrdinalIgnoreCase));
            return Paged([.. kept.Select(row => new JsonObject { ["key"] = row.Key, ["display_names"] = new JsonArray(row.Name) })], query);
        }

        private JsonObject Collection(string id) => new()
        {
            ["id"] = id, ["etag"] = $"\"{id}\"", ["name"] = Collections.Single(row => row.Id == id).Name, ["channel_ids"] = new JsonArray(),
        };

        private HttpResponseMessage Create(JsonObject body)
        {
            var id = "new-" + Collections.Count;
            Collections = [.. Collections, (id, body["name"]!.GetValue<string>())];
            return Reply(Collection(id), 201);
        }
    }
}
