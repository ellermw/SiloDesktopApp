using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using SiloPlayer.Core.Services.Tv;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

// The live TV server of the fixture: 120 made-up channels at quarter past eight on a December evening in New York.
internal static partial class LivePageNativeFixture
{
    private const string Zone = "America/New_York";
    /// <summary>How many channels there are. The guide's own fixtures have a lineup of thousands.</summary>
    private static int Lineup = 120;
    private static readonly DateTimeOffset Evening = new(2026, 12, 4, 1, 14, 0, TimeSpan.Zero);
    private static readonly System.Diagnostics.Stopwatch Elapsed = System.Diagnostics.Stopwatch.StartNew();
    private static readonly JsonSerializerOptions Wire = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    private static DateTimeOffset ServerNow => Evening + Elapsed.Elapsed;

    private static class Server
    {
        /// <summary>What the capability route says: available, disabled, denied, missing (404) or fail (503).</summary>
        internal static string Mode = "missing";
        internal static string Revision = "rev-1";
        internal static string? LastChannel = "ch-0";
        internal static string? ChosenZone = Zone;
        internal static bool FailOnNow, RefuseSearch, NoChannels, FailWrites;
        /// <summary>Channels a change of the lineup put before all others.</summary>
        internal static int Added;
        /// <summary>How long an answer about live TV takes, in milliseconds.</summary>
        internal static int Latency;
        /// <summary>The guide's blocks that fail, by where they start in the list and in time (hours from the evening).</summary>
        internal static Func<int, double, bool> FailGuide = static (_, _) => false;
        /// <summary>While set, every live TV answer but the capability waits for it.</summary>
        internal static TaskCompletionSource? Hold;
        internal static readonly HashSet<int> Favorites = [0, 2, 9, 11, 17, 24, 31, 40, 52, 63, 77, 90];
        internal static readonly HashSet<string> Hidden = ["c-shopping"];
        internal static readonly List<string> Asked = [];
        internal static readonly List<string> Written = [];

        internal static int Count(string start) { lock (Asked) return Asked.Count(path => path.StartsWith("/api/v2/tv/" + start, StringComparison.Ordinal)); }
    }

    private static readonly (string Name, string Kind, string? Color, string Program)[] Stations =
    [
        ("Cinema Nova", "movie", "purple", "The Glass Horizon"), ("Harbor News 24", "news", "amber", "Evening Report"),
        ("Northern Drama", "series", "blue", "Tidewater"), ("Quiet Channel", "documentary", null, "Nothing"),
        ("Open Studio", "music", null, "Unlisted"), ("Stadium Live", "sports", "green", "Harbor City at Lakeside"),
        ("Planet Docs", "documentary", "teal", "Rivers of the North"), ("Vinyl & Co", "music", null, "Late Night Sessions"),
        ("Kids Lagoon", "kids", null, "Pip and the Lighthouse"), ("Classic Reel", "movie", "red", "A Long Winter's Journey Through the Mountains of the Forgotten Northern Kingdom and Home Again"),
        ("Pop Loop", "music", "pink", "Two Minute Clips"), ("Court Side", "sports", "orange", "Championship Tennis"),
    ];

    private static readonly (string Id, string Name, Func<int, bool> Holds)[] Collections =
    [
        ("c-movies", "Movies tonight", index => index % 12 is 0 or 9), ("c-news", "News and weather", index => index % 12 == 1),
        ("c-kids", "Kids", index => index % 12 == 8 && index < 60), ("c-shopping", "Shopping", index => index % 40 == 7),
    ];

    private sealed record WholeList((int, int, int, int, bool) Of, List<int> List);
    private static WholeList? s_whole;

    private static string NameOf(int index) => index < 12 ? Stations[index].Name : Stations[index % 12].Name + " " + (index / 12 + 1).ToString(CultureInfo.InvariantCulture);
    private static string GroupOf(int index) => "Region " + (index % 60 + 1).ToString("00", CultureInfo.InvariantCulture) + " | " + Stations[index % 12].Kind;
    private static bool Listed(int index) => !Server.Hidden.Any(id => Collections.First(collection => collection.Id == id).Holds(index)) || Server.Favorites.Contains(index);

    private static object ChannelOf(int index, object? matched = null) => new
    {
        id = "ch-" + index, number = index == 7 ? null : (100 + index).ToString(CultureInfo.InvariantCulture), name = NameOf(index), mode = index % 12 == 4 ? "live" : "scheduled", group = GroupOf(index),
        color = Stations[index % 12].Color, tags = Array.Empty<string>(), favorite = Server.Favorites.Contains(index), listed = true, unplayable = index % 120 == 5 ? "unsupported" : null, matched,
        logo_url = (index % 12) switch
        {
            3 or 7 => $"/api/v2/tv/channel-logos/dark-{index}?exp=9999999999&sig=x{Guid.NewGuid():N}", 8 or 4 => $"/api/v2/tv/channel-logos/light-{index}?exp=9999999999&sig=x{Guid.NewGuid():N}",
            1 => "/art/logo-color-" + index + ".png", _ => null,
        },
    };

    private static object? Slot(int index, int step)
    {
        var station = Stations[index % 12];
        if (index % 120 == 3 && step == 0) return null;
        var unlisted = index % 12 == 4;
        var length = index % 120 == 10 ? 3 : (index % 4 + 1) * 30;
        var start = index % 120 == 10 ? Evening.AddMinutes(-1.5) : Evening.AddMinutes(-(index * 7 % (length - 5) + 2));
        start = start.AddMinutes(length * step);
        var library = index % 12 is 0 or 2 or 6 or 9;
        var title = step == 0 ? station.Program : (step % 2 == 1 ? "After " : "Later: ") + station.Program;
        return new
        {
            program = new
            {
                id = $"p-{index}-{step}", channel_id = "ch-" + index, start_at = At(start), end_at = At(start.AddMinutes(length)), title = unlisted ? NameOf(index) : title,
                subtitle = index % 12 == 1 ? "The hour's headlines" : null, season_number = index % 12 == 8 ? 2 : (int?)null, episode_number = index % 12 == 8 ? 6 : (int?)null,
                rating = index % 12 is 5 or 11 ? "TV-G" : null, year = index % 12 == 9 ? 1974 : (int?)null, categories = new[] { station.Kind, "Evening" }, kind = station.Kind,
                is_live = index % 12 is 1 or 5, is_new = index % 12 == 9, is_premiere = index % 12 == 2, star_rating = index % 12 == 0 ? "3.5/4" : null, listing = unlisted ? "none" : null,
                image_url = index % 12 is 1 or 11 && index % 24 < 12 ? $"/api/v2/tv/program-images/guide-{index}?exp=9999999999&sig=x{Guid.NewGuid():N}" : null, media_item_id = library ? "item-" + index : null,
            },
            summary = !library ? null : new
            {
                media_item_id = "item-" + index, type = index % 12 == 2 ? "episode" : "movie", title = index % 12 == 2 ? "The Lighthouse Keeper's Daughter" : title, genres = new[] { "Drama", "Mystery" },
                series_title = index % 12 == 2 ? station.Program : null, season_number = index % 12 == 2 ? 2 : (int?)null, episode_number = index % 12 == 2 ? 6 : (int?)null, year = index % 12 == 0 ? 2024 : (int?)null,
                content_rating = "PG-13", runtime = 112, overview = index % 12 == 9 ? null : "A surveyor sent to map a drowned valley finds a town that is on no chart, and the people in it who have been waiting for her since before the water came. By the second night she knows two of their names, and they know all of hers.",
                backdrop_url = index % 12 == 6 ? null : $"/art/backdrop-{index}.png", backdrop_thumbhash = index % 12 == 2 ? "1QcSHQRnh493V4dIh4eXh1h4kJUI" : null, poster_url = $"/art/poster-{index}.png",
            },
        };
    }

    /// <summary>What a channel shows over a window of the guide, cut to it. Short clips are one entry for each half hour.</summary>
    private static List<object> GuideCells(int index, DateTimeOffset from, DateTimeOffset to, JsonObject summaries)
    {
        var cells = new List<object>();
        if (index % 120 == 10)
        {
            for (var at = from; at < to; at = at.AddMinutes(30))
                cells.Add(new { start_at = At(at), end_at = At(at.AddMinutes(30)), status = "block", block = new { start_at = At(at), end_at = At(at.AddMinutes(30)), program_count = 10 } });
            return cells;
        }
        var length = (index % 4 + 1) * 30;
        var first = Evening.AddMinutes(-(index * 7 % (length - 5) + 2));
        for (var step = (int)Math.Floor((from - first).TotalMinutes / length); first.AddMinutes(length * step) is var start && start < to; step++)
        {
            var (cutFrom, cutTo) = (start < from ? from : start, start.AddMinutes(length) > to ? to : start.AddMinutes(length));
            if (Slot(index, step) is not { } slot)
            {
                cells.Add(new { start_at = At(cutFrom), end_at = At(cutTo), status = "unavailable", reason = "no_program" });
                continue;
            }
            var made = JsonSerializer.SerializeToNode(slot, Wire)!.AsObject();
            var program = made["program"]!.DeepClone();
            if (made["summary"]?.DeepClone() is { } summary)
            {
                var item = $"item-{index}-{step}";
                (program["media_item_id"], summary["media_item_id"]) = (item, item);
                summaries[item] = summary;
            }
            cells.Add(new { start_at = At(cutFrom), end_at = At(cutTo), status = "program", program });
        }
        return cells;
    }

    private static object Item(int index, bool upcoming, object? matched = null) => new
    {
        channel = ChannelOf(index, matched), now = Slot(index, 0), reason = Slot(index, 0) == null ? "no_program" : null, next = Slot(index, 1),
        upcoming = upcoming ? new[] { Slot(index, 1), Slot(index, 2), Slot(index, 3) } : null,
    };

    private static string At(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    /// <summary>Null for what the shell asks beside live TV: the shell's own fixture answers that.</summary>
    internal static Task<HttpResponseMessage>? RespondAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var path = request.RequestUri!.AbsolutePath;
        if (path.StartsWith("/art/", StringComparison.Ordinal) || path.StartsWith(TvImages.LogoPath, StringComparison.Ordinal) || path.StartsWith(TvImages.ProgramPath, StringComparison.Ordinal)) return Task.Run(() => PictureAsync(path), ct);
        if (path == "/api/v2/settings/values/effective" && request.RequestUri.Query.Contains(LivePageSettings.TimeZoneKey, StringComparison.Ordinal))
            return Task.FromResult(Json(new
            {
                items = new[]
                {
                    new { key = LivePageSettings.TimeZoneKey, value = Server.ChosenZone ?? "UTC", source = Server.ChosenZone == null ? "default" : "profile" },
                    new { key = LivePageSettings.LastChannelKey, value = Server.LastChannel!, source = Server.LastChannel == null ? "default" : "profile_device" },
                },
                revision = 1,
            }));
        if (path.Contains(LivePageSettings.TimeZoneKey, StringComparison.Ordinal) && request.Method != HttpMethod.Get) return SaveZoneAsync(request, ct);
        return path.StartsWith("/api/v2/tv/", StringComparison.Ordinal) ? AnswerAsync(request, path["/api/v2/tv/".Length..], ct) : null;
    }

    private static async Task<HttpResponseMessage> SaveZoneAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Server.ChosenZone = null;
        if (request.Method == HttpMethod.Delete) return new(HttpStatusCode.NoContent);
        using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
        Server.ChosenZone = body.RootElement.GetProperty("value").GetString();
        return Json(new { key = LivePageSettings.TimeZoneKey, value = Server.ChosenZone, source = "profile" });
    }

    private static async Task<HttpResponseMessage> AnswerAsync(HttpRequestMessage request, string route, CancellationToken ct)
    {
        lock (Server.Asked) Server.Asked.Add(request.RequestUri!.PathAndQuery);
        if (route == "capabilities")
            return Server.Mode switch
            {
                "missing" => Problem(HttpStatusCode.NotFound, "not_found", "Not found."), "fail" => Problem(HttpStatusCode.ServiceUnavailable, "unavailable", "The server is busy."),
                _ => Json(new { state = Server.Mode == "disabled" ? "disabled" : "available", allowed = Server.Mode != "denied", supported_modes = new[] { "scheduled", "live" }, home_rows = true, revision = "c-" + Server.Mode }),
            };
        if (Server.Hold is { } hold) await hold.Task.WaitAsync(ct).ConfigureAwait(false);
        if (Server.Latency > 0) await Task.Delay(Server.Latency, ct).ConfigureAwait(false);
        if (request.Method != HttpMethod.Get)
        {
            if (Server.FailWrites) return Problem(HttpStatusCode.ServiceUnavailable, "unavailable", "The server is busy.");
            lock (Server.Written) Server.Written.Add(request.Method + " " + route);
            var on = request.Method == HttpMethod.Put;
            if (route.StartsWith("favorites/ch-", StringComparison.Ordinal) && int.Parse(route["favorites/ch-".Length..], CultureInfo.InvariantCulture) is var channel) _ = on ? Server.Favorites.Add(channel) : Server.Favorites.Remove(channel);
            else if (route.StartsWith("hidden-collections/", StringComparison.Ordinal)) _ = on ? Server.Hidden.Add(route["hidden-collections/".Length..]) : Server.Hidden.Remove(route["hidden-collections/".Length..]);
            Server.Revision = "rev-" + Guid.NewGuid().ToString("N")[..6];
            return new(HttpStatusCode.NoContent);
        }
        var query = request.RequestUri!.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries).Select(pair => pair.Split('=', 2)).ToDictionary(pair => pair[0], pair => Uri.UnescapeDataString(pair[1].Replace('+', ' ')));
        string? Asked(string name) => query.GetValueOrDefault(name);
        if (route == "collections")
            return Json(new
            {
                items = Collections.Where(collection => Asked("include_hidden") == "true" || !Server.Hidden.Contains(collection.Id)).Select(collection => new
                {
                    id = collection.Id, name = collection.Name, channel_ids = Array.Empty<string>(), channel_count = Server.NoChannels ? 0 : Enumerable.Range(0, Lineup).Count(collection.Holds), hidden = Server.Hidden.Contains(collection.Id),
                }),
                uncollected_count = Server.NoChannels ? 0 : Enumerable.Range(0, Lineup).Count(index => !Collections.Any(collection => collection.Holds(index))), lineup_revision = Server.Revision,
            });
        if (route == "groups")
            return Json(new { items = Enumerable.Range(0, 60).Select(index => new { name = GroupOf(index), channel_count = Lineup / 60 }), page = new { has_more = false }, lineup_revision = Server.Revision });
        if (route.StartsWith("programs/p-", StringComparison.Ordinal))
        {
            var parts = route.Split('-');
            var read = JsonSerializer.SerializeToNode(Slot(int.Parse(parts[1], CultureInfo.InvariantCulture), int.Parse(parts[2], CultureInfo.InvariantCulture)), Wire)!["program"]!;
            read["description"] = "The guide's own words about this program, for the titles the library does not know. It runs on for a few sentences, so the panel shows its first four lines and offers the rest. The second half brings a guest from the harbor, a question from last week, and the answer nobody in the studio had expected to hear.";
            read["credits"] = JsonSerializer.SerializeToNode(new[] { new { role = "director", name = "Mara Ellison" }, new { role = "actor", name = "Jonah Reyes" }, new { role = "actor", name = "Ada Lindqvist" }, new { role = "writer", name = "Theo Barnes" } });
            return Json(read);
        }
        if (route is not ("channels" or "on-now" or "guide")) return Problem(HttpStatusCode.NotFound, "not_found", "Not found.");

        if (Asked("channel_id") is { } one)
        {
            var index = int.Parse(one["ch-".Length..], CultureInfo.InvariantCulture);
            return Json(new { items = new[] { Item(index, upcoming: true) }, page = new { has_more = false }, position = new { offset = 0, total = 1 }, lineup_revision = Server.Revision, server_time = At(ServerNow) });
        }
        if (route == "on-now" && Server.FailOnNow) return Problem(HttpStatusCode.InternalServerError, "internal", "The server could not read its guide.");
        var search = Asked("q");
        if (search != null && Server.RefuseSearch) return Problem(HttpStatusCode.UnprocessableEntity, "validation_failed", "q is not valid.");
        IEnumerable<int> found = Server.NoChannels ? [] : Enumerable.Range(Lineup, Server.Added).Concat(Enumerable.Range(0, Lineup)).Where(Listed);
        if (Asked("favorites_only") == "true") found = found.Where(Server.Favorites.Contains);
        if (Asked("collection_id") is { } collectionId) found = found.Where(index => Collections.First(collection => collection.Id == collectionId).Holds(index));
        if (Asked("uncollected") == "true") found = found.Where(index => !Collections.Any(collection => collection.Holds(index)));
        if (Asked("group") is { } group) found = found.Where(index => GroupOf(index) == group);
        if (Asked("program_kind") is { } kind) found = found.Where(index => Stations[index % 12].Kind == kind);
        // The last channel a search finds is found by what comes on later.
        if (search != null) found = found.Where(index => NameOf(index).Contains(search, StringComparison.OrdinalIgnoreCase) || search == "news" && index == 30);
        // The whole of a long lineup is gone through once: the pages of it are slices of the same list.
        var of = (Lineup, Server.Added, Server.Favorites.Count, Server.Hidden.Count, Server.NoChannels);
        var list = query.Keys.Any(key => key is "q" or "favorites_only" or "collection_id" or "uncollected" or "group" or "program_kind") ? found.ToList()
            : s_whole is { } whole && whole.Of == of ? whole.List : (s_whole = new(of, found.ToList())).List;
        if (Asked("around") is { } around)
        {
            var place = list.IndexOf(int.Parse(around["ch-".Length..], CultureInfo.InvariantCulture));
            return place < 0 ? Problem(HttpStatusCode.NotFound, "not_found", "Not found.")
                : Json(new { items = new[] { ChannelOf(list[place]) }, page = new { has_more = false }, position = new { offset = place, total = list.Count }, lineup_revision = Server.Revision });
        }
        var offset = Asked("cursor") is { } cursor ? int.Parse(cursor["at-".Length..], CultureInfo.InvariantCulture) : int.Parse(Asked("offset") ?? "0", CultureInfo.InvariantCulture);
        var page = list.Skip(offset).Take(int.Parse(Asked("limit") ?? "50", CultureInfo.InvariantCulture)).ToList();
        var end = offset + page.Count;
        object? MatchOf(int index) => search == null || index != 30 ? null
            : new { by = "upcoming", program_title = "Harbor News Special: The Night the Lights Went Out", program_id = "p-30-2", program_start_at = At(Evening.AddHours(3)), program_end_at = At(Evening.AddHours(4)) };
        if (route == "guide")
        {
            var (from, to) = (DateTimeOffset.Parse(Asked("start")!, CultureInfo.InvariantCulture), DateTimeOffset.Parse(Asked("end")!, CultureInfo.InvariantCulture));
            if (Server.FailGuide(offset, (from - Evening).TotalHours)) return Problem(HttpStatusCode.InternalServerError, "internal", "The server could not read its guide.");
            var summaries = new JsonObject();
            var rows = page.Select(index => new { channel = ChannelOf(index, MatchOf(index)), cells = GuideCells(index, from, to, summaries) }).ToList();
            return Json(new
            {
                items = rows, page = new { has_more = end < list.Count, next_cursor = end < list.Count ? "at-" + end : null }, position = new { offset, total = list.Count }, summaries,
                lineup_revision = Server.Revision, start = At(from), end = At(to), server_time = At(ServerNow), timezone = Zone, utc_offsets = Array.Empty<object>(), search_revision = search == null ? null : "s-1",
            });
        }
        return Json(new
        {
            items = page.Select(index => route == "channels" ? ChannelOf(index) : Item(index, upcoming: false, matched: MatchOf(index))),
            page = new { has_more = end < list.Count, next_cursor = end < list.Count ? "at-" + end : null }, position = new { offset, total = list.Count },
            lineup_revision = Server.Revision, server_time = At(ServerNow), search_revision = search == null ? null : "s-1",
        });
    }

    private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body, Wire), Encoding.UTF8, "application/json") };
    private static HttpResponseMessage Problem(HttpStatusCode status, string type, string detail)
        => new(status) { Content = new StringContent(JsonSerializer.Serialize(new { type, title = type, status = (int)status, detail }), Encoding.UTF8, "application/problem+json") };

    // ---- pictures ----------------------------------------------------------------------------------------------

    /// <summary>A wide scene, a poster, or a logo: a ring with a bar on no ground, in light or dark ink.</summary>
    private static async Task<HttpResponseMessage> PictureAsync(string path)
    {
        var (logo, poster) = (path.Contains("logo", StringComparison.Ordinal), path.Contains("poster", StringComparison.Ordinal));
        var (width, height) = logo ? (128, 128) : poster ? (240, 360) : (640, 360);
        var seed = path.Sum(letter => letter) % 7;
        // Few are different from each other: each is drawn once, so that a lineup of thousands costs the machine nothing.
        var kind = (logo, poster, logo ? 0 : seed, path.Contains("light", StringComparison.Ordinal), path.Contains("dark", StringComparison.Ordinal), path.Contains("color", StringComparison.Ordinal));
        if (Drawn.TryGetValue(kind, out var made)) return Picture(made);
        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                var at = (y * width + x) * 4;
                if (logo)
                {
                    var from = Math.Sqrt((x - 64) * (x - 64) + (y - 64) * (y - 64));
                    if (from is < 44 or > 60 && !(from < 44 && Math.Abs(y - 64) < 9)) continue;
                    var ink = path.Contains("light", StringComparison.Ordinal) ? (byte)245 : path.Contains("dark", StringComparison.Ordinal) ? (byte)24 : (byte)90;
                    (pixels[at], pixels[at + 1], pixels[at + 2], pixels[at + 3]) = (path.Contains("color", StringComparison.Ordinal) ? (byte)220 : ink, ink, ink, 255);
                    continue;
                }
                // Sky, a sun and hills: enough to see how it is cut.
                var sky = (double)y / height;
                var hill = y > height * (.66 + .1 * Math.Sin(x / (width / (4.0 + seed))));
                var sun = Math.Pow(x - width * .7, 2) + Math.Pow(y - height * .35, 2) < Math.Pow(height * .13, 2);
                var (r, g, b) = hill ? (30 + seed * 6, 44, 60) : sun ? (250, 214, 150) : ((int)(60 + 150 * sky), 70 + seed * 12, (int)(150 - 60 * sky));
                (pixels[at], pixels[at + 1], pixels[at + 2], pixels[at + 3]) = ((byte)b, (byte)g, (byte)r, 255);
            }
        using var stream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, (uint)width, (uint)height, 96, 96, pixels);
        await encoder.FlushAsync();
        var bytes = new byte[stream.Size];
        stream.Seek(0);
        await stream.ReadAsync(bytes.AsBuffer(), (uint)bytes.Length, InputStreamOptions.None);
        Drawn[kind] = bytes;
        return Picture(bytes);

        static HttpResponseMessage Picture(byte[] bytes)
        {
            var content = new ByteArrayContent(bytes);
            content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            return new(HttpStatusCode.OK) { Content = content };
        }
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(bool, bool, int, bool, bool, bool), byte[]> Drawn = new();
}
