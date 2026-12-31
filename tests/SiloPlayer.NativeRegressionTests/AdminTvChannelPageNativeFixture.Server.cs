using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

/// <summary>A made-up server with a few channels, whose administration routes answer the page of one of them as the real ones do.</summary>
internal static partial class AdminTvChannelPageNativeFixture
{
    private sealed class Server : HttpMessageHandler
    {
        private const string Tv = "/api/v2/admin/tv/";
        private int _version = 1;

        public readonly Dictionary<string, JsonObject> Channels = new(StringComparer.Ordinal);
        public readonly ConcurrentQueue<(string Op, JsonObject? Body, string? IfMatch)> Writes = new();
        public readonly Dictionary<string, byte[]> Pictures = [];
        /// <summary>An operation waits for this before it is answered, by its method and path after <c>/admin/tv/</c>.</summary>
        public readonly Dictionary<string, TaskCompletionSource> Held = [];
        /// <summary>An operation is refused in place of being done.</summary>
        public readonly Dictionary<string, (int Status, string Detail, string? Field)> Refused = [];
        public bool HasTv = true;
        public int Viewers;
        public JsonObject? OnAir;
        public string? GuideMatch = "name";
        public string? CreationReplyId;
        /// <summary>What the next writes find about the schedule.</summary>
        public string[] Warnings = [];

        public Server() => Reset();

        public void Reset()
        {
            Channels.Clear();
            Refused.Clear();
            (Viewers, GuideMatch, Warnings) = (0, "name", []);
            CreationReplyId = null;
            OnAir = null;
            foreach (var held in Held.Values) held.TrySetResult();
            Held.Clear();
            Put("""
                {"id":"7","name":"Midnight Movies","number":"12","callsign":"MIDN","content_rating":"R","color":"purple","program_kind":"movie","mode":"scheduled","enabled":true,
                 "guide_min_duration_seconds":300,"collection_ids":["c4"],"logo_url":"/pictures/light",
                 "schedule_rule":{"ordering":"shuffle","seed":3,"sources":{"match":"any","series_ids":["s1"]},"anchor_at":"2026-12-01T00:00:00Z"},
                 "schedule":{"built_at":"2026-12-24T18:05:00Z","candidate_count":128,"horizon_at":"2027-01-07T18:00:00Z"},
                 "on_screen_logo":{"enabled":true,"corner":"bottom_right","anchor":"picture","style":"color","width_percent":12,"margin_x_percent":4,"margin_y_percent":4,"opacity_percent":80,
                  "every_seconds":900,"show_seconds":20,"avoid_credits":true,"show_on_tune":true}}
                """);
            Put("""{"id":"8","name":"Empty Shelf","number":"13","mode":"scheduled","enabled":false,"guide_min_duration_seconds":0,"collection_ids":[],"schedule":{}}""");
            Put("""
                {"id":"live-1","name":"Harbour World News and Weather","number":"40","mode":"live","enabled":true,"guide_min_duration_seconds":300,"collection_ids":["c2","c3"],"color":"teal",
                 "schedule":{},"live":{"source":{"id":"src-1","name":"Harbour playlist","enabled":true,"number_mode":"source"},"present":false,"source_name":"Harbour News","source_number":"7",
                 "source_group":"News","source_logo_url":"/pictures/dark","name_overridden":true,"number_overridden":true}}
                """);
        }

        private void Put(string json)
        {
            var channel = JsonNode.Parse(json)!.AsObject();
            channel["etag"] = "\"c1\"";
            channel["tags"] = new JsonArray();
            Channels[channel["id"]!.GetValue<string>()] = channel;
        }

        /// <summary>Another administrator changed the channel.</summary>
        public void ChangeElsewhere(string id, string json)
        {
            Merge(Channels[id], JsonNode.Parse(json)!.AsObject());
        }

        private void Merge(JsonObject channel, JsonObject members)
        {
            foreach (var (key, value) in members)
                if (value == null) channel.Remove(key); else channel[key] = value.DeepClone();
            channel["etag"] = $"\"c{++_version}\"";
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.StartsWith("/pictures/"))
            {
                var picture = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Pictures[path.Split('/')[^1]]) };
                picture.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
                return picture;
            }
            var isJson = request.Content?.Headers.ContentType?.MediaType == "application/json";
            var body = isJson && await request.Content!.ReadAsStringAsync(ct) is { Length: > 0 } text ? JsonNode.Parse(text) as JsonObject : null;
            if (path == "/api/v2/admin/system/build") return Reply(new() { ["display"] = "fixture", ["available"] = true });
            if (path == "/api/v2/admin/server/status") return Reply(new() { ["restart_required"] = false });
            if (path == "/api/v2/catalog/filters") return Reply(new() { ["content_ratings"] = new JsonArray("G", "PG", "R", "TV-Y", "TV-14", "TV-MA", "Unrated") });
            if (path == "/api/v2/tv/on-now") return Reply(new() { ["server_time"] = DateTimeOffset.UtcNow.ToString("O"), ["items"] = new JsonArray() });
            if (!path.StartsWith(Tv)) return Reply(new() { ["items"] = new JsonArray() });
            if (!HasTv) return Problem(404, "No such route.");
            var op = request.Method.Method + " " + path[Tv.Length..];
            var ifMatch = request.Headers.TryGetValues("If-Match", out var values) ? values.Single() : null;
            if (request.Method != HttpMethod.Get) Writes.Enqueue((op, body, ifMatch));
            if (Held.TryGetValue(op, out var held)) await held.Task.WaitAsync(ct);
            else await Task.Delay(15, ct);
            if (Refused.TryGetValue(op, out var refusal)) return Problem(refusal.Status, refusal.Detail, refusal.Field);
            var parts = path[Tv.Length..].Split('/');
            switch (parts)
            {
                case ["settings"]: return Reply(new() { ["enabled"] = true, ["live_enabled"] = true });
                case ["streams"]:
                    var viewers = new JsonArray();
                    for (var at = 0; at < Viewers; at++) viewers.Add(new JsonObject { ["channel_id"] = "live-1", ["state"] = "ready" });
                    return Reply(new() { ["viewers"] = viewers });
                case ["channel-numbers"]: return Numbers(request.RequestUri.Query);
                case ["collections"]:
                    return Items([Collection("c1", "Kids", 12, true), Collection("c2", "News and weather from the whole country", 1048, true, "News"), Collection("c3", "Sports", 31, false), Collection("c4", "Movies", 8, true)]);
                case ["sources", _, "channels"]:
                    return Items(GuideMatch == null ? [] : [new() { ["channel_id"] = "live-1", ["guide"] = new JsonObject { ["match"] = GuideMatch } }]);
                case ["channels"] when request.Method == HttpMethod.Post:
                    Put("""{"id":"21","name":"","mode":"scheduled","enabled":true,"guide_min_duration_seconds":300,"collection_ids":[],"schedule":{}}""");
                    Merge(Channels["21"], body!);
                    return Channel("21", header: false);
                case ["channels"]:
                    var enabled = Channels.Values.Count(channel => channel["enabled"]!.GetValue<bool>());
                    return Reply(new()
                    {
                        ["items"] = new JsonArray([.. Channels.Values.Select(channel => channel.DeepClone())]), ["page"] = new JsonObject { ["has_more"] = false },
                        ["counts"] = new JsonObject { ["matching"] = Channels.Count, ["total"] = Channels.Count, ["enabled"] = enabled, ["available"] = enabled },
                    });
                case ["sources"]: return Items([new() { ["id"] = "src-1", ["name"] = "Harbour playlist", ["enabled"] = true, ["status"] = "ok" }]);
                case ["sources", _, "groups"]: return Items([new() { ["name"] = "News" }]);
            }
            if (parts is not ["channels", var id, ..] || !Channels.TryGetValue(id, out var channel)) return Problem(404, "No such channel.");
            if (request.Method == HttpMethod.Get && parts is [.., "on-air"])
                return OnAir is { } now ? Reply(now) : Problem(404, "No such route.");
            if (request.Method == HttpMethod.Get) return Channel(id);
            // The set of collections is written without a validator.
            if (parts is not [.., "collections"] && ifMatch != channel["etag"]!.GetValue<string>()) return Problem(412, "The channel changed.");
            switch (request.Method.Method, parts.Length == 2 ? "" : parts[2])
            {
                case ("PATCH", ""): Merge(channel, body!); return Channel(id, found: true);
                case ("PUT", "schedule-rule"):
                    var savedRule = body!.DeepClone().AsObject();
                    savedRule.Remove("replace_program_id");
                    Merge(channel, new() { ["schedule_rule"] = savedRule });
                    var ruled = Reply(new() { ["channel"] = channel.DeepClone(), ["warnings"] = Found() });
                    ruled.Headers.TryAddWithoutValidation("ETag", channel["etag"]!.GetValue<string>());
                    return ruled;
                case ("DELETE", ""): Channels.Remove(id); return new(HttpStatusCode.NoContent);
                case ("PUT", "collections"): channel["collection_ids"] = body!["collection_ids"]!.DeepClone(); return Channel(id);
                case ("PUT", "logo"): Merge(channel, new() { ["logo_url"] = "/pictures/dark" }); return Channel(id);
                case ("PUT", "on-screen-logo"): Merge(channel, new() { ["on_screen_logo_url"] = "/pictures/dark" }); return Channel(id);
                case ("DELETE", "logo"): Merge(channel, new() { ["logo_url"] = null }); return new(HttpStatusCode.NoContent);
                case ("DELETE", "on-screen-logo"): Merge(channel, new() { ["on_screen_logo_url"] = null }); return new(HttpStatusCode.NoContent);
                default: return Problem(404, "No such route.");
            }
        }

        private JsonArray Found() => new([.. Warnings.Select(warning => JsonValue.Create(warning))]);

        private HttpResponseMessage Channel(string id, bool header = true, bool found = false)
        {
            var channel = Channels[id].DeepClone().AsObject();
            if (!header && CreationReplyId != null) channel["id"] = CreationReplyId;
            if (found) channel["warnings"] = Found();
            var answer = Reply(channel);
            if (header) answer.Headers.TryAddWithoutValidation("ETag", Channels[id]["etag"]!.GetValue<string>());
            return answer;
        }

        private HttpResponseMessage Numbers(string query)
        {
            var asked = query.StartsWith("?number=") ? Uri.UnescapeDataString(query[8..]) : null;
            var used = new JsonArray();
            foreach (var channel in Channels.Values.Where(channel => asked != null && channel["number"]?.GetValue<string>() == asked))
                used.Add(new JsonObject { ["id"] = channel["id"]!.DeepClone(), ["name"] = channel["name"]!.DeepClone() });
            var use = new JsonObject { ["next_number"] = "41", ["used_by"] = used };
            if (asked != null) use["number"] = asked;
            return Reply(use);
        }

        private static JsonObject Collection(string id, string name, int count, bool everyone, string? group = null) => new()
        {
            ["id"] = id, ["name"] = name, ["etag"] = "\"k\"", ["channel_count"] = count, ["default_visible"] = everyone,
            ["groups"] = group == null ? new JsonArray() : new JsonArray(new JsonObject { ["source_id"] = "src-1", ["group"] = group, ["state"] = "following" }),
        };

        private static HttpResponseMessage Items(IReadOnlyList<JsonObject> items) =>
            Reply(new() { ["items"] = new JsonArray([.. items]), ["page"] = new JsonObject { ["has_more"] = false } });

        private static HttpResponseMessage Reply(JsonObject body, int status = 200, string type = "application/json") =>
            new((HttpStatusCode)status) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, type) };

        private static HttpResponseMessage Problem(int status, string detail, string? field = null)
        {
            var problem = new JsonObject { ["type"] = "https://silo.test/docs/api/v2/problems/invalid", ["title"] = "Refused", ["status"] = status, ["detail"] = detail };
            if (field != null) problem["errors"] = new JsonArray(new JsonObject { ["code"] = "invalid", ["location"] = field, ["detail"] = detail });
            return Reply(problem, status, "application/problem+json");
        }
    }
}
