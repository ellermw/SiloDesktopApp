using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;

/// <summary>A made-up server as the schedule section asks it. Its answers have the shapes of <c>AdminTvScheduleServer</c> of the unit tests.</summary>
internal static partial class AdminTvScheduleNativeFixture
{
    private sealed class Server : HttpMessageHandler
    {
        public readonly ConcurrentQueue<(string Op, string Path, JsonObject? Body)> Calls = new();
        /// <summary>Answers a preview in place of the usual day; null lets the usual one through.</summary>
        public Func<HttpResponseMessage?>? Preview;
        public TaskCompletionSource? HoldPreview;
        public TaskCompletionSource? HoldLibraries;
        public bool FailCollections, FailSeasons, FailLibraries;
        public JsonObject Day = Schedule(48);
        public List<JsonObject> Collections = [];

        public Server() => Reset();

        public void Reset()
        {
            FailLibraries = false;
            HoldLibraries = null;
            (Preview, HoldPreview, FailCollections, FailSeasons, Day) = (null, null, false, false, Schedule(48));
            Collections =
            [
                Collection("lc_1", "Staff picks", "manual"), Collection("lc_2", "Best of the decade, as voted for by the readers of a magazine", "mdblist"),
                Collection("lc_3", "Unwatched films", "smart", """{"media_scope":"movie","groups":[{"rules":[{"field":"watched"}]}]}"""),
                Collection("lc_4", "New comedies", "smart", """{"media_scope":"movie","groups":[]}"""), Collection("lc_5", "Popular films", "tmdb"),
                Collection("lc_6", "Holiday specials", "manual"), Collection("lc_7", "\u05E1\u05E8\u05D8\u05D9\u05DD \u05E7\u05DC\u05D0\u05E1\u05D9\u05D9\u05DD", "manual"),
            ];
        }

        private static JsonObject Collection(string id, string title, string type, string? query = null) => new()
        {
            ["id"] = id, ["title"] = title, ["collection_type"] = type, ["query_definition"] = query == null ? null : JsonNode.Parse(query), ["source_config"] = new JsonObject { ["mode"] = "tmdb_list" },
        };

        private static readonly (string Title, string? Episode, int Minutes, string Kind)[] Titles =
        [
            ("Night Harbor", null, 96, "movie"), ("Cold Meridian", "Pilot", 44, "episode"), ("Quiet Harbor", "The Long Way Round to the Lighthouse and Back", 22, "episode"),
            ("", null, 30, "block"), ("Harbor Lights", "Two", 12, "episode"), ("The Lighthouse Keeper's Daughter and Other Stories", null, 128, "movie"), ("Cold Meridian", "Frost", 44, "episode"),
        ];

        /// <summary>A day that starts now: films, episodes and runs of short clips, or clips alone.</summary>
        public static JsonObject Schedule(int count, int? each = null, string overrides = "{}")
        {
            var from = new DateTimeOffset(2026, 1, 2, 19, 20, 0, TimeSpan.Zero);
            // Start partway through the first program, even for the one-minute clip stress case.
            var (at, slots) = (each == null ? from.AddMinutes(-11) : from.AddSeconds(-11), new JsonArray());
            for (var index = 0; index < count && at < from.AddHours(24); index++)
            {
                var title = Titles[index % Titles.Length];
                var end = at.AddSeconds((each ?? title.Minutes * 60));
                var slot = new JsonObject { ["kind"] = title.Kind == "block" ? "block" : "program", ["start_at"] = Say(at), ["end_at"] = Say(end), ["program_count"] = title.Kind == "block" ? 18 : 1 };
                if (title.Kind != "block")
                {
                    (slot["media_item_id"], slot["media_type"], slot["title"], slot["content_rating"]) = ("m" + index % Titles.Length, title.Kind, title.Title, title.Kind == "movie" ? "PG-13" : "TV-14");
                    if (title.Kind == "movie") slot["year"] = 1968;
                    else (slot["subtitle"], slot["season_number"], slot["episode_number"]) = (title.Episode, 1, index % 20 + 1);
                }
                slots.Add((JsonNode)slot);
                at = end;
            }
            var day = new JsonObject
            {
                ["count_only"] = false, ["title_count"] = 1234, ["candidate_count"] = 5210, ["truncated"] = false, ["capped"] = false, ["runtime_seconds"] = 9_504_000, ["first_repeat_seconds"] = 84240,
                ["first_repeat_title"] = "Night Harbor", ["from"] = Say(from), ["to"] = Say(from.AddHours(24)), ["slots"] = slots,
                ["airtime"] = JsonNode.Parse("""[{"title":"Cold Meridian","share":0.41},{"title":"","share":0.27},{"title":"Quiet Harbor","share":0.18},{"title":"Harbor Lights","share":0.09},{"title":"Other","share":0.05}]"""),
            };
            foreach (var (key, value) in JsonNode.Parse(overrides)!.AsObject()) day[key] = value?.DeepClone();
            return day;
        }

        private static string Say(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

        public static HttpResponseMessage Reply(JsonNode body, int status = 200) =>
            new((HttpStatusCode)status) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, status >= 400 ? "application/problem+json" : "application/json") };

        public static HttpResponseMessage Problem(int status, string detail, int? after = null)
        {
            var answer = Reply(new JsonObject { ["type"] = "about:blank", ["title"] = "Problem", ["status"] = status, ["detail"] = detail }, status);
            if (after != null) answer.Headers.TryAddWithoutValidation("Retry-After", after.Value.ToString(CultureInfo.InvariantCulture));
            return answer;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            await Task.Yield();
            var path = request.RequestUri!.AbsolutePath;
            var body = request.Content == null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(ct)) as JsonObject;
            Calls.Enqueue((request.Method.Method + " " + path, request.RequestUri.PathAndQuery, body));
            if (path == "/api/v2/admin/tv/schedule-rule-preview")
            {
                if (body?["count_only"]?.GetValue<bool>() == true) return Reply(Schedule(0, null, """{"count_only":true,"title_count":1234}"""));
                if (HoldPreview is { } hold) await hold.Task.WaitAsync(ct);
                return Preview?.Invoke() ?? Reply(Day.DeepClone());
            }
            if (path == "/api/v2/admin/collections") return FailCollections ? Problem(500, "No.") : Reply(new JsonObject { ["groups"] = new JsonArray(), ["items"] = new JsonArray([.. Collections.Select(row => row.DeepClone())]) });
            if (path == "/api/v2/libraries")
            {
                if (HoldLibraries is { } hold) await hold.Task.WaitAsync(ct);
                if (FailLibraries) return Problem(500, "No.");
                return Reply(JsonNode.Parse("""{"items":[{"id":"1","name":"Films","type":"movies"},{"id":"2","name":"Shows","type":"series"},{"id":"3","name":"Audiobooks","type":"audiobooks"},{"id":"4","name":"Documentaries and short films from the archive","type":"mixed"}]}""")!);
            }
            if (path == "/api/v2/catalog/query")
                return Reply(JsonNode.Parse("""{"items":[{"content_id":"series:a","title":"Quiet Harbor","year":2019},{"content_id":"series:b","title":"Harbor Lights"},{"content_id":"series:c","title":"The Harbor Masters of the Northern Coast: A History in Twelve Parts","year":2004}]}""")!);
            if (path.EndsWith("/seasons")) return FailSeasons ? Problem(500, "No.") : Reply(JsonNode.Parse("""{"items":[{"season_number":0},{"season_number":1},{"season_number":2},{"season_number":3}]}""")!);
            if (path.StartsWith("/api/v2/catalog/items/")) return Reply(new JsonObject { ["content_id"] = "x", ["title"] = path.EndsWith("a") ? "Quiet Harbor" : "Cold Meridian" });
            if (path == "/api/v2/catalog/search/capabilities")
                return Reply(JsonNode.Parse("""{"extended_query_rules":true,"show_title_rules":true,"keyword_rules":true,"facet_value_search":true,"people_media_scope":true}""")!);
            if (path == "/api/v2/capabilities/ratings") return Reply(JsonNode.Parse("""{"state":"available","sources":[{"source":"imdb"}]}""")!);
            if (path == "/api/v2/catalog/filters/search") return Reply(JsonNode.Parse("""{"matches":[],"values":[{"value":"Drama","count":9},{"value":"Comedy","count":4}]}""")!);
            if (path == "/api/v2/catalog/filters") return Reply(JsonNode.Parse("""{"original_languages":["en"],"technical":{"audio_languages":["en"],"subtitle_languages":["en"]}}""")!);
            return Problem(404, "No such route: " + path);
        }
    }
}
