using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Auth;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using SiloPlayer.Views.Admin;
using Windows.Graphics.Imaging;
using Windows.Storage;

/// <summary>
/// Manage › Libraries › Libraries in the real Admin shell through its production
/// registration hook (<c>AddAdminLibraries</c>), against a state-aware synthetic server and
/// a scripted realtime channel (no live server, account or media; no file picker). Proves the
/// table and cards, status badges, active work and warnings, the scan queue popover and its
/// cancel, every row command (scan, refresh dialog, stop refresh, mount check, delete and
/// cleanup confirmations), keyboard and card-menu reorder, the add/edit editor with its four
/// sections, validation, server folder browser, provider order, translation prewarm and save,
/// the five diagnostics sections (search, paging, ignore/undo, match tool, matcher detail and
/// retry, root override, skipped details/sort, stale IDs), the legacy Autoscan link notice,
/// leave guard, authority retirement, and captures at 1440×900, 1440×600, 1920×600 and 800×600.
/// Dispatch: SILO_NATIVE_TEST_ONLY=admin-libraries.
/// </summary>
internal static partial class AdminLibrariesNativeFixture
{
    private static readonly List<string> Failures = [];

    private static void Check(bool condition, string label)
    {
        Program.Log((condition ? "PASS: " : "FAIL: ") + label);
        if (!condition) Failures.Add(label);
    }

    private static async Task Until(Func<bool> condition, int milliseconds = 5000)
    {
        for (var waited = 0; waited < milliseconds && !condition(); waited += 25) await Task.Delay(25);
        if (!condition()) throw new InvalidOperationException("Libraries fixture prerequisite timed out.");
    }

    private sealed class Realtime : IAdminRealtimeChannel
    {
        public WebSocketState CurrentState => WebSocketState.Open;
        public event Action<string, JsonElement>? SnapshotReceived;
        public event Action<string, string, JsonElement>? EventReceived;
        public event Action<WebSocketState>? StateChanged;
        public int Leases;
        /// <summary>How many scans snapshots the fake has sent.</summary>
        public int SnapshotsSent;
        private readonly Dictionary<string, int> _refs = new(StringComparer.Ordinal);
        public IDisposable Subscribe(params string[] channels)
        {
            var names = channels.Where(name => !string.IsNullOrWhiteSpace(name)).ToArray();
            var first = false;
            lock (_refs)
                foreach (var name in names)
                {
                    _refs.TryGetValue(name, out var count);
                    _refs[name] = count + 1;
                    // Like EventChannelClient: a subscribe frame (and so a snapshot) goes out only when the channel's ref-count rises from 0 to 1.
                    // A subscriber that joins a channel another subscriber already holds (the activity store holds scans) receives none.
                    if (name == "scans" && count == 0) first = true;
                }
            if (names.Contains("scans")) Interlocked.Increment(ref Leases);
            if (first)
                _ = Task.Run(async () =>
                {
                    await Task.Delay(50);
                    Interlocked.Increment(ref SnapshotsSent);
                    SnapshotReceived?.Invoke("scans", JsonDocument.Parse(Scans).RootElement.Clone());
                });
            return new Release(() =>
            {
                lock (_refs) foreach (var name in names) _refs[name] = Math.Max(0, _refs.GetValueOrDefault(name) - 1);
                if (names.Contains("scans")) Interlocked.Decrement(ref Leases);
            });
        }
        public bool TryGetLatestSnapshot(string channel, out JsonElement snapshot)
        {
            snapshot = JsonDocument.Parse(channel == "scans" ? Scans : "[]").RootElement.Clone();
            return channel == "scans";
        }
        public string Scans =
            "[{\"id\":\"s1\",\"library_id\":1,\"mode\":\"library\",\"status\":\"running\",\"trigger\":\"manual\",\"started_at\":\"2026-11-15T09:00:00Z\",\"result\":{\"total_files\":400,\"files_processed\":100,\"message\":\"Scanning files\"}}," +
            "{\"id\":\"s2\",\"library_id\":2,\"mode\":\"subtree\",\"path\":\"/media/shows/A\",\"status\":\"running\",\"trigger\":\"realtime_monitor\"}," +
            string.Join(',', Enumerable.Range(3, 5).Select(i => "{\"id\":\"s" + i + "\",\"library_id\":2,\"mode\":\"file\",\"path\":\"/media/shows/B/e" + i + ".mkv\",\"status\":\"accepted\",\"trigger\":\"autoscan\"}")) + "]";
        /// <summary>A scans snapshot the server sends later (it replaces every active scan).</summary>
        public void SendScansSnapshot(string json) => SnapshotReceived?.Invoke("scans", JsonDocument.Parse(json).RootElement.Clone());
        public void Event(string channel, string name, string json) => EventReceived?.Invoke(channel, name, JsonDocument.Parse(json).RootElement.Clone());
        private sealed class Release(Action release) : IDisposable { private Action? _release = release; public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke(); }
        internal void Silence() { SnapshotReceived?.Invoke("", default); StateChanged?.Invoke(CurrentState); }
    }

    private sealed record Lib(string Id, string Name, string Type, string[] Paths, string? Warning, string? Poster = null, string EpisodeOrderProvider = "", bool? Generate = null);

    /// <summary>A queue path whose last segment has no break opportunity: it must wrap inside the table, not widen it (official #5228).</summary>
    private const string LongMatcherPath = "/media/movies/Incoming/Some.Extremely.Long.Release.Name.With.No.Spaces.Anywhere.2024.2160p.UHD.BluRay.REMUX.HDR10Plus.DV.TrueHD.Atmos.7.1.HEVC-GROUPNAMEWITHOUTBREAKS.mkv";

    private const string RtlUnlinkedPath = "/media/مسلسلات/الموسم/file.mkv";

    /// <summary>A synthetic library server: stateful order, jobs, diagnostics and directory tree.</summary>
    private sealed class Server : HttpMessageHandler
    {
        private readonly object _gate = new();
        public ConcurrentQueue<string> Requests { get; } = new();
        public ConcurrentDictionary<string, string> Bodies { get; } = new();
        public List<Lib> Libraries =
        [
            new("1", "Movies", "movies", ["/media/movies"], null, "/posters/1.png"),
            new("2", "Shows", "series", ["/media/shows", "/media/shows-4k"], null),
            new("3", "Audiobooks", "audiobooks", ["/media/books"], "dead_root"),
            new("4", "Mixed", "mixed", ["/media/mixed"], "empty_root"),
        ];
        /// <summary>The server ingests seek-preview sidecars (official #6098); off is an older server.</summary>
        public bool Sidecars;
        /// <summary>The Watch Companion capability answer (official #6930); null is a server without it (404).</summary>
        public string? Companion;
        /// <summary>The server lists unlinked episode files (0.24.0): their number; null is an older server.</summary>
        public int? Unlinked;
        public bool UnlinkedReadFails;
        public TaskCompletionSource? CapabilitiesGate;
        /// <summary>The Movies library already has dialogue processing turned on.</summary>
        public bool DialogueSaved;
        public bool RefreshJobCanceling;
        public bool TranslationRunning;
        public bool MetadataAiReadFails;
        public bool TranslationJobsReadFails;
        public bool OmitEpisodeOrderingCapability;
        public bool EpisodeOrderRefreshRunning;
        public bool UnmatchedReadFails;
        public bool LibrariesReadFails;
        public bool DiagnosticMatchApplied;
        /// <summary>The refresh jobs read fails, or answers an empty first page that still offers older jobs.</summary>
        public bool JobsReadFails, JobsEmpty, MatcherReadFails;
        /// <summary>Holds the answer to the refresh jobs read, or to a scan start, until released (a read or write that is in flight).</summary>
        public TaskCompletionSource? JobsGate, ScanGate;
        public readonly HashSet<string> Ignored = new(StringComparer.Ordinal);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var query = Query(request.RequestUri);
            var line = $"{request.Method} {request.RequestUri.PathAndQuery}";
            Requests.Enqueue(line);
            if (request.Content != null) Bodies[line] = await request.Content.ReadAsStringAsync(cancellationToken);
            if (path == "/api/v2/libraries/capabilities" && CapabilitiesGate is { } capabilitiesGate) await capabilitiesGate.Task.WaitAsync(cancellationToken);
            if (path == "/api/v2/admin/jobs" && JobsGate is { } jobsGate) await jobsGate.Task.WaitAsync(cancellationToken);
            if (path == "/api/v2/scan" && request.Method == HttpMethod.Post && ScanGate is { } scanGate) await scanGate.Task.WaitAsync(cancellationToken);
            lock (_gate) return Route(request.Method, path, query, line);
        }

        private static Dictionary<string, string> Query(Uri uri) => uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.Split('=', 2)).ToDictionary(part => part[0], part => part.Length > 1 ? Uri.UnescapeDataString(part[1]) : "", StringComparer.Ordinal);

        private HttpResponseMessage Route(HttpMethod method, string path, Dictionary<string, string> query, string line)
        {
            switch (path)
            {
                case "/api/v2/libraries" when method == HttpMethod.Get && LibrariesReadFails:
                    return Json("{\"title\":\"Service unavailable\",\"status\":503}", HttpStatusCode.ServiceUnavailable);
                case "/api/v2/libraries" when method == HttpMethod.Get:
                    return Json("{\"items\":[" + string.Join(',', Libraries.Select(LibraryJson)) + "],\"page\":{\"has_more\":false}}");
                case "/api/v2/libraries" when method == HttpMethod.Post:
                {
                    using var body = JsonDocument.Parse(Bodies[line]);
                    var created = new Lib("9", body.RootElement.GetProperty("name").GetString()!, body.RootElement.GetProperty("type").GetString()!,
                        body.RootElement.GetProperty("paths").EnumerateArray().Select(item => item.GetString()!).ToArray(), null);
                    Libraries.Add(created);
                    return Json(LibraryJson(created), HttpStatusCode.Created);
                }
                case "/api/v2/libraries/reorder":
                {
                    using var body = JsonDocument.Parse(Bodies[line]);
                    var order = body.RootElement.GetProperty("entries").EnumerateArray().Select(entry => entry.GetProperty("id").GetString()!).ToList();
                    Libraries = order.Select(id => Libraries.First(library => library.Id == id)).ToList();
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                }
                case "/api/v2/capabilities/watch-companion":
                    return Companion == null ? Json("{\"title\":\"Not found\",\"status\":404}", HttpStatusCode.NotFound) : Json(Companion);
                case "/api/v2/admin/ai/providers":
                    return Json("{\"providers\":[{\"id\":\"writer\",\"type\":\"openai\",\"name\":\"Synthetic Writer\",\"base_url\":\"https://example.invalid/v1\",\"has_api_key\":true,\"capabilities\":[\"chat\"],\"used_by\":[\"text\"]}],\"types\":[]}");
                case "/api/v2/libraries/capabilities":
                    return Json("{\"allowed\":true,\"box_sets\":true,\"ignore_unmatched\":true,\"realtime_monitoring\":true,\"revision\":\"r1\",\"state\":\"available\",\"trickplay\":true,\"trickplay_supported\":true" +
                        (Unlinked == null ? "" : ",\"unlinked_episode_files\":true") + (OmitEpisodeOrderingCapability ? "" : ",\"episode_ordering\":true") + (Sidecars ? ",\"trickplay_sidecars\":true" : "") + "}");
                case "/api/v2/libraries/realtime-monitoring":
                    return Json("{\"server_enabled\":true,\"libraries\":[{\"library_id\":\"1\",\"enabled\":true,\"state\":\"limit_reached\",\"backend\":\"inotify\",\"detail\":\"inotify watch limit reached\",\"directories\":1200},{\"library_id\":\"2\",\"enabled\":true,\"state\":\"monitoring\",\"backend\":\"inotify\",\"detail\":\"\",\"directories\":12}]}");
                case "/api/v2/admin/trickplay/libraries" when Sidecars:
                    return Json("{\"items\":[{\"library_id\":\"1\",\"name\":\"Movies\",\"pending\":6,\"awaiting_sidecar\":4,\"running\":2,\"ready\":8,\"unusable\":0,\"sheet_bytes\":52428800,\"trickplay_generate\":true}," +
                        "{\"library_id\":\"2\",\"name\":\"Shows\",\"pending\":6,\"awaiting_sidecar\":6,\"running\":0,\"ready\":20,\"unusable\":0,\"sheet_bytes\":104857600,\"trickplay_generate\":false}]}");
                case "/api/v2/admin/trickplay/libraries":
                    return Json("{\"items\":[{\"library_id\":\"1\",\"name\":\"Movies\",\"pending\":10,\"running\":2,\"ready\":8,\"unusable\":1,\"sheet_bytes\":52428800}]}");
                case "/api/v2/admin/jobs" when JobsReadFails:
                    return Json("{\"title\":\"Service unavailable\",\"status\":503}", HttpStatusCode.ServiceUnavailable);
                case "/api/v2/admin/jobs" when JobsEmpty:
                    if (query.ContainsKey("cursor"))
                        return Json("{\"items\":[{\"id\":\"jolder\",\"kind\":\"library_refresh\",\"state\":\"succeeded\",\"terminal\":true,\"cancelable\":false,\"created_at\":\"2026-11-13T09:30:00Z\",\"library_id\":\"2\",\"library_ids\":[\"2\"]}],\"page\":{\"has_more\":false}}");
                    // No active refresh: one finished job, and an older page still to read (an empty page that claims more is not a valid page).
                    return Json("{\"items\":[{\"id\":\"jold\",\"kind\":\"library_refresh\",\"state\":\"succeeded\",\"terminal\":true,\"cancelable\":false,\"created_at\":\"2026-11-14T09:30:00Z\",\"library_id\":\"1\",\"library_ids\":[\"1\"]}],\"page\":{\"has_more\":true,\"next_cursor\":\"older\"}}");
                case "/api/v2/admin/jobs":
                    return Json("{\"items\":[{\"id\":\"j2\",\"kind\":\"library_refresh\",\"state\":\"" + (RefreshJobCanceling ? "canceling" : "running") + "\",\"terminal\":false,\"cancelable\":true,\"created_at\":\"2026-11-15T09:30:00Z\",\"library_id\":\"2\",\"library_ids\":[\"2\"],\"artifact_size_bytes\":0,\"public_link_supported\":false,\"progress\":{\"current\":40,\"total\":120,\"unit\":\"items\"}}],\"page\":{\"has_more\":true,\"next_cursor\":\"older\"}}");
                case "/api/v2/scan":
                    return Json("{\"library_id\":\"4\",\"mode\":\"library\",\"status\":\"accepted\"}", HttpStatusCode.Accepted);
                case "/api/v2/scan/cancel":
                    return Json("{\"library_id\":\"2\",\"cancelled\":6}");
                case "/api/v2/admin/tasks/scan_libraries/run":
                    return Json("{\"key\":\"scan_libraries\",\"name\":\"Scan libraries\",\"state\":\"running\"}");
                case "/api/v2/library-jobs/j2/cancel":
                    RefreshJobCanceling = true;
                    return Json("{\"id\":\"j2\",\"kind\":\"library_refresh\",\"state\":\"canceling\",\"terminal\":false,\"cancelable\":false,\"created_at\":\"2026-11-15T09:30:00Z\"}", HttpStatusCode.Accepted);
                case "/api/v2/libraries/metadata-match-queue" when MatcherReadFails:
                    return Json("{\"title\":\"Service unavailable\",\"status\":503}", HttpStatusCode.ServiceUnavailable);
                case "/api/v2/libraries/metadata-match-queue":
                    return Json("{\"items\":[{\"library_id\":\"1\",\"movie_count\":2,\"series_count\":0,\"raw_file_count\":1,\"pending_count\":2,\"parked_count\":1,\"total_count\":3}]}");
                case "/api/v2/libraries/1/metadata-match-queue":
                    return Json("{\"library_id\":\"1\",\"movies\":[{\"library_id\":\"1\",\"media_file_id\":\"51\",\"file_path\":\"/media/movies/Heat.1995.mkv\",\"state\":\"parked\",\"failure_kind\":\"low_confidence\",\"attempt_count\":3,\"failure_detail\":{\"decision\":{\"outcome\":\"candidate_rejected\",\"rejection\":\"below_floor\",\"required_score\":0.9,\"top_candidates\":[{\"title\":\"Heat\",\"year\":1995,\"score\":0.81,\"reasons\":[\"title\"],\"sources\":[\"tmdb\"]}]}}},{\"library_id\":\"1\",\"media_file_id\":\"53\",\"file_path\":\"" + LongMatcherPath + "\",\"state\":\"pending\",\"attempt_count\":1}],\"series\":[],\"raw_files\":[{\"library_id\":\"1\",\"media_file_id\":\"52\",\"file_path\":\"/media/movies/Unknown.mkv\",\"base_title\":\"Unknown\",\"base_year\":2001,\"base_type\":\"movie\"}],\"page\":{\"has_more\":false},\"total_count\":3}");
                case "/api/v2/libraries/1/metadata-match-queue/retry":
                    return Json("{\"library_id\":\"1\",\"status\":\"queued\",\"queue\":{\"library_id\":\"1\",\"movie_count\":2,\"series_count\":0,\"raw_file_count\":1,\"pending_count\":3,\"parked_count\":0,\"total_count\":3}}");
                case "/api/v2/libraries/unmatched-items":
                {
                    if (UnmatchedReadFails) return Json("{}", HttpStatusCode.ServiceUnavailable);
                    var ignored = query.ContainsKey("ignored");
                    var all = Enumerable.Range(1, 23).Select(i => "u" + i).Where(id => (!DiagnosticMatchApplied || id != "u1") && (ignored ? Ignored.Contains(id) : !Ignored.Contains(id))).ToList();
                    if (query.TryGetValue("q", out var q)) all = all.Where(id => ("Unmatched " + id).Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
                    var limit = int.Parse(query["limit"]);
                    var offset = query.TryGetValue("cursor", out var cursor) ? int.Parse(cursor[1..]) : 0;
                    var page = all.Skip(offset).Take(limit).ToList();
                    var next = offset + limit < all.Count ? ",\"page\":{\"has_more\":true,\"next_cursor\":\"o" + (offset + limit) + "\"}" : ",\"page\":{\"has_more\":false}";
                    return Json("{\"items\":[" + string.Join(',', page.Select(id => "{\"content_id\":\"" + id + "\",\"content_type\":\"" + (id == "u2" ? "audiobook" : "movie") + "\",\"library_id\":\"1\",\"library_name\":\"Movies\",\"status\":\"unmatched\",\"title\":\"Unmatched " + id + "\",\"year\":2004}")) + "]" + next + ",\"total\":" + all.Count + "}");
                }
                case "/api/v2/libraries/roots":
                    return Json("{\"items\":[" + string.Join(',', Enumerable.Range(1, 12).Select(i => "{\"library_id\":\"" + query["library_id"] + "\",\"library_name\":\"Movies\",\"root_path\":\"/media/movies/Root " + i + "\",\"state\":\"ambiguous\",\"inferred_type\":\"" + (i % 2 == 0 ? "series" : "movie") + "\",\"type_confidence\":\"low\",\"title\":\"Root " + i + "\",\"year\":1999,\"observed_file_count\":" + i + ",\"first_seen_at\":\"2026-11-14T10:00:00Z\",\"last_seen_at\":\"2026-11-15T10:00:00Z\",\"evidence_json\":{\"has_folder_ids\":false,\"season_structure_files\":2}" + (i == 1 ? ",\"content_id\":\"c-root-1\",\"active_override\":{\"forced_type\":\"movie\",\"note\":\"checked\"}" : "") + "}")) + "],\"page\":{\"has_more\":true,\"next_cursor\":\"r2\"},\"total\":30}");
                case "/api/v2/libraries/roots/override":
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                case "/api/v2/libraries/skipped-roots":
                    return Json("{\"items\":[" + string.Join(',', new[] { ("/media/movies/Extras", "no media files", 0), ("/media/shows/Specials", "unsupported layout", 4), ("/media/movies/Samples", "sample files only", 2) }
                        .Select(row => "{\"library_id\":\"1\",\"library_name\":\"Movies\",\"root_path\":\"" + row.Item1 + "\",\"reason\":\"" + row.Item2 + "\",\"file_count\":" + row.Item3 + ",\"sample_file_path\":\"" + row.Item1 + "/a.mkv\",\"first_seen_at\":\"2026-11-1" + row.Item3 + "T10:00:00Z\",\"last_seen_at\":\"2026-11-15T10:00:00Z\"}")) + "],\"page\":{\"has_more\":false},\"total\":3}");
                case "/api/v2/libraries/unlinked-episode-files":
                {
                    if (UnlinkedReadFails) return Json("{\"title\":\"Service unavailable\",\"status\":503}", HttpStatusCode.ServiceUnavailable);
                    var files = Enumerable.Range(1, Unlinked ?? 0).Select(i => (Id: i, Path: i == 61 ? RtlUnlinkedPath : i == 2 ? "/media/shows/Long/" + string.Concat(Enumerable.Repeat("An_unbroken_folder_name_", 8)) + "/E00.mkv" : "/media/shows/Lost (2004)/Season 02/Lost - S02E00 part " + i + ".mkv"))
                        .Where(file => !query.TryGetValue("q", out var text) || file.Path.Contains(text, StringComparison.OrdinalIgnoreCase)).ToList();
                    var start = query.TryGetValue("cursor", out var from) ? int.Parse(from[1..]) : 0;
                    var end = start + int.Parse(query["limit"]);
                    return Json("{\"items\":[" + string.Join(',', files.Skip(start).Take(end - start).Select(file => "{\"file_id\":\"" + file.Id + "\",\"content_id\":\"series-lost\",\"title\":\"" + (file.Id == 2 ? "A Series With a Title Long Enough to Need a Second Line in Its Column" : "Lost") + "\",\"year\":" + (file.Id == 3 ? 0 : 2004) + ",\"library_id\":\"" + (file.Id == 61 ? "2147483648" : "2") + "\",\"library_name\":\"Shows\",\"file_path\":\"" + file.Path + "\"}")) +
                        "],\"page\":{\"has_more\":" + (end < files.Count ? "true,\"next_cursor\":\"o" + end + "\"" : "false") + "},\"total\":" + files.Count + "}");
                }
                case "/api/v2/libraries/stale-ids":
                    if (DiagnosticMatchApplied) return Json("{\"items\":[],\"page\":{\"has_more\":false},\"total\":0}");
                    return Json("{\"items\":[{\"content_id\":\"st1\",\"content_type\":\"movie\",\"library_id\":\"1\",\"library_name\":\"Movies\",\"provider\":\"tmdb\",\"provider_id\":\"1234\",\"title\":\"Old Film\",\"year\":1987,\"first_seen_at\":\"2026-11-10T10:00:00Z\",\"last_seen_at\":\"2026-11-15T10:00:00Z\"}],\"page\":{\"has_more\":false},\"total\":1}");
                case "/api/v2/admin/filesystem/browse":
                {
                    var browse = query["path"];
                    var limit = int.Parse(query["limit"]);
                    var children = browse switch
                    {
                        "/" => new[] { "mnt", "srv" },
                        "/mnt" => new[] { "media" },
                        "/mnt/media" => new[] { "movies", "shows", "music" },
                        // Two Arabic folder names under a Latin one (official #5639): drawn as one run they would trade places.
                        "/srv" => new[] { "أفلام" },
                        "/srv/أفلام" => new[] { "عربي" },
                        _ => Array.Empty<string>(),
                    };
                    if (query.TryGetValue("name_prefix", out var prefix)) children = children.Where(name => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToArray();
                    var parent = browse == "/" ? "/" : browse[..Math.Max(1, browse.LastIndexOf('/'))];
                    var shown = children.Take(limit).ToArray();
                    var more = children.Length > limit ? "{\"has_more\":true,\"next_cursor\":\"b\"}" : "{\"has_more\":false}";
                    return Json("{\"path\":\"" + browse + "\",\"parent\":\"" + parent + "\",\"items\":[" + string.Join(',', shown.Select(name => "{\"name\":\"" + name + "\",\"path\":\"" + (browse == "/" ? "" : browse) + "/" + name + "\"}")) + "],\"page\":" + more + "}");
                }
                case "/api/v2/libraries/provider-defaults":
                    return Json(Chain(query["library_type"]));
                case "/api/v2/capabilities/metadata-ai":
                    if (MetadataAiReadFails) return Json("{\"type\":\"dependency_unavailable\",\"title\":\"Temporarily unavailable\"}", HttpStatusCode.ServiceUnavailable);
                    return Json("{\"allowed\":true,\"state\":\"available\",\"on_view\":\"button\",\"revision\":\"r\"}");
            }
            if (path.StartsWith("/api/v2/libraries/", StringComparison.Ordinal))
            {
                var rest = path["/api/v2/libraries/".Length..];
                var id = rest.Split('/')[0];
                var library = Libraries.FirstOrDefault(entry => entry.Id == id);
                if (rest == id && method == HttpMethod.Patch && library != null)
                {
                    using var body = JsonDocument.Parse(Bodies[line]);
                    var updated = library with { Name = body.RootElement.GetProperty("name").GetString()! };
                    if (body.RootElement.TryGetProperty("trickplay_generate", out var generate)) updated = updated with { Generate = generate.GetBoolean() };
                    if (body.RootElement.TryGetProperty("episode_order_provider", out var order))
                    {
                        if (EpisodeOrderRefreshRunning)
                            return Json("""{"type":"conflict","title":"Refresh is running.","status":409}""", HttpStatusCode.Conflict);
                        updated = updated with { EpisodeOrderProvider = order.GetString()! };
                    }
                    Libraries[Libraries.IndexOf(library)] = updated;
                    return Json(LibraryJson(updated));
                }
                if (rest == id && method == HttpMethod.Delete)
                    return Json("{\"id\":\"d" + id + "\",\"kind\":\"delete_library\",\"state\":\"queued\",\"terminal\":false,\"cancelable\":false,\"created_at\":\"2026-11-15T10:00:00Z\"}", HttpStatusCode.Accepted);
                if (rest == id + "/check-mount")
                    return Json("{\"library_id\":\"" + id + "\",\"library_name\":\"x\",\"healthy\":" + (id == "3" ? "false" : "true") + ",\"status\":\"x\",\"summary\":\"" + (id == "3" ? "1 of 1 roots unreachable" : "All roots reachable") + "\",\"checked_at\":\"2026-11-15T10:00:00Z\",\"roots\":[{\"path\":\"/media/books\",\"reachable\":" + (id == "3" ? "false" : "true") + ",\"suspect_empty\":false,\"error_code\":null,\"error_message\":" + (id == "3" ? "\"no such directory\"" : "null") + "}]}");
                if (rest == id + "/confirm-empty-root-cleanup") return Json("{\"status\":\"queued\",\"message\":\"Cleanup queued\"}");
                if (rest == id + "/refresh-metadata")
                    return Json("{\"id\":\"j" + id + "\",\"kind\":\"library_refresh\",\"state\":\"queued\",\"terminal\":false,\"cancelable\":true,\"created_at\":\"2026-11-15T10:00:00Z\"}", HttpStatusCode.Accepted);
                if (rest == id + "/providers" && method == HttpMethod.Get) return Json(Chain(library?.Type ?? "movies"));
                if (rest == id + "/providers" && method == HttpMethod.Put) return new HttpResponseMessage(HttpStatusCode.NoContent);
                if (rest == id + "/poster" && method == HttpMethod.Delete)
                {
                    if (library != null) Libraries[Libraries.IndexOf(library)] = library with { Poster = null };
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                }
                if (rest.StartsWith("unmatched-items/", StringComparison.Ordinal) && rest.EndsWith("/ignore", StringComparison.Ordinal))
                {
                    var content = rest["unmatched-items/".Length..^"/ignore".Length];
                    if (method == HttpMethod.Put) Ignored.Add(content); else Ignored.Remove(content);
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                }
            }
            if (path.StartsWith("/api/v2/admin/libraries/", StringComparison.Ordinal))
            {
                if (path.EndsWith("/metadata-translation", StringComparison.Ordinal)) { TranslationRunning = true; return Json(TranslationJob("pending"), HttpStatusCode.Accepted); }
                if (path.EndsWith("/cancel", StringComparison.Ordinal)) { TranslationRunning = false; return new HttpResponseMessage(HttpStatusCode.NoContent); }
                if (path.EndsWith("/jobs", StringComparison.Ordinal)) return TranslationJobsReadFails
                    ? Json("{}", HttpStatusCode.ServiceUnavailable)
                    : Json("{\"jobs\":[" + (TranslationRunning ? TranslationJob("running") : "") + "]}");
            }
            var json = path switch
            {
                "/api/v2/admin/users" => "{\"items\":[],\"page\":{\"has_more\":false}}",
                "/api/v2/admin/sessions" => "{\"items\":[],\"page\":{\"has_more\":false}}",
                "/api/v2/admin/tasks" => "{\"items\":[]}",
                "/api/v2/admin/downloads/preparations" => "{\"counts\":{\"running\":0,\"queued\":0,\"retrying\":0,\"paused\":0,\"failed_recent\":0},\"items\":[]}",
                "/api/v2/admin/system/build" => "{\"display\":\"v1.2.3\",\"revision\":\"abc\",\"dirty\":false,\"build_number\":4321,\"available\":true}",
                "/api/v2/admin/server/status" => "{\"restart_required\":false,\"restart_mark_count\":0,\"restart_requested\":false}",
                _ => "{}",
            };
            return Json(json);
        }

        private static string TranslationJob(string status) =>
            "{\"id\":\"t1\",\"status\":\"" + status + "\",\"target_language\":\"de\",\"progress_message\":\"Translating descriptions\",\"progress\":0.25,\"fields_done\":25,\"fields_total\":100,\"updated_at\":\"2026-11-15T10:00:00Z\"}";

        private static string Chain(string type) =>
            "{\"levels\":[" + string.Join(',', AdminLibraryPresentation.ContentLevels(type).Select(level => "{\"content_level\":\"" + level + "\",\"entries\":[" +
                "{\"plugin_installation_id\":\"0\",\"capability_id\":\"local\",\"provider_slug\":\"nfo\",\"priority\":0,\"enabled\":true,\"local\":true}," +
                "{\"plugin_installation_id\":\"11\",\"capability_id\":\"metadata\",\"provider_slug\":\"tmdb\",\"priority\":1,\"enabled\":true,\"local\":false}," +
                "{\"plugin_installation_id\":\"12\",\"capability_id\":\"metadata\",\"provider_slug\":\"omdb\",\"priority\":2,\"enabled\":false,\"local\":false}]}")) + "]}";

        private string LibraryJson(Lib library) =>
            "{\"id\":\"" + library.Id + "\",\"name\":\"" + library.Name + "\",\"type\":\"" + library.Type + "\",\"paths\":[" + string.Join(',', library.Paths.Select(path => "\"" + path + "\"")) +
            "],\"enabled\":" + (library.Id == "3" ? "false" : "true") + ",\"metadata_language\":\"en\",\"auto_translate_metadata\":false,\"chapter_thumbnails_enabled\":false,\"chapter_thumbnails_supported\":true," +
            "\"intro_detection_enabled\":true,\"trickplay_enabled\":false,\"trickplay_supported\":true,\"box_sets_enabled\":false,\"box_set_min_movies\":2,\"box_sets_in_search\":true," +
            "\"trailer_kinds\":[\"trailer\",\"teaser\"],\"realtime_monitoring\":true,\"sort_order\":" + library.Id + ",\"last_scanned_at\":\"2026-11-15T08:00:00Z\"" +
            ",\"episode_order_provider\":\"" + library.EpisodeOrderProvider + "\"" +
            (library.Generate is { } generate ? ",\"trickplay_generate\":" + (generate ? "true" : "false") : "") +
            (DialogueSaved && library.Id == "1" ? ",\"dialogue_processing_enabled\":true" : "") +
            (library.Poster == null ? "" : ",\"poster_url\":\"" + library.Poster + "\"") +
            (library.Warning == null ? "" : ",\"scan_warning_code\":\"" + library.Warning + "\",\"scan_warning_at\":\"2026-11-15T07:00:00Z\"") + "}";

        private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }

    internal static async Task RunAsync(Window window)
    {
        _window = window;
        var server = new Server();
        using var http = new HttpClient(server);
        var client = new SiloApiClient(http);
        client.SetBaseUrl("https://fixture.invalid");
        using var auth = new AuthService(client, new AuthApi(client));
        auth.SetTokens("synthetic-access", "synthetic-refresh", 86400);
        auth.SetCurrentUser(new UserInfo { Id = "1", Username = "synthetic-admin", Role = "admin" });
        auth.SelectProfile("p1", null, new Profile { Id = "p1", Name = "Primary", IsPrimary = true });
        using var authority = new AdminMonitorAuthority(client, auth);
        var monitor = new AdminMonitorApi(client);
        var realtime = new Realtime();
        using var store = new ServerActivityStore(monitor, authority, realtime);
        var navigation = new NavigationService();
        var services = new ServiceCollection()
            .AddSingleton(client).AddSingleton(auth).AddSingleton(authority).AddSingleton(monitor).AddSingleton(store)
            .AddSingleton(navigation).AddSingleton(new ToastService()).AddSingleton(new SettingsService(Program.ResultDirectory))
            .AddSingleton<SettingsApi>().AddSingleton<ThemeService>().AddSingleton<AccessibilityService>()
            .AddSingleton(new MediaMaintenanceApi(client))
            .AddSingleton(new AdminIntegrationsApi(client))
            .AddSingleton(new AdminLibrariesRealtimeSource(realtime))
            .AddAdminLibraries();
        await using var provider = services.BuildServiceProvider();
        var field = typeof(SiloPlayer.App).GetField("_services", BindingFlags.NonPublic | BindingFlags.Static)!;
        var previous = field.GetValue(null);
        var previousContent = window.Content;
        field.SetValue(null, provider);
        try
        {
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_LIBRARIES_REMEDIATION_ONLY") == "1")
            {
                await RunRemediationAsync(window);
                if (Failures.Count > 0) throw new InvalidOperationException(string.Join("; ", Failures));
                return;
            }
            Resize(window, 1440, 900);
            var outer = new Frame();
            window.Content = outer;
            navigation.Frame = outer;

            // ── Entry through the production registration hook ───────────
            var request = new AdminRouteRequest(AdminRoute.Libraries);
            Check(AdminShellPage.CanOpen(request), "the registration hook makes Libraries openable");
            Check(AdminShellPage.Open(request), "Libraries enters Admin");
            await Until(() => outer.Content is AdminShellPage);
            var shell = (AdminShellPage)outer.Content;
            var inner = (Frame)Field(shell, "_frame")!;
            await Until(() => inner.Content is AdminLibrariesPage { Controller.State.Loaded: true } && Find<FrameworkElement>(shell, "LibrariesTable") != null);
            var page = (AdminLibrariesPage)inner.Content;
            var controller = page.Controller!;
            Check(controller.State is { Loaded: true, Error: null } && controller.State.Libraries.Count == 4, "the list settles with every synthetic library");
            Check(inner.ContentTransitions == null || inner.ContentTransitions.Count == 0, "the page swaps in place without a transition");
            var sidebar = (Grid)Field(shell, "_desktopSidebarHost")!;
            Check(Descendants(sidebar).OfType<Button>().Any(button => AutomationProperties.GetName(button) == "Libraries"), "the sidebar shows the registered Libraries leaf");
            foreach (var call in new[] { "GET /api/v2/libraries", "GET /api/v2/libraries/capabilities", "GET /api/v2/libraries/realtime-monitoring", "GET /api/v2/admin/trickplay/libraries",
                         "GET /api/v2/admin/jobs?kind=library_refresh&limit=50", "GET /api/v2/libraries/metadata-match-queue", "GET /api/v2/libraries/unmatched-items?limit=10",
                         "GET /api/v2/libraries/unmatched-items?limit=10&ignored=true" })
                Check(server.Requests.Contains(call), "page open reads " + call);
            Check(!server.Requests.Any(line => line.Contains("roots", StringComparison.Ordinal) || line.Contains("stale-ids", StringComparison.Ordinal)), "closed diagnostics sections read nothing");
            Check(realtime.Leases >= 2, "the page leases the shared scans channel (alongside the activity store)");
            var texts = Texts(shell);
            Check(texts.Contains("Libraries") && texts.Contains(AdminLibrariesText.T("web.admin.libraries.page.scanAll")) && texts.Contains("Add Library"), "header renders WebUI title and actions");
            Check(Find<Button>(shell, "LibrariesCatalogMaintenance") == null && Find<Button>(shell, "LibrariesScanQueue") == null, "the header has no Catalog Maintenance link and no scan queue popover (#5087)");
            Check(texts.Contains(AdminLibrariesText.T("web.admin.libraries.page.subtitle")), "the header shows the current subtitle");
            Check(page.SelectedTab == AdminLibrariesTab.Libraries && Find<Button>(shell, "LibrariesTab_Libraries") is { } librariesTab && SelectedInAutomation(librariesTab) == true, "Libraries is the default tab");

            // The scans snapshot arrives after the subscription (like the server): wait for it and for the rows it adds.
            await Until(() => controller.State.Scans.Count == 7 && Find<Button>(shell, "LibrariesScanPill_2") != null && Find<FrameworkElement>(shell, "LibrariesSummary") != null);

            // Rows: badges, warnings, per-row actions. Active work is not drawn in the rows any more: it is a pill and the Scan Activity tab.
            Check(Texts(shell).Any(text => text.StartsWith("Monitoring: ", StringComparison.Ordinal) || text.Contains("limit", StringComparison.OrdinalIgnoreCase)), "the monitoring attention badge renders");
            Check(Texts(shell).Any(text => text.StartsWith("Previews", StringComparison.Ordinal)), "the seek-preview badge renders");
            Check(Find<Button>(shell, "LibrariesRefreshPill_2") != null && Find<Button>(shell, "LibrariesStopRefresh_2") == null && Find<FrameworkElement>(shell, "LibrariesActiveWork_2") == null,
                "a running refresh shows as a pill on its row, and its stop control lives in Scan Activity");
            Check(Find<Button>(shell, "LibrariesScan_1") is { } stopScan && AutomationProperties.GetName(stopScan) == AdminLibrariesText.T("web.admin.libraries.list.stopScans") && Texts(stopScan).Contains("Stop"),
                "a library with active scans offers Stop (named Stop Library Scans, labeled Stop)");
            Check(Find<Button>(shell, "LibrariesScan_3") is { } scanButton && AutomationProperties.GetName(scanButton) == AdminLibrariesText.T("web.admin.libraries.list.scanLibrary") && Texts(scanButton).Contains("Scan"),
                "an idle library offers Scan (named Scan Library, labeled Scan)");
            Check(Find<FrameworkElement>(shell, "LibrariesWarning_3") != null && Find<FrameworkElement>(shell, "LibrariesWarning_4") != null, "scan warnings render below their own rows");
            Check(Find<Button>(shell, "LibrariesCleanup_3") == null && Find<Button>(shell, "LibrariesWarningCleanup_3") != null && Find<Button>(shell, "LibrariesWarningCleanup_4") == null,
                "the warning row offers cleanup for an unreachable root only (empty roots offer it in the menu)");
            Check(Find<Button>(shell, "LibrariesEdit_1") is { } edit1 && AutomationProperties.GetName(edit1) == "Edit Movies" && Texts(edit1).Contains("Edit"), "row actions carry WebUI accessible names and labels");
            Check(Find<Button>(shell, "LibrariesMenu_1") is { } menu1 && AutomationProperties.GetName(menu1) == "More actions for Movies", "the row menu is named for its library");
            Check(!Texts(shell).Contains("Enabled"), "no row carries an Enabled pill (a healthy library is quiet)");
            Check(Find<Button>(shell, "LibrariesTab_Activity") is { } activityTab && AutomationProperties.GetName(activityTab).Contains(AdminLibrariesText.T("web.admin.libraries.tabs.activeCount", ("count", 8)), StringComparison.Ordinal),
                "the Scan Activity tab counts the 7 scans and the 1 refresh it holds");

            await CaptureAsync(outer, "libraries-table-1440x900.png");

            // ── Scan Activity tab ────────────────────────────────────────
            // A row's scan pill goes straight to Scan Activity, filtered to that library, with focus on the tab.
            await InvokeAsync(Find<Button>(shell, "LibrariesScanPill_2"));
            await Until(() => page.SelectedTab == AdminLibrariesTab.Activity && Find<FrameworkElement>(shell, "LibrariesActivityCard_2") != null);
            Check(Find<FrameworkElement>(shell, "LibrariesActivityCard_1") == null && !Shown(Find<FrameworkElement>(shell, "LibrariesTable")),
                "the pill opens Scan Activity for that library (the table is no longer shown)");
            Check(Find<Button>(shell, "LibrariesQueueToggle_2") != null, "a queue longer than two rows collapses behind Show all");
            Check(Find<Button>(shell, "LibrariesStopRefresh_2") != null, "the refresh job shows in Scan Activity with its stop control");
            Check(Find<Button>(shell, "LibrariesStopScans_2") is { } stopScans && AutomationProperties.GetName(stopScans) == AdminLibrariesText.T("web.admin.libraries.activeWork.cancelScans"), "the library card stops its scans");
            await CaptureAsync(outer, "libraries-scan-activity-1440x900.png");
            await InvokeAsync(Find<Button>(shell, "LibrariesStopScans_2"));
            await Until(() => server.Requests.Contains("POST /api/v2/scan/cancel"));
            Check(server.Bodies.TryGetValue("POST /api/v2/scan/cancel", out var cancelBody) && cancelBody == "{\"library_id\":\"2\"}", "Stop asks the server to stop that library's scans");
            realtime.Event("scans", "scan.cancelled", "{\"id\":\"s2\",\"library_id\":2,\"mode\":\"subtree\",\"status\":\"cancelled\"}");
            for (var i = 3; i <= 7; i++) realtime.Event("scans", "scan.cancelled", "{\"id\":\"s" + i + "\",\"library_id\":2,\"mode\":\"file\",\"status\":\"cancelled\"}");
            await Until(() => controller.State.Scans.All(scan => scan.LibraryId != "2"));
            Check(controller.State.Scans.All(scan => scan.LibraryId != "2"), "finished scans leave the queue from channel events");
            await InvokeAsync(Find<Button>(shell, "LibrariesTab_Libraries"));
            await Until(() => page.SelectedTab == AdminLibrariesTab.Libraries && Shown(Find<FrameworkElement>(shell, "LibrariesTable")));

            // ── Row commands ─────────────────────────────────────────────
            await Until(() => Find<Button>(shell, "LibrariesScan_4") is { IsLoaded: true, IsEnabled: true });
            await InvokeAsync(Find<Button>(shell, "LibrariesScan_4"));
            await Until(() => server.Requests.Contains("POST /api/v2/scan"));
            Check(server.Bodies.GetValueOrDefault("POST /api/v2/scan") == "{\"library_id\":\"4\"}", "Scan library sends one accepted scan request");
            await InvokeAsync(Find<Button>(shell, "LibrariesScanAll"));
            await Until(() => server.Requests.Contains("POST /api/v2/admin/tasks/scan_libraries/run"));
            Check(server.Requests.Contains("POST /api/v2/admin/tasks/scan_libraries/run"), "Scan all runs the scan_libraries task");

            await InvokeMenuAsync(window, shell, "1", "LibrariesMenuRefresh");
            await Until(() => DialogControl<Button>(window, "LibrariesRefreshMissing") != null);
            Check(DialogControl<Button>(window, "LibrariesRefreshAll") != null, "the refresh dialog offers missing and full refresh");
            await CaptureAsync(outer, "libraries-refresh-dialog-1440x900.png");
            await CapturePopupAsync(window, "libraries-refresh-dialog-1440x900-popup.png");
            await InvokeAsync(DialogControl<Button>(window, "LibrariesRefreshMissing"));
            await Until(() => DialogControl<Button>(window, "LibrariesRefreshMissing") == null);
            Check(server.Bodies.GetValueOrDefault("POST /api/v2/libraries/1/refresh-metadata") == "{\"mode\":\"quick\"}", "the missing-only refresh queues mode quick and closes");

            await InvokeAsync(Find<Button>(shell, "LibrariesTab_Activity"));
            await Until(() => page.SelectedTab == AdminLibrariesTab.Activity && Find<Button>(shell, "LibrariesStopRefresh_2") != null);
            await InvokeAsync(Find<Button>(shell, "LibrariesStopRefresh_2"));
            await Until(() => server.Requests.Contains("POST /api/v2/library-jobs/j2/cancel"));
            await Until(() => Texts(shell).Contains("Cancellation requested"));
            Check(Texts(shell).Contains("Cancellation requested"), "a canceling job stays visible as cancellation requested, not completed");
            await InvokeAsync(Find<Button>(shell, "LibrariesTab_Libraries"));
            await Until(() => page.SelectedTab == AdminLibrariesTab.Libraries && Shown(Find<FrameworkElement>(shell, "LibrariesTable")));

            await InvokeMenuAsync(window, shell, "3", "LibrariesMenuMount");
            await Until(() => controller.State.MountResults.ContainsKey("3"));
            await Until(() => FindInPopups<Button>(window, "LibrariesMenuMount_3") is { } open && Texts(open).Any(text => text.Contains("no such directory", StringComparison.Ordinal)));
            Check(FindInPopups<Button>(window, "LibrariesMenuMount_3") is { } mount && Texts(mount).Any(text => text.Contains("no such directory", StringComparison.Ordinal)),
                "the mount check result shows under the menu item, which stays open");
            ClosePopups(window);

            await InvokeMenuAsync(window, shell, "4", "LibrariesMenuDelete");
            await Until(() => DialogControl<Button>(window, "LibrariesDeleteConfirm") != null);
            await CaptureAsync(outer, "libraries-delete-confirm-1440x900.png");
            await CapturePopupAsync(window, "libraries-delete-confirm-1440x900-popup.png");
            Check(DialogControl<Button>(window, "LibrariesDeleteCancel") != null, "the delete confirmation offers Cancel");
            await InvokeAsync(DialogControl<Button>(window, "LibrariesDeleteConfirm"));
            await Until(() => server.Requests.Contains("DELETE /api/v2/libraries/4"));
            await Task.Delay(200);
            Check(server.Requests.Count(line => line == "DELETE /api/v2/libraries/4") == 1, "exactly one DELETE starts the deletion job");
            Check(controller.State.Libraries.Any(library => library.Id == "4"), "the library stays listed until the server removes it (202 is not completion)");

            await InvokeMenuAsync(window, shell, "3", "LibrariesMenuCleanup");
            await Until(() => DialogControl<Button>(window, "LibrariesCleanupConfirm") != null);
            await InvokeAsync(DialogControl<Button>(window, "LibrariesCleanupConfirm"));
            await Until(() => server.Requests.Contains("POST /api/v2/libraries/3/confirm-empty-root-cleanup"));
            Check(server.Requests.Contains("POST /api/v2/libraries/3/confirm-empty-root-cleanup"), "confirming cleanup sends one cleanup request");

            // ── Keyboard reorder ─────────────────────────────────────────
            await Until(() => controller.State.CanReorder && Find<Button>(shell, "LibrariesGrip_1") is { IsEnabled: true });
            // The cleanup just reloaded the list: let that render settle so the focused grip is the one the keys reach.
            await Task.Delay(700);
            await Until(() => controller.State.CanReorder && Find<Button>(shell, "LibrariesGrip_1") is { IsEnabled: true, IsLoaded: true });
            var grip = Find<Button>(shell, "LibrariesGrip_1")!;
            Check(AutomationProperties.GetName(grip) == AdminLibrariesText.T("web.admin.libraries.list.dragToReorder"), "the grip has the drag-to-reorder name");
            grip.Focus(FocusState.Keyboard);
            await Task.Delay(100);
            var keyboard = TrySendKey(0x20);
            await Task.Delay(120);
            if (keyboard) { TrySendKey(0x28); await Task.Delay(120); TrySendKey(0x20); }
            await Until(() => server.Requests.Contains("POST /api/v2/libraries/reorder"), 3000);
            Check(keyboard, "keyboard input reaches the focused grip");
            Check(server.Bodies.GetValueOrDefault("POST /api/v2/libraries/reorder") == "{\"entries\":[{\"id\":\"2\",\"position\":0},{\"id\":\"1\",\"position\":1},{\"id\":\"3\",\"position\":2},{\"id\":\"4\",\"position\":3}]}",
                "Space, Down, Space moves the library one place and writes the whole order");
            Check(Find<TextBlock>(shell, "LibrariesAnnouncer")?.Text.Contains("position 2 of 4", StringComparison.Ordinal) == true, "the move is announced with its new position");
            await Until(() => controller.State.CanReorder && controller.State.Libraries[0].Id == "2");
            Check(controller.State.Libraries.Select(library => library.Id).SequenceEqual(["2", "1", "3", "4"]), "the list reloads with the saved order before another move");

            // ── Editor: add ──────────────────────────────────────────────
            await InvokeAsync(Find<Button>(shell, "LibrariesAdd"));
            await Until(() => Find<FrameworkElement>(shell, "LibraryEditor") != null && Find<TextBox>(shell, "LibraryEditorName") != null);
            Check(page.EditorSession?.State.IsEditing == false, "Add library opens an empty editor");
            Check(Find<Button>(shell, "LibraryEditorTab_Advanced") != null, "a movies library offers the Advanced section");
            await CaptureAsync(outer, "libraries-editor-general-1440x900.png");
            SelectRadio(Find<RadioButton>(shell, "LibraryEditorType_series")!);
            await InvokeAsync(Find<Button>(shell, "LibraryEditorTab_Metadata"));
            Check(Find<FrameworkElement>(shell, "LibraryEditorEpisodeOrder") == null, "a new shows library hides Episode order");
            await InvokeAsync(Find<Button>(shell, "LibraryEditorTab_General"));
            SelectRadio(Find<RadioButton>(shell, "LibraryEditorType_movies")!);
            await InvokeAsync(Find<Button>(shell, "LibraryEditorSave"));
            await Until(() => Find<TextBlock>(shell, "LibraryEditorError")?.Text.Length > 0);
            Check(Find<TextBlock>(shell, "LibraryEditorError")?.Text.Contains(AdminLibrariesText.T("web.admin.common.libraryEditor.errors.nameRequired"), StringComparison.Ordinal) == true, "an empty create explains what is required");
            Find<TextBox>(shell, "LibraryEditorName")!.Text = "Synthetic Films";
            await InvokeAsync(Find<Button>(shell, "LibraryEditorSave"));
            await Until(() => Find<TextBox>(shell, "LibraryEditorPath_0") != null);
            Check(Find<TextBox>(shell, "LibraryEditorPath_0") != null, "a missing folder switches to the Folders section");
            await InvokeAsync(Find<Button>(shell, "LibraryEditorBrowse"));
            await Until(() => DialogControl<Button>(window, "FolderBrowserEntry_mnt") != null);
            Check(DialogControl<Button>(window, "FolderBrowserEntry_srv") != null, "the folder browser lists the server's root folders");
            await InvokeAsync(DialogControl<Button>(window, "FolderBrowserEntry_srv"));
            await Until(() => DialogControl<Button>(window, "FolderBrowserEntry_أفلام") != null);
            await InvokeAsync(DialogControl<Button>(window, "FolderBrowserEntry_أفلام"));
            await Until(() => DialogControl<Button>(window, "FolderBrowserEntry_عربي") != null);
            await InvokeAsync(DialogControl<Button>(window, "FolderBrowserEntry_عربي"));
            await Until(() => DialogControl<TextBlock>(window, "FolderBrowserCurrent") is { ActualWidth: > 0 } current && current.Text.Contains("عربي", StringComparison.Ordinal));
            var arabicPath = DialogControl<TextBlock>(window, "FolderBrowserCurrent")!;
            arabicPath.UpdateLayout();
            Check(await BidiPathOrder.LeftToRightAsync(arabicPath, "أفلام", "عربي", "folder browser"), "the current folder's Arabic names keep their places, left to right (official #5639)");
            await CapturePopupAsync(window, "libraries-folder-browser-arabic-1440x900-popup.png");
            foreach (var back in new[] { "عربي", "أفلام", "mnt" })
            {
                await Until(() => DialogControl<Button>(window, "FolderBrowserUp") is { IsEnabled: true });
                await InvokeAsync(DialogControl<Button>(window, "FolderBrowserUp"));
                await Until(() => DialogControl<Button>(window, "FolderBrowserEntry_" + back) != null);
            }
            await InvokeAsync(DialogControl<Button>(window, "FolderBrowserEntry_mnt"));
            await Until(() => DialogControl<Button>(window, "FolderBrowserEntry_media") != null);
            await InvokeAsync(DialogControl<Button>(window, "FolderBrowserEntry_media"));
            await Until(() => DialogControl<Button>(window, "FolderBrowserSelect_movies") != null);
            await InvokeAsync(DialogControl<Button>(window, "FolderBrowserSelect_movies"));
            await Until(() => DialogControl<Button>(window, "FolderBrowserAccept") is { } accept && ((string)accept.Content).Contains('1'));
            await CaptureAsync(outer, "libraries-folder-browser-1440x900.png");
            await CapturePopupAsync(window, "libraries-folder-browser-1440x900-popup.png");
            await InvokeAsync(DialogControl<Button>(window, "FolderBrowserAccept"));
            await Until(() => page.EditorSession?.State.Paths.Contains("/mnt/media/movies") == true);
            Check(page.EditorSession?.State.Paths.SequenceEqual(["/mnt/media/movies"]) == true, "the chosen server folder becomes the library path");
            Check(server.Requests.Any(line => line.StartsWith("GET /api/v2/admin/filesystem/browse?path=%2Fmnt%2Fmedia&limit=50", StringComparison.Ordinal)), "browsing reads one bounded page per folder");
            await InvokeAsync(Find<Button>(shell, "LibraryEditorTab_Metadata"));
            await Until(() => Find<CheckBox>(shell, "LibraryEditorProvider_movie_0") != null);
            Check(Find<ToggleSwitch>(shell, "LibraryEditorLocalMetadata") != null, "local metadata is one pinned switch");
            Check(Find<Button>(shell, "LibraryEditorProviderUp_movie_0") is { IsEnabled: false }, "the first remote provider cannot move up");
            Check(AutomationProperties.GetName(Find<CheckBox>(shell, "LibraryEditorProvider_movie_0")!) == "TMDB", "a provider has the name the rest of the interface gives it");
            Check(AutomationProperties.GetHelpText(Find<ToggleSwitch>(shell, "LibraryEditorLocalMetadata")!).Length > 20 && AutomationProperties.GetHelpText(Find<ToggleSwitch>(shell, "LibraryEditorAutoTranslate")!).Length > 20, "a switch is read with its explanation");
            // Invoke the same rendered arrow twice before the dispatcher can rebuild the rows.
            await InvokeAsync(Find<Button>(shell, "LibraryEditorProviderDown_movie_0"), twice: true);
            await Until(() => page.EditorSession?.State.ChainDirty == true);
            Check(page.EditorSession?.State.RemoteChains["movie"].Select(item => item.ProviderSlug).SequenceEqual(["omdb", "tmdb"]) == true, "Move down reorders remote providers once and ignores the stale arrow");
            Check(((TextBlock)typeof(AdminLibrariesPage).GetField("_announcer", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page)!).Text == "TMDB is now at position 2 of 2.", "a move is announced");
            await CaptureAsync(outer, "libraries-editor-metadata-1440x900.png");
            await InvokeAsync(Find<Button>(shell, "LibraryEditorTab_Advanced"));
            await Until(() => Find<ToggleSwitch>(shell, "LibraryEditorTrickplay") != null);
            Check(Find<ToggleSwitch>(shell, "LibraryEditorIntroDetection") is { IsOn: false }, "new movie libraries leave credits detection off");
            await InvokeAsync(Find<Button>(shell, "LibraryEditorSave"));
            await Until(() => page.EditorSession == null);
            Check(page.EditorSession == null, "a confirmed create closes the editor");
            var create = server.Bodies.GetValueOrDefault("POST /api/v2/libraries") ?? "";
            using var createBody = JsonDocument.Parse(create);
            Check(create.Contains("\"name\":\"Synthetic Films\"") && !createBody.RootElement.TryGetProperty("enabled", out _) && !create.Contains("auto_translate_metadata"), "create sends only LibraryCreate members");
            // Official #6268: the edited chain travels with the create, so the first scan uses it.
            Check(createBody.RootElement.TryGetProperty("providers", out var createChain)
                && createChain.GetProperty("levels")[0].GetProperty("entries").EnumerateArray().Select(entry => entry.GetProperty("plugin_installation_id").GetString()).SequenceEqual(["0", "12", "11"]), "the edited chain is sent with the new library");
            Check(!server.Requests.Contains("PUT /api/v2/libraries/9/providers"), "the chain sent with the new library is not written again");

            // ── Editor: edit, translation prewarm, leave guard ───────────
            await Until(() => Find<Button>(shell, "LibrariesEdit_1") is { IsEnabled: true });
            await InvokeAsync(Find<Button>(shell, "LibrariesEdit_1"));
            await Until(() => page.EditorSession?.State.IsEditing == true && Find<Button>(shell, "LibraryEditorPosterUpload") != null);
            Check(Find<Button>(shell, "LibraryEditorPosterRemove") != null, "an existing poster offers Replace and Remove");
            await InvokeAsync(Find<Button>(shell, "LibraryEditorTab_Metadata"));
            await Until(() => Find<ComboBox>(shell, "LibraryEditorTranslateLanguage") != null, 6000);
            Check(Find<ComboBox>(shell, "LibraryEditorTranslateLanguage") != null, "the translate panel shows while AI translation is available");
            Check(Find<FrameworkElement>(shell, "LibraryEditorEpisodeOrder") == null, "a movies library hides Episode order");
            var target = Find<ComboBox>(shell, "LibraryEditorTranslateLanguage")!;
            target.SelectedItem = target.Items.Cast<ComboBoxItem>().First(item => (string)item.Tag == "de");
            await InvokeAsync(Find<Button>(shell, "LibraryEditorTranslateStart"));
            await Until(() => Find<Button>(shell, "LibraryEditorTranslateStop") != null, 6000);
            Check(server.Bodies.GetValueOrDefault("POST /api/v2/admin/libraries/1/metadata-translation") == "{\"target_language\":\"de\"}", "Translate starts one prewarm for the chosen language");
            Check(Texts(shell).Any(text => text.Contains("Translating descriptions", StringComparison.Ordinal)), "the running job shows its progress");
            await CaptureAsync(outer, "libraries-editor-translate-1440x900.png");
            await InvokeAsync(Find<Button>(shell, "LibraryEditorTranslateStop"));
            await Until(() => server.Requests.Contains("POST /api/v2/admin/libraries/1/metadata-translation/jobs/t1/cancel"));
            Check(server.Requests.Contains("POST /api/v2/admin/libraries/1/metadata-translation/jobs/t1/cancel"), "Stop cancels the prewarm job");
            await InvokeAsync(Find<Button>(shell, "LibraryEditorTab_General"));
            await Until(() => Find<TextBox>(shell, "LibraryEditorName") is { IsLoaded: true });
            Find<TextBox>(shell, "LibraryEditorName")!.Text = "Movies Renamed";
            await Until(() => page.EditorSession?.State.IsDirty == true);
            Check(shell.RequiresLeaveConfirmation, "an unsaved edit arms the shell leave guard");
            await InvokeAsync(Find<Button>(shell, "LibraryEditorSave"));
            await Until(() => page.EditorSession == null && server.Requests.Contains("PATCH /api/v2/libraries/1"));
            var patch = server.Bodies.GetValueOrDefault("PATCH /api/v2/libraries/1") ?? "";
            Check(patch.Contains("\"name\":\"Movies Renamed\"") && patch.Contains("\"enabled\":true"), "Save changes sends the update body");
            Check(!shell.RequiresLeaveConfirmation, "a confirmed save releases the leave guard");

            await CheckEpisodeOrderAsync(outer, shell, page, server);

            // ── Diagnostics ──────────────────────────────────────────────
            await OpenHealthTileAsync(shell, page, "Unmatched");
            await Until(() => Find<HyperlinkButton>(shell, "UnmatchedItem_u1") != null);
            Check(Find<Button>(shell, "UnmatchedIgnore_u2") == null, "books cannot be ignored");
            // Official a4d6cff61: the API's type and status are English data; the badges show their labels, not the raw values.
            Check(Texts(shell).IsSupersetOf(["Movie", "Audiobook", "Unmatched"]) && !Texts(shell).Overlaps(["movie", "audiobook", "unmatched"]),
                "unmatched Type and Status badges show their labels, not the API values");
            await CaptureAsync(outer, "libraries-unmatched-labels-1440x900.png");
            Check(Find<TextBlock>(shell, "UnmatchedRange")?.Text.Contains("1", StringComparison.Ordinal) == true, "the pager shows the range");
            await InvokeAsync(Find<Button>(shell, "UnmatchedNext"));
            await Until(() => Find<HyperlinkButton>(shell, "UnmatchedItem_u11") != null);
            Check(server.Requests.Contains("GET /api/v2/libraries/unmatched-items?limit=10&cursor=o10"), "Next reads the next cursor page");
            await InvokeAsync(Find<Button>(shell, "UnmatchedIgnore_u11"));
            await Until(() => server.Requests.Contains("PUT /api/v2/libraries/unmatched-items/u11/ignore") && Find<Button>(shell, "UnmatchedUndo") != null);
            Check(Find<Button>(shell, "UnmatchedUndo") != null, "Ignore offers Undo");
            await CaptureAsync(outer, "libraries-unmatched-1440x900.png");
            await InvokeAsync(Find<Button>(shell, "UnmatchedUndo"));
            await Until(() => server.Requests.Contains("DELETE /api/v2/libraries/unmatched-items/u11/ignore"));
            Check(server.Requests.Contains("DELETE /api/v2/libraries/unmatched-items/u11/ignore"), "Undo restores the item");
            await Until(() => Find<Button>(shell, "UnmatchedMatch_u11") is { IsEnabled: true });
            await InvokeAsync(Find<Button>(shell, "UnmatchedMatch_u11"));
            await Until(() => OpenDialog(window) is SiloPlayer.Controls.MatchItemDialog);
            Check(OpenDialog(window) is SiloPlayer.Controls.MatchItemDialog, "Match opens the existing item match tool");
            OpenDialog(window)?.Hide();
            await Until(() => OpenDialog(window) == null);

            await OpenHealthTileAsync(shell, page, "Matcher");
            await Until(() => Find<HyperlinkButton>(shell, "MatcherLibrary_1") != null);
            await InvokeAsync(Find<HyperlinkButton>(shell, "MatcherLibrary_1"));
            await Until(() => Find<FrameworkElement>(shell, "MatcherDetail") != null && Texts(shell).Any(text => text.Contains("Heat (1995)", StringComparison.Ordinal)));
            Check(Texts(shell).Any(text => text.Contains("Heat (1995)", StringComparison.Ordinal)), "the matcher detail shows rejected candidates");
            await CheckMatcherLongPathAsync(window, outer, shell);
            await InvokeAsync(Find<Button>(shell, "MatcherRetry_1"));
            await Until(() => server.Requests.Contains("POST /api/v2/libraries/1/metadata-match-queue/retry"));
            Check(server.Requests.Contains("POST /api/v2/libraries/1/metadata-match-queue/retry"), "Retry now asks the matcher to retry");

            await OpenHealthTileAsync(shell, page, "Ambiguous");
            await Until(() => Find<Button>(shell, "AmbiguousOverride_" + Uri.EscapeDataString("/media/movies/Root 1")) != null);
            Check(server.Requests.Any(line => line.StartsWith("GET /api/v2/libraries/roots?library_id=2&limit=50&state=ambiguous", StringComparison.Ordinal)), "ambiguous roots read the first library's first page on open");
            Check(Find<Button>(shell, "AmbiguousLoadMore") != null && Find<Button>(shell, "AmbiguousNext") != null, "more roots page locally and load on demand");
            await InvokeAsync(Find<Button>(shell, "AmbiguousOverride_" + Uri.EscapeDataString("/media/movies/Root 1")));
            await Until(() => DialogControl<Button>(window, "RootOverrideSave") != null);
            Check(DialogControl<Button>(window, "RootOverrideRemove") is { IsEnabled: true }, "an active override can be removed");
            await CaptureAsync(outer, "libraries-root-override-1440x900.png");
            await CapturePopupAsync(window, "libraries-root-override-1440x900-popup.png");
            await InvokeAsync(DialogControl<Button>(window, "RootOverrideSave"));
            await Until(() => server.Requests.Contains("PUT /api/v2/libraries/roots/override"));
            Check(server.Bodies.GetValueOrDefault("PUT /api/v2/libraries/roots/override")?.Contains("\"forced_type\":\"movie\"") == true, "Save sends the forced values");

            await OpenHealthTileAsync(shell, page, "Skipped");
            await Until(() => Find<Button>(shell, "SkippedSort_reason") != null);
            await InvokeAsync(Find<Button>(shell, "SkippedSort_reason"));
            Check(Find<Button>(shell, "SkippedSort_reason") is { } sort && AutomationProperties.GetItemStatus(sort) == "ascending", "a header click sorts ascending");
            await InvokeAsync(Find<Button>(shell, "SkippedRow_" + Uri.EscapeDataString("1:/media/movies/Extras")));
            await Until(() => Texts(shell).Contains("/media/movies/Extras/a.mkv"));
            Check(Texts(shell).Contains("/media/movies/Extras/a.mkv"), "a skipped root expands to its paths");

            await OpenHealthTileAsync(shell, page, "Stale");
            await Until(() => Find<Button>(shell, "StaleMatch_" + Uri.EscapeDataString("st1:tmdb")) != null);
            Check(Find<Button>(shell, "StaleMatch_" + Uri.EscapeDataString("st1:tmdb")) != null, "stale identifiers offer Match");
            await CaptureAsync(outer, "libraries-diagnostics-1440x900.png");
            await CheckDiagnosticsLayoutAsync(window, outer, shell, page);
            await CheckUnlinkedFilesAsync(window, outer, shell, page, server, realtime);
            await InvokeAsync(Find<Button>(shell, "LibrariesTab_Libraries"));
            await Until(() => page.SelectedTab == AdminLibrariesTab.Libraries && Shown(Find<FrameworkElement>(shell, "LibrariesTable")));


            // ── Libraries / Scan Activity / Catalog Health tabs ───────────
            page = await RunTabsAsync(window, outer, shell, inner, page, server, realtime);
            controller = page.Controller!;
            await Until(() => controller.State.CanReorder);

            // ── Viewports ────────────────────────────────────────────────
            foreach (var (width, height) in new[] { (1440, 600), (1920, 600) })
            {
                Resize(window, width, height);
                await Task.Delay(300);
                ((ScrollViewer)Field(page, "_scroll")!).ChangeView(null, 0, null, true);
                await Task.Delay(100);
                Check(Find<FrameworkElement>(shell, "LibrariesTable") != null, $"the table shows at {width}×{height}");
                await CaptureAsync(outer, $"libraries-{width}x{height}.png");
            }
            Resize(window, 800, 600);
            await Until(() => Find<FrameworkElement>(shell, "LibrariesCards") != null);
            Check(Find<FrameworkElement>(shell, "LibrariesCards") != null && Find<FrameworkElement>(shell, "LibrariesTable") == null, "below 1024 px the list becomes cards");
            ((ScrollViewer)Field(page, "_scroll")!).ChangeView(null, 0, null, true);
            await CaptureAsync(outer, "libraries-cards-800x600.png");
            await Until(() => controller.State.CanReorder && Find<Button>(shell, "LibrariesMenu_1") != null);
            await InvokeAsync(Find<Button>(shell, "LibrariesMenu_1"));
            await Until(() => FindInPopups<Button>(window, "LibrariesMenuUp_1") != null);
            await CaptureAsync(outer, "libraries-card-menu-800x600.png");
            await CapturePopupAsync(window, "libraries-card-menu-800x600-popup.png");
            var reorders = server.Requests.Count(line => line == "POST /api/v2/libraries/reorder");
            await InvokeAsync(FindInPopups<Button>(window, "LibrariesMenuUp_1"));
            await Until(() => server.Requests.Count(line => line == "POST /api/v2/libraries/reorder") == reorders + 1);
            Check(server.Bodies.GetValueOrDefault("POST /api/v2/libraries/reorder")?.StartsWith("{\"entries\":[{\"id\":\"1\",\"position\":0}", StringComparison.Ordinal) == true,
                "the card menu's Move up writes the new order");
            await Until(() => FindInPopups<Button>(window, "LibrariesMenuUp_1") is { IsEnabled: false });
            Check(FindInPopups<Button>(window, "LibrariesMenuUp_1") is { IsEnabled: false }, "the menu stays open and updates after a move");
            ClosePopups(window);
            await InvokeAsync(Find<Button>(shell, "LibrariesAdd"));
            await Until(() => Find<FrameworkElement>(shell, "LibraryEditor") != null);
            await CaptureAsync(outer, "libraries-editor-800x600.png");
            await InvokeAsync(Find<Button>(shell, "LibraryEditorCancel"));
            await Until(() => page.EditorSession == null);
            Check(page.EditorSession == null, "Cancel closes the editor");
            Resize(window, 1440, 900);
            await Until(() => Find<FrameworkElement>(shell, "LibrariesTable") != null);
            RunLayoutPrimitiveChecks();
            await RunVisualMatrixAsync(window, outer, shell, page, server);
            page = await RunTabsLayoutAsync(window, outer, shell, inner, page, server, realtime);
            controller = page.Controller!;
            await CheckScaledDiagnosticsLayoutAsync(window, outer, shell, page);

            // ── Legacy Autoscan link ─────────────────────────────────────
            // ── A fresh page seeds its scans from the activity store, with no snapshot ──
            // The store has held `scans` since the admin authority became available, so a page opened now is a second holder of the channel; the real client
            // (ref-counted: a subscribe frame and its snapshot only go out when a channel's count rises from 0 to 1) sends it nothing. The rows must come from the store.
            var storeScans = store.Current.Scans.Count;
            var snapshotsBefore = realtime.SnapshotsSent;
            Check(store.Current.ScansLoaded && storeScans > 0, $"the activity store holds scans before the new page opens (holds {storeScans})");
            AdminShellPage.Open(new AdminRouteRequest(AdminRoute.Libraries, new Dictionary<string, string> { ["tab"] = "autoscan", ["view"] = "activity" }));
            await Until(() => inner.Content is AdminLibrariesPage legacy && legacy != page && Texts(shell).Contains(AdminLibrariesText.T("admin.native.libraries.autoscanMoved")));
            Check(Texts(shell).Contains(AdminLibrariesText.T("admin.native.libraries.autoscanMoved")), "an old Autoscan tab link explains that Autoscan is not available yet");
            page = (AdminLibrariesPage)inner.Content;
            await Until(() => page.Controller?.State.Loaded == true);
            Check(realtime.SnapshotsSent == snapshotsBefore, "opening a new page sends no scans snapshot (the store already holds the channel)");
            Check(page.Controller!.State.Scans.Count == storeScans, $"the new page seeds its {storeScans} scan(s) from the activity store (shows {page.Controller.State.Scans.Count})");
            await Until(() => Find<Button>(shell, "LibrariesScanPill_1") is { IsLoaded: true } && Find<FrameworkElement>(shell, "LibrariesSummary") is { IsLoaded: true });
            Check(Find<Button>(shell, "LibrariesScanPill_1") != null && Find<FrameworkElement>(shell, "LibrariesSummary") != null, "the seeded scans render as the row pill and the summary strip without any snapshot");
            Check(realtime.SnapshotsSent == snapshotsBefore, "no scans snapshot arrived while the seeded rows rendered");

            server.OmitEpisodeOrderingCapability = true;
            await page.Controller!.OpenAsync();
            await Until(() => Find<Button>(shell, "LibrariesEdit_2") is { IsLoaded: true, IsEnabled: true });
            await InvokeAsync(Find<Button>(shell, "LibrariesEdit_2"));
            await InvokeAsync(Find<Button>(shell, "LibraryEditorTab_Metadata"));
            await Until(() => Find<ToggleSwitch>(shell, "LibraryEditorAutoTranslate") is { IsLoaded: true });
            Check(Find<FrameworkElement>(shell, "LibraryEditorEpisodeOrder") == null, "a server omitting episode_ordering hides Episode order");
            await InvokeAsync(Find<Button>(shell, "LibraryEditorCancel"));
            await Until(() => page.EditorSession == null);

            // Last of the page checks: it re-opens the controller, which resets the diagnostics already read.
            await CheckSeekPreviewSidecarsAsync(window, outer, shell, page, server);
            await CheckDialogueCardAsync(window, outer, shell, page, server);

            // ── Retirement ───────────────────────────────────────────────
            await Until(() => Find<Button>(shell, "LibrariesAdd") is { IsLoaded: true, IsEnabled: true });
            await InvokeAsync(Find<Button>(shell, "LibrariesAdd"));
            await Until(() => page.EditorSession != null);
            auth.SetCurrentUser(new UserInfo { Id = "1", Username = "synthetic-admin", Role = "user" });
            await Until(() => page.Controller == null || page.Controller.State.Owner == null);
            Check(page.Controller == null || page.Controller.State is { Owner: null, Libraries.Count: 0 }, "authority retirement clears the page data");
            await Until(() => page.EditorSession == null && Find<FrameworkElement>(shell, "LibraryEditor") == null, 2000);
            Check(page.EditorSession == null && Find<FrameworkElement>(shell, "LibraryEditor") == null, "authority retirement closes the editor");
            realtime.Silence();
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_LIBRARIES_SKIP_REMEDIATION") != "1") await RunRemediationAsync(window);
        }
        finally
        {
            window.Content = previousContent;
            field.SetValue(null, previous);
        }
        if (Failures.Count > 0) throw new InvalidOperationException($"Admin Libraries fixture failed: {string.Join("; ", Failures)}");
        Program.Log("PASS: Admin Libraries native fixture completed; synthetic server only, no live server, file picker, phone or visual parity certification.");
    }

    // ── Helpers ──────────────────────────────────────────────────────────

    private static void SelectRadio(RadioButton radio) =>
        ((ISelectionItemProvider)new RadioButtonAutomationPeer(radio).GetPattern(PatternInterface.SelectionItem)).Select();

    private static async Task CheckEpisodeOrderAsync(FrameworkElement outer, AdminShellPage shell, AdminLibrariesPage page, Server server)
    {
        const string id = "LibraryEditorEpisodeOrder";
        const string key = "web.admin.common.libraryEditor.metadata.episodeOrder";
        string? Fallback() => Find<TextBlock>(shell, id + "Fallback")?.Text;
        var disabled = AdminLibrariesText.T(key + "NoFallback", ("provider", "TMDB"), ("other", "TVDB"));
        var enabled = AdminLibrariesText.T(key + "Fallback", ("provider", "TVDB"), ("other", "TMDB"));
        async Task OpenAsync()
        {
            await Until(() => Find<Button>(shell, "LibrariesEdit_2") is { IsLoaded: true, IsEnabled: true });
            await InvokeAsync(Find<Button>(shell, "LibrariesEdit_2"));
            await InvokeAsync(Find<Button>(shell, "LibraryEditorTab_Metadata"));
        }
        async Task CaptureOrderAsync(string name)
        {
            var card = Find<FrameworkElement>(shell, id)!;
            card.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false, VerticalAlignmentRatio = 0 });
            await Task.Delay(100);
            await CaptureAsync(outer, name);
        }

        await OpenAsync();
        await Until(() => Find<RadioButton>(shell, id + "_tmdb") is { IsLoaded: true, IsChecked: true } && Fallback() == disabled);
        Check(Fallback() == disabled, "inherited Episode order selects TMDB and explains that TVDB is turned off");
        Check(Texts(Find<FrameworkElement>(shell, id)!).Contains(AdminLibrariesText.T(key + "Override")), "Episode order names the per-show override");
        Check(Find<TextBlock>(shell, id + "Change") == null, "unchanged Episode order hides the renumbering note");
        await CaptureOrderAsync("libraries-episode-order-inherited.png");

        SelectRadio(Find<RadioButton>(shell, id + "_tvdb")!);
        await Until(() => Find<TextBlock>(shell, id + "Change") is { IsLoaded: true });
        Check(Fallback() == enabled, "changing Episode order to TVDB shows the TMDB fallback");
        Check(Find<TextBlock>(shell, id + "Change")?.Text == AdminLibrariesText.T(key + "Change") && page.EditorSession?.State.IsDirty == true,
            "changing Episode order shows the renumbering note and marks the draft dirty");
        await CaptureOrderAsync("libraries-episode-order-changed.png");

        server.EpisodeOrderRefreshRunning = true;
        await InvokeAsync(Find<Button>(shell, "LibraryEditorSave"));
        await Until(() => Find<TextBlock>(shell, "LibraryEditorError")?.Text.Length > 0);
        Check(Find<TextBlock>(shell, "LibraryEditorError")?.Text == "Refresh is running." &&
            Find<RadioButton>(shell, id + "_tvdb")?.IsChecked == true, "a running refresh shows the server's message and keeps the choice");
        server.EpisodeOrderRefreshRunning = false;
        await InvokeAsync(Find<Button>(shell, "LibraryEditorSave"));
        await Until(() => page.EditorSession == null);
        using var patch = JsonDocument.Parse(server.Bodies["PATCH /api/v2/libraries/2"]);
        Check(patch.RootElement.GetProperty("episode_order_provider").GetString() == "tvdb", "Save writes the chosen Episode order on PATCH");

        await OpenAsync();
        await Until(() => Find<RadioButton>(shell, id + "_tvdb") is { IsLoaded: true, IsChecked: true });
        Check(Find<TextBlock>(shell, id + "Change") == null, "reopening preserves the saved Episode order without a renumbering note");
        await InvokeAsync(Find<Button>(shell, "LibraryEditorCancel"));
    }

    /// <summary>Imported seek previews (official #6098): the FFmpeg switch and the badges; an older server shows neither.</summary>
    private static async Task CheckSeekPreviewSidecarsAsync(Window window, FrameworkElement outer, AdminShellPage shell, AdminLibrariesPage page, Server server)
    {
        const string previews = "LibraryEditorTrickplay";
        const string generate = "LibraryEditorTrickplayGenerate";
        ToggleSwitch? Switch(string id) => Find<ToggleSwitch>(shell, id);
        async Task OpenAsync(string button)
        {
            await Until(() => Find<Button>(shell, button) is { IsLoaded: true, IsEnabled: true });
            await InvokeAsync(Find<Button>(shell, button));
            await Until(() => Find<Button>(shell, "LibraryEditorTab_Advanced") != null);
            await InvokeAsync(Find<Button>(shell, "LibraryEditorTab_Advanced"));
            await Until(() => Switch(previews) is { IsLoaded: true });
        }
        async Task PreviewsAsync(bool on)
        {
            Switch(previews)!.IsOn = on;
            await Task.Delay(300);
        }
        async Task CaptureCardsAsync(string name)
        {
            var last = Switch(generate) ?? Switch(previews)!;
            last.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false, VerticalAlignmentRatio = 0.6 });
            await Task.Delay(300);
            await CaptureAsync(outer, name);
        }
        async Task CloseAsync()
        {
            await InvokeAsync(Find<Button>(shell, "LibraryEditorCancel"));
            await Until(() => page.EditorSession == null);
        }
        bool Badge(string text) => Descendants(shell).OfType<FrameworkElement>().Any(element => AutomationProperties.GetName(element).Contains(text, StringComparison.Ordinal));

        await OpenAsync("LibrariesEdit_1");
        await PreviewsAsync(true);
        Check(Switch(generate) == null, "a server without sidecars offers no FFmpeg generation switch");
        await CaptureCardsAsync("libraries-editor-previews-old-server-1440x900.png");
        await PreviewsAsync(false);
        await CloseAsync();

        server.Sidecars = true;
        server.Libraries = server.Libraries.Select(library => library.Id is "1" or "2" ? library with { Generate = library.Id == "1" } : library).ToList();
        await page.Controller!.OpenAsync();
        await Until(() => Badge("sidecars only"));
        Check(Badge("8 ready \u00b7 2 waiting \u00b7 4 awaiting sidecar \u00b7 2 in progress"), "a library awaiting sidecars counts them apart from waiting files");
        Check(Badge("20 ready \u00b7 6 awaiting sidecar \u00b7 sidecars only") && Badge("Previews ready"), "a sidecar-only library with nothing left to do reads as ready");
        await CaptureAsync(outer, "libraries-previews-sidecars-1440x900.png");

        await OpenAsync("LibrariesEdit_1");
        Check(Switch(generate) == null, "the FFmpeg switch is hidden while seek previews are off");
        await CaptureCardsAsync("libraries-editor-previews-off-1440x900.png");
        await PreviewsAsync(true);
        await Until(() => Switch(generate) is { IsLoaded: true });
        Check(Switch(generate) is { IsOn: true, IsEnabled: true } &&
            Texts(shell).Contains(AdminLibrariesText.T("web.admin.common.libraryEditor.advanced.trickplayGenerate")), "turning seek previews on offers FFmpeg generation, on by default");
        await CaptureCardsAsync("libraries-editor-generate-on-1440x900.png");
        Switch(generate)!.IsOn = false;
        await Until(() => page.EditorSession?.State.TrickplayGenerate == false && Switch(generate) is { IsLoaded: true, IsOn: false });
        await CaptureCardsAsync("libraries-editor-generate-off-1440x900.png");
        Resize(window, 800, 600);
        await Task.Delay(400);
        await CaptureCardsAsync("libraries-editor-generate-off-800x600.png");
        Resize(window, 1440, 900);
        await Task.Delay(400);
        await PreviewsAsync(false);
        await InvokeAsync(Find<Button>(shell, "LibraryEditorSave"));
        await Until(() => page.EditorSession == null);
        using (var patch = JsonDocument.Parse(server.Bodies["PATCH /api/v2/libraries/1"]))
            Check(patch.RootElement.TryGetProperty("trickplay_generate", out var sent) && !sent.GetBoolean() && !patch.RootElement.TryGetProperty("trickplay_enabled", out _),
                "the changed setting is saved while previews are off, without the unchanged preview switch");

        // A new library has no setting of its own: the server's capability alone offers the switch.
        await OpenAsync("LibrariesAdd");
        await PreviewsAsync(true);
        Check(Switch(generate) is { IsOn: true }, "a new library offers FFmpeg generation when the server reports sidecars");
        await PreviewsAsync(false);
        await CloseAsync();

        server.Sidecars = false;
        server.Libraries = server.Libraries.Select(library => library with { Generate = null }).ToList();
        await page.Controller!.OpenAsync();
        await Until(() => !Badge("sidecars only") && Find<Button>(shell, "LibrariesEdit_1") is { IsLoaded: true, IsEnabled: true });
    }

    /// <summary>Official #6930/#6941: the "Process dialogue" consent card, its provider states and a server without it.</summary>
    private static async Task CheckDialogueCardAsync(Window window, FrameworkElement outer, AdminShellPage shell, AdminLibrariesPage page, Server server)
    {
        ToggleSwitch? Consent() => Find<ToggleSwitch>(shell, "LibraryEditorDialogue");
        // The next editor opening reads the capability again, as after its 60 seconds.
        void Stale() => typeof(AdminLibrariesController).GetField("_dialogueReadAt", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(page.Controller, null);
        async Task OpenAsync()
        {
            await Until(() => Find<Button>(shell, "LibrariesEdit_1") is { IsLoaded: true, IsEnabled: true });
            await InvokeAsync(Find<Button>(shell, "LibrariesEdit_1"));
            await Until(() => Find<Button>(shell, "LibraryEditorTab_Advanced") != null);
            await InvokeAsync(Find<Button>(shell, "LibraryEditorTab_Advanced"));
            await Until(() => Find<ToggleSwitch>(shell, "LibraryEditorIntroDetection") is { IsLoaded: true });
        }
        async Task CloseAsync()
        {
            await InvokeAsync(Find<Button>(shell, "LibraryEditorCancel"));
            await Until(() => page.EditorSession == null);
        }
        async Task CaptureCardAsync(string name)
        {
            Consent()!.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false, VerticalAlignmentRatio = 0.7 });
            await Task.Delay(300);
            await CaptureAsync(outer, name);
        }
        bool Says(string text) => Texts(shell).Any(value => value.Contains(text, StringComparison.Ordinal));
        const string unavailable = "Set up a text provider in AI Services first.";
        const string nothingSent = "No text provider is set, so nothing is sent. Set one up in AI Services.";

        await OpenAsync();
        Check(Consent() == null, "a server without the Watch Companion capability shows no Process dialogue card");
        await CloseAsync();

        server.Companion = "{\"state\":\"available\",\"text_provider\":\"set\"}";
        Stale(); await OpenAsync();
        await Until(() => Consent() is { IsLoaded: true });
        Check(Says("Process dialogue") && Says("(now Synthetic Writer)") && Says("Just said works without this."), "the consent card states what is sent and names the text provider");
        var intro = Find<ToggleSwitch>(shell, "LibraryEditorIntroDetection")!;
        Check(Consent()!.TransformToVisual(outer).TransformPoint(default).Y > intro.TransformToVisual(outer).TransformPoint(default).Y, "the card is last in Advanced");
        Check(Consent() is { IsOn: false, IsEnabled: true } && !Says(unavailable), "consent is off and can be turned on");
        await CaptureCardAsync("admin-library-dialogue.png");
        Consent()!.IsOn = true;
        await Until(() => page.EditorSession?.State.DialogueEnabled == true);
        await InvokeAsync(Find<Button>(shell, "LibraryEditorSave"));
        await Until(() => page.EditorSession == null);
        using (var patch = JsonDocument.Parse(server.Bodies["PATCH /api/v2/libraries/1"]))
            Check(patch.RootElement.TryGetProperty("dialogue_processing_enabled", out var sent) && sent.GetBoolean(), "turning consent on saves it");

        server.Companion = "{\"state\":\"available\",\"text_provider\":\"none\"}";
        Stale(); await OpenAsync();
        await Until(() => Consent() is { IsLoaded: true } && Says(unavailable));
        Check(Consent() is { IsOn: false, IsEnabled: false } && !Says("(now "), "without a text provider consent cannot be turned on");
        await CaptureCardAsync("admin-library-dialogue-no-provider.png");
        await CloseAsync();

        server.DialogueSaved = true;
        await page.Controller!.OpenAsync();
        Stale(); await OpenAsync();
        await Until(() => Consent() is { IsLoaded: true, IsOn: true } && Says(nothingSent));
        Check(Consent()!.IsEnabled, "a saved consent can still be turned off without a provider");
        Check(AutomationProperties.GetHelpText(Consent()!).Contains(nothingSent, StringComparison.Ordinal), "the consent switch explains that nothing is sent without a provider");
        Resize(window, 560, 800);
        await Task.Delay(400);
        await CaptureCardAsync("admin-library-dialogue-560.png");
        Resize(window, 1440, 900);
        await Task.Delay(400);
        Consent()!.IsOn = false;
        await Until(() => Says(unavailable) && Consent() is { IsOn: false, IsEnabled: false });
        await InvokeAsync(Find<Button>(shell, "LibraryEditorSave"));
        await Until(() => page.EditorSession == null);
        using (var patch = JsonDocument.Parse(server.Bodies["PATCH /api/v2/libraries/1"]))
            Check(patch.RootElement.TryGetProperty("dialogue_processing_enabled", out var sent) && !sent.GetBoolean(), "turning consent off saves it");

        server.DialogueSaved = false; server.Companion = null;
        await page.Controller!.OpenAsync();
        await Until(() => Find<Button>(shell, "LibrariesEdit_1") is { IsLoaded: true, IsEnabled: true });
    }

    private static void Resize(Window window, int width, int height)
    {
        var scale = window.Content?.XamlRoot?.RasterizationScale ?? 1;
        window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32((int)Math.Round(width * scale), (int)Math.Round(height * scale)));
    }

    private static async Task CaptureAsync(FrameworkElement element, string name)
    {
        element.UpdateLayout();
        await Task.Delay(200);
        var bitmap = new RenderTargetBitmap();
        await bitmap.RenderAsync(element);
        Check(bitmap.PixelWidth > 0 && bitmap.PixelHeight > 0, $"{name} rendered");
        var folder = await StorageFolder.GetFolderFromPathAsync(Path.GetFullPath(Program.ResultDirectory));
        var file = await folder.CreateFileAsync(name, CreationCollisionOption.ReplaceExisting);
        using var stream = await file.OpenAsync(FileAccessMode.ReadWrite);
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96,
            (await bitmap.GetPixelsAsync()).ToArray());
        await encoder.FlushAsync();
    }

    private static Window? _window;

    /// <summary>
    /// Captures the open dialog or flyout element (a page capture does not include the popup layer).
    /// When the host cannot rasterize that layer the run records a NOTE, not a pass.
    /// </summary>
    private static async Task CapturePopupAsync(Window window, string name)
    {
        if (window.Content?.XamlRoot is not { } root) return;
        FrameworkElement? target = null;
        foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(root))
        {
            if (popup.Child == null) continue;
            target = Descendants(popup.Child).OfType<ContentDialog>().FirstOrDefault() as FrameworkElement
                ?? Descendants(popup.Child).OfType<FlyoutPresenter>().FirstOrDefault() ?? target;
        }
        Check(target != null, name + " has an open dialog or flyout");
        if (target == null) return;
        try
        {
            target.UpdateLayout();
            await Task.Delay(150);
            var bitmap = new RenderTargetBitmap();
            await bitmap.RenderAsync(target);
            if (bitmap.PixelWidth == 0 || bitmap.PixelHeight == 0) { Program.Log("NOTE: " + name + " not captured: the popup rendered no pixels"); return; }
            var folder = await StorageFolder.GetFolderFromPathAsync(Path.GetFullPath(Program.ResultDirectory));
            var file = await folder.CreateFileAsync(name, CreationCollisionOption.ReplaceExisting);
            using var stream = await file.OpenAsync(FileAccessMode.ReadWrite);
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
            encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, (await bitmap.GetPixelsAsync()).ToArray());
            await encoder.FlushAsync();
            Program.Log("PASS: " + name + " captured (" + bitmap.PixelWidth + "x" + bitmap.PixelHeight + ")");
        }
        catch (ArgumentException) { Program.Log("NOTE: " + name + " not captured: the popup layer cannot be rendered to a bitmap here"); }
    }

    private static async Task InvokeAsync(ButtonBase? button, bool twice = false)
    {
        if (button == null) { Check(false, "expected button exists"); return; }
        var id = AutomationProperties.GetAutomationId(button);
        button.StartBringIntoView();
        await Task.Delay(100);
        // A re-render may have replaced the control after it was found; act on the current one.
        if (!button.IsLoaded && _window?.Content is { } content)
        {
            // The replacement is in the tree before it is laid out: wait until it is loaded (bounded), then act on it. Without this the check below
            // fails whenever a re-render lands inside the 100 ms above, although the button the admin would press is there and enabled.
            await Until(() => (Find<ButtonBase>(content, id) ?? FindInPopups<ButtonBase>(_window, id)) is { IsLoaded: true });
            button = Find<ButtonBase>(content, id) ?? FindInPopups<ButtonBase>(_window, id) ?? button;
        }
        Check(button.IsLoaded && button.IsEnabled, $"{AutomationProperties.GetAutomationId(button)} is rendered and enabled before invocation");
        var peer = FrameworkElementAutomationPeer.CreatePeerForElement(button) as Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider;
        if (peer == null) throw new InvalidOperationException("The rendered button has no invocation provider.");
        peer.Invoke();
        if (twice) peer.Invoke();
        await Task.Delay(80);
    }

    private static ContentDialog? OpenDialog(Window window)
    {
        if (window.Content?.XamlRoot is not { } root) return null;
        foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(root))
            if (popup.Child is { } child && Descendants(child).OfType<ContentDialog>().FirstOrDefault() is { } dialog) return dialog;
        return null;
    }

    private static T? DialogControl<T>(Window window, string automationId) where T : FrameworkElement => FindInPopups<T>(window, automationId);

    private static T? FindInPopups<T>(Window window, string automationId) where T : FrameworkElement
    {
        if (window.Content?.XamlRoot is not { } root) return null;
        foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(root))
            if (popup.Child is { } child && Find<T>(child, automationId) is { } match) return match;
        return null;
    }

    private static void ClosePopups(Window window)
    {
        if (window.Content?.XamlRoot is not { } root) return;
        foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(root).ToArray())
            if (popup.Child is FlyoutPresenter || (popup.Child != null && Descendants(popup.Child).OfType<FlyoutPresenter>().Any())) popup.IsOpen = false;
    }

    private static bool TrySendKey(nuint key)
    {
        var target = GetFocus();
        GetWindowThreadProcessId(target, out var process);
        if (target == 0 || process != (uint)Environment.ProcessId) return false;
        return PostMessage(target, 0x0100, key, 1) && PostMessage(target, 0x0101, key, unchecked((nint)0xC0000001u));
    }

    [DllImport("user32.dll")] private static extern nint GetFocus();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint target, out uint process);
    [DllImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool PostMessage(nint target, uint message, nuint wParam, nint lParam);

    private static T? Find<T>(DependencyObject root, string automationId) where T : FrameworkElement =>
        Descendants(root).OfType<T>().FirstOrDefault(element => AutomationProperties.GetAutomationId(element) == automationId);

    /// <summary>Drawn on screen: loaded, laid out, and no ancestor collapsed (a tab's collapsed panel keeps its children and their last size).</summary>
    private static bool Shown(FrameworkElement? element)
    {
        if (element is not { IsLoaded: true, ActualWidth: > 0 }) return false;
        for (DependencyObject? current = element; current != null; current = VisualTreeHelper.GetParent(current))
            if (current is UIElement { Visibility: Visibility.Collapsed }) return false;
        return true;
    }

    /// <summary>Opens a row's "More actions" menu and invokes one of its items (Verify mounts keeps the menu open; the others close it).</summary>
    private static async Task InvokeMenuAsync(Window window, DependencyObject root, string libraryId, string item)
    {
        var opened = false;
        for (var attempt = 0; attempt < 6 && !opened; attempt++)
        {
            // A menu that just closed (or a command that just finished) re-renders the list: let that settle, then use the button the list has now.
            await Task.Delay(300);
            if (Find<Button>(root, "LibrariesMenu_" + libraryId) is not { IsLoaded: true, IsEnabled: true } button) continue;
            var peer = FrameworkElementAutomationPeer.CreatePeerForElement(button) as Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider;
            if (peer == null) continue;
            peer.Invoke();
            try { await Until(() => FindInPopups<Button>(window, item + "_" + libraryId) is { IsEnabled: true }, 1500); opened = true; }
            catch (InvalidOperationException) { ClosePopups(window); }
        }
        if (!opened) throw new InvalidOperationException("The Libraries row menu for " + libraryId + " did not open.");
        await InvokeAsync(FindInPopups<Button>(window, item + "_" + libraryId));
    }

    /// <summary>Catalog Health on a page (no shell): selects the tab, then one tile, as clicks would.</summary>
    private static async Task ShowHealthAsync(AdminLibrariesPage page, string tile)
    {
        if (page.SelectedTab != AdminLibrariesTab.Health) { await InvokeAsync(Find<Button>(page, "LibrariesTab_Health")); await Until(() => page.SelectedTab == AdminLibrariesTab.Health); }
        await InvokeAsync(Find<Button>(page, "LibrariesTile_" + tile));
        await Until(() => page.SelectedHealthSection.ToString() == tile);
        await Task.Delay(100);
    }

    /// <summary>Back to the list: selects the Libraries tab on a page.</summary>
    private static async Task ShowLibrariesAsync(AdminLibrariesPage page)
    {
        if (page.SelectedTab == AdminLibrariesTab.Libraries) return;
        await InvokeAsync(Find<Button>(page, "LibrariesTab_Libraries"));
        await Until(() => page.SelectedTab == AdminLibrariesTab.Libraries);
        await Task.Delay(100);
    }

    /// <summary>Catalog Health: selects the tab, then one tile, as a click would.</summary>
    /// <summary>The shown diagnostics section draws its table (a bordered sideways scroller over a grid) rather than cards.</summary>
    private static bool ShowsDiagnosticsTable(DependencyObject root) =>
        Descendants(root).OfType<ScrollViewer>().Any(scroller => scroller.Content is Grid && scroller.VerticalScrollBarVisibility == ScrollBarVisibility.Disabled
            && scroller.HorizontalScrollBarVisibility == ScrollBarVisibility.Auto && Shown(scroller));

    private static double RightOf(FrameworkElement element, FrameworkElement root) =>
        element.TransformToVisual(root).TransformPoint(new Windows.Foundation.Point(0, 0)).X + element.ActualWidth;

    /// <summary>Official #5191: Ambiguous Roots, Troubleshooting and Stale External IDs show their table from 1280 px and cards below; touch sizing stays below 1024.</summary>
    private static async Task CheckDiagnosticsLayoutAsync(Window window, FrameworkElement outer, AdminShellPage shell, AdminLibrariesPage page)
    {
        var buttons = new Dictionary<string, string>
        {
            ["Ambiguous"] = "AmbiguousOverride_" + Uri.EscapeDataString("/media/movies/Root 1"),
            ["Skipped"] = "SkippedLoadMore",
            ["Stale"] = "StaleMatch_" + Uri.EscapeDataString("st1:tmdb"),
        };
        foreach (var (width, table) in new[] { (1440, true), (1280, true), (1279, false), (1100, false), (800, false), (560, false) })
        {
            Resize(window, width, 900);
            await Task.Delay(500);
            foreach (var (tile, buttonId) in buttons)
            {
                await OpenHealthTileAsync(shell, page, tile);
                await Task.Delay(400);
                ((ScrollViewer)Field(page, "_scroll")!).ChangeView(null, 0, null, true);
                await Until(() => ShowsDiagnosticsTable(shell) == table);
                Check(ShowsDiagnosticsTable(shell) == table, $"[{width}] {tile} shows {(table ? "its table" : "cards")}");
                var cardAction = Find<Button>(shell, buttonId);
                if (!table && tile != "Skipped" && cardAction != null)
                    Check(width >= 1024 ? cardAction.ActualHeight <= 36 : cardAction.ActualHeight >= 43.5, $"[{width}] a {tile} card action is {(width >= 1024 ? "the desktop" : "the touch")} height (is {cardAction.ActualHeight:0})");
                if (table && tile != "Skipped") Check(cardAction != null && cardAction.ActualHeight <= 36, $"[{width}] a {tile} table action stays compact");
                var page1 = (ScrollViewer)Field(page, "_scroll")!;
                Check(page1.ScrollableWidth < 1, $"[{width}] {tile} does not make the page scroll sideways ({page1.ScrollableWidth:0})");
                if (width is 1440 or 1100 or 560) await CaptureAsync(outer, $"libraries-diagnostics-{tile.ToLowerInvariant()}-{width}x900.png");
            }
        }
        Resize(window, 1440, 900);
        await Task.Delay(500);
    }

    /// <summary>Unlinked Episode Files (0.24.0): the tile with its total before it is chosen, the table and cards, filter, paging, and a scan that reads it again.</summary>
    private static async Task CheckUnlinkedFilesAsync(Window window, FrameworkElement outer, AdminShellPage shell, AdminLibrariesPage page, Server server, Realtime realtime)
    {
        int Reads() => server.Requests.Count(line => line.Contains("unlinked-episode-files", StringComparison.Ordinal));
        string[] Tiles() => [.. Descendants(shell).OfType<Button>().Where(Shown).Select(AutomationProperties.GetAutomationId).Where(id => id.StartsWith("LibrariesTile_", StringComparison.Ordinal))];
        int FirstRow()
        {
            var tiles = Descendants(shell).OfType<Button>().Where(button => AutomationProperties.GetAutomationId(button).StartsWith("LibrariesTile_", StringComparison.Ordinal) && Shown(button)).ToArray();
            return tiles.Count(tile => Math.Abs(tile.TransformToVisual(outer).TransformPoint(default).Y - tiles[0].TransformToVisual(outer).TransformPoint(default).Y) < 2);
        }
        string Count() => AutomationProperties.GetName(Find<Button>(shell, "LibrariesTile_Unlinked")!);
        bool Table() => Texts(shell).Contains("File path");
        // The capabilities answer after the page is up, as on a slow server.
        Task Capabilities(int? files)
        {
            server.Unlinked = files;
            return (Task)typeof(AdminLibrariesController).GetMethod("LoadCapabilitiesAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page.Controller, [page.Controller!.State.Owner])!;
        }
        Check(Tiles().Length == 5 && FirstRow() == 5 && Reads() == 0, "a server without the list keeps five tiles and is not asked for unlinked files");

        await Capabilities(63);
        await Until(() => Tiles().Length == 6 && FirstRow() == 6 && Count().StartsWith("63 ", StringComparison.Ordinal));
        Check(Tiles()[1] == "LibrariesTile_Unlinked" && FirstRow() == 6 && page.SelectedHealthSection == AdminHealthSection.Stale && Reads() == 1, "Unlinked Episode Files is the second of six tiles in one row and shows its total before it is chosen");
        await OpenHealthTileAsync(shell, page, "Unlinked");
        await Until(() => Table() && Texts(shell).Contains("/media/shows/Lost (2004)/Season 02/Lost - S02E00 part 1.mkv"));
        Check(Reads() == 1 && new[] { "Title", "Library", "File path", "(2004)" }.All(Texts(shell).Contains), "the chosen tile shows what was read, in a table");
        var help = Descendants(shell).OfType<TextBlock>().First(text => text.Inlines.OfType<Microsoft.UI.Xaml.Documents.Run>().Any(run => run.Text == "S01E02"));
        Check(help.Inlines.OfType<Microsoft.UI.Xaml.Documents.Run>().Where(run => run.FontFamily.Source == "Consolas").Select(run => run.Text).SequenceEqual(["S01E02", "S00E05", "E00"]) && !help.Text.Contains('<'), "the description sets the file names' codes in a fixed-width font");
        Check(Descendants(shell).OfType<TextBlock>().First(text => text.Text.EndsWith("part 1.mkv", StringComparison.Ordinal)).IsTextSelectionEnabled, "a path can be selected and copied");
        Check(Texts(shell).Contains("Showing 50 files"), "the footer says how many are loaded");
        await InvokeAsync(Find<Button>(shell, "UnlinkedLoadMore"));
        await Until(() => Texts(shell).Any(text => text.Contains("63", StringComparison.Ordinal)) && Find<Button>(shell, "UnlinkedLoadMore") == null);
        await InvokeAsync(Find<Button>(shell, "UnlinkedLast"));
        await Until(() => Texts(shell).Contains("/media/shows/Lost (2004)/Season 02/Lost - S02E00 part 63.mkv"));

        Check(Find<HyperlinkButton>(shell, "UnlinkedSeries_62") != null && Find<HyperlinkButton>(shell, "UnlinkedSeries_61") == null &&
            Texts(shell).Contains(AdminLibrariesText.T("admin.native.libraries.seriesScopeUnavailable", ("id", "2147483648"))), "an oversized library ID explains why the series cannot open instead of offering an unscoped link");
        Check(Descendants(shell).OfType<TextBlock>().Any(text => text.Text == AdminPathText.Isolate(RtlUnlinkedPath) && !text.IsTextSelectionEnabled) &&
            Find<Button>(shell, "UnlinkedCopy_61")?.CommandParameter as string == RtlUnlinkedPath, "adjacent RTL folders are isolated for display and Copy path receives the original string");

        void ScanCompleted() => realtime.Event("scans", "scan.completed", "{\"id\":\"unlinked\",\"library_id\":2,\"mode\":\"library\",\"status\":\"completed\"}");
        server.Unlinked = 62;
        ScanCompleted();
        await Until(() => Count().StartsWith("62 ", StringComparison.Ordinal) && !Texts(shell).Contains("/media/shows/Lost (2004)/Season 02/Lost - S02E00 part 63.mkv"));
        Check(Texts(shell).Contains("/media/shows/Lost (2004)/Season 02/Lost - S02E00 part 62.mkv"), "a completed scan reads the loaded files again and keeps the page");

        var search = Find<TextBox>(shell, "UnlinkedSearch")!;
        search.Text = "part 7.mkv";
        await Until(() => Texts(shell).Contains("/media/shows/Lost (2004)/Season 02/Lost - S02E00 part 7.mkv") && !Texts(shell).Contains("/media/shows/Lost (2004)/Season 02/Lost - S02E00 part 62.mkv"));
        Check(Count().StartsWith("62 ", StringComparison.Ordinal), "a filter does not change the tile's total");
        server.Unlinked = 61;
        var beforeScan = Reads();
        ScanCompleted();
        await Until(() => Count().StartsWith("61 ", StringComparison.Ordinal) && Reads() >= beforeScan + 2);
        Check(Texts(shell).Contains("/media/shows/Lost (2004)/Season 02/Lost - S02E00 part 7.mkv"), "a scan updates the catalog total without losing the filter");
        search.Text = "nothing like this";
        await Until(() => Texts(shell).Contains("No unlinked episode files match your filter."));
        search.Text = "";
        await Until(() => Texts(shell).Contains("/media/shows/Lost (2004)/Season 02/Lost - S02E00 part 1.mkv"));
        foreach (var (width, table, columns) in new[] { (1440, true, 6), (1280, true, 6), (1279, false, 3), (1100, false, 3), (560, false, 2) })
        {
            Resize(window, width, 900);
            await Task.Delay(500);
            ((ScrollViewer)Field(page, "_scroll")!).ChangeView(null, 0, null, true);
            await Until(() => Table() == table && FirstRow() == columns);
            var path = Descendants(shell).OfType<TextBlock>().First(text => text.Text.EndsWith("/E00.mkv", StringComparison.Ordinal));
            var card = (FrameworkElement)Field(page, "_healthBody")!;
            Check(RightOf(path, card) <= card.ActualWidth - 8, $"[{width}] a long path wraps inside the list ({RightOf(path, card):0} of {card.ActualWidth:0})");
            Check(((ScrollViewer)Field(page, "_scroll")!).ScrollableWidth < 1 && !Descendants(shell).OfType<ScrollViewer>().Any(scroller => scroller.ScrollableWidth > 1 && Shown(scroller) && scroller.Content is Grid), $"[{width}] {columns} tiles in a row, {(table ? "the table" : "cards")}, nothing scrolls sideways");
            if (width is 1440 or 1100 or 560) await CaptureAsync(outer, $"libraries-unlinked-{width}x900.png");
        }
        Resize(window, 1440, 900);
        await Task.Delay(500);
        server.Unlinked = 0;
        ScanCompleted();
        await Until(() => Texts(shell).Contains("No unlinked episode files."));
        server.UnlinkedReadFails = true;
        ScanCompleted();
        await Until(() => Find<Button>(shell, "UnlinkedRetry") != null && page.TileStatus(AdminHealthSection.Unlinked).Error);
        Check(Texts(shell).Contains("Couldn't load unlinked episode files.") && !Texts(shell).Contains("No unlinked episode files."), "a failed refresh does not claim the list is empty");
        server.UnlinkedReadFails = false;
        server.Unlinked = 3;
        await InvokeAsync(Find<Button>(shell, "UnlinkedRetry"));
        await Until(() => Count().StartsWith("3 ", StringComparison.Ordinal) && Table());
        await Capabilities(null);
        await Until(() => Tiles().Length == 5 && page.SelectedHealthSection == AdminHealthSection.Unmatched);

        await Capabilities(3);
        await Until(() => Tiles().Length == 6 && Count().StartsWith("3 ", StringComparison.Ordinal));
        var owner = page.Controller!.State.Owner;
        var beforeRetire = Reads();
        server.Unlinked = null;
        var gate = server.CapabilitiesGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        typeof(AdminLibrariesController).GetMethod("OnRetired", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page.Controller, null);
        await Until(() => page.Controller!.State is { Loaded: true, Owner: { } current, Capabilities: null } && !ReferenceEquals(current, owner) && Tiles().Length == 5);
        Check(Reads() == beforeRetire && page.TileStatus(AdminHealthSection.Unlinked).Count == null, "pending capabilities inherit neither the previous owner's count nor permission to read");
        gate.SetResult();
        server.CapabilitiesGate = null;
        await Until(() => page.Controller!.State.Capabilities != null);
        Check(Tiles().Length == 5 && Reads() == beforeRetire, "the new unsupported owner never requests unlinked files");
    }

    private static async Task CheckScaledDiagnosticsLayoutAsync(Window window, FrameworkElement outer, AdminShellPage shell, AdminLibrariesPage page)
    {
        var scroller = (ScrollViewer)Field(page, "_scroll")!;
        Resize(window, 1440, 900);
        await Task.Delay(400);
        var accessibility = SiloPlayer.App.Services.GetRequiredService<AccessibilityService>();
        try
        {
            foreach (var (preference, scale, compact, wide) in new[] { ("large", 1.125, 1152, 1440), ("x-large", 1.25, 1280, 1600) })
            {
                accessibility.Apply(preference, "default", false, page);
                foreach (var width in new[] { 1440, 560, compact - 8, compact, wide - 8, wide }.Distinct())
                {
                    Resize(window, width, 900);
                    await ShowLibrariesAsync(page);
                    var id = width >= compact ? "LibrariesTable" : "LibrariesCards";
                    await Until(() => Shown(Find<FrameworkElement>(page, id)));
                    Check(Shown(Find<FrameworkElement>(page, id)), $"[{preference} {width}] Libraries shows {id}");
                    if (width is 1440 or 560)
                    {
                        accessibility.ApplySaved(page);
                        scroller.ChangeView(null, 0, null, disableAnimation: true);
                        await Task.Delay(200);
                        await CaptureAsync(outer, $"libraries-list-{preference}-{width}.png");
                        if (width == 560 && Find<FrameworkElement>(page, id) is { } cards)
                            await CaptureAsync(cards, $"libraries-list-{preference}-{width}-cards.png");
                    }
                    await OpenHealthTileAsync(shell, page, "Stale");
                    await Until(() => ShowsDiagnosticsTable(shell) == (width >= wide));
                    Check(ShowsDiagnosticsTable(shell) == (width >= wide), $"[{preference} {width}] Stale IDs follows the scaled wide breakpoint");
                    if (width is 1440 or 560)
                    {
                        accessibility.ApplySaved(page);
                        var tile = Find<Button>(page, "LibrariesTile_Stale")!;
                        var label = Descendants(tile).OfType<TextBlock>().First(text => text.Text == "Stale External IDs");
                        Check(Math.Abs(label.FontSize - 12 * scale) < .1, $"[{preference} {width}] the Catalog Health label applies the saved scale once");
                        var section = (FrameworkElement)Field(page, "_healthBody")!;
                        outer.UpdateLayout();
                        var top = section.TransformToVisual(scroller).TransformPoint(new(0, 0)).Y;
                        scroller.ChangeView(null, Math.Clamp(scroller.VerticalOffset + top - 24, 0, scroller.ScrollableHeight), null, disableAnimation: true);
                        await Task.Delay(200);
                        await CaptureAsync(outer, $"libraries-stale-{preference}-{width}.png");
                        scroller.ChangeView(null, 0, null, disableAnimation: true);
                    }
                }
                Resize(window, 1440, 900);
                await Task.Delay(300);
            }
        }
        finally
        {
            accessibility.Apply("default", "default", false, page);
            Resize(window, 1440, 900);
        }
    }

    /// <summary>Official #5228: a long unbroken queue path wraps in the width it has, the badges stay on its first line, nothing widens the table or page.</summary>
    private static async Task CheckMatcherLongPathAsync(Window window, FrameworkElement outer, AdminShellPage shell)
    {
        await Until(() => Texts(shell).Contains(LongMatcherPath));
        foreach (var width in new[] { 1440, 1100, 560 })
        {
            Resize(window, width, 900);
            await Task.Delay(500);
            var path = Descendants(shell).OfType<TextBlock>().First(text => text.Text == LongMatcherPath);
            var detail = Find<FrameworkElement>(shell, "MatcherDetail")!;
            Check(path.TextWrapping == TextWrapping.Wrap && path.TextTrimming == TextTrimming.None, $"[{width}] the long matcher path wraps instead of being cut");
            Check(RightOf(path, detail) <= detail.ActualWidth + 1, $"[{width}] the long matcher path stays inside its entry ({RightOf(path, detail):0} of {detail.ActualWidth:0})");
            if (width < 1100) Check(path.ActualHeight > path.FontSize * 2.4, $"[{width}] the long matcher path takes more than one line (is {path.ActualHeight:0} px)");
            Check(!Descendants(shell).OfType<ScrollViewer>().Any(scroller => scroller.ScrollableWidth > 1 && Shown(scroller)), $"[{width}] the matcher queue does not scroll sideways");
            await CaptureAsync(outer, $"libraries-matcher-long-path-{width}x900.png");
        }
        Resize(window, 1440, 900);
        await Task.Delay(500);
    }

    private static async Task OpenHealthTileAsync(AdminShellPage shell, AdminLibrariesPage page, string tile)
    {
        if (page.SelectedTab != AdminLibrariesTab.Health) { await InvokeAsync(Find<Button>(shell, "LibrariesTab_Health")); await Until(() => page.SelectedTab == AdminLibrariesTab.Health); }
        await InvokeAsync(Find<Button>(shell, "LibrariesTile_" + tile));
        await Until(() => page.SelectedHealthSection.ToString() == tile);
    }

    private static HashSet<string> Texts(DependencyObject root) => Descendants(root).OfType<TextBlock>().Select(text => text.Text).ToHashSet(StringComparer.Ordinal);

    private static object? Field(object target, string name) => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target);

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        yield return root;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var child in Descendants(VisualTreeHelper.GetChild(root, i))) yield return child;
    }
}
