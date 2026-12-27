using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Tests;

internal sealed record AdminTvMadeChannel(string Id, string Name, string? Number = null, string? Source = null, string? Group = null, bool Enabled = true, bool Listed = true);

internal sealed class AdminTvMadeCollection
{
    public required string Id { get; init; }
    public string Name { get; set; } = "Kids";
    public string Order { get; set; } = "manual";
    public bool Visible { get; set; } = true;
    public List<string> Channels { get; set; } = [];
    public List<(string Source, string Group, string State)> Groups { get; set; } = [];
    public List<string> LeftOut { get; set; } = [];
    public int Revision { get; set; } = 1;
    public List<(string User, string Profile)> Profiles { get; set; } = [];
    public string Etag => $"\"{Id}-{Revision}\"";
}

/// <summary>One request as the server saw it.</summary>
internal sealed record AdminTvAsked(string Op, IReadOnlyDictionary<string, string[]> Query, JsonObject? Body, string? IfMatch)
{
    public string? One(string key) => Query.TryGetValue(key, out var values) ? values[0] : null;
}

/// <summary>
/// The administrator's collection routes over a made-up lineup, as the server answers them: it filters, orders, pages by cursor, counts what a collection
/// holds, and refuses a write at an old version or one that names a channel that is gone.
/// </summary>
internal sealed class AdminTvCollectionServer
{
    public const string Tv = "/api/v2/admin/tv";
    public List<AdminTvMadeChannel> Lineup { get; } = [];
    public List<AdminTvMadeCollection> Collections { get; } = [];
    public List<(string Id, string Name)> Sources { get; } = [("src-1", "Playlist A")];
    public bool HasLivePart { get; set; } = true;
    public List<(string Id, string Name, string Email, List<(string Id, string Name, bool Child)> Profiles)> Accounts { get; } =
    [
        ("5", "sam", "sam@silo.test", [("p1", "Sam", false), ("p2", "Kid", true)]),
        ("6", "ana", "ana@silo.test", [("p3", "Ana", false)]),
    ];
    public string Mode { get; set; } = "restricted";
    public JsonArray ReachItems { get; set; } = [];
    public ConcurrentQueue<AdminTvAsked> Asked { get; } = new();
    /// <summary>Answers a request before the server does; null lets the server answer.</summary>
    public Func<AdminTvAsked, HttpResponseMessage?> Intercept { get; set; } = _ => null;
    /// <summary>Holds the answer to requests it names.</summary>
    public Func<AdminTvAsked, Task?> Hold { get; set; } = _ => null;

    public AdminTvMadeCollection The => Collections[0];
    public IEnumerable<AdminTvAsked> Of(string op) => Asked.Where(asked => asked.Op == op);
    public IReadOnlyList<string> Writes => [.. Asked.Where(asked => !asked.Op.StartsWith("GET ", StringComparison.Ordinal)).Select(asked => asked.Op)];

    public const string Get = "GET " + Tv + "/collections/3";
    public const string Patch = "PATCH " + Tv + "/collections/3";
    public const string Put = "PUT " + Tv + "/collections/3/contents";
    public const string GetProfiles = "GET " + Tv + "/collections/3/profiles";
    public const string PutProfiles = "PUT " + Tv + "/collections/3/profiles";
    public const string Ids = "GET " + Tv + "/channel-ids";
    public const string Channels = "GET " + Tv + "/channels";

    /// <summary>A collection "3" of its own channels c1 to cN, in a lineup that has as many more.</summary>
    public static AdminTvCollectionServer WithOwn(int own, int more = 0)
    {
        var server = new AdminTvCollectionServer();
        for (var i = 1; i <= own + more; i++) server.Lineup.Add(new($"c{i}", $"Harbour {i:000}", i.ToString(CultureInfo.InvariantCulture)));
        server.Collections.Add(new() { Id = "3", Channels = [.. server.Lineup.Take(own).Select(channel => channel.Id)] });
        return server;
    }

    /// <summary>A collection "3" that keeps the group News of src-1 in sync: "1" Alpha and "2" Bravo. "7", "8" and "9" are in no group.</summary>
    public static AdminTvCollectionServer WithGroup()
    {
        var server = new AdminTvCollectionServer();
        server.Lineup.AddRange([new("1", "Alpha", "1", "src-1", "News"), new("2", "Bravo", "2", "src-1", "News"), new("7", "Channel 7", "7"), new("8", "Channel 8", "8"), new("9", "Channel 9", "9")]);
        server.Collections.Add(new() { Id = "3", Name = "Newsroom", Groups = [("src-1", "News", "following")] });
        return server;
    }

    public async Task<HttpResponseMessage> RespondAsync(HttpRequestMessage request, CancellationToken ct)
    {
        // An answer never comes in the moment it is asked for.
        await Task.Yield();
        var text = request.Content == null ? null : await request.Content.ReadAsStringAsync(ct);
        var asked = new AdminTvAsked($"{request.Method} {request.RequestUri!.AbsolutePath}",
            request.RequestUri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries).Select(part => part.Split('=', 2))
                .GroupBy(part => Uri.UnescapeDataString(part[0])).ToDictionary(group => group.Key, group => group.Select(part => Uri.UnescapeDataString(part[1])).ToArray()),
            string.IsNullOrEmpty(text) ? null : JsonNode.Parse(text) as JsonObject,
            request.Headers.TryGetValues("If-Match", out var match) ? match.Single() : null);
        Asked.Enqueue(asked);
        if (Hold(asked) is { } hold) await hold.WaitAsync(ct);
        return Intercept(asked) ?? Answer(asked);
    }

    private HttpResponseMessage Answer(AdminTvAsked asked)
    {
        var parts = asked.Op[(asked.Op.IndexOf(' ') + 1)..].Split('/', StringSplitOptions.RemoveEmptyEntries);
        AdminTvMadeCollection? collection = parts is ["api", "v2", "admin", "tv", "collections", var id, ..] ? Collections.FirstOrDefault(row => row.Id == id) : null;
        if (parts.Length > 5 && parts[4] == "collections" && collection == null) return AdminTvServer.Problem(404, "not_found", "No such collection.");
        var stale = asked.IfMatch != null && collection != null && asked.IfMatch != collection.Etag;
        switch (asked.Op.Split(' ')[0], string.Join('/', parts.Skip(4)))
        {
            case ("GET", "channels"): return ChannelPage(asked);
            case ("GET", "channel-ids"):
                var kept = Keeps(asked);
                return AdminTvServer.Json(new() { ["ids"] = AdminTvRow.Strings(kept.Select(channel => channel.Id)), ["matching"] = kept.Count });
            case ("GET", "sources"):
                return HasLivePart ? Page(Sources.Select(source => new JsonObject { ["id"] = source.Id, ["name"] = source.Name, ["enabled"] = true, ["status"] = "ok" }))
                    : AdminTvServer.Problem(501, "not_implemented", "Not in this build.");
            case ("GET", "collections"): return Page(Collections.Select(row => Json(row, summary: true)));
            case ("POST", "collections"):
                var made = new AdminTvMadeCollection { Id = "77", Name = asked.Body!["name"]!.GetValue<string>() };
                Collections.Add(made);
                return AdminTvServer.Json(Json(made), 201);
            case ("GET", "access/reach"):
                return AdminTvServer.Json(new() { ["mode"] = Mode, ["channels"] = 2, ["items"] = ReachItems.DeepClone(), ["page"] = new JsonObject { ["has_more"] = false },
                    ["target"] = new JsonObject { ["kind"] = "collection", ["collection_id"] = asked.One("collection_id") } });
            case ("GET", _) when parts is [.., "sources", var source, "groups"]:
                return Page(Lineup.Where(channel => channel.Source == source && channel.Group?.Contains(asked.One("q") ?? "", StringComparison.OrdinalIgnoreCase) == true).GroupBy(channel => channel.Group!)
                    .Select(group => new JsonObject { ["name"] = group.Key, ["channel_count"] = group.Count(), ["present_count"] = group.Count(), ["enabled_count"] = group.Count(channel => channel.Enabled) }));
            case ("GET", _) when parts is [.., "sources", var source, "channels"]:
                return Page(Lineup.Where(channel => channel.Source == source && channel.Group == asked.One("group") && channel.Enabled && channel.Listed)
                    .Select(channel => new JsonObject { ["channel_id"] = channel.Id, ["name"] = channel.Name, ["number"] = channel.Number }));
            case ("GET", _) when parts is ["api", "v2", "admin", "users"]:
                return Page(Accounts.Select(account => new JsonObject { ["id"] = account.Id, ["username"] = account.Name, ["email"] = account.Email }));
            case ("GET", _) when parts is ["api", "v2", "admin", "users", var user, "profiles"]:
                return Page(Accounts.Single(account => account.Id == user).Profiles.Select(profile => new JsonObject { ["id"] = profile.Id, ["name"] = profile.Name, ["is_child"] = profile.Child }));
            case ("GET", _) when parts is [.., "profiles"]: return AdminTvServer.Json(ProfilesOf(collection!));
            case ("PUT", _) when parts is [.., "profiles"]:
                collection!.Profiles = [.. asked.Body!["profiles"]!.AsArray().Select(profile => (profile!["user_id"]!.GetValue<string>(), profile["profile_id"]!.GetValue<string>()))];
                return AdminTvServer.Json(ProfilesOf(collection));
            case ("GET", _) when collection != null: return AdminTvServer.Json(Json(collection));
            case var _ when stale: return AdminTvServer.Problem(412, "precondition_failed", "It changed.");
            case ("PATCH", _):
                if (asked.Body!["name"] is { } name) collection!.Name = name.GetValue<string>();
                if (asked.Body["channel_order"] is { } order) collection!.Order = order.GetValue<string>();
                if (asked.Body["default_visible"] is { } visible) collection!.Visible = visible.GetValue<bool>();
                collection!.Revision++;
                return AdminTvServer.Json(Json(collection));
            case ("PUT", _):
                string[] Texts(string key) => [.. asked.Body![key]!.AsArray().Select(value => value!.GetValue<string>())];
                collection!.Channels = [.. Texts("channel_ids")];
                collection.LeftOut = [.. Texts("left_out_channel_ids")];
                var states = collection.Groups.ToDictionary(group => (group.Source, group.Group), group => group.State);
                collection.Groups = [.. asked.Body!["groups"]!.AsArray().Select(group => (group!["source_id"]!.GetValue<string>(), group["group"]!.GetValue<string>()))
                    .Select(key => (key.Item1, key.Item2, states.GetValueOrDefault(key, "following")))];
                collection.Revision++;
                return AdminTvServer.Json(Json(collection));
            case ("DELETE", _):
                Collections.Remove(collection!);
                return new(HttpStatusCode.NoContent);
        }
        return AdminTvServer.Problem(404, "not_found", "No such route: " + asked.Op);
    }

    private IEnumerable<AdminTvMadeChannel> OfGroup(AdminTvMadeCollection collection, (string Source, string Group, string State) group) =>
        Lineup.Where(channel => group.State == "following" && channel.Source == group.Source && channel.Group == group.Group && channel.Enabled && channel.Listed && !collection.Channels.Contains(channel.Id));

    private bool Holds(AdminTvMadeCollection collection, AdminTvMadeChannel channel) => collection.Channels.Contains(channel.Id)
        || !collection.LeftOut.Contains(channel.Id) && collection.Groups.Any(group => OfGroup(collection, group).Contains(channel));

    private JsonObject Json(AdminTvMadeCollection row, bool summary = false)
    {
        var groups = new JsonArray();
        foreach (var group in row.Groups)
            groups.Add((JsonNode)new JsonObject
            {
                ["source_id"] = group.Source, ["group"] = group.Group, ["state"] = group.State,
                ["channel_count"] = OfGroup(row, group).Count(channel => !row.LeftOut.Contains(channel.Id)), ["left_out_count"] = OfGroup(row, group).Count(channel => row.LeftOut.Contains(channel.Id)),
            });
        return new()
        {
            ["id"] = row.Id, ["etag"] = row.Etag, ["name"] = row.Name, ["sort_order"] = 0, ["channel_order"] = row.Order, ["default_visible"] = row.Visible,
            ["channel_ids"] = AdminTvRow.Strings(summary ? [] : row.Channels), ["channel_count"] = Lineup.Count(channel => Holds(row, channel)), ["groups"] = groups,
            ["left_out_channel_ids"] = AdminTvRow.Strings(summary ? [] : row.LeftOut), ["granted_profile_count"] = row.Profiles.Count,
        };
    }

    private JsonObject ProfilesOf(AdminTvMadeCollection collection)
    {
        var profiles = new JsonArray();
        foreach (var (user, id) in collection.Profiles)
        {
            var account = Accounts.FirstOrDefault(account => account.Id == user);
            var profile = account.Profiles?.FirstOrDefault(profile => profile.Id == id) ?? default;
            profiles.Add((JsonNode)new JsonObject { ["user_id"] = user, ["user_name"] = account.Name ?? "", ["profile_id"] = id, ["profile_name"] = profile.Name ?? id, ["is_child"] = profile.Child });
        }
        return new() { ["collection_id"] = collection.Id, ["profiles"] = profiles };
    }

    private List<AdminTvMadeChannel> Keeps(AdminTvAsked asked) => [.. Lineup.Where(channel =>
        (asked.One("q") is not { } q || channel.Name.Contains(q, StringComparison.OrdinalIgnoreCase))
        && (asked.One("ids") == null || asked.Query["ids"].Contains(channel.Id))
        && (asked.One("kind") is not { } kind || (kind == "live") == (channel.Source != null))
        && (asked.One("source_id") is not { } source || channel.Source == source)
        && (asked.One("source_group") is not { } group || channel.Group == group)
        && (asked.One("enabled") is not { } enabled || channel.Enabled == (enabled == "true"))
        && (asked.One("available") == null || channel.Enabled)
        && (asked.One("listed") == null || channel.Listed)
        && (asked.One("collection_id") is not { } id || Holds(Collections.Single(row => row.Id == id), channel)))];

    private HttpResponseMessage ChannelPage(AdminTvAsked asked)
    {
        var kept = Keeps(asked);
        if (asked.One("sort") == "name") kept = [.. kept.OrderBy(channel => channel.Name, StringComparer.OrdinalIgnoreCase)];
        else if (asked.One("sort") == "number") kept = [.. kept.OrderBy(channel => int.TryParse(channel.Number, out var number) ? number : int.MaxValue)];
        var limit = int.Parse(asked.One("limit")!, CultureInfo.InvariantCulture);
        var scope = string.Join('&', asked.Query.Where(pair => pair.Key is not ("limit" or "cursor")).OrderBy(pair => pair.Key).Select(pair => pair.Key + "=" + string.Join(',', pair.Value)));
        var from = 0;
        if (asked.One("cursor") is { } cursor)
        {
            var at = cursor.LastIndexOf('#');
            if (cursor[..at] != scope) return AdminTvServer.Problem(400, "invalid_cursor", "The cursor belongs to another list.");
            from = int.Parse(cursor[(at + 1)..], CultureInfo.InvariantCulture);
        }
        var page = new JsonObject { ["has_more"] = from + limit < kept.Count };
        if (from + limit < kept.Count) page["next_cursor"] = $"{scope}#{from + limit}";
        var items = new JsonArray();
        foreach (var channel in kept.Skip(from).Take(limit))
        {
            var json = new JsonObject { ["id"] = channel.Id, ["name"] = channel.Name, ["enabled"] = channel.Enabled, ["etag"] = "\"x\"" };
            if (channel.Number != null) json["number"] = channel.Number;
            if (channel.Source != null)
            {
                json["live"] = new JsonObject { ["source"] = new JsonObject { ["id"] = channel.Source, ["name"] = "Playlist A", ["enabled"] = true }, ["present"] = channel.Listed };
                if (channel.Group != null) json["live"]!["source_group"] = channel.Group;
            }
            items.Add((JsonNode)json);
        }
        return AdminTvServer.Json(new() { ["items"] = items, ["page"] = page,
            ["counts"] = new JsonObject { ["matching"] = kept.Count, ["total"] = Lineup.Count, ["enabled"] = Lineup.Count, ["available"] = Lineup.Count } });
    }

    private static HttpResponseMessage Page(IEnumerable<JsonObject> items)
    {
        var array = new JsonArray();
        foreach (var item in items) array.Add((JsonNode)item);
        return AdminTvServer.Json(new() { ["items"] = array, ["page"] = new JsonObject { ["has_more"] = false } });
    }
}

/// <summary>The two models over the made-up server, on a clock a test moves.</summary>
internal sealed class AdminTvCollectionBench : IDisposable
{
    public AdminMonitorKit Kit { get; } = AdminMonitorKit.Create();
    public AdminTvCollectionServer Server { get; }
    public DashboardManualTime Time { get; } = new();
    public AdminMonitorAuthority Authority { get; }
    public AdminTvCollectionsStore Store { get; }
    public AdminTvCollectionEditorController Page { get; }
    public AdminTvCollectionsController List { get; }
    public List<string> Toasts { get; } = [];
    public List<string> Said { get; } = [];
    public List<AdminTvCollectionFocus> Focused { get; } = [];

    public AdminTvCollectionBench(AdminTvCollectionServer server)
    {
        Server = server;
        Kit.Http.Respond = server.RespondAsync;
        Authority = new(Kit.Client, Kit.Auth);
        Store = new(new AdminTvCollectionsApi(Kit.Client), Authority, Time);
        Page = new(Store);
        List = new(Store);
        Page.Toast += toast => Toasts.Add(toast.Message);
        Page.Announced += Said.Add;
        Page.FocusAsked += Focused.Add;
    }

    /// <summary>Opens the collection "3" and waits until all of it is there.</summary>
    public async Task OpenAsync()
    {
        Page.Open("3");
        await SettleAsync();
    }

    public Task SettleAsync() => UntilAsync(() => Page is { State: AdminTvCollectionState.Ready, IsBusy: false, GrantsLoading: false, Preview.IsReading: false, Own.Settled: true, LeftOut.Settled: true } && Page.SourcesRead.Answered, "the page to settle");

    public async Task SaveAsync()
    {
        await Page.SaveAsync();
        await SettleAsync();
    }

    public static Task UntilAsync(Func<bool> condition, string what) => AdminTvPage.UntilAsync(condition, what);

    public static void Run(AdminTvCollectionServer server, Func<AdminTvCollectionBench, Task> test) => AdminTvPump.Run(async () =>
    {
        using var bench = new AdminTvCollectionBench(server);
        await test(bench);
    });

    public void Dispose()
    {
        Page.Dispose();
        List.Dispose();
        Authority.Dispose();
        Kit.Dispose();
    }
}
