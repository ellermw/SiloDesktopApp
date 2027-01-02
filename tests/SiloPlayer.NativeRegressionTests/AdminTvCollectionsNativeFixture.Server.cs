using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;

/// <summary>
/// The made-up lineup and its collections the Channel collections page is driven against. It filters, orders and pages by cursor as the server does, counts
/// what a collection holds, and refuses a write at an old version or one that names a channel that is gone.
/// </summary>
internal static partial class AdminTvCollectionsNativeFixture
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
        public void RaiseCollections()
        {
            if (Leases > 0) EventReceived?.Invoke("tv", "tv.collections_changed", JsonSerializer.SerializeToElement(new { lineup_revision = Guid.NewGuid().ToString("N") }));
        }
        private sealed class Release(Action done) : IDisposable { private Action? _done = done; public void Dispose() { _done?.Invoke(); _done = null; } }
    }

    private sealed record Channel(int Place, string Name, string? Source = null, string? Group = null, bool Enabled = true, string? Logo = null, string Kind = "series")
    {
        public string Id => "ch-" + Place;
        public string Number => Place.ToString(CultureInfo.InvariantCulture);
    }

    private sealed class Collection
    {
        public required string Id { get; init; }
        public required string Name { get; set; }
        public string Order { get; set; } = "manual";
        public bool Visible { get; set; } = true;
        public List<string> Own { get; set; } = [];
        public List<(string Source, string Group, string State)> Groups { get; set; } = [];
        public List<string> LeftOut { get; set; } = [];
        public List<(string User, string Profile)> Profiles { get; set; } = [];
        public int Revision { get; set; } = 1;
        public string Etag => $"\"{Id}-{Revision}\"";
    }

    private sealed record Asked(string Op, IReadOnlyDictionary<string, string[]> Query, JsonObject? Body, string? IfMatch)
    {
        public string? One(string key) => Query.TryGetValue(key, out var values) ? values[0] : null;
    }

    private sealed class Server : HttpMessageHandler
    {
        public const string Tv = "/api/v2/admin/tv/";
        private static readonly string[] Places = ["Harbour", "Meadow", "Northgate", "Lakeside", "Old Town", "Riverside", "Summit", "Westfield"];
        private static readonly string[] Kinds = ["News", "Drama", "Kitchen", "Comedy", "Nature", "Classics", "Music", "Travel", "Science"];

        public List<Channel> Lineup = FreshLineup();
        public List<Collection> Collections = FreshCollections();
        public List<(string Id, string Name)> Sources = [("src-1", "Harbour playlist"), ("src-2", "Attic antenna")];
        public readonly ConcurrentQueue<Asked> Requests = new();
        public readonly Dictionary<string, byte[]> Pictures = [];
        public bool HasTv = true, HasLivePart = true;
        public string Mode = "restricted";
        /// <summary>Holds the answer to the requests it names.</summary>
        public Func<Asked, Task?> Hold = _ => null;
        /// <summary>Answers a request before the server does.</summary>
        public Func<Asked, HttpResponseMessage?> Intercept = _ => null;

        public Collection The => Collections.Single(row => row.Id == "c2");
        public string[] Writes => [.. Requests.Where(asked => !asked.Op.StartsWith("GET ")).Select(asked => asked.Op.Replace(Tv, ""))];

        /// <summary>1 to 9 are the group News, 10 to 73 Sports, 74 to 79 a group with a long name, 80 to 84 the antenna's; the others are in no group.</summary>
        public static List<Channel> FreshLineup()
        {
            var lineup = new List<Channel>();
            for (var place = 1; place <= 150; place++)
            {
                var name = Places[place % Places.Length] + " " + Kinds[place % Kinds.Length];
                lineup.Add(place switch
                {
                    1 => new(1, "Harbour News", "src-1", "News", Logo: "light", Kind: "news"),
                    <= 9 => new(place, name, "src-1", "News", Kind: "news"),
                    10 => new(10, "Northgate Sports and Outdoors International Extra", "src-1", "Sports", Kind: "sports"),
                    <= 73 => new(place, name, "src-1", "Sports", Enabled: place != 40, Kind: "sports"),
                    <= 79 => new(place, name, "src-1", "Kids and family programmes from every region of the country", Kind: "kids"),
                    <= 84 => new(place, name, "src-2", "Local"),
                    86 => new(86, "The long way round: travel and slow television from the northern coast"),
                    87 => new(87, "\u05E2\u05E8\u05D5\u05E5 \u05D4\u05E0\u05DE\u05DC"),
                    88 => new(88, name, Logo: "dark"),
                    90 => new(90, name, Enabled: false),
                    _ => new(place, name),
                });
            }
            return lineup;
        }

        public static List<Collection> FreshCollections()
        {
            static string[] Range(int from, int count) => [.. Enumerable.Range(from, count).Select(place => "ch-" + place)];
            return
            [
                new() { Id = "c1", Name = "Kids", Visible = false, Own = [.. Range(85, 1), .. Range(91, 7)], Profiles = [("5", "p1"), ("5", "p2")] },
                new()
                {
                    Id = "c2", Name = "Evening line-up", Own = [.. Range(85, 56)], LeftOut = ["ch-3", "ch-12"], Profiles = [("5", "p1"), ("5", "p2"), ("6", "p3")],
                    Groups = [("src-1", "News", "following"), ("src-1", "Sports", "following"), ("src-1", "Regional", "group_missing")],
                },
                new() { Id = "c3", Name = "Attic", Order = "number", Groups = [("src-2", "Local", "following")] },
                new() { Id = "c4", Name = "Shopping, travel and slow television from the whole of the northern region", Order = "name", Own = [.. Range(86, 4)], Groups = [("gone", "Retired", "source_missing")] },
                new() { Id = "c5", Name = "Fresh shelf" },
            ];
        }

        private static readonly (string Id, string Name, string Email, (string Id, string Name, bool Child)[] Profiles)[] Accounts =
        [
            ("5", "sam", "sam@silo.test", [("p1", "Sam", false), ("p2", "Kid", true)]), ("6", "ana", "ana@silo.test", [("p3", "Ana", false)]),
            .. Enumerable.Range(7, 14).Select(at => ($"{at}", $"viewer{at:00}", $"viewer{at:00}@silo.test", new[] { ($"p{at}a", $"Viewer {at}", false), ($"p{at}b", $"Guest {at}", false), ($"p{at}c", $"Little {at}", true) })),
        ];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            var text = request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct);
            if (path.StartsWith("/pictures/"))
            {
                var picture = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Pictures[path.Split('/')[^1]]) };
                picture.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
                return picture;
            }
            var asked = new Asked(request.Method.Method + " " + path,
                request.RequestUri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries).Select(part => part.Split('=', 2))
                    .GroupBy(part => part[0]).ToDictionary(group => group.Key, group => group.Select(part => Uri.UnescapeDataString(part[1])).ToArray()),
                text.TrimStart().StartsWith('{') ? JsonNode.Parse(text)!.AsObject() : null,
                request.Headers.TryGetValues("If-Match", out var match) ? match.Single() : null);
            Requests.Enqueue(asked);
            if (path == "/api/v2/admin/system/build") return Reply(new() { ["display"] = "fixture", ["available"] = true });
            if (path == "/api/v2/admin/server/status") return Reply(new() { ["restart_required"] = false });
            if (path.StartsWith(Tv) && !HasTv) return Problem(404, "not_found", "No such route.");
            if (Hold(asked) is { } hold) await hold.WaitAsync(ct);
            return Intercept(asked) ?? Answer(asked, path);
        }

        private HttpResponseMessage Answer(Asked asked, string path)
        {
            var method = asked.Op.Split(' ')[0];
            if (path == "/api/v2/admin/users") return Items(Accounts.Select(account => new JsonObject { ["id"] = account.Id, ["username"] = account.Name, ["email"] = account.Email }));
            if (path.StartsWith("/api/v2/admin/users/") && path.EndsWith("/profiles"))
                return Items(Accounts.Single(account => account.Id == path.Split('/')[^2]).Profiles.Select(profile => new JsonObject { ["id"] = profile.Id, ["name"] = profile.Name, ["is_child"] = profile.Child }));
            if (!path.StartsWith(Tv)) return Items([]);
            var parts = path[Tv.Length..].Split('/');
            var collection = parts is ["collections", var id, ..] ? Collections.FirstOrDefault(row => row.Id == id) : null;
            if (parts[0] == "collections" && parts.Length > 1 && collection == null) return Problem(404, "not_found", "No such collection.");
            switch (method, parts)
            {
                case ("GET", ["settings"]): return Reply(new() { ["enabled"] = true, ["live_enabled"] = true });
                case ("GET", ["channels"]): return ChannelPage(asked);
                case ("GET", ["channel-ids"]):
                    var kept = Keeps(asked);
                    return Reply(new() { ["ids"] = Strings(kept.Select(channel => channel.Id)), ["matching"] = kept.Count });
                case ("GET", ["sources"]):
                    return !HasLivePart ? Problem(501, "not_implemented", "Not in this build.")
                        : Items(Sources.Select(source => new JsonObject { ["id"] = source.Id, ["name"] = source.Name, ["enabled"] = true, ["status"] = "ok" }));
                case ("GET", ["sources", var source, "groups"]):
                    return Paged(asked, [.. Groups(source).Where(group => group.Name.Contains(asked.One("q") ?? "", StringComparison.OrdinalIgnoreCase))
                        .Select(group => new JsonObject { ["name"] = group.Name, ["channel_count"] = group.On, ["present_count"] = group.On, ["enabled_count"] = group.On })]);
                case ("GET", ["sources", var source, "channels"]):
                    return Paged(asked, [.. Lineup.Where(channel => channel.Source == source && channel.Group == asked.One("group") && channel.Enabled)
                        .Select(channel => new JsonObject { ["channel_id"] = channel.Id, ["name"] = channel.Name, ["number"] = channel.Number })]);
                case ("GET", ["collection-order"]):
                    var orderReply = Reply(new() { ["collection_ids"] = JsonSerializer.SerializeToNode(Collections.Select(row => row.Id)) });
                    orderReply.Headers.ETag = new("\"fixture-order\"");
                    return orderReply;
                case ("PUT", ["collection-order"]):
                    if (asked.IfMatch != "\"fixture-order\"") return Problem(412, "precondition_failed", "Order changed");
                    Collections = asked.Body!["collection_ids"]!.AsArray().Select(item => Collections.Single(row => row.Id == item!.GetValue<string>())).ToList();
                    return Reply(asked.Body);
                case ("GET", ["collections"]): return Items(Collections.Select(row => Json(row, summary: true)));
                case ("POST", ["collections"]): return Create(asked.Body!);
                case ("GET", ["access", "reach"]): return Reach(asked);
                case ("GET", ["collections", _, "profiles"]): return Reply(ProfilesOf(collection!));
                case ("PUT", ["collections", _, "profiles"]):
                    collection!.Profiles = [.. asked.Body!["profiles"]!.AsArray().Select(profile => (profile!["user_id"]!.GetValue<string>(), profile["profile_id"]!.GetValue<string>()))];
                    return Reply(ProfilesOf(collection));
                case ("GET", ["collections", _]): return Reply(Json(collection!));
            }
            if (collection == null) return Items([]);
            if (asked.IfMatch != collection.Etag) return Problem(412, "precondition_failed", "The collection changed.");
            switch (method)
            {
                case "PATCH":
                    if (asked.Body!["name"] is { } name) collection.Name = name.GetValue<string>();
                    if (asked.Body["channel_order"] is { } order) collection.Order = order.GetValue<string>();
                    if (asked.Body["default_visible"] is { } visible) collection.Visible = visible.GetValue<bool>();
                    break;
                case "PUT":
                    string[] Texts(string key) => [.. asked.Body![key]!.AsArray().Select(value => value!.GetValue<string>())];
                    if (Texts("channel_ids").Any(own => Lineup.All(channel => channel.Id != own))) return Problem(422, "validation_failed", "A channel no longer exists.");
                    var states = collection.Groups.ToDictionary(group => (group.Source, group.Group), group => group.State);
                    (collection.Own, collection.LeftOut) = ([.. Texts("channel_ids")], [.. Texts("left_out_channel_ids")]);
                    collection.Groups = [.. asked.Body!["groups"]!.AsArray().Select(group => (Source: group!["source_id"]!.GetValue<string>(), Group: group["group"]!.GetValue<string>()))
                        .Select(group => (group.Source, group.Group, states.GetValueOrDefault((group.Source, group.Group), "following")))];
                    break;
                default:
                    Collections.Remove(collection);
                    return new(HttpStatusCode.NoContent);
            }
            collection.Revision++;
            return Reply(Json(collection));
        }

        private HttpResponseMessage Create(JsonObject body)
        {
            var made = new Collection
            {
                Id = "n" + Collections.Count, Name = body["name"]!.GetValue<string>(), Order = body["channel_order"]?.GetValue<string>() ?? "manual", Visible = body["default_visible"]?.GetValue<bool>() ?? true,
            };
            if (made.Name == "Taken") return Problem(409, "conflict", "There are 200 collections.");
            if (body["follows"] is { } follows) made.Groups.Add((follows["source_id"]!.GetValue<string>(), follows["group"]!.GetValue<string>(), "following"));
            if (body["from_group"] is { } copied)
                made.Own.AddRange(Lineup.Where(channel => channel.Source == copied["source_id"]!.GetValue<string>() && channel.Group == copied["group"]!.GetValue<string>()).Select(channel => channel.Id));
            Collections.Add(made);
            return Reply(Json(made), 201);
        }

        private IEnumerable<(string Name, int On)> Groups(string source) =>
            Lineup.Where(channel => channel.Source == source && channel.Group != null).GroupBy(channel => channel.Group!).Select(group => (group.Key, group.Count(channel => channel.Enabled)))
                .Concat(source == "src-1" ? Enumerable.Range(1, 60).Select(at => ($"Region {at:00}", at)) : []);

        private IEnumerable<Channel> OfGroup(Collection collection, (string Source, string Group, string State) group) => Lineup.Where(channel =>
            group.State == "following" && channel.Source == group.Source && channel.Group == group.Group && channel.Enabled && !collection.Own.Contains(channel.Id));

        private bool Holds(Collection collection, Channel channel) => collection.Own.Contains(channel.Id)
            || !collection.LeftOut.Contains(channel.Id) && collection.Groups.Any(group => OfGroup(collection, group).Contains(channel));

        private JsonObject Json(Collection row, bool summary = false) => new()
        {
            ["id"] = row.Id, ["etag"] = row.Etag, ["name"] = row.Name, ["sort_order"] = 0, ["channel_order"] = row.Order, ["default_visible"] = row.Visible,
            ["channel_ids"] = Strings(summary ? [] : row.Own), ["channel_count"] = Lineup.Count(channel => Holds(row, channel)),
            ["groups"] = Array(row.Groups.Select(group => new JsonObject
            {
                ["source_id"] = group.Source, ["group"] = group.Group, ["state"] = group.State,
                ["channel_count"] = OfGroup(row, group).Count(channel => !row.LeftOut.Contains(channel.Id)), ["left_out_count"] = OfGroup(row, group).Count(channel => row.LeftOut.Contains(channel.Id)),
            })),
            ["left_out_channel_ids"] = Strings(summary ? [] : row.LeftOut), ["granted_profile_count"] = row.Profiles.Count,
        };

        private static JsonObject ProfilesOf(Collection collection) => new()
        {
            ["collection_id"] = collection.Id,
            ["profiles"] = Array(collection.Profiles.Select(held =>
            {
                var account = Accounts.Single(account => account.Id == held.User);
                var profile = account.Profiles.Single(profile => profile.Id == held.Profile);
                return new JsonObject { ["user_id"] = account.Id, ["user_name"] = account.Name, ["profile_id"] = profile.Id, ["profile_name"] = profile.Name, ["is_child"] = profile.Child };
            })),
        };

        private HttpResponseMessage Reach(Asked asked)
        {
            static JsonObject Item(JsonObject subject, bool whole, params JsonObject[] via) => new() { ["subject"] = subject, ["whole"] = whole, ["via"] = Array(via) };
            JsonObject[] first =
            [
                Item(new() { ["kind"] = "group", ["name"] = "Family and friends" }, true, new JsonObject { ["kind"] = "all" }),
                Item(new() { ["kind"] = "user", ["name"] = "sam" }, false, new() { ["kind"] = "source", ["source_id"] = "src-1" }, new() { ["kind"] = "source_group", ["source_id"] = "src-2", ["group"] = "Local" }),
            ];
            JsonObject[] second = [Item(new() { ["kind"] = "profile", ["name"] = "Kid", ["user_name"] = "sam", ["child"] = true }, true, new JsonObject { ["kind"] = "collection", ["collection_id"] = "c2" })];
            var more = asked.One("cursor") == null && Mode != "everyone";
            var page = new JsonObject { ["has_more"] = more };
            if (more) page["next_cursor"] = "second";
            return Reply(new()
            {
                ["mode"] = Mode, ["channels"] = 126, ["items"] = Array(Mode == "everyone" ? [] : asked.One("cursor") == null ? first : second), ["page"] = page,
                ["target"] = new JsonObject { ["kind"] = "collection", ["collection_id"] = asked.One("collection_id") },
            });
        }

        private List<Channel> Keeps(Asked asked) => [.. Lineup.Where(channel =>
            (asked.One("q") is not { } q || channel.Name.Contains(q, StringComparison.OrdinalIgnoreCase))
            && (asked.One("ids") == null || asked.Query["ids"].Contains(channel.Id))
            && (asked.One("kind") is not { } kind || kind == "live" == (channel.Source != null))
            && (asked.One("mostly") is not { } mostly || channel.Kind == mostly)
            && (asked.One("source_id") is not { } source || channel.Source == source)
            && (asked.One("source_group") is not { } group || channel.Group == group)
            && (asked.One("enabled") is not { } enabled || channel.Enabled == (enabled == "true"))
            && (asked.One("available") == null || channel.Enabled)
            && (asked.One("collection_id") is not { } id || Holds(Collections.Single(row => row.Id == id), channel)))];

        private HttpResponseMessage ChannelPage(Asked asked)
        {
            var kept = Keeps(asked);
            if (asked.One("sort") == "name") kept = [.. kept.OrderBy(channel => channel.Name, StringComparer.OrdinalIgnoreCase)];
            var limit = int.Parse(asked.One("limit")!, CultureInfo.InvariantCulture);
            var from = int.Parse(asked.One("cursor") ?? "0", CultureInfo.InvariantCulture);
            var page = new JsonObject { ["has_more"] = from + limit < kept.Count };
            if (from + limit < kept.Count) page["next_cursor"] = (from + limit).ToString(CultureInfo.InvariantCulture);
            return Reply(new()
            {
                ["items"] = Array(kept.Skip(from).Take(limit).Select(Json)), ["page"] = page,
                ["counts"] = new JsonObject { ["matching"] = kept.Count, ["total"] = Lineup.Count, ["enabled"] = Lineup.Count(channel => channel.Enabled), ["available"] = Lineup.Count(channel => channel.Enabled) },
            });
        }

        private JsonObject Json(Channel channel)
        {
            var json = new JsonObject { ["id"] = channel.Id, ["name"] = channel.Name, ["number"] = channel.Number, ["enabled"] = channel.Enabled, ["etag"] = "\"x\"" };
            if (channel.Logo != null) json["logo_url"] = "https://tv.fixture.invalid/pictures/" + channel.Logo;
            if (channel.Source == null) return json;
            json["live"] = new JsonObject { ["source"] = new JsonObject { ["id"] = channel.Source, ["name"] = Sources.FirstOrDefault(source => source.Id == channel.Source).Name ?? "", ["enabled"] = true }, ["present"] = true };
            if (channel.Group != null) json["live"]!["source_group"] = channel.Group;
            return json;
        }

        private static HttpResponseMessage Paged(Asked asked, JsonObject[] all)
        {
            var from = int.Parse(asked.One("cursor") ?? "0", CultureInfo.InvariantCulture);
            var limit = int.Parse(asked.One("limit") ?? "50", CultureInfo.InvariantCulture);
            return Items(all.Skip(from).Take(limit), from + limit < all.Length ? (from + limit).ToString(CultureInfo.InvariantCulture) : null);
        }

        public static HttpResponseMessage Reply(JsonObject body, int status = 200)
        {
            var response = new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
            response.Headers.TryAddWithoutValidation("ETag", body["etag"]?.GetValue<string>() ?? "\"fixture\"");
            return response;
        }

        public static HttpResponseMessage Problem(int status, string type, string detail) => new((HttpStatusCode)status)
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
    }
}
