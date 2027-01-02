using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Auth;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Core.Services.Admin.Users;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using SiloPlayer.Views.Admin;

internal static partial class AdminUsersNativeFixture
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
    internal sealed partial class Server : HttpMessageHandler
    {
        internal readonly ConcurrentQueue<string> Requests = new();
        internal bool ReturningDevices, KeyedSession;
        internal TaskCompletionSource? HoldAppKeyRead;
        internal bool UnconfirmedResetEmail;
        internal readonly ConcurrentQueue<bool?> PasswordRequirements = new();
        internal readonly ConcurrentQueue<string> CreatedBodies = new();
        internal readonly ConcurrentQueue<string> ResetBodies = new();
        internal readonly ConcurrentQueue<JsonObject> ProfileUpdates = new();
        internal readonly ConcurrentQueue<JsonObject> AccountBodies = new();
        internal readonly ConcurrentQueue<JsonObject> QuotaBodies = new();
        internal readonly ConcurrentQueue<JsonObject> CodeBodies = new(), InvitationBodies = new(), ProfileCreates = new(), IdentityBodies = new();
        internal readonly ConcurrentQueue<JsonObject> SectionBodies = new();
        internal readonly ConcurrentQueue<string> Deletes = new();
        internal readonly JsonObject Target = JsonNode.Parse("""{"id":"2","username":"Target","email":"target@example.test","role":"user","is_owner":false,"enabled":true,"password_login":true,"password_change_required":false,"break_glass":false,"access_group_id":null,"max_profiles":null,"effective_policy":{"max_profiles":3,"max_streams":0,"max_transcodes":0,"transcode_allowed":true,"permissions":[],"library_ids":null},"created_at":"2026-11-16T00:00:00Z"}""")!.AsObject();
        internal int Version = 1;
        internal int Writes;
        internal bool LoseNextWriteResponse;
        internal bool LoseNextResetResponse;
        internal string? ViewAsSession;
        internal bool RejectNextAccountWrite;
        /// <summary>The next password write is refused by a server password rule (422 at <c>body.password</c>).</summary>
        internal bool RefuseNextPassword;
        internal bool QuotaWithInheritedWindow;
        internal bool PreferenceRemovedElsewhere;
        internal int PreferenceDeleteAttempts;
        internal int AvatarReads;
        internal bool FailNextFixturePage;
        internal int FixturePageCalls;
        internal string? SecondProfileRating;
        internal TaskCompletionSource? HoldWatchSummary;
        internal TaskCompletionSource? HoldGroups;
        internal bool TallUsers;
        internal bool ShowSecondUser;
        internal string? ReadFaultPath;
        internal int ReadFaultSkip;
        internal HttpStatusCode ReadFaultStatus = HttpStatusCode.Forbidden;
        internal bool UsersCapabilityUnavailable;
        internal bool SiloAppDevicesSupported;
        internal bool AppBoundToProvider;
        internal bool SiloAppSignInDisabled;
        internal string? SecondCode;
        internal bool LoseCodeWrite;
        internal bool RejectCodeWrite;
        internal bool LoseResetResponse;
        internal string? AppliedCode;
        internal int CodeWrites;
        internal const string FixtureCode = "FIXTURE-CODE";
        private const string Capabilities = """{"available":true,"allowed":true,"state":"available","guarded_configuration":true,"access_groups":true,"default_profile":true,"profile_limits":true,"profile_management":true,"profile_sections":true,"profile_avatars":true,"account_devices":true,"account_downloads":true,"login_sessions":true,"password_reset_link":true,"password_reset_email":true,"ownership_transfer":true,"exact_identity_filter":true,"policy_defaults":true,"request_usage":true,"watch_summary":true,"admin_identities":true,"break_glass":true,"admin_management":true,"email_delivery":true,"profileless":true,"client_selected_code":true,"manifest_revision":30,"scopes":["account","profile","profile_device","profile_client","profile_library","profile_series"],"client_families":["tv","mobile","tablet","desktop","web"]}""";
        private const string Profiles = """{"items":[{"id":"p2","name":"Primary","is_primary":true,"is_child":false,"has_pin":true,"avatar":null},{"id":"p3","name":"Second","is_primary":false,"is_child":false,"has_pin":false,"avatar":null}]}""";
        private const string SecondUser = """{"id":"3","username":"Other fixture user","email":"other@example.test","role":"user","is_owner":false,"enabled":true,"password_login":true}""";
        // ── Synthetic data for the layout screenshots (Rich) ───────────────────────────────────────────────────
        internal bool Rich;
        internal string? LivePositionRows;
        internal int LivePositionReads;
        internal bool EmptyUsers;
        internal bool MoreUsers;
        internal bool FailContinuation;
        internal int DirectoryContinuations;
        internal int RowDeletes, MissingRowReads;
        internal bool RemovedRow, StaleDirectory, LoseRowDeleteResponse;
        internal TaskCompletionSource? HoldPostDeleteReview;
        internal bool MoreGroups;
        internal string? InvitationRows;
        internal readonly ConcurrentQueue<string> IdentityQueries = new();
        internal bool FailUsers;
        private static string Ago(TimeSpan span) => DateTimeOffset.UtcNow.Subtract(span).ToString("O");
        private readonly string ProfileSeenA = Ago(TimeSpan.FromHours(2)), ProfileSeenB = Ago(TimeSpan.FromDays(3));
        private static HttpResponseMessage Items(string items) => Json("{\"items\":[" + items + "],\"page\":{\"has_more\":false}}");
        // Fixed once: a guarded write compares the account it reviewed with a fresh read, so the synthetic account must not change between reads.
        private readonly string RichUpdated = Ago(TimeSpan.FromDays(9)), RichActive = Ago(TimeSpan.FromHours(2));
        private JsonObject RichTarget()
        {
            var target = Target.DeepClone().AsObject();
            target["access_group_id"] = "g1"; target["max_streams"] = 3; target["max_profiles"] = 5;
            target["created_at"] = "2026-03-14T09:30:00Z"; target["updated_at"] = RichUpdated; target["last_active_at"] = RichActive;
            target["effective_policy"] = JsonNode.Parse("""{"max_profiles":5,"max_streams":3,"max_transcodes":1,"transcode_allowed":true,"audio_transcode_allowed":true,"max_playback_quality":"standard","max_remote_stream_bitrate_kbps":20000,"max_local_stream_bitrate_kbps":0,"download_allowed":true,"download_transcode_allowed":false,"requests_allowed":true,"permissions":["marker_edit"],"library_ids":null}""");
            if (LiveLimits) AddLiveLimits(target);
            return target;
        }
        private HttpResponseMessage? RichReply(HttpRequestMessage request, string path)
        {
            if (path == "/api/v2/admin/users")
            {
                if (FailUsers) throw new HttpRequestException("Synthetic users read failure.");
                if (EmptyUsers) return Items("");
                string User(string id, string name, string email, string role, bool owner, bool enabled, string? group, string created, string? active) =>
                    "{\"id\":\"" + id + "\",\"username\":\"" + name + "\",\"email\":\"" + email + "\",\"role\":\"" + role + "\",\"is_owner\":" + (owner ? "true" : "false") + ",\"enabled\":" + (enabled ? "true" : "false") +
                    ",\"password_login\":true,\"access_group_id\":" + (group == null ? "null" : "\"" + group + "\"") + ",\"created_at\":\"" + created + "\",\"last_active_at\":" + (active == null ? "null" : "\"" + active + "\"") + "}";
                if (request.RequestUri!.Query.Contains("identity=", StringComparison.Ordinal))
                {
                    var asked = Uri.UnescapeDataString(request.RequestUri.Query);
                    IdentityQueries.Enqueue(asked);
                    return Items(asked.Contains("zed.remote@example.test", StringComparison.Ordinal) ? User("8", "Zed Remote", "zed.remote@example.test", "user", false, true, null, "2026-06-01T10:00:00Z", null) : "");
                }
                if (MoreUsers && request.RequestUri.Query.Contains("cursor=c2", StringComparison.Ordinal))
                {
                    DirectoryContinuations++;
                    if (RemovedRow && !StaleDirectory) return Items("");
                    if (FailContinuation) throw new HttpRequestException("Synthetic continuation failure.");
                    return Items(string.Join(",", Enumerable.Range(9, 20).Select(id =>
                        User(id.ToString(), "Reader " + id, "reader" + id + "@example.test", "user", false, true, null, "2026-06-01T10:00:00Z", null))
                        .Append(User("8", "Zed Remote", "zed.remote@example.test", "user", false, true, "books", "2026-06-01T10:00:00Z", null))));
                }
                var everyone = string.Join(",",
                [
                    User("1", "Owner", "owner@example.test", "admin", true, true, null, "2026-01-08T10:00:00Z", Ago(TimeSpan.FromHours(1))),
                    RichTarget().ToJsonString(),
                    User("3", "Alice Johnson", "alice@example.test", "user", false, true, "g2", "2026-03-02T15:12:00Z", Ago(TimeSpan.FromDays(3))),
                    User("4", "Bob", "bob@example.test", "user", false, false, null, "2026-04-20T08:00:00Z", null),
                    User("5", "Carol Admin", "carol@example.test", "admin", false, true, null, "2026-02-11T19:45:00Z", Ago(TimeSpan.FromMinutes(20))),
                    User("6", "Dave", "dave@example.test", "user", false, true, "g1", "2026-09-05T12:00:00Z", null),
                    User("7", "Eleanor Vandenberghe-Wolfeschlegelstein", "eleanor.vandenberghe.wolfeschlegelstein@a-rather-long-example-domain.test", "user", false, true, "g2", "2026-05-30T07:30:00Z", Ago(TimeSpan.FromDays(45))),
                ]);
                return MoreUsers ? Json("{\"items\":[" + everyone + "],\"page\":{\"has_more\":true,\"next_cursor\":\"c2\"}}") : Items(everyone);
            }
            if (MoreUsers && path == "/api/v2/admin/users/8")
            {
                if (RemovedRow) { MissingRowReads++; return new(HttpStatusCode.NotFound); }
                var account = RichTarget();
                account["id"] = "8"; account["username"] = "Zed Remote"; account["email"] = "zed.remote@example.test"; account["access_group_id"] = "books";
                return Json(account.ToJsonString(), "\"account-8\"");
            }
            if (path == "/api/v2/admin/users/2") return Json(RichTarget().ToJsonString(), "\"account-" + Version + "\"");
            if (path == "/api/v2/admin/users/5") return Json("{\"id\":\"5\",\"username\":\"Carol Admin\",\"email\":\"carol@example.test\",\"role\":\"admin\",\"is_owner\":false,\"enabled\":true,\"password_login\":true,\"password_change_required\":false,\"break_glass\":false,\"access_group_id\":null,\"max_profiles\":null,\"created_at\":\"2026-02-11T19:45:00Z\",\"updated_at\":\"" + RichUpdated + "\",\"last_active_at\":\"" + RichActive + "\",\"effective_policy\":{\"max_profiles\":3,\"max_streams\":0,\"max_transcodes\":0,\"transcode_allowed\":true,\"audio_transcode_allowed\":true,\"max_playback_quality\":\"any\",\"max_remote_stream_bitrate_kbps\":0,\"max_local_stream_bitrate_kbps\":0,\"download_allowed\":true,\"download_transcode_allowed\":true,\"requests_allowed\":true,\"permissions\":[],\"library_ids\":null}}", "\"admin-5\"");
            if (path == "/api/v2/admin/request-users/5/limit") return Json("""{"user_id":"5","limit_mode":"custom","max_requests":2,"window_days":7,"approval_mode":"inherit"}""", "\"quota-5\"");
            if (path == "/api/v2/admin/request-users/5/usage") return Json("""{"requests_enabled":true,"allowed":true,"unlimited":true,"used":0,"max_requests":0,"window_days":7}""");
            if (path == "/api/v2/libraries") return Items("{\"id\":\"l1\",\"name\":\"Movies\",\"type\":\"movie\",\"enabled\":true},{\"id\":\"l2\",\"name\":\"TV Shows\",\"type\":\"series\",\"enabled\":true},{\"id\":\"l3\",\"name\":\"Music\",\"type\":\"music\",\"enabled\":false}");
            if (MoreGroups && path == "/api/v2/admin/access-groups")
                return request.RequestUri!.Query.Contains("cursor=groups2", StringComparison.Ordinal)
                    ? Items("""{"id":"g1","name":"Family","is_default":true},{"id":"g2","name":"Guests"},{"id":"books","name":"Books"}""")
                    : Json("""{"items":[{"id":"g0","name":"Other"}],"page":{"has_more":true,"next_cursor":"groups2"}}""");
            if (path == "/api/v2/admin/access-groups") return Items(TimeoutLiveProbe ? "" : RichGroups());
            if (TimeoutLiveProbe && path == "/api/v2/admin/users/policy-defaults")
            {
                TimeoutLiveProbe = false;
                throw new OperationCanceledException("Synthetic policy defaults timeout.");
            }
            if (path == "/api/v2/admin/invitations") return Items(InvitationRows ?? InvitationText());
            if (path.StartsWith("/api/v2/admin/invitations/", StringComparison.Ordinal) && ((JsonArray)JsonNode.Parse("[" + InvitationText() + "]")!).OfType<JsonObject>().FirstOrDefault(item => path.EndsWith("/" + item.Text("id"), StringComparison.Ordinal)) is { } oneInvitation) return Json(oneInvitation.ToJsonString());
            if (path == "/api/v2/admin/invite-codes")
                return Items("{\"id\":\"c1\",\"code\":\"BETA2026\",\"label\":\"Beta testers\",\"enabled\":true,\"use_count\":3,\"max_uses\":10,\"created_at\":\"" + Ago(TimeSpan.FromDays(12)) + "\"}," +
                    "{\"id\":\"c2\",\"code\":\"FRIENDS\",\"label\":\"\",\"enabled\":false,\"use_count\":5,\"max_uses\":5,\"created_at\":\"" + Ago(TimeSpan.FromDays(40)) + "\"}");
            if (!path.StartsWith("/api/v2/admin/users/2/", StringComparison.Ordinal) && path != "/api/v2/admin/sessions" && path != "/api/v2/admin/playback-history" && !path.EndsWith("/usage", StringComparison.Ordinal)
                && path != "/api/v2/settings/contract" && !path.EndsWith("/plugins/installations", StringComparison.Ordinal)) return null;
            if (path.EndsWith("/profiles", StringComparison.Ordinal))
                return Items("{\"id\":\"p2\",\"name\":\"Primary\",\"is_primary\":true,\"is_child\":false,\"has_pin\":true,\"avatar\":null,\"avatar_url\":\"/fixture-pictures/primary.png\",\"last_seen_at\":\"" + ProfileSeenA + "\"}," +
                    "{\"id\":\"p3\",\"name\":\"Kids\",\"is_primary\":false,\"is_child\":true,\"has_pin\":false,\"avatar\":null,\"avatar_url\":\"/fixture-pictures/missing.png\",\"last_seen_at\":\"" + ProfileSeenB + "\"}," +
                    "{\"id\":\"p4\",\"name\":\"Guest room TV\",\"is_primary\":false,\"is_child\":false,\"has_pin\":true,\"avatar\":null}");
            if (path == "/api/v2/admin/sessions" && LivePositionRows is { } liveRows)
            {
                Interlocked.Increment(ref LivePositionReads);
                return Items(liveRows);
            }
            if (path == "/api/v2/admin/sessions")
                return Items("{\"session_id\":\"s1\",\"profile_id\":\"p2\",\"profile_name\":\"Primary\",\"media_title\":\"Severance\",\"series_title\":\"Severance\",\"season_number\":2,\"episode_number\":4,\"client_label\":\"Silo for Windows\",\"client_name\":\"Silo for Windows\",\"client_version\":\"1.2.2788\",\"client_ip\":\"192.168.1.20\",\"position_seconds\":1500,\"file_duration\":3300,\"play_method\":\"direct\",\"effective_play_method\":\"direct\"}");
            if (path == "/api/v2/admin/playback-history")
                return Items("{\"session_id\":\"h1\",\"media_item_id\":\"m1\",\"media_title\":\"The Strike\",\"series_title\":\"Severance\",\"season_number\":2,\"episode_number\":3,\"profile_id\":\"p2\",\"profile_name\":\"Primary\",\"play_method\":\"direct\",\"ended_at\":\"" + Ago(TimeSpan.FromHours(20)) + "\",\"end_position_seconds\":3200,\"duration_seconds\":3300,\"completed\":true}," +
                    "{\"session_id\":\"h2\",\"media_item_id\":\"m2\",\"media_title\":\"Dune: Part Two\",\"origin\":\"tv\",\"profile_id\":\"p3\",\"profile_name\":\"Kids\",\"play_method\":\"transcode\",\"ended_at\":\"" + Ago(TimeSpan.FromDays(2)) + "\",\"end_position_seconds\":1800,\"duration_seconds\":9960,\"completed\":false}," +
                    "{\"session_id\":\"h3\",\"media_item_id\":\"m3\",\"media_title\":\"Pilot\",\"series_title\":\"Andor\",\"season_number\":1,\"episode_number\":1,\"profile_id\":\"p2\",\"profile_name\":\"Primary\",\"play_method\":\"direct_stream\",\"ended_at\":\"" + Ago(TimeSpan.FromDays(5)) + "\",\"end_position_seconds\":2700,\"duration_seconds\":2800,\"completed\":true}," +
                    "{\"session_id\":\"h4\",\"media_item_id\":\"m4\",\"media_title\":\"Blade Runner 2049\",\"profile_id\":\"p2\",\"profile_name\":\"Primary\",\"play_method\":\"remux\",\"ended_at\":\"" + Ago(TimeSpan.FromDays(9)) + "\",\"end_position_seconds\":9000,\"duration_seconds\":9840,\"completed\":false}");
            if (path.EndsWith("/usage", StringComparison.Ordinal)) return Json("{\"requests_enabled\":true,\"allowed\":true,\"unlimited\":false,\"used\":3,\"max_requests\":10,\"window_days\":7}");
            if (path.EndsWith("/watch-summary", StringComparison.Ordinal)) return Json("{\"watched_seconds\":66000,\"plays\":42}");
            if (path.EndsWith("/ips", StringComparison.Ordinal))
                return Items("{\"client_ip\":\"192.168.1.20\",\"first_seen\":\"" + Ago(TimeSpan.FromDays(80)) + "\",\"last_seen\":\"" + Ago(TimeSpan.FromHours(2)) + "\",\"request_count\":18400,\"location\":\"local\"}," +
                    "{\"client_ip\":\"203.0.113.77\",\"first_seen\":\"" + Ago(TimeSpan.FromDays(2)) + "\",\"last_seen\":\"" + Ago(TimeSpan.FromDays(1)) + "\",\"request_count\":52,\"location\":\"remote\"}");
            if (path.EndsWith("/devices", StringComparison.Ordinal))
                return Items("{\"device_id\":\"device2\",\"device_name\":\"Pixel 8\",\"device_platform\":\"android\",\"client_version\":\"1.3.0\",\"client_build\":\"31\",\"last_seen_at\":\"" + Ago(TimeSpan.FromHours(3)) + "\",\"override_count\":2,\"profiles\":[{\"profile_id\":\"p2\"}]}," +
                    "{\"device_id\":\"device3\",\"device_name\":\"Living room TV\",\"device_platform\":\"tv\",\"last_seen_at\":\"" + Ago(TimeSpan.FromDays(4)) + "\",\"override_count\":0,\"profiles\":[{\"profile_id\":\"p3\"}]}");
            if (path.EndsWith("/downloads", StringComparison.Ordinal))
                return Items("{\"id\":\"d1\",\"device_id\":\"device3\",\"profile_id\":\"p3\",\"content_id\":\"movie1\",\"episode_id\":\"\",\"title\":\"Dune: Part Two\",\"status\":\"completed\",\"quality\":\"original\",\"file_size\":14200000000,\"created_at\":\"" + Ago(TimeSpan.FromDays(6)) + "\"}," +
                    "{\"id\":\"d2\",\"device_id\":\"device2\",\"profile_id\":\"p2\",\"content_id\":\"series1\",\"episode_id\":\"e1\",\"title\":\"Severance\",\"status\":\"downloading\",\"quality\":\"original\",\"file_size\":2100000000,\"created_at\":\"" + Ago(TimeSpan.FromDays(1)) + "\",\"episode\":{\"season_number\":2,\"episode_number\":4,\"title\":\"Woe's Hollow\"}}," +
                    "{\"id\":\"d3\",\"device_id\":\"device2\",\"profile_id\":\"p2\",\"content_id\":\"series1\",\"episode_id\":\"e2\",\"title\":\"Severance\",\"status\":\"ready\",\"quality\":\"original\",\"file_size\":2300000000,\"created_at\":\"" + Ago(TimeSpan.FromDays(1)) + "\",\"episode\":{\"season_number\":2,\"episode_number\":5,\"title\":\"Trojan's Horse\"}}," +
                    "{\"id\":\"d4\",\"device_id\":\"device2\",\"profile_id\":\"p2\",\"content_id\":\"movie2\",\"episode_id\":\"\",\"title\":\"Blade Runner 2049\",\"status\":\"failed\",\"quality\":\"1080p\",\"file_size\":9800000000,\"created_at\":\"" + Ago(TimeSpan.FromDays(12)) + "\"}");
            if (path.EndsWith("/download-subscriptions", StringComparison.Ordinal))
                return Items("{\"id\":\"sub1\",\"series_id\":\"series1\",\"series_title\":\"Severance\",\"profile_id\":\"p2\",\"device_id\":\"device2\",\"mode\":\"new_only\",\"delete_watched\":true,\"max_storage_bytes\":10737418240,\"active\":true,\"on_device\":3,\"in_progress\":1,\"removed_episodes\":0}");
            if (path.EndsWith("/identities", StringComparison.Ordinal))
                return Items("{\"id\":\"external1\",\"provider_name\":\"Synthetic provider\",\"external_subject\":\"issuer|user-2\",\"username\":\"target\",\"email\":\"target@example.test\",\"linked_at\":\"" + Ago(TimeSpan.FromDays(40)) + "\",\"last_sign_in_at\":\"" + Ago(TimeSpan.FromDays(2)) + "\",\"last_check_status\":\"ok\",\"last_checked_at\":\"" + Ago(TimeSpan.FromHours(6)) + "\"}");
            if (path.EndsWith("/login-sessions", StringComparison.Ordinal))
                return Items("{\"id\":\"ls1\",\"device_name\":\"" +
                    (LongSessionLabel ? "Silo for Windows in the downstairs living room by the hallway and office" : "Silo for Windows") +
                    "\",\"device_platform\":\"windows\",\"ip_address\":\"192.168.1.20\",\"created_at\":\"" + Ago(TimeSpan.FromDays(14)) + "\",\"expires_at\":\"" + Ago(TimeSpan.FromDays(-16)) + "\",\"last_seen_at\":\"" + Ago(TimeSpan.FromMinutes(40)) + "\",\"current\":false}," +
                    "{\"id\":\"ls2\",\"device_name\":\"Pixel 8\",\"device_platform\":\"android\",\"ip_address\":\"203.0.113.77\",\"created_at\":\"" + Ago(TimeSpan.FromDays(3)) + "\",\"expires_at\":\"" + Ago(TimeSpan.FromDays(-27)) + "\",\"last_seen_at\":\"" + Ago(TimeSpan.FromDays(1)) + "\",\"current\":false}");
            if (path.EndsWith("/settings/values", StringComparison.Ordinal))
                return Items("{\"key\":\"synthetic.setting\",\"scope\":\"profile\",\"profile_id\":\"p2\",\"value\":0,\"revision\":\"r1\"},{\"key\":\"player.autoplay\",\"scope\":\"profile\",\"profile_id\":\"p2\",\"value\":true,\"revision\":\"r2\"},{\"key\":\"player.skip_intro\",\"scope\":\"account\",\"value\":false,\"revision\":\"r3\"}");
            if (path == "/api/v2/settings/contract")
                return Json("{\"definitions\":[" +
                    "{\"key\":\"synthetic.setting\",\"label\":\"Synthetic setting\",\"description\":\"A synthetic whole number.\",\"category\":\"display\",\"introduced_in\":1,\"persistence\":\"remote\",\"allowed_scopes\":[\"account\",\"profile\",\"profile_device\",\"profile_client\",\"profile_library\",\"profile_series\"],\"value_schema\":{\"type\":\"integer\",\"nullable\":true,\"minimum\":0},\"default_value\":7,\"resolution_order\":[\"profile_device\",\"profile\",\"account\",\"default\"]}," +
                    "{\"key\":\"player.autoplay\",\"label\":\"Autoplay next episode\",\"description\":\"Start the next episode when one ends.\",\"category\":\"playback\",\"introduced_in\":1,\"persistence\":\"remote\",\"allowed_scopes\":[\"account\",\"profile\",\"profile_device\"],\"value_schema\":{\"type\":\"boolean\"},\"default_value\":false,\"resolution_order\":[\"profile_device\",\"profile\",\"account\",\"default\"]}," +
                    "{\"key\":\"player.skip_intro\",\"label\":\"Skip intros\",\"description\":\"Jump over intro markers automatically.\",\"category\":\"playback\",\"introduced_in\":1,\"persistence\":\"remote\",\"allowed_scopes\":[\"account\",\"profile\"],\"value_schema\":{\"type\":\"boolean\"},\"default_value\":true,\"resolution_order\":[\"profile\",\"account\",\"default\"]}]}");
            if (path.EndsWith("/sections/settings", StringComparison.Ordinal))
                return Items("{\"id\":\"home1\",\"title\":\"Continue watching\",\"position\":0,\"hidden\":false},{\"id\":\"home2\",\"title\":\"Recently added\",\"position\":1,\"hidden\":false},{\"id\":\"home3\",\"title\":\"Up next\",\"position\":2,\"hidden\":true}");
            return null;
        }
        // ── Who sets the access group (official #5824) ──
        internal string? GroupCapability;   // null: the server's ordinary plugin capability answer; "404": an older server
        internal bool GroupPinned, GroupPending, FailGroupState, GroupManaged = true, GroupHasProvider = true;
        internal string GroupReason = "rule";
        internal string? RefuseGroupWrite;  // "detail": the server says why; "empty": nothing to say
        internal TaskCompletionSource? HoldGroupWrite, GroupWriteArrived;
        internal readonly ConcurrentQueue<string> GroupRequests = new(), GroupWrites = new();
        internal void ResetGroup()
        {
            GroupPinned = GroupPending = FailGroupState = false; GroupManaged = GroupHasProvider = true; GroupReason = "rule"; RefuseGroupWrite = null;
            HoldGroupWrite = GroupWriteArrived = null;
            while (GroupWrites.TryDequeue(out _)) { }
            while (GroupRequests.TryDequeue(out _)) { }
        }
        private string GroupState() => "{\"pinned\":" + (GroupPinned ? "true" : "false") + ",\"pending\":" + (GroupPending ? "true" : "false") + (GroupHasProvider
            ? ",\"provider\":{\"installation_id\":\"5\",\"plugin_id\":\"silo.auth.oidc\",\"mapping_state\":\"on\",\"managed\":" + (GroupManaged ? "true" : "false") +
              ",\"groups\":[],\"groups_seen_at\":null,\"expected_access_group_id\":\"g1\",\"reason\":\"" + GroupReason + "\"}" : "") + "}";
        internal bool LongSessionLabel;
        private string? _invitationText;
        private string InvitationText() => _invitationText ??= "{\"id\":\"inv1\",\"email\":\"newperson@example.test\",\"access_group_id\":\"g2\",\"delivery\":\"email_sent\",\"role\":\"user\",\"status\":\"pending\",\"expires_at\":\"" + Ago(TimeSpan.FromDays(-5)) + "\",\"invited_by_name\":\"Owner\",\"created_at\":\"" + Ago(TimeSpan.FromDays(2)) + "\"}," +
                    "{\"id\":\"inv2\",\"email\":\"\",\"delivery\":\"link\",\"role\":\"user\",\"status\":\"pending\",\"note\":\"For the neighbours\",\"expires_at\":\"" + Ago(TimeSpan.FromDays(-3)) + "\",\"invited_by_name\":\"Owner\",\"created_at\":\"" + Ago(TimeSpan.FromDays(4)) + "\"}," +
                    "{\"id\":\"inv3\",\"email\":\"joined@example.test\",\"delivery\":\"email_unconfirmed\",\"role\":\"admin\",\"status\":\"accepted\",\"invited_by_name\":\"Owner\",\"created_at\":\"" + Ago(TimeSpan.FromDays(30)) + "\"}," +
                    "{\"id\":\"inv4\",\"email\":\"old@example.test\",\"delivery\":\"email_sent\",\"role\":\"user\",\"status\":\"expired\",\"created_at\":\"" + Ago(TimeSpan.FromDays(60)) + "\"}";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            Requests.Enqueue(request.Method + " " + request.RequestUri.PathAndQuery);
            if (SubtitlePreferences && await SubtitlePreferencesReplyAsync(request, path, token) is { } subtitleReply)
                return subtitleReply;
            if (ProfilePictureProbe.Answer(request) is { } picture) return picture;
            if (ReturningDevices && request.Method == HttpMethod.Get)
            {
                if (path == "/api/v2/admin/users/capabilities")
                {
                    var supported = JsonNode.Parse(Capabilities)!.AsObject();
                    supported["app_keys"] = true;
                    return Json(supported.ToJsonString());
                }
                if (path == "/api/v2/auth/keys/capability")
                {
                    if (HoldAppKeyRead is { } probe) await probe.Task.WaitAsync(token);
                    return Json("""{"state":"available","sign_in":true,"app_codes":false}""");
                }
                if (path == "/api/v2/admin/users/2/keys") return Json("""{"devices":[]}""");
                if (path == "/api/v2/admin/users/2/device-preapprovals") return Json("""{"items":[]}""");
                if (KeyedSession && path.EndsWith("/login-sessions", StringComparison.Ordinal))
                    return Json("""{"items":[{"id":"session1","device_name":"Synthetic desktop","current":false,"device_key_id":"device-1"}],"page":{"has_more":false}}""");
            }
            if (GroupCapability != null && path == "/api/v2/admin/plugins/capabilities")
                return GroupCapability == "404"
                    ? new(HttpStatusCode.NotFound) { Content = new StringContent("""{"type":"not_found","title":"Not found","status":404}""", Encoding.UTF8, "application/json") }
                    : Json(GroupCapability);
            if (GroupCapability != null && path.EndsWith("/plugins/installations", StringComparison.Ordinal))
                return Items("""{"id":"5","plugin_id":"silo.auth.oidc","capabilities":[{"type":"auth_provider.v1","id":"c1","display_name":"OIDC"}],"global_configs":[{"key":"display_name","value":{"value":"Acme SSO"}}]}""");
            if (path == "/api/v2/admin/users/2/access-group-management")
            {
                GroupRequests.Enqueue(request.Method + " " + path);
                if (request.Method == HttpMethod.Put)
                {
                    GroupWrites.Enqueue(await request.Content!.ReadAsStringAsync(token));
                    GroupWriteArrived?.TrySetResult();
                    if (HoldGroupWrite is { } hold) await hold.Task.WaitAsync(token);
                    if (RefuseGroupWrite == "detail")
                        return new(HttpStatusCode.UnprocessableEntity) { Content = new StringContent("""{"detail":"The provider has not reported this account's groups yet."}""", Encoding.UTF8, "application/json") };
                    if (RefuseGroupWrite == "empty") return new(HttpStatusCode.BadRequest) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
                    GroupPinned = JsonNode.Parse(GroupWrites.Last())!["pinned"]!.GetValue<bool>();
                    return Json(GroupState());
                }
                if (FailGroupState) return new(HttpStatusCode.InternalServerError) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
                return Json(GroupState());
            }
            if (path == "/api/v2/admin/settings/effective") return Json("""{"signup.enabled":"true"}""", "\"signup-fixture\"");
            if (path == "/api/v2/admin/users/2/watch-summary" && HoldWatchSummary is { } summary)
                await summary.Task.WaitAsync(token);
            if (path == "/api/v2/admin/access-groups" && HoldGroups is { } groups)
                await groups.Task.WaitAsync(token);
            if (path.StartsWith("/profile-avatars/", StringComparison.Ordinal))
            {
                Check(request.Headers.Authorization == null && !request.Headers.Contains("Cookie"), "avatar pictures never carry desktop account headers");
                AvatarReads++;
                return FarmAvatarArt.Response(path);
            }
            if (request.Method == HttpMethod.Post && path == "/api/v2/admin/users/2/password-reset")
            {
                var resetBody = await request.Content!.ReadAsStringAsync(token);
                ResetBodies.Enqueue(resetBody);
                if (LoseNextResetResponse || LoseResetResponse)
                {
                    LoseNextResetResponse = false;
                    throw new HttpRequestException("Synthetic password reset response lost.");
                }
                var link = JsonNode.Parse(resetBody)!["delivery"]!.GetValue<string>() == "link";
                if (!link && UnconfirmedResetEmail)
                    return Json("""{"delivery":"email","delivery_status":"failed_or_unknown","expires_at":"2026-11-27T10:00:00Z"}""");
                return new(HttpStatusCode.OK) { Content = new StringContent(link ? """{"delivery":"link","reset_url":"https://silo.example.test/reset-password?token=fixture-token-0123456789abcdef","expires_at":"2026-11-27T10:00:00Z"}"""
                    : """{"delivery":"email","delivery_status":"sent","expires_at":"2026-11-27T10:00:00Z"}""", Encoding.UTF8, "application/json") };
            }
            if (request.Method == HttpMethod.Post && path == "/api/v2/admin/users")
            {
                CreatedBodies.Enqueue(await request.Content!.ReadAsStringAsync(token));
                return new(HttpStatusCode.Created) { Content = new StringContent("""{"id":"9","username":"fixture-new-user"}""", Encoding.UTF8, "application/json") };
            }
            if (request.Method == HttpMethod.Post && path == "/api/v2/admin/invite-codes" && !LoseCodeWrite)
            {
                if (RejectCodeWrite) return new(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("""{"code":"invalid_code","detail":"The server rejected this invite code."}""", Encoding.UTF8, "application/json")
                };
                CodeBodies.Enqueue(JsonNode.Parse(await request.Content!.ReadAsStringAsync(token))!.AsObject());
                return new(HttpStatusCode.Created) { Content = new StringContent("""{"id":"c9","code":"FIXTURE1"}""", Encoding.UTF8, "application/json") };
            }
            if (request.Method == HttpMethod.Post && path == "/api/v2/admin/invitations")
            {
                InvitationBodies.Enqueue(JsonNode.Parse(await request.Content!.ReadAsStringAsync(token))!.AsObject());
                return new(HttpStatusCode.Created) { Content = new StringContent("""{"invitation":{"id":"inv9","email":"fixture-invite@example.test"},"delivery_status":"sent","claim_url":"https://silo.example.test/invite/fixture-token-0123456789"}""", Encoding.UTF8, "application/json") };
            }
            if (request.Method == HttpMethod.Post && path == "/api/v2/admin/users/2/profiles")
            {
                ProfileCreates.Enqueue(JsonNode.Parse(await request.Content!.ReadAsStringAsync(token))!.AsObject());
                return new(HttpStatusCode.Created) { Content = new StringContent("""{"id":"p9","name":"Fixture Profile"}""", Encoding.UTF8, "application/json") };
            }
            if (request.Method == HttpMethod.Post && path == "/api/v2/admin/users/2/identities")
            {
                IdentityBodies.Enqueue(JsonNode.Parse(await request.Content!.ReadAsStringAsync(token))!.AsObject());
                return new(HttpStatusCode.Created) { Content = new StringContent("""{"id":"external9"}""", Encoding.UTF8, "application/json") };
            }
            if (request.Method == HttpMethod.Post && path == "/api/v2/auth/logout") return Json("{}");
            if (request.Method == HttpMethod.Post && path == "/api/v2/admin/users/2/impersonate" && ViewAsSession is { } viewAs) return Json(viewAs);
            if (request.Method == HttpMethod.Post && path == "/api/v2/admin/users/2/impersonate")
                throw new HttpRequestException("Synthetic View as response lost.");
            if (request.Method == HttpMethod.Delete && path == "/api/v2/admin/users/2/settings/values/synthetic.setting")
            {
                PreferenceDeleteAttempts++;
                PreferenceRemovedElsewhere = true;
                return new(HttpStatusCode.NotFound);
            }
            if (request.Method == HttpMethod.Delete && path == "/api/v2/admin/users/8" && MoreUsers)
            {
                Check(request.Headers.IfMatch.Single().ToString() == "\"account-8\"", "row delete used the selected account validator");
                RowDeletes++;
                RemovedRow = true;
                if (LoseRowDeleteResponse) throw new HttpRequestException("Lost synthetic delete response.");
                return new(HttpStatusCode.NoContent);
            }
            if (request.Method != HttpMethod.Get)
            {
                if (path == "/api/v2/admin/invite-codes" && request.Method == HttpMethod.Post && LoseCodeWrite)
                {
                    CodeWrites++;
                    AppliedCode = JsonNode.Parse(await request.Content!.ReadAsStringAsync(token)).Text("code");
                    throw new HttpRequestException("Synthetic invite-code response lost.");
                }
                Writes++;
                if (request.Method == HttpMethod.Put && path == "/api/v2/admin/users/2")
                {
                    Check(request.Headers.IfMatch.Single().ToString() == "\"account-" + Version + "\"", "account mutation carries its reviewed strong validator");
                    if (RejectNextAccountWrite)
                    {
                        RejectNextAccountWrite = false;
                        Version++;
                        return new(HttpStatusCode.PreconditionFailed);
                    }
                    var patch = JsonNode.Parse(await request.Content!.ReadAsStringAsync(token))!.AsObject();
                    if (RefuseNextPassword && patch.ContainsKey("password"))
                    {
                        RefuseNextPassword = false;
                        return new(HttpStatusCode.UnprocessableEntity)
                        {
                            Content = new StringContent("""{"type":"https://fixture.invalid/docs/api/v2/problems/validation_failed","errors":[{"location":"body.password","code":"password_too_short"}]}""", Encoding.UTF8, "application/json")
                        };
                    }
                    AccountBodies.Enqueue(patch.Copy());
                    if (patch.ContainsKey("password"))
                    {
                        PasswordRequirements.Enqueue(patch["require_password_change"]?.GetValue<bool>());
                        Target["password_change_required"] = patch["require_password_change"]?.GetValue<bool>() ?? false;
                    }
                    foreach (var pair in patch)
                        if (pair.Key is not ("password" or "require_password_change")) Target[pair.Key] = pair.Value?.DeepClone();
                    Version++;
                    if (LoseNextWriteResponse)
                    {
                        LoseNextWriteResponse = false;
                        throw new HttpRequestException("Synthetic response lost after applying account update.");
                    }
                    return new(HttpStatusCode.NoContent);
                }
                if (request.Method == HttpMethod.Put && path == "/api/v2/admin/request-users/2/limit")
                {
                    Check(request.Headers.IfMatch.Single().ToString() == "\"quota-1\"", "the request limit carries its own reviewed validator");
                    QuotaBodies.Enqueue(JsonNode.Parse(await request.Content!.ReadAsStringAsync(token))!.AsObject());
                    return new(HttpStatusCode.NoContent);
                }
                if (request.Method == HttpMethod.Delete && path.StartsWith("/api/v2/admin/users/2/", StringComparison.Ordinal))
                {
                    Deletes.Enqueue(path);
                    return new(HttpStatusCode.NoContent);
                }
                if (request.Method == HttpMethod.Put && path.EndsWith("/sections", StringComparison.Ordinal))
                {
                    SectionBodies.Enqueue(JsonNode.Parse(await request.Content!.ReadAsStringAsync(token))!.AsObject());
                    return new(HttpStatusCode.NoContent);
                }
                if (request.Method == HttpMethod.Patch && path.StartsWith("/api/v2/admin/users/2/profiles/", StringComparison.Ordinal))
                {
                    ProfileUpdates.Enqueue(JsonNode.Parse(await request.Content!.ReadAsStringAsync(token))!.AsObject());
                    return new(HttpStatusCode.NoContent);
                }
                throw new InvalidOperationException("Unexpected synthetic U1 mutation route.");
            }
            if (path == ReadFaultPath)
            {
                if (ReadFaultSkip == 0)
                    return new(ReadFaultStatus) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
                ReadFaultSkip--;
            }
            if (Rich && RichReply(request, path) is { } rich) return rich;
            if (path == "/api/v2/admin/fixture-pages")
            {
                FixturePageCalls++;
                if (FailNextFixturePage) { FailNextFixturePage = false; throw new HttpRequestException("Synthetic continuation failure."); }
                var cursor = request.RequestUri.Query.Split('&').FirstOrDefault(part => part.StartsWith("cursor=", StringComparison.Ordinal));
                var index = cursor == null ? 0 : int.Parse(cursor[7..]);
                return Json(new JsonObject { ["items"] = new JsonArray(new JsonObject { ["id"] = index.ToString() }),
                    ["page"] = new JsonObject { ["has_more"] = true, ["next_cursor"] = (index + 1).ToString() } }.ToJsonString());
            }
            if (path == "/api/v2/admin/users/capabilities" && RemovedRow && HoldPostDeleteReview is { } review)
                await review.Task.WaitAsync(token);
            if (path == "/api/v2/admin/users/capabilities" && UsersCapabilityUnavailable) return Json("""{"available":false,"state":"unavailable"}""");
            if (path == "/api/v2/admin/users/capabilities" && SiloAppDevicesSupported)
            {
                var caps = JsonNode.Parse(Capabilities)!.AsObject();
                caps["app_keys"] = true;
                caps["profile_set_edits"] = true;
                caps["sign_in_links"] = true;
                return Json(caps.ToJsonString());
            }
            if (path.EndsWith("/capabilities", StringComparison.Ordinal)) return Json(Capabilities);
            if (path == "/api/v2/admin/users/1") return Json("""{"id":"1","username":"Owner","role":"admin","is_owner":true,"enabled":true,"password_login":true}""", "\"owner-1\"");
            if (path == "/api/v2/admin/users/2") return Json(Target.ToJsonString(), "\"account-" + Version + "\"");
            if (SiloAppDevicesSupported && path == "/api/v2/auth/keys/capability")
                return Json(SiloAppSignInDisabled ? """{"state":"disabled","sign_in":false,"app_codes":false}""" :
                    """{"state":"available","sign_in":true,"app_codes":false}""");
            if (SiloAppDevicesSupported && path == "/api/v2/admin/users/2/keys")
                return Json(AppBoundToProvider
                    ? """{"devices":[{"id":"0c5f1a52-7e0c-4f0e-9f43-2f1f6f0c7d11","kind":"app","name":"Fixture connected app","status":"active","identity_id":"external1","provider_bound":true}]}"""
                    : """{"devices":[{"id":"0c5f1a52-7e0c-4f0e-9f43-2f1f6f0c7d11","kind":"app","name":"Fixture connected app","status":"active"}]}""");
            if (SiloAppDevicesSupported && path == "/api/v2/admin/users/2/device-preapprovals")
                return Json("""{"items":[{"id":"5b1d7f0e-6a57-4d4e-8c59-0f3f3a0f4a10","device_name":"Fixture approved TV","expires_at":"2099-01-01T00:00:00Z"}]}""");
            if (SiloAppDevicesSupported && path == "/api/v2/admin/users/2/profile-set/edits")
                return Json("""{"edits":[{"kind":"override","profile_id":"p2","profile_name":"Primary","field":"name","etag":"\"override-v1\"","clear_applies":true,"value":"Primary","set_value":"From app"}]}""");
            if (path == "/api/v2/admin/users/3" && ShowSecondUser) return Json(SecondUser, "\"other-1\"");
            if (path == "/api/v2/admin/users")
            {
                var items = new JsonArray(Target.DeepClone());
                if (ShowSecondUser) items.Add(JsonNode.Parse(SecondUser));
                if (TallUsers)
                    for (var i = 0; i < 24; i++) items.Add(new JsonObject { ["id"] = (100 + i).ToString(), ["username"] = $"Fixture user {i:00}", ["role"] = "user", ["enabled"] = true });
                return Json(new JsonObject { ["items"] = items, ["page"] = new JsonObject { ["has_more"] = false } }.ToJsonString());
            }
            if (path == "/api/v2/admin/invite-codes")
            {
                var next = SecondCode != null && !request.RequestUri.Query.Contains("cursor=", StringComparison.Ordinal);
                var code = next || SecondCode == null ? FixtureCode : SecondCode;
                var items = new JsonArray(new JsonObject { ["id"] = code == FixtureCode ? "code1" : "code2", ["code"] = code, ["enabled"] = true, ["max_uses"] = 10 });
                if (AppliedCode != null) items.Add(new JsonObject { ["id"] = "code3", ["code"] = AppliedCode, ["enabled"] = true, ["max_uses"] = 10 });
                return Json(new JsonObject { ["items"] = items, ["page"] = next ? new JsonObject { ["has_more"] = true, ["next_cursor"] = "second" }
                    : new JsonObject { ["has_more"] = false } }.ToJsonString());
            }
            if (path == "/api/v2/profiles") return Json("""{"items":[],"max_advisory_age_supported":true,"require_advisory_age_supported":true,"requests_allowed_supported":true,"farm_avatars_supported":true}""");
            if (path == "/api/v2/auth/password-policy")
                return Json("""{"minimum_length":12,"maximum_bytes":72,"require_uppercase":true,"require_special":true}""");
            if (path.EndsWith("/profiles", StringComparison.Ordinal)) return Json(Profiles);
            if (path.EndsWith("/profiles/p2", StringComparison.Ordinal)) return Json("""{"id":"p2","name":"Primary","is_primary":true,"is_child":false,"has_pin":true,"avatar":null,"allowed_library_ids":[],"library_restrictions_enabled":false,"requests_allowed":true,"max_advisory_age":null,"require_advisory_age":false}""");
            if (path.EndsWith("/profiles/p3", StringComparison.Ordinal))
            {
                var profile = JsonNode.Parse("""{"id":"p3","name":"Second","is_primary":false,"is_child":false,"has_pin":false,"avatar":null}""")!.AsObject();
                if (SecondProfileRating is { } rating) profile["max_content_rating"] = rating;
                return Json(profile.ToJsonString());
            }
            if (path.EndsWith("/sections/settings", StringComparison.Ordinal)) return Json("""{"items":[{"id":"home1","title":"Continue watching","position":0,"hidden":false}]}""");
            if (path.EndsWith("/settings/values", StringComparison.Ordinal))
                return PreferenceRemovedElsewhere ? Items("") : Items("""{"key":"synthetic.setting","scope":"profile","profile_id":"p2","value":0,"revision":"r1"}""");
            if (path == "/api/v2/settings/contract") return Json("""{"definitions":[{"key":"synthetic.setting","label":"Synthetic setting","category":"display","introduced_in":1,"persistence":"remote","allowed_scopes":["account","profile","profile_device","profile_client","profile_library","profile_series"],"value_schema":{"type":"integer","nullable":true,"minimum":0},"default_value":7,"resolution_order":["profile_device","profile","account","default"]}]}""");
            if (path.EndsWith("/identities", StringComparison.Ordinal)) return Json("""{"items":[{"id":"external1","provider_name":"Synthetic provider","external_subject":"Issuer|Exact"}]}""");
            if (path.EndsWith("/plugins/installations", StringComparison.Ordinal)) return Json("""{"items":[{"id":"provider1","plugin_id":"synthetic","metadata":{"name":"Synthetic provider"},"capabilities":[{"id":"auth1","type":"auth_provider.v1"}],"auth_bindings":[{"capability_id":"auth1"}]}],"page":{"has_more":false}}""");
            if (path.EndsWith("/login-sessions", StringComparison.Ordinal)) return Json("""{"items":[{"id":"session1","device_name":"Synthetic desktop","current":false}],"page":{"has_more":false}}""");
            if (QuotaWithInheritedWindow && path == "/api/v2/admin/request-users/2/limit")
                return Json("""{"user_id":"2","limit_mode":"custom","max_requests":3,"window_days":null,"approval_mode":"inherit"}""", "\"quota-1\"");
            if (path.EndsWith("/limit", StringComparison.Ordinal)) return Json("""{"user_id":"2","limit_mode":"inherit","max_requests":null,"window_days":null,"approval_mode":"inherit"}""", "\"quota-1\"");
            if (path.EndsWith("/request-settings", StringComparison.Ordinal)) return Json("""{"requests_enabled":true,"global_max_requests":10,"global_window_days":7,"global_auto_approval_enabled":false}""");
            if (path.EndsWith("/policy-defaults", StringComparison.Ordinal)) return Json("""{"admin":{"max_profiles":3},"ungrouped":{"max_profiles":3}}""");
            if (path.EndsWith("/devices", StringComparison.Ordinal)) return Json("""{"items":[{"device_id":"device2","device_name":"Synthetic phone","device_platform":"android","profiles":[{"profile_id":"p2"}]}]}""");
            if (path.EndsWith("/sections", StringComparison.Ordinal) || path == "/api/v2/libraries") return Json("""{"items":[]}""");
            if (path.EndsWith("/summary", StringComparison.Ordinal) || path.EndsWith("/watch-summary", StringComparison.Ordinal) || path.EndsWith("/usage", StringComparison.Ordinal)) return Json("{}");
            return Json("""{"items":[],"page":{"has_more":false}}""");
        }
        private static HttpResponseMessage Json(string content, string? tag = null)
        {
            var reply = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(content, Encoding.UTF8, "application/json") };
            if (tag != null) reply.Headers.ETag = new EntityTagHeaderValue(tag);
            return reply;
        }
    }
    internal static async Task RunAsync(Window window, bool subtitlePreferencesOnly = false)
    {
        using var server = new Server { SubtitlePreferences = subtitlePreferencesOnly }; using var http = new HttpClient(server);
        var client = new SiloApiClient(http); client.SetBaseUrl("https://fixture.invalid");
        using var auth = new AuthService(client, new AuthApi(client));
        auth.SetTokens("synthetic-access", "synthetic-refresh", 86400);
        auth.SetCurrentUser(new UserInfo { Id = "1", Username = "Owner", Role = "admin" });
        auth.SelectProfile("p1", null, new Profile { Id = "p1", Name = "Primary", IsPrimary = true });
        using var authority = new AdminMonitorAuthority(client, auth);
        var monitor = new AdminMonitorApi(client);
        using var store = new ServerActivityStore(monitor, authority, new Realtime());
        var navigation = new NavigationService();
        // The farm pictures load the way all artwork does; a fresh folder keeps the read count honest.
        using var avatarImages = new ImageService(Path.Combine(Program.ResultDirectory, "admin-avatar-images-" + Guid.NewGuid().ToString("N")));
        var clock = new AdminLivePositionFixtureClock();
        var services = new ServiceCollection().AddSingleton(client).AddSingleton(auth).AddSingleton(authority).AddSingleton(monitor).AddSingleton(store)
            .AddSingleton(navigation).AddSingleton(new ToastService()).AddSingleton(new SettingsService(Program.ResultDirectory)).AddAdminUsers().AddSingleton(http).AddSingleton(new ImageService(Path.Combine(Program.ResultDirectory, "profile-pictures")))
            .AddSingleton(new AdminServerSettingsStore(new AdminServerSettingsApi(client), authority, ["signup.enabled"], []))
            .AddSingleton<SettingsApi>().AddSingleton<ThemeService>().AddSingleton<AccessibilityService>()
            .AddSingleton(http).AddSingleton(avatarImages).AddSingleton(new AuthApi(client)).AddSingleton<TimeProvider>(clock);
        await using var provider = services.BuildServiceProvider();
        var registration = provider.GetServices<AdminPageRegistration>().Single();
        Check(registration.Route == AdminRoute.Users && registration.PageType == typeof(AdminUsersPage), "production Users registration exposes only its own leaf");
        var servicesField = typeof(SiloPlayer.App).GetField("_services", BindingFlags.NonPublic | BindingFlags.Static)!;
        var previousServices = servicesField.GetValue(null); var previousContent = window.Content;
        servicesField.SetValue(null, provider);
        try
        {
            var outer = new Frame(); window.Content = outer; navigation.Frame = outer;
            Check(((Microsoft.UI.Xaml.Markup.IXamlMetadataProvider)Application.Current).GetXamlType(typeof(AdminUsersPage)) != null, "Users has generated WinUI navigation activation metadata");
            Check(AdminShellPage.CanOpen(new(AdminRoute.Users)), "U1 registration opens the real Users leaf");
            var entry = subtitlePreferencesOnly
                ? new AdminRouteRequest(AdminRoute.Users, new Dictionary<string, string> { ["tab"] = "preferences" }) { Segments = ["2"] }
                : new AdminRouteRequest(AdminRoute.Users);
            Check(AdminShellPage.Open(entry), "Users enters the real Admin shell");
            await SettledAsync(() => outer.Content is AdminShellPage);
            var shell = (AdminShellPage)outer.Content;
            var inner = (Frame)Field(shell, "_frame")!;
            await SettledAsync(() => inner.Content is AdminUsersPage page && Ready(page));
            var users = (AdminUsersPage)inner.Content;
            if (subtitlePreferencesOnly)
            {
                await CheckSubtitlePreferencesAsync(window, users, shell, server);
                return;
            }
            await ScreenshotsAsync(window, users, server, clock);
            await CallAsync(users, "LoadAsync", new AdminRouteRequest(AdminRoute.Users));
            await SettledAsync(() => Ready(users));
            Check(TabStops(users, "UsersTab_") == 3, "every list tab, selected or not, is a keyboard tab stop");
            foreach (var tab in new[] { ("Invitations", "invitations"), ("Invite Codes", "invite-codes"), ("Users", "users") })
            {
                await InvokeAsync(FindButton(users, tab.Item1));
                await SettledAsync(() => Ready(users) && shell.CurrentRequest.Get("tab") == tab.Item2);
                Check(ReferenceEquals(inner.Content, users), tab.Item1 + " replaces route state without remounting");
                if (tab.Item2 == "invitations")
                {
                    await InvokeAsync(FindButton(users, "Create invitation"));
                    await SettledAsync(() => Field(users, "_dialog") is ContentDialog);
                    var inviteDialog = (ContentDialog)Field(users, "_dialog")!;
                    ExpectedPrimary = "Send invite";
                    await CheckAccessFormAsync(window, inviteDialog, "Invite someone", "invite-create", "How should they get it?", "Create link", "Send email", "Role", "Access group", "Library Access", "Create their first profile");
                    Descendants((DependencyObject)inviteDialog.Content).OfType<TextBox>().First(box => AutomationProperties.GetAutomationId(box) == "InvitationEmail").Text = "fixture-invite@example.test";
                    await InvokeAsync(DialogButton(window, "PrimaryButton"));
                    await SettledAsync(() => Texts(inviteDialog).Any(text => text.StartsWith("Email sent to ", StringComparison.Ordinal)) && inviteDialog.PrimaryButtonText == "Done");
                    Check(Texts(inviteDialog).Any(text => text.StartsWith("https://silo.example.test/invite/")) && !Texts(inviteDialog).Any(text => text.Contains("Private result")), "the invitation window says what happened and shows the link");
                    Check(server.InvitationBodies.TryDequeue(out var invitationBody) && invitationBody.Text("delivery") == "email" && invitationBody.Text("email") == "fixture-invite@example.test" && invitationBody.Text("role") == "user" && invitationBody.Flag("create_profile") && invitationBody.Flag("show_tour")
                        && !invitationBody.ContainsKey("access_group_id") && !invitationBody.ContainsKey("library_ids") && !invitationBody.ContainsKey("note"), "the invitation sends the delivery, the address, the role and the two switches, and inherits the rest");
                    await CapturePasswordDialogAsync(window, inviteDialog, "invite-created");
                    await InvokeAsync(DialogButton(window, "PrimaryButton"));
                    await SettledAsync(() => Ready(users) && Field(users, "_dialog") == null);
                }
                else if (tab.Item2 == "invite-codes")
                {
                    await InvokeAsync(FindButton(users, "Create invite code"));
                    await SettledAsync(() => Field(users, "_dialog") is ContentDialog);
                    var codeDialog = (ContentDialog)Field(users, "_dialog")!;
                    ExpectedPrimary = "Create";
                    await CheckAccessFormAsync(window, codeDialog, "Create Invite Code", "code-create", "Code", "Label", "Max uses");
                    await InvokeAsync(DialogButton(window, "PrimaryButton"));
                    await SettledAsync(() => Texts(codeDialog).Contains("Fill in this field."));
                    Check(server.CodeBodies.IsEmpty, "an empty code is refused at its field before anything is sent");
                    Descendants((DependencyObject)codeDialog.Content).OfType<TextBox>().First(box => AutomationProperties.GetAutomationId(box) == "InviteCode").Text = "FIXTURE1";
                    Descendants((DependencyObject)codeDialog.Content).OfType<TextBox>().First(box => AutomationProperties.GetAutomationId(box) == "InviteUses").Text = "0";
                    await InvokeAsync(DialogButton(window, "PrimaryButton"));
                    await SettledAsync(() => Texts(codeDialog).Contains("Max uses must be a positive number"));
                    Descendants((DependencyObject)codeDialog.Content).OfType<TextBox>().First(box => AutomationProperties.GetAutomationId(box) == "InviteUses").Text = "5";
                    await InvokeAsync(DialogButton(window, "PrimaryButton"));
                    await SettledAsync(() => Ready(users) && Field(users, "_dialog") == null);
                    Check(server.CodeBodies.TryDequeue(out var codeBody) && codeBody.Text("code") == "FIXTURE1" && codeBody.Text("label") == "" && codeBody.Count("max_uses") == 5 && codeBody.Count == 3, "Create invite code sends the code, the label and the number of uses");
                }
            }
            await InviteCodeReadChecksAsync(window, users, shell, server);
            await InvokeAsync(FindButton(users, "Add User"));
            await SettledAsync(() => Field(users, "_dialog") is ContentDialog);
            var createUserDialog = (ContentDialog)Field(users, "_dialog")!;
            await SettledAsync(() => Descendants((DependencyObject)createUserDialog.Content).OfType<TextBlock>()
                .Any(text => text.Text.StartsWith("At least 12 characters.")));
            Program.Log("PASS: Create user shows the live password policy");
            Check(createUserDialog.PrimaryButtonText == "Save" && createUserDialog.CloseButtonText == "Cancel" && string.IsNullOrEmpty(createUserDialog.SecondaryButtonText),
                "Create user ends in Save and Cancel, not Apply and Read back");
            TextBox CreateBox(string id) => Descendants((DependencyObject)createUserDialog.Content).OfType<TextBox>().First(box => AutomationProperties.GetAutomationId(box) == id);
            CreateBox("CreateUserUsername").Text = "fixture-new-user";
            CreateBox("CreateUserEmail").Text = "fixture-new-user@example.test";
            var writesBeforeCreate = server.Writes;
            await InvokeAsync(DialogButton(window, "PrimaryButton"));
            await SettledAsync(() => Descendants((DependencyObject)createUserDialog.Content).OfType<TextBlock>()
                .Any(text => text.Text == "Use at least 12 characters."));
            Check(server.Writes == writesBeforeCreate && createUserDialog.IsPrimaryButtonEnabled,
                "Create user places the password error at its field before sending");
            var createText = Descendants((DependencyObject)createUserDialog.Content).OfType<TextBlock>().Select(text => text.Text).ToArray();
            Check(createText.Contains("Username") && createText.Contains("Email") && createText.Contains("Password") && createText.Contains("Role") && createText.Contains("Require change at first sign-in")
                && createText.Contains("Create a default profile"), "Create user uses the official labels");
            Check(!createText.Any(text => text.Contains("Set an explicit value") || text.Contains("Access Group Id") || text.Contains("Require Password Change")), "Create user shows no raw field names");
            Check(!Descendants((DependencyObject)createUserDialog.Content).OfType<ComboBox>().SelectMany(box => box.Items.OfType<ComboBoxItem>()).Any(item => item.Content is "true" or "false"),
                "Create user has no drop-down holding the words true and false");
            await CheckDialogFieldsInsideAsync(window, createUserDialog, "Create user", "account", "access", "limits");
            await CapturePasswordDialogAsync(window, createUserDialog, "user-create-account");
            await InvokeAsync(FindDialogButton(createUserDialog, "CreateUserTab_access"));
            await CapturePasswordDialogAsync(window, createUserDialog, "user-create-access");
            await InvokeAsync(FindDialogButton(createUserDialog, "CreateUserTab_limits"));
            await CapturePasswordDialogAsync(window, createUserDialog, "user-create-limits");
            // A real save: the typed account, the permission switches and one overridden limit; everything else inherits and is not sent.
            T CreateControl<T>(string id) where T : FrameworkElement => Descendants((DependencyObject)createUserDialog.Content).OfType<T>().First(element => AutomationProperties.GetAutomationId(element) == id);
            CreateControl<PasswordBox>("CreateUserPassword").Password = "Synthetic-Fixture-Password-1!";
            CreateControl<ToggleSwitch>("CreateUserMetadataCuration").IsOn = true;
            CreateControl<ToggleSwitch>("CreateUser_maxStreamsOverride").IsOn = true;
            CreateControl<TextBox>("CreateUser_maxStreams").Text = "2";
            CreateControl<ToggleSwitch>("CreateUserRequireChange").IsOn = true;
            var transcodesOverride = CreateControl<ToggleSwitch>("CreateUser_maxTranscodesOverride");
            transcodesOverride.IsOn = true;
            CreateControl<TextBox>("CreateUser_maxTranscodes").Text = "3";
            var bitrateOverride = CreateControl<ToggleSwitch>("CreateUser_maxRemoteBitrateOverride");
            bitrateOverride.IsOn = true;
            var bitrateChoice = CreateControl<ComboBox>("CreateUser_maxRemoteBitrate");
            bitrateChoice.SelectedItem = bitrateChoice.Items.OfType<ComboBoxItem>().Single(item => item.Tag is "custom");
            CreateControl<TextBox>("CreateUser_maxRemoteBitrateCustom").Text = "12.5";
            await Task.Delay(50);
            transcodesOverride.IsOn = false;
            bitrateOverride.IsOn = false;
            await SettledAsync(() => createUserDialog.IsPrimaryButtonEnabled);
            await InvokeAsync(DialogButton(window, "PrimaryButton"));
            await SettledAsync(() => Field(users, "_dialog") == null && Ready(users));
            Check(server.CreatedBodies.TryDequeue(out var createdBody), "Save sends one create request");
            var created = JsonNode.Parse(createdBody!)!.AsObject();
            Check(created["username"]?.GetValue<string>() == "fixture-new-user" && created["email"]?.GetValue<string>() == "fixture-new-user@example.test" && created["role"]?.GetValue<string>() == "user"
                && created["password"]?.GetValue<string>() == "Synthetic-Fixture-Password-1!" && created["require_password_change"]?.GetValue<bool>() == true && created["create_default_profile"]?.GetValue<bool>() == true,
                "the create request carries the typed account fields");
            Check(created["permissions"]!.AsArray().Select(node => node!.GetValue<string>()).Order().SequenceEqual(["marker_edit", "metadata_curation"]), "the create request carries the permission switches (Marker Editing starts on)");
            Check(created["max_streams"]?.GetValue<long>() == 2 && !created.ContainsKey("max_transcodes") && !created.ContainsKey("download_allowed") && !created.ContainsKey("library_ids") && !created.ContainsKey("max_playback_quality"),
                "only the overridden limit is sent; everything that inherits is left out");
            Check(!created.ContainsKey("max_transcodes") && !created.ContainsKey("max_remote_stream_bitrate_kbps"),
                "turning off numeric and custom bitrate overrides restores inheritance on the first Save");
            await InvokeAsync(FindButton(users, "Add User"));
            await SettledAsync(() => Field(users, "_dialog") is ContentDialog);
            createUserDialog = (ContentDialog)Field(users, "_dialog")!;
            await CloseDialogAsync(users, "Create user");
            await DelayedListDraftCheckAsync(users, shell, server);
            await CreateSaveRefusalChecksAsync(window, users, server);
            int ReadCount(string path) => server.Requests.Count(request => request.Split('?')[0] == "GET " + path);
            // The Create User save refreshed the list after the delayed-groups check switched off the tall fixture.
            server.TallUsers = true;
            try { await CallAsync(users, "LoadAsync", shell.CurrentRequest); }
            finally { server.TallUsers = false; }
            await SettledAsync(() => Ready(users) && FindButton(users, "Fixture user 00") != null);
            var listReads = ReadCount("/api/v2/admin/users");
            var listScroller = (ScrollViewer)users.Content;
            var listOffset = Math.Min(listScroller.ScrollableHeight, 180);
            Check(listOffset > 0, "synthetic Users rows fill a scrollable list");
            listScroller.ChangeView(null, listOffset, null, true);
            await SettledAsync(() => Math.Abs(listScroller.VerticalOffset - listOffset) < 2);
            var summaryReads = ReadCount("/api/v2/admin/users/2/watch-summary");
            var summary = server.HoldWatchSummary = new(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                await InvokeAsync(FindButton(users, "Target"), false);
                await SettledAsync(() => ReadCount("/api/v2/admin/users/2/watch-summary") > summaryReads &&
                    Descendants(users).OfType<TextBlock>().Any(text => text.Text == "Second"));
                Check(!Ready(users), "overview renders profiles while the watch-summary read is still in flight");
            }
            finally
            {
                server.HoldWatchSummary = null;
                summary.TrySetResult();
            }
            await SettledAsync(() => Ready(users) && shell.CurrentRequest.Segment(0) == "2");
            Check(TabStops(users, "UserTab_") == 7, "every detail tab, selected or not, is a keyboard tab stop");
            var accountReads = ReadCount("/api/v2/admin/users/2");
            var profileReads = ReadCount("/api/v2/admin/users/2/profiles");
            await InvokeAsync(FindButton(users, "Profiles"));
            await SettledAsync(() => Ready(users) && shell.CurrentRequest.Get("tab") == "profiles");
            Check(ReadCount("/api/v2/admin/users/2") == accountReads &&
                ReadCount("/api/v2/admin/users/2/profiles") == profileReads, "Profiles shares the fresh account review and overview profile rows");
            Check(shell.TryGoBack(), "the shell handles Back from the account opened in Users");
            await SettledAsync(() => Ready(users) && shell.CurrentRequest.Segment(0) == null);
            await SettledAsync(() => Math.Abs(listScroller.VerticalOffset - listOffset) < 2);
            Check(ReadCount("/api/v2/admin/users") == listReads && FindButton(users, "Target") != null, "shell Back restores the fresh Users list and its scroll offset without a read");
            await InvokeAsync(FindButton(users, "Target"));
            await SettledAsync(() => Ready(users) && shell.CurrentRequest.Segment(0) == "2");
            Check(ReadCount("/api/v2/admin/users/2") == accountReads, "returning to the fresh account keeps its review");
            foreach (var tab in new[] { "profiles", "access", "sign-in", "activity", "downloads", "preferences", "overview" })
            {
                await InvokeAsync(FindButton(users, TabLabel(tab)));
                await SettledAsync(() => Ready(users) && shell.CurrentRequest.Get("tab") == tab);
                Check(!((Dictionary<string, string>)Field(users, "_loadErrors")!).Any(), tab + " has no synthetic read failures");
            }
            var viewAsConfirm = await OpenConfirmAsync(window, users, "View as user", "confirm-view-as", "View as user", "View as user", false, "", "Continue as \"Target\"?");
            await ConfirmCloseAsync(users, viewAsConfirm);
            await ViewAsChecksAsync(window, users, shell, auth, server);
            var disableConfirm = await OpenConfirmAsync(window, users, "Disable account", "confirm-disable", "Disable Target?", "Disable account", true, "", "They can't sign in until you enable the account again.");
            await ConfirmCloseAsync(users, disableConfirm);
            var deleteConfirm = await OpenConfirmAsync(window, users, "Delete account…", "confirm-delete-account", "Delete Target?", "Delete account", true, "Disable instead", "Type Target to confirm", "Want to keep the history?", "This removes the account");
            Check(!deleteConfirm.IsPrimaryButtonEnabled, "Delete account stays off until the name is typed");
            Descendants((DependencyObject)deleteConfirm.Content).OfType<TextBox>().First(box => AutomationProperties.GetAutomationId(box) == "ConfirmTyped").Text = "Target";
            await SettledAsync(() => deleteConfirm.IsPrimaryButtonEnabled);
            await ConfirmCloseAsync(users, deleteConfirm);
            // "Disable instead" disables the account and stays on it: it is not followed as a delete.
            await InvokeAsync(FindButton(users, "Delete account…"));
            await SettledAsync(() => Field(users, "_dialog") is ContentDialog);
            var writesBeforeDisableInstead = server.Writes;
            var bodiesBeforeDisableInstead = server.AccountBodies.Count;
            await InvokeAsync(DialogButton(window, "SecondaryButton"));
            await SettledAsync(() => Ready(users) && Field(users, "_dialog") == null && server.Writes == writesBeforeDisableInstead + 1);
            for (var index = 0; index < bodiesBeforeDisableInstead; index++)
                if (server.AccountBodies.TryDequeue(out var earlier)) server.AccountBodies.Enqueue(earlier);
            Check(server.AccountBodies.TryDequeue(out var disabledInstead) && disabledInstead.Count == 1 && disabledInstead["enabled"]?.GetValue<bool>() == false &&
                server.Deletes.IsEmpty && shell.CurrentRequest.Segment(0) == "2",
                "Disable instead sends only the disable, deletes nothing and stays on the account");
            server.Writes--;   // the write counts further down are about the saves they follow
            server.Target["enabled"] = true; server.Version++;
            await InvokeAsync(FindButton(users, "Reload / review current server state")); await SettledAsync(() => Ready(users));
            foreach (var action in new[] { "Password reset link", "Email password reset", "Set password" })
            { await InvokeAsync(FindButton(users, action)); await CloseDialogAsync(users, action); }
            server.Target["role"] = "admin"; server.Version++;
            await InvokeAsync(FindButton(users, "Reload / review current server state")); await SettledAsync(() => Ready(users));
            var transferConfirm = await OpenConfirmAsync(window, users, "Make owner", "confirm-transfer", "Make Target the server owner?", "Make owner", false, "", "becomes the only account that can manage admins");
            await ConfirmCloseAsync(users, transferConfirm);
            await InvokeAsync(FindButton(users, "Profiles")); await SettledAsync(() => Ready(users) && shell.CurrentRequest.Get("tab") == "profiles");
            foreach (var action in new[] { "Add profile", "Edit profile", "Change PIN" })
            { await InvokeAsync(FindButton(users, action)); await CloseDialogAsync(users, action); }
            var removePinConfirm = await OpenConfirmAsync(window, users, "Remove PIN", "confirm-remove-pin", "Remove Primary's PIN?", "Remove PIN", false, "", "Anyone signed in to this account can then open this profile");
            await ConfirmCloseAsync(users, removePinConfirm);
            var deleteProfileConfirm = await OpenConfirmAsync(window, users, "Delete profile", "confirm-delete-profile", "Delete Second?", "Delete profile", true, "", "The profile and what it saved on this account", "This can't be undone.");
            await ConfirmCloseAsync(users, deleteProfileConfirm);
            await Task.Delay(600);
            await InvokeAsync(FindButton(users, "Add profile"));
            await SettledAsync(() => Field(users, "_dialog") is ContentDialog);
            var avatarDialog = (ContentDialog)Field(users, "_dialog")!;
            ExpectedPrimary = "Save profile";
            try { await SettledAsync(() => server.AvatarReads >= 12); } catch (TimeoutException) { Check(false, "the farm pictures load as the picker is shown (read " + server.AvatarReads + " of 12)"); }
            await Task.Delay(300);
            ToggleButton[] Tiles() => Descendants(avatarDialog).OfType<ToggleButton>().Where(tile => AutomationProperties.GetAutomationId(tile).StartsWith("FarmAvatar_", StringComparison.Ordinal)).ToArray();
            ToggleButton Tile(string id) => Tiles().Single(tile => AutomationProperties.GetAutomationId(tile) == "FarmAvatar_" + id);
            Check(Tiles().Length == 12 && Tiles().All(tile => tile.IsChecked == false && AutomationProperties.GetName(tile).Length > 0) && Texts(avatarDialog).Contains("Initials fallback"),
                "Add profile offers the twelve farm animals, none chosen, each with a name");
            new Microsoft.UI.Xaml.Automation.Peers.ToggleButtonAutomationPeer(Tile("farm-hen")).Toggle();
            await Task.Delay(300);
            Check(Tile("farm-hen").IsChecked == true && Tiles().Count(tile => tile.IsChecked == true) == 1 && Texts(avatarDialog).Contains("Hen") && !Texts(avatarDialog).Contains("Initials fallback")
                && Descendants(avatarDialog).OfType<Microsoft.UI.Xaml.Shapes.Ellipse>().Any(picture => picture.Width == 92 && picture.Visibility == Visibility.Visible && picture.Fill is ImageBrush { ImageSource: { } source } && SiloPlayer.Converters.UrlToImageSourceConverter.GetLoadOutcome(source) is { IsCompletedSuccessfully: true, Result: true }),
                "choosing a farm picture from the keyboard or a screen reader marks it and shows it in the preview");
            await CheckAccessFormAsync(window, avatarDialog, "New profile", "profile-new", "Profile", "Access", "Name", "PIN (optional)", "Kids profile", "Maximum content rating", "Maximum playback quality", "Restrict libraries", "Preset avatars");
            await Task.Delay(500);
            Check(server.AvatarReads == 12, "each shown picture is read once and then cached, and no other category is read (read " + server.AvatarReads + ")");
            // A real add: a name only; everything the form owns is sent, nothing else.
            Descendants((DependencyObject)avatarDialog.Content).OfType<TextBox>().First(box => AutomationProperties.GetAutomationId(box) == "ProfileName").Text = "Fixture Profile";
            await InvokeAsync(DialogButton(window, "PrimaryButton"));
            await SettledAsync(() => Ready(users) && Field(users, "_dialog") == null);
            Check(server.ProfileCreates.TryDequeue(out var profileCreate) && profileCreate.Text("name") == "Fixture Profile" && !profileCreate.ContainsKey("pin") && !profileCreate.ContainsKey("max_content_rating") && profileCreate.Count("max_profiles") == 0
                && !profileCreate.Flag("library_restrictions_enabled") && profileCreate["allowed_library_ids"] is JsonArray { Count: 0 }, "Add profile sends the name, the kids and library settings, and what was chosen");
            Check(profileCreate.ContainsKey("avatar") && profileCreate.Text("avatar") == "preset:farm-hen", "Add profile sends the preset that was picked");
            server.SiloAppDevicesSupported = true;
            await InvokeAsync(FindButton(users, "Reload / review current server state"));
            await SettledAsync(() => Ready(users) && Descendants(users).OfType<FrameworkElement>()
                .Any(element => AutomationProperties.GetAutomationId(element) == "AdminProfileSetEdits"));
            Check(FindButton(users, "Clear override") != null,
                "Admin profile sharing exposes the reviewed override action");
            await InvokeAsync(FindButton(users, "Sign-in")); await SettledAsync(() => Ready(users) && shell.CurrentRequest.Get("tab") == "sign-in");
            await SettledAsync(() => Descendants(users).OfType<TextBlock>().Any(block => block.Text == "Fixture connected app"));
            Check(Descendants(users).OfType<TextBlock>().Any(block => block.Text == "Fixture approved TV"),
                "Admin sign-in shows existing connected apps and advance approvals with enrollment closed");
            server.AppBoundToProvider = true;
            var boundUnlink = await OpenConfirmAsync(window, users, "Unlink Synthetic provider", "confirm-unlink-app", "Unlink Synthetic provider?", "Unlink", true, "", "Silo app keys linked to this provider account");
            await ConfirmCloseAsync(users, boundUnlink);
            server.SiloAppSignInDisabled = true;
            await InvokeAsync(FindButton(users, "Reload / review current server state"));
            await SettledAsync(() => Ready(users) && Descendants(users).OfType<TextBlock>().Any(block =>
                block.Text == SiloPlayer.Core.Localization.AppStrings.Get("web.settings.appKeys.off")));
            Check(Descendants(users).OfType<TextBlock>().Any(block => block.Text == "Fixture connected app"),
                "A disabled app sign-in notice leaves connected devices visible for removal");
            server.SiloAppDevicesSupported = false;
            server.Target["break_glass"] = true; server.Target["password_login"] = false; server.Version++;
            await InvokeAsync(FindButton(users, "Reload / review current server state")); await SettledAsync(() => Ready(users));
            Check(HasBreakGlassWarning(users), "the owner sees the break-glass warning without opening the editor");
            await InvokeAsync(FindButton(users, "Set account password"));
            await SettledAsync(() => Field(users, "_dialog") is ContentDialog);
            var setupDialog = (ContentDialog)Field(users, "_dialog")!;
            Descendants((DependencyObject)setupDialog.Content).OfType<PasswordBox>().Single().Password = "Synthetic-Fixture-Password-1!";
            await SettledAsync(() => setupDialog.IsPrimaryButtonEnabled);
            var writesBeforeSetup = server.Writes;
            server.Target["enabled"] = false; server.Version++;
            await InvokeAsync(DialogButton(window, "PrimaryButton"));
            await SettledAsync(() => Texts(setupDialog).Contains(AdminUsersText.T("web.admin.users.detail.header.disabledNotice")));
            Check(!setupDialog.IsPrimaryButtonEnabled && server.Writes == writesBeforeSetup, "disabling the account during password setup prevents the write");
            await CloseDialogAsync(users, "Password setup on a newly disabled account");
            await InvokeAsync(FindButton(users, "Reload / review current server state")); await SettledAsync(() => Ready(users));
            Check(FindButton(users, "Set account password") is { IsEnabled: false }, "Sign-in disables password setup for a disabled account");
            server.Target["enabled"] = true; server.Target["password_login"] = true; server.Version++;
            await InvokeAsync(FindButton(users, "Reload / review current server state")); await SettledAsync(() => Ready(users));
            Check(!HasBreakGlassWarning(users), "the break-glass warning disappears when password login is enabled");
            server.Target["break_glass"] = false; server.Version++;
            await InvokeAsync(FindButton(users, "Reload / review current server state")); await SettledAsync(() => Ready(users));
            foreach (var action in new[] { "Configure break-glass", "Link external identity" })
            { await InvokeAsync(FindButton(users, action)); await CloseDialogAsync(users, action); }
            var unlinkConfirm = await OpenConfirmAsync(window, users, "Unlink Synthetic provider", "confirm-unlink", "Unlink Synthetic provider?", "Unlink", true, "", "Target can no longer sign in with this provider account.");
            await ConfirmCloseAsync(users, unlinkConfirm);
            static StackPanel? DeviceNote(DependencyObject root) =>
                Descendants(root is ContentDialog dialog ? (DependencyObject)dialog.Content : root).OfType<StackPanel>()
                .FirstOrDefault(element => AutomationProperties.GetAutomationId(element) == "AppDeviceReturnNotice");
            static bool DeviceWarning(DependencyObject root) => AppDeviceReturnNativeFixture.PlainWarning(DeviceNote(root));
            async Task CheckFreshWarningsAsync(bool enabled)
            {
                server.ReturningDevices = enabled; // Do not reload the page before opening either dialog.
                foreach (var action in new[] { "Sign out all login sessions", "Set account password" })
                {
                    await InvokeAsync(FindButton(users, action));
                    await SettledAsync(() => Field(users, "_dialog") is ContentDialog { IsLoaded: true });
                    var opened = (ContentDialog)Field(users, "_dialog")!;
                    if (enabled) await SettledAsync(() => DeviceWarning(opened));
                    Check(enabled ? DeviceWarning(opened) : DeviceNote(opened) == null,
                        action + " follows the fresh app-key flag: " + enabled);
                    await CloseDialogAsync(users, action);
                }
            }
            await CheckFreshWarningsAsync(true);
            await InvokeAsync(FindButton(users, "Reload / review current server state"));
            await SettledAsync(() => Ready(users) && DeviceWarning(users));
            Check(DeviceWarning(users), "The sign-in tab explains returning app devices while enrollment is closed");
            await CheckFreshWarningsAsync(false);
            server.ReturningDevices = true;
            var signOutAllConfirm = await OpenConfirmAsync(window, users, "Sign out all login sessions", "confirm-sign-out-all", "Sign Target out everywhere?", "Sign out everywhere", true, "", "Every active sign-in to Target");
            Check(DeviceWarning(signOutAllConfirm), "Signing out everywhere warns about app keys");
            await ConfirmCloseAsync(users, signOutAllConfirm);
            var revokeConfirm = await OpenConfirmAsync(window, users, "Sign out this login session", "confirm-revoke-session", "Sign out Synthetic desktop?", "Sign out Synthetic desktop", true, "", "This client on Target");
            Check(DeviceNote(revokeConfirm) == null, "An ordinary session does not warn about an app key");
            await ConfirmCloseAsync(users, revokeConfirm);
            server.KeyedSession = true;
            await InvokeAsync(FindButton(users, "Reload / review current server state"));
            await SettledAsync(() => Ready(users) && DeviceWarning(users));
            var appConfirm = await OpenConfirmAsync(window, users, "Sign out this login session", "confirm-revoke-app-session",
                "Sign out Synthetic desktop?", "Sign out Synthetic desktop", true, "", "This client on Target");
            Check(DeviceWarning(appConfirm), "A device-bound session warns before sign-out");
            await ConfirmCloseAsync(users, appConfirm);
            Check(server.Deletes.IsEmpty && server.ResetBodies.IsEmpty, "Closing the warnings submits no sign-out or reset");
            var heldKeys = server.HoldAppKeyRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
            server.UnconfirmedResetEmail = true;
            try
            {
                const string probePath = "/api/v2/auth/keys/capability";
                var beforePage = ReadCount(probePath);
                await InvokeAsync(FindButton(users, "Reload / review current server state"));
                await SettledAsync(() => Ready(users) && ReadCount(probePath) > beforePage &&
                    AppDeviceReturnNativeFixture.PlainWarning(DeviceNote(users), pending: true));
                var beforeDialog = ReadCount(probePath);
                await InvokeAsync(FindButton(users, "Set account password"));
                await SettledAsync(() => Field(users, "_dialog") is ContentDialog && ReadCount(probePath) > beforeDialog);
                var emailDialog = (ContentDialog)Field(users, "_dialog")!;
                Descendants((DependencyObject)emailDialog.Content).OfType<RadioButton>().Single(radio =>
                    AutomationProperties.GetAutomationId(radio) == "PasswordResetOption_email").IsChecked = true;
                Check(AppDeviceReturnNativeFixture.PlainWarning(DeviceNote(emailDialog), pending: true),
                    "The reset warning is visible before the probe completes");
                await InvokeAsync(DialogButton(window, "PrimaryButton"));
                var unconfirmed = SiloPlayer.Core.Localization.AppStrings.Get("web.admin.users.passwordResetDialog.emailUnconfirmed",
                    fallback: "The mail server did not confirm delivery. Send it again, or create a link to share.");
                await SettledAsync(() => emailDialog.IsPrimaryButtonEnabled && Texts(emailDialog).Contains(unconfirmed));
                Check(!heldKeys.Task.IsCompleted && server.ResetBodies.TryDequeue(out var sent) &&
                    JsonNode.Parse(sent)!.Text("delivery") == "email" && server.ResetBodies.IsEmpty,
                    "One email reset completes without waiting for either optional probe");
                heldKeys.SetResult();
                await SettledAsync(() => DeviceWarning(emailDialog));
                Check(DeviceWarning(emailDialog), "Unconfirmed delivery keeps the warning without a dead navigation link");
                await CloseDialogAsync(users, "Unconfirmed reset email");
                await SettledAsync(() => Ready(users));
            }
            finally
            {
                server.HoldAppKeyRead = null;
                server.UnconfirmedResetEmail = false;
                heldKeys.TrySetResult();
            }
            server.KeyedSession = server.ReturningDevices = false;
            await InvokeAsync(FindButton(users, "Reload / review current server state"));
            await SettledAsync(() => Ready(users) && DeviceNote(users) == null);
            await InvokeAsync(FindButton(users, "Preferences")); await SettledAsync(() => Ready(users) && shell.CurrentRequest.Get("tab") == "preferences");
            foreach (var action in new[] { "View JSON · synthetic.setting", "Edit · synthetic.setting" })
            { await InvokeAsync(FindButton(users, action)); await CloseDialogAsync(users, action); }
            await OpenConfirmAsync(window, users, "Remove Synthetic setting", "confirm-reset-setting", "Go back to the app default?", "Use app default", false, "", "Synthetic setting goes back to the app default");
            await InvokeAsync(DialogButton(window, "PrimaryButton"));
            await SettledAsync(() => Ready(users) && Field(users, "_dialog") == null && FindButton(users, "Remove Synthetic setting") == null);
            Check(server.PreferenceDeleteAttempts == 1, "Preferences closes and removes the row after a confirmed concurrent deletion without replaying DELETE");
            var resetHomeConfirm = await OpenConfirmAsync(window, users, "Reset this profile Home layout", "confirm-reset-home", "Reset Primary's Home sections?", "Reset", false, "", "Home goes back to the server's section order");
            await ConfirmCloseAsync(users, resetHomeConfirm);
            // Hiding a Home row is saved the moment it is clicked, as on the web: one guarded write, no window.
            await InvokeAsync(FindButton(users, "Hide"));
            await SettledAsync(() => Ready(users) && !server.SectionBodies.IsEmpty);
            Check(server.SectionBodies.TryDequeue(out var sectionBody) && sectionBody["overrides"] is JsonArray, "Hide saves the Home layout at once with the overrides the row changed");
            var writesBeforeRename = server.Writes;
            await InvokeAsync(FindButton(users, "Access & limits")); await SettledAsync(() => Ready(users) && shell.CurrentRequest.Get("tab") == "access");
            await InvokeAsync(FindButton(users, "Edit Sign-in & role"));
            await SettledAsync(() => Field(users, "_dialog") is ContentDialog);
            var editor = (ContentDialog)Field(users, "_dialog")!;
            await CheckAccessFormAsync(window, editor, "Sign-in & role", "access-signin", "Username", "Email", "Role", "Can sign in", "Profiles allowed");
            var name = Descendants((DependencyObject)editor.Content).OfType<TextBox>().Single(box => box.Text == "Target"); name.Text = "Target Renamed";
            await InvokeAsync(DialogButton(window, "PrimaryButton"));
            await SettledAsync(() => Ready(users) && Field(users, "_dialog") == null && server.Target.Text("username") == "Target Renamed");
            Check(server.Writes == writesBeforeRename + 1, "one Save produces exactly one synthetic mutation");
            Check(server.AccountBodies.TryDequeue(out var renameBody) && renameBody.Count == 1 && renameBody.Text("username") == "Target Renamed", "Sign-in & role sends only the row that changed");
            server.LoseNextWriteResponse = true;
            await InvokeAsync(FindButton(users, "Edit Sign-in & role"));
            await SettledAsync(() => Field(users, "_dialog") is ContentDialog);
            editor = (ContentDialog)Field(users, "_dialog")!;
            name = Descendants((DependencyObject)editor.Content).OfType<TextBox>().Single(box => box.Text == "Target Renamed");
            name.Text = "Applied Without Response";
            await InvokeAsync(DialogButton(window, "PrimaryButton"));
            var workspace = (AdminUsersWorkspace)Field(users, "_workspace")!;
            await SettledAsync(() => workspace.OutcomeUnknown && !editor.IsPrimaryButtonEnabled);
            Check(server.Writes == writesBeforeRename + 2, "an unknown account outcome is not sent a second time from the same window");
            Check(Texts(editor).Any(text => text.Contains("couldn't confirm that this change was saved", StringComparison.Ordinal)) && !Texts(editor).Any(text => text.Contains("Read back", StringComparison.Ordinal) || text.Contains("Apply", StringComparison.Ordinal)),
                "the window says it could not confirm the change in plain words");
            await CloseDialogAsync(users, "Unknown outcome reconciliation");
            await SettledAsync(() => Ready(users));
            Check(server.Target.Text("username") == "Applied Without Response" && server.Writes == writesBeforeRename + 2, "closing the window reads the account again and reconciles the applied state without another write");
            while (server.AccountBodies.TryDequeue(out _)) { }
            foreach (var requirePasswordChange in new[] { true, false })
            {
                var writesBeforePassword = server.Writes;
                await InvokeAsync(FindButton(users, "Set password"));
                await SettledAsync(() => Field(users, "_dialog") is ContentDialog);
                var passwordDialog = (ContentDialog)Field(users, "_dialog")!;
                var dialogTexts = () => Descendants((DependencyObject)passwordDialog.Content).OfType<TextBlock>().Select(text => text.Text).ToArray();
                var password = Descendants((DependencyObject)passwordDialog.Content).OfType<PasswordBox>().Single();
                var mustChange = Descendants((DependencyObject)passwordDialog.Content).OfType<CheckBox>().Single(box => AutomationProperties.GetAutomationId(box) == "PasswordResetMustChange");
                Check(passwordDialog.Title is string dialogTitle && dialogTitle.StartsWith("Reset password for ", StringComparison.Ordinal) && dialogTexts().Contains("Set a temporary password") && dialogTexts().Contains("Email a reset link") && dialogTexts().Contains("Create a link to share"),
                    "Set password opens the official reset dialog with its three choices (title " + passwordDialog.Title + ": " + string.Join(" / ", dialogTexts()) + ")");
                Check(passwordDialog.PrimaryButtonText == "Set password" && passwordDialog.CloseButtonText == "Cancel" && string.IsNullOrEmpty(passwordDialog.SecondaryButtonText),
                    "the reset dialog ends in Set password and Cancel, not Apply and Read back");
                Check(mustChange.IsChecked == true, "the temporary password must be changed at the next sign-in by default");
                if (!requirePasswordChange) mustChange.IsChecked = false;
                Check(dialogTexts().Any(text => text.StartsWith("At least 12 characters and no more than")), "Set password shows the live password policy");
                foreach (var invalidPassword in new[] { "", "short" })
                {
                    password.Password = invalidPassword;
                    await SettledAsync(() => !passwordDialog.IsPrimaryButtonEnabled);
                    Check(ReferenceEquals(Field(users, "_dialog"), passwordDialog) && server.Writes == writesBeforePassword && server.PasswordRequirements.IsEmpty,
                        "a blank or short password cannot be set and sends nothing, must-change=" + requirePasswordChange);
                }
                if (requirePasswordChange) await CheckDialogFieldsInsideAsync(window, passwordDialog, "Reset password");
                if (requirePasswordChange) await CapturePasswordDialogAsync(window, passwordDialog, "user-reset-password");
                password.Password = "Synthetic-Fixture-Password-1!";
                await SettledAsync(() => passwordDialog.IsPrimaryButtonEnabled);
                await InvokeAsync(DialogButton(window, "PrimaryButton"));
                await SettledAsync(() => dialogTexts().Any(text => text.StartsWith("Password set. ") && text.Contains("is signed out everywhere.")));
                Check(passwordDialog.PrimaryButtonText == "Done" && dialogTexts().Any(text => text.Contains(requirePasswordChange ? "They must choose a new one" : "signed out everywhere.")), "the dialog says the password was set and offers Done");
                if (requirePasswordChange) await CapturePasswordDialogAsync(window, passwordDialog, "user-reset-password-done");
                await InvokeAsync(DialogButton(window, "PrimaryButton"));
                await SettledAsync(() => Ready(users) && Field(users, "_dialog") == null);
                Check(server.PasswordRequirements.TryDequeue(out var sentRequirement) && sentRequirement == (requirePasswordChange ? true : null),
                    requirePasswordChange ? "a temporary password is sent with require_password_change true" : "a permanent password sends no require_password_change (the official form omits it)");
                Check(server.Writes == writesBeforePassword + 1 && server.Target.Flag("password_change_required") == requirePasswordChange,
                    "one guarded password submission preserves the selected server requirement");
            }
            foreach (var method in new[] { "link", "email" })
            {
                await InvokeAsync(FindButton(users, "Set password"));
                await SettledAsync(() => Field(users, "_dialog") is ContentDialog);
                var resetDialog = (ContentDialog)Field(users, "_dialog")!;
                var resetTexts = () => Descendants((DependencyObject)resetDialog.Content).OfType<TextBlock>().Select(text => text.Text).ToArray();
                var option = Descendants((DependencyObject)resetDialog.Content).OfType<RadioButton>().First(radio => AutomationProperties.GetAutomationId(radio) == "PasswordResetOption_" + method);
                option.IsChecked = true;
                await SettledAsync(() => resetDialog.PrimaryButtonText == (method == "link" ? "Create link" : "Email link") && resetDialog.IsPrimaryButtonEnabled);
                await InvokeAsync(DialogButton(window, "PrimaryButton"));
                if (method == "link")
                {
                    await SettledAsync(() => resetTexts().Any(text => text.StartsWith("https://")));
                    Check(resetTexts().Any(text => text.StartsWith("Share this link only with ")) && Descendants((DependencyObject)resetDialog.Content).OfType<Button>().Any(button => button.Content?.ToString() == "Copy link" || AutomationProperties.GetName(button) == "Copy link"),
                        "Create link shows the link, who to share it with and a Copy link button");
                    await CapturePasswordDialogAsync(window, resetDialog, "user-reset-link");
                }
                else
                {
                    await SettledAsync(() => resetTexts().Any(text => text.StartsWith("Sent a reset link to ")));
                    Check(resetDialog.PrimaryButtonText == "Done", "Email link says it sent the link and offers Done");
                }
                await InvokeAsync(DialogButton(window, "PrimaryButton"));
                await SettledAsync(() => Ready(users) && Field(users, "_dialog") == null);
                Check(server.ResetBodies.TryDequeue(out var resetBody) && JsonNode.Parse(resetBody)!["delivery"]!.GetValue<string>() == method, "the " + method + " reset is sent with that delivery and nothing else changes");
            }
            // The other Access cards: each is the official form, whole inside its window at 1440 and 560, captured, and sends only the row that changed.
            async Task<ContentDialog> OpenCardAsync(string button)
            {
                await InvokeAsync(FindButton(users, button));
                await SettledAsync(() => Field(users, "_dialog") is ContentDialog);
                return (ContentDialog)Field(users, "_dialog")!;
            }
            async Task SaveCardAsync()
            {
                await InvokeAsync(DialogButton(window, "PrimaryButton"));
                await SettledAsync(() => Ready(users) && Field(users, "_dialog") == null);
            }
            T Control<T>(ContentDialog dialog, string id) where T : FrameworkElement => Descendants((DependencyObject)dialog.Content).OfType<T>().First(element => AutomationProperties.GetAutomationId(element) == id);
            var cardWrites = server.Writes;
            while (server.AccountBodies.TryDequeue(out _)) { }
            var libraryDialog = await OpenCardAsync("Edit Library access");
            await CheckAccessFormAsync(window, libraryDialog, "Library access", "access-library", "Libraries", "Marker editing", "Metadata curation");
            Control<ToggleSwitch>(libraryDialog, "Access_metadata_curation").IsOn = true;
            await SaveCardAsync();
            server.AccountBodies.TryDequeue(out var libraryBody);
            Check(libraryBody != null && libraryBody.Count == 1 && libraryBody["permissions"] is JsonArray sentPermissions && sentPermissions.Select(node => node!.GetValue<string>()).SequenceEqual(["metadata_curation"]),
                "Library access sends only the permission list that changed (sent " + libraryBody?.ToJsonString() + ")");
            var playbackDialog = await OpenCardAsync("Edit Playback & streaming");
            await CheckAccessFormAsync(window, playbackDialog, "Playback & streaming", "access-playback", "Streams", "Total streams", "Quality and bitrate", "Max quality", "Video transcoding", "Audio-only transcoding", "Bitrate cap, remote", "Bitrate cap, local");
            await InvokeAsync(FindDialogButton(playbackDialog, "AccessStreamsCustom"));
            Control<TextBox>(playbackDialog, "AccessStreamsValue").Text = "2";
            await SaveCardAsync();
            Check(server.AccountBodies.TryDequeue(out var streamsBody) && streamsBody.Count == 1 && streamsBody["max_streams"]!.GetValue<long>() == 2, "Playback sends only the streams limit it set; every Default row sends nothing");
            var downloadsDialog = await OpenCardAsync("Edit Downloads");
            await CheckAccessFormAsync(window, downloadsDialog, "Downloads", "access-downloads", "Offline downloads", "Server-prepared downloads");
            await InvokeAsync(FindDialogButton(downloadsDialog, "AccessDownloadCustom"));
            Control<ComboBox>(downloadsDialog, "AccessDownloadValue").SelectedIndex = 1;
            await SaveCardAsync();
            Check(server.AccountBodies.TryDequeue(out var downloadBody) && downloadBody.Count == 1 && !downloadBody["download_allowed"]!.GetValue<bool>(), "Downloads sends Not allowed as a real false for the one row set to Custom");
            var requestsDialog = await OpenCardAsync("Edit Requests");
            await CheckAccessFormAsync(window, requestsDialog, "Requests", "access-requests", "Can request media");
            await InvokeAsync(FindDialogButton(requestsDialog, "AccessRequestsCustom"));
            Control<ComboBox>(requestsDialog, "AccessRequestsValue").SelectedIndex = 1;
            await SaveCardAsync();
            Check(server.AccountBodies.TryDequeue(out var requestsBody) && requestsBody.Count == 1 && !requestsBody["requests_allowed"]!.GetValue<bool>(), "Requests sends the one switch it set");
            var adminQuota = await OpenCardAsync("Edit limit");
            await CheckAccessFormAsync(window, adminQuota, "Admin request quota", "access-quota-admin", "Approval");
            Check(Descendants((DependencyObject)adminQuota.Content).OfType<FrameworkElement>().All(element => AutomationProperties.GetAutomationId(element) != "RequestLimit"),
                "an admin account's Edit limit form hides the Limit field");
            await CloseDialogAsync(users, "Admin request quota");
            server.QuotaWithInheritedWindow = true;
            adminQuota = await OpenCardAsync("Edit limit");
            await SettledAsync(() => adminQuota.IsLoaded);
            Check(!adminQuota.IsPrimaryButtonEnabled, "the admin quota form starts unchanged");
            Control<ComboBox>(adminQuota, "RequestApproval").SelectedIndex = 2;
            await SettledAsync(() => adminQuota.IsPrimaryButtonEnabled);
            await SaveCardAsync();
            var expectedAdminQuota = JsonNode.Parse("""{"limit_mode":"custom","max_requests":3,"window_days":null,"approval_mode":"auto"}""");
            Check(server.QuotaBodies.TryDequeue(out var adminQuotaBody) && JsonNode.DeepEquals(adminQuotaBody, expectedAdminQuota),
                "an admin can save an approval change without replacing the hidden custom limit or its null window");
            server.QuotaWithInheritedWindow = false;
            server.Target["role"] = "user"; server.Version++;
            var quotaDialog = await OpenCardAsync("Edit limit");
            await CheckAccessFormAsync(window, quotaDialog, "Request quota", "access-quota", "Approval", "Limit");
            Control<ComboBox>(quotaDialog, "RequestApproval").SelectedIndex = 2;
            Control<ComboBox>(quotaDialog, "RequestLimit").SelectedIndex = 1;
            Control<TextBox>(quotaDialog, "RequestLimitMax").Text = "5"; Control<TextBox>(quotaDialog, "RequestLimitWindow").Text = "14";
            await SaveCardAsync();
            Check(server.QuotaBodies.TryDequeue(out var quotaBody) && quotaBody.Text("approval_mode") == "auto" && quotaBody.Text("limit_mode") == "custom" && quotaBody.Count("max_requests") == 5 && quotaBody.Count("window_days") == 14 && quotaBody.Count == 4,
                "Request quota sends the four fields of the record under its own validator");
            server.Target["role"] = "admin"; server.Version++;
            Check(server.Writes == cardWrites + 6, "each card Save was exactly one synthetic mutation");
            server.Target["max_playback_quality"] = "720p"; server.Version++;
            playbackDialog = await OpenCardAsync("Edit Playback & streaming");
            var quality = Control<ComboBox>(playbackDialog, "AccessQualityValue");
            Check(quality.SelectedItem is ComboBoxItem { Content: "Custom (720p)" } && !playbackDialog.IsPrimaryButtonEnabled,
                "the stored 720p ceiling is a separate choice and is not an unsaved change");
            quality.SelectedItem = quality.Items.OfType<ComboBoxItem>().Single(item => item.Tag as string == "4k");
            quality.SelectedItem = quality.Items.OfType<ComboBoxItem>().Single(item => item.Tag as string == "standard");
            await SettledAsync(() => playbackDialog.IsPrimaryButtonEnabled);
            await SaveCardAsync();
            Check(server.AccountBodies.TryDequeue(out var qualityBody) && qualityBody.Count == 1 && qualityBody.Text("max_playback_quality") == "1080p",
                "selecting 4K then 1080p replaces the stored 720p ceiling with 1080p");
            await InvokeAsync(FindButton(users, "Sign-in")); await SettledAsync(() => Ready(users) && shell.CurrentRequest.Get("tab") == "sign-in");
            var glassDialog = await OpenCardAsync("Configure break-glass");
            await CheckAccessFormAsync(window, glassDialog, "Break-glass", "access-breakglass", "Break-glass account");
            Control<ToggleSwitch>(glassDialog, "BreakGlassSwitch").IsOn = true;
            await SaveCardAsync();
            Check(server.AccountBodies.TryDequeue(out var glassBody) && glassBody.Count == 1 && glassBody.Flag("break_glass"), "Break-glass sends only the switch");
            var identityDialog = await OpenCardAsync("Link external identity");
            ExpectedPrimary = "Connect";
            await CheckAccessFormAsync(window, identityDialog, "Connect a sign-in identity", "identity-link", "Provider", "Subject", "Username", "Email", "Name");
            await InvokeAsync(DialogButton(window, "PrimaryButton"));
            await SettledAsync(() => Texts(identityDialog).Contains("Enter the provider's subject for this person."));
            Check(server.IdentityBodies.IsEmpty, "an empty subject is refused before anything is sent");
            Control<TextBox>(identityDialog, "IdentitySubject").Text = "  issuer|user-2  ";
            await SaveCardAsync();
            Check(server.IdentityBodies.TryDequeue(out var identityBody) && identityBody.Count == 2 && identityBody.Text("installation_id") == "provider1" && identityBody.Text("external_subject") == "issuer|user-2", "Link identity sends the provider and the exact subject only");
            var unlinkDialog = await OpenCardAsync("Unlink Synthetic provider");
            await SaveCardAsync();
            Check(server.Deletes.TryDequeue(out var unlinked) && unlinked.EndsWith("/identities/external1", StringComparison.Ordinal), "Unlink removes only that identity");
            var revokeDialog = await OpenCardAsync("Sign out this login session");
            await SaveCardAsync();
            Check(server.Deletes.TryDequeue(out var revoked) && revoked.EndsWith("/login-sessions/session1", StringComparison.Ordinal), "Sign out removes only that login session");
            await InvokeAsync(FindButton(users, "Access & limits"));
            await SettledAsync(() => Ready(users) && shell.CurrentRequest.Get("tab") == "access");
            await ResetSaveRefusalChecksAsync(window, users, server);
            // Official #5907: a refusal of the password itself goes away once the password is edited.
            var writesBeforeRule = server.Writes;
            await InvokeAsync(FindButton(users, "Set password"));
            await SettledAsync(() => Field(users, "_dialog") is ContentDialog);
            var ruleRefused = (ContentDialog)Field(users, "_dialog")!;
            var ruleBox = Descendants((DependencyObject)ruleRefused.Content).OfType<PasswordBox>().Single();
            bool RuleAlert() => Descendants((DependencyObject)ruleRefused.Content).OfType<TextBlock>().Any(text => text.Visibility == Visibility.Visible && text.Text == "This password is too short.");
            ruleBox.Password = "Synthetic-Fixture-Password-1!";
            await SettledAsync(() => ruleRefused.IsPrimaryButtonEnabled);
            server.RefuseNextPassword = true;
            await InvokeAsync(DialogButton(window, "PrimaryButton"));
            await SettledAsync(RuleAlert);
            await SettledAsync(() => ruleRefused.IsPrimaryButtonEnabled);
            Check(ReferenceEquals(Field(users, "_dialog"), ruleRefused) && ruleBox.Password == "Synthetic-Fixture-Password-1!" && ruleBox.IsEnabled && !workspace.NeedsReview &&
                server.Writes == writesBeforeRule + 1 && server.PasswordRequirements.IsEmpty,
                "a password the server's rule refuses stays in the open dialog with the rule shown, and can be changed and sent again");
            await CapturePasswordDialogAsync(window, ruleRefused, "user-reset-password-refused");
            ruleBox.Password = "Synthetic-Fixture-Password-2!";
            await SettledAsync(() => !RuleAlert());
            Check(!RuleAlert() && ruleRefused.IsPrimaryButtonEnabled && server.Writes == writesBeforeRule + 1, "editing the refused password clears its alert and sends nothing");
            await CloseDialogAsync(users, "Rule-refused password");
            var writesBeforeRefusal = server.Writes;
            await InvokeAsync(FindButton(users, "Set password"));
            await SettledAsync(() => Field(users, "_dialog") is ContentDialog);
            var refusedReset = (ContentDialog)Field(users, "_dialog")!;
            Descendants((DependencyObject)refusedReset.Content).OfType<PasswordBox>().Single().Password = "Synthetic-Fixture-Password-1!";
            await SettledAsync(() => refusedReset.IsPrimaryButtonEnabled);
            server.RejectNextAccountWrite = true;
            await InvokeAsync(DialogButton(window, "PrimaryButton"));
            await SettledAsync(() => Descendants((DependencyObject)refusedReset.Content).OfType<TextBlock>()
                .Any(text => text.Text.Contains("request was refused", StringComparison.Ordinal) && text.Text.Contains("reload the account", StringComparison.Ordinal)));
            Check(!refusedReset.IsPrimaryButtonEnabled && workspace.NeedsReview && !workspace.OutcomeUnknown &&
                server.Writes == writesBeforeRefusal + 1 && server.PasswordRequirements.IsEmpty,
                "a refused password reset stays blocked, prompts for reload, and does not change the password");
            Descendants((DependencyObject)refusedReset.Content).OfType<PasswordBox>().Single().Password = "Synthetic-Fixture-Password-2!";
            await Task.Delay(100);
            Check(Descendants((DependencyObject)refusedReset.Content).OfType<TextBlock>().Any(text => text.Visibility == Visibility.Visible && text.Text.Contains("request was refused", StringComparison.Ordinal)),
                "an error that is not about the password itself stays when the password is edited");
            await CloseDialogAsync(users, "Refused password reset");
            await InvokeAsync(FindButton(users, AdminUsersText.T("admin.native.users.reloadName")));
            await SettledAsync(() => Ready(users) && !workspace.NeedsReview);
            Check(server.Writes == writesBeforeRefusal + 1, "reloading after a refused password reset does not replay it");
            await ResetReceiptScopeChecksAsync(window, users, shell, server);
            await InvokeAsync(FindButton(users, "Profiles"));
            await SettledAsync(() => Ready(users) && shell.CurrentRequest.Get("tab") == "profiles");
            await InvokeAsync(FindButtons(users, "Edit profile").Last());
            await SettledAsync(() => Field(users, "_dialog") is ContentDialog);
            var sparseProfileDialog = (ContentDialog)Field(users, "_dialog")!;
            Control<TextBox>(sparseProfileDialog, "ProfileName").Text = "Second Renamed";
            server.SecondProfileRating = "PG";
            await InvokeAsync(DialogButton(window, "PrimaryButton"));
            var conflict = AdminUsersText.T("web.admin.users.detail.access.card.conflict");
            await SettledAsync(() => workspace.NeedsReview && !sparseProfileDialog.IsPrimaryButtonEnabled && Texts(sparseProfileDialog).Contains(conflict));
            Check(!workspace.OutcomeUnknown && server.ProfileUpdates.IsEmpty, "a changed profile requires review before any write, not an unknown-outcome warning");
            var reloadProfile = FindButton((DependencyObject)sparseProfileDialog.Content, AdminUsersText.T("web.admin.users.detail.access.card.reloadAndReview"));
            await SettledAsync(() => reloadProfile is { ActualHeight: > 0 });
            await InvokeAsync(reloadProfile);
            await SettledAsync(() => sparseProfileDialog.IsPrimaryButtonEnabled && !workspace.NeedsReview);
            Check(Control<TextBox>(sparseProfileDialog, "ProfileName").Text == "Second Renamed" &&
                Control<ComboBox>(sparseProfileDialog, "ProfileRating").SelectedItem is ComboBoxItem { Tag: "PG" } && server.ProfileUpdates.IsEmpty,
                "Reload and review preserves the name draft, shows the fresh rating, and does not send the write");
            await InvokeAsync(DialogButton(window, "PrimaryButton"));
            await SettledAsync(() => Ready(users) && Field(users, "_dialog") == null);
            server.SecondProfileRating = null;
            Check(server.ProfileUpdates.TryDequeue(out var profilePatch) && profilePatch.Count == 1 && profilePatch.Text("name") == "Second Renamed",
                "renaming sparse p3 submits only name, preserving absent library and playback policy fields");
            var pinDialog = await OpenCardAsync("Set PIN");
            ExpectedPrimary = "Save PIN";
            await CheckAccessFormAsync(window, pinDialog, "Set PIN", "profile-pin", "New PIN");
            Control<PasswordBox>(pinDialog, "ProfileNewPin").Password = "12";
            await InvokeAsync(DialogButton(window, "PrimaryButton"));
            await SettledAsync(() => Texts(pinDialog).Contains("PIN must be exactly 4 digits."));
            Check(server.ProfileUpdates.IsEmpty, "a short PIN is refused at its field before anything is sent");
            Control<PasswordBox>(pinDialog, "ProfileNewPin").Password = "1234";
            await SaveCardAsync();
            Check(server.ProfileUpdates.TryDequeue(out var pinPatch) && pinPatch.Count == 1 && pinPatch.Text("pin") == "1234", "Set PIN sends only the PIN");
            // Confirmations send exactly the one change they name.
            var removePinDialog = await OpenCardAsync("Remove PIN");
            await SaveCardAsync();
            Check(server.ProfileUpdates.TryDequeue(out var removePinPatch) && removePinPatch.Count == 1 && removePinPatch.ContainsKey("pin") && removePinPatch["pin"] == null, "Remove PIN sends only pin: null");
            var deleteProfileDialog = await OpenCardAsync("Delete profile");
            await SaveCardAsync();
            Check(server.Deletes.TryDequeue(out var deletedProfile) && deletedProfile.EndsWith("/profiles/p3", StringComparison.Ordinal), "Delete profile deletes that one profile");
            await InvokeAsync(FindButton(users, "Access & limits"));
            await SettledAsync(() => Ready(users) && shell.CurrentRequest.Get("tab") == "access");
            await ContinuationRetryChecksAsync(users, server);
            var detachedAction = FindButton(users, "View as user");
            var detachedWorkspace = (AdminUsersWorkspace)Field(users, "_workspace")!;
            var detachedGeneration = detachedWorkspace.Generation;
            outer.Navigate(typeof(Page));
            await SettledAsync(() => !users.IsLoaded);
            Check(!detachedWorkspace.IsCurrent(detachedGeneration), "leaving the Admin shell retires the Users lifetime");
            var detachedRequests = server.Requests.Count;
            await InvokeAsync(detachedAction, false);
            Check(server.Requests.Count == detachedRequests, "unloaded controls cannot issue reads or writes");
            Check(AdminShellPage.Open(new(AdminRoute.Users) { Segments = ["2"] }), "Users can reopen through normal shell navigation after unloading");
            await SettledAsync(() => outer.Content is AdminShellPage);
            shell = (AdminShellPage)outer.Content;
            inner = (Frame)Field(shell, "_frame")!;
            await SettledAsync(() => inner.Content is AdminUsersPage current && Ready(current));
            users = (AdminUsersPage)inner.Content;
            Check(!ReferenceEquals(workspace, Field(users, "_workspace")), "reopened Users owns a fresh authority workspace");
            await AccountReviewRefusalChecksAsync(users, shell, server);
            await FormSaveRefusalChecksAsync(window, users, shell, server);
            await ScopedReceiptDialogChecksAsync(window, users, shell, server);
            await ScopedReceiptFormChecksAsync(window, users, shell, server);
            // Restore the action before retaining it for the authority-retirement check below.
            var reopenedWorkspace = (AdminUsersWorkspace)Field(users, "_workspace")!;
            foreach (var operation in new[] { AdminUsersOperation.ViewAs, AdminUsersOperation.ResetLink })
                if (reopenedWorkspace.ReceiptReview("2", operation) is { } receipt)
                    reopenedWorkspace.AcceptVerifiedOutcome(reopenedWorkspace.Generation, receipt);
            await CallAsync(users, "LoadAsync", shell.CurrentRequest);
            var retained = FindButton(users, "View as user");
            auth.SetCurrentUser(new UserInfo { Id = "1", Username = "Owner", Role = "user" });
            await SettledAsync(() => Field(users, "_review") == null);
            Check(!Descendants(users).OfType<TextBlock>().Any(text => text.Text.Contains("Applied Without Response", StringComparison.Ordinal)), "authority retirement removes account data");
            var count = server.Requests.Count;
            if (retained != null) await InvokeAsync(retained, false);
            Check(server.Requests.Count == count, "retired rendered action cannot start another request");
        }
        finally
        {
            try { await RestoreContentAsync(window, previousContent); }
            finally { servicesField.SetValue(null, previousServices); }
        }
    }
    // ── Layout screenshots (synthetic data only) ───────────────────────────────────────────────────────

    private static void Resize(Window window, int width, int height)
    {
        var scale = window.Content?.XamlRoot?.RasterizationScale ?? 1;
        window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32((int)Math.Round(width * scale), (int)Math.Round(height * scale)));
    }

    /// <summary>
    /// Every input in a dialog (a text box, password box or drop-down that is shown) lies inside the dialog's content area with its whole border, at 1440 and 560 px,
    /// on each tab: a form wider than the area it scrolls in would cut off the right edge of its fields.
    /// </summary>
    /// <summary>
    /// A confirmation: the official title naming the thing, Cancel and the confirm label (red when destructive, with a second action only where the web has one), no developer
    /// wording, every line whole inside the window at 1440 and 560, and a capture of each. The dialog stays open for the caller.
    /// </summary>
    private static async Task<ContentDialog> OpenConfirmAsync(Window window, AdminUsersPage users, string button, string capture, string title, string confirm, bool destructive = false, string secondary = "", params string[] texts)
    {
        await InvokeAsync(FindButton(users, button));
        await SettledAsync(() => Field(users, "_dialog") is ContentDialog);
        var dialog = (ContentDialog)Field(users, "_dialog")!;
        Check((dialog.Title as string) == title, button + " is titled \"" + title + "\" (was \"" + dialog.Title + "\")");
        Check(dialog.PrimaryButtonText == confirm && dialog.CloseButtonText == "Cancel" && (dialog.SecondaryButtonText ?? "") == secondary, button + " ends in " + confirm + " and Cancel" + (secondary.Length > 0 ? " with " + secondary : ""));
        Check(ReferenceEquals(dialog.PrimaryButtonStyle, Application.Current.Resources["DestructiveButtonStyle"]) == destructive, button + (destructive ? " has a red confirm button" : " has an ordinary confirm button"));
        var shown = Texts(dialog);
        foreach (var expected in texts) Check(shown.Any(text => text.Contains(expected, StringComparison.Ordinal)), button + " says \"" + expected + "\" (found: " + string.Join(" / ", shown) + ")");
        Check(!shown.Any(text => text.Contains("Read back") || text.Contains("Apply") || text.Contains("Account #") || text.Contains("owner=") || text.Contains("Review the exact")), button + " shows no developer wording");
        var scroller = (ScrollViewer)dialog.Content;
        var original = window.AppWindow.Size;
        var problems = new List<string>();
        try
        {
            foreach (var width in new[] { 1440, 560 })
            {
                Resize(window, width, 900);
                await SettledAsync(() => Math.Abs((window.Content.XamlRoot?.Size.Width ?? 0) - width) < 2);
                await Task.Delay(400);
                scroller.UpdateLayout();
                foreach (var element in Descendants((DependencyObject)scroller.Content).OfType<FrameworkElement>().Where(item => item is TextBlock or TextBox or Button && item.ActualWidth > 0 && item.ActualHeight > 0))
                {
                    var origin = element.TransformToVisual(scroller).TransformPoint(new Windows.Foundation.Point(0, 0));
                    if (origin.X < -0.5 || origin.X + element.ActualWidth > scroller.ViewportWidth + 0.5) problems.Add($"[{width}] {element.GetType().Name} spans {origin.X:0.#}..{origin.X + element.ActualWidth:0.#} of {scroller.ViewportWidth:0.#}");
                }
                await CaptureAsync(dialog, $"{capture}-{width}.png");
            }
        }
        finally { window.AppWindow.Resize(original); }
        Check(problems.Count == 0, button + " keeps every line whole inside its window" + (problems.Count == 0 ? "" : ": " + string.Join("; ", problems)));
        return dialog;
    }

    private static async Task ConfirmCloseAsync(AdminUsersPage users, ContentDialog dialog)
    {
        dialog.Hide();
        await SettledAsync(() => Field(users, "_dialog") == null && !(bool)Field(users, "_actionBusy")!);
    }

    private static string ExpectedPrimary = "Save";
    private static string[] Texts(ContentDialog dialog) => Descendants((DependencyObject)dialog.Content).OfType<TextBlock>().Select(text => text.Text).ToArray();

    /// <summary>A rebuilt Users form: official labels, Save and Cancel, no developer wording, every input whole inside the window at 1440 and 560, and captures of both.</summary>
    private static async Task CheckAccessFormAsync(Window window, ContentDialog dialog, string label, string capture, params string[] labels)
    {
        var texts = Texts(dialog);
        foreach (var expected in labels) Check(texts.Contains(expected), label + " shows the official label \"" + expected + "\" (found: " + string.Join(" / ", texts.Take(40)) + ")");
        Check(dialog.PrimaryButtonText == ExpectedPrimary && dialog.CloseButtonText == "Cancel" && string.IsNullOrEmpty(dialog.SecondaryButtonText), label + " ends in " + ExpectedPrimary + " and Cancel, not Apply and Read back"); ExpectedPrimary = "Save";
        Check(!texts.Any(text => text.Contains("Set an explicit value") || text.Contains("Read back") || text.Contains("Apply") || text.Contains("Inherit (null")), label + " shows no raw wording");
        Check(!Descendants((DependencyObject)dialog.Content).OfType<ComboBox>().SelectMany(box => box.Items.OfType<ComboBoxItem>()).Any(item => item.Content is "true" or "false"), label + " has no drop-down holding the words true and false");
        await CheckDialogFieldsInsideAsync(window, dialog, label);
        await CapturePasswordDialogAsync(window, dialog, capture);
    }

    private static async Task CheckDialogFieldsInsideAsync(Window window, ContentDialog dialog, string label, params string[] tabs)
    {
        var scroller = (ScrollViewer)dialog.Content;
        var original = window.AppWindow.Size;
        var problems = new List<string>();
        try
        {
            foreach (var width in new[] { 1440, 560 })
            {
                Resize(window, width, 900);
                await SettledAsync(() => Math.Abs((window.Content.XamlRoot?.Size.Width ?? 0) - width) < 2);
                await Task.Delay(500);
                foreach (var tab in tabs.Length == 0 ? [""] : tabs)
                {
                    if (tab.Length > 0) { await InvokeAsync(FindDialogButton(dialog, "CreateUserTab_" + tab)); await Task.Delay(300); }
                    scroller.UpdateLayout();
                    var inputs = 0;
                    foreach (var input in Descendants(scroller).OfType<Control>().Where(control => control is TextBox or PasswordBox or ComboBox or CheckBox or RadioButton or ToggleSwitch or Button))
                    {
                        var shown = input.ActualWidth > 0 && input.ActualHeight > 0;
                        for (DependencyObject? parent = input; shown && parent != null && !ReferenceEquals(parent, scroller); parent = VisualTreeHelper.GetParent(parent))
                            if (parent is UIElement { Visibility: Visibility.Collapsed }) shown = false;
                        if (!shown) continue;
                        inputs++;
                        var origin = input.TransformToVisual(scroller).TransformPoint(new Windows.Foundation.Point(0, 0));
                        var right = origin.X + input.ActualWidth;
                        if (origin.X < -0.5 || right > scroller.ViewportWidth + 0.5)
                        {
                            // Name the control and its owner, so a template part (no automation id) can be told apart.
                            var owner = input as DependencyObject;
                            var chain = new List<string>();
                            for (var hops = 0; owner != null && hops < 8 && chain.Count < 3; hops++, owner = VisualTreeHelper.GetParent(owner))
                                if (owner is FrameworkElement named && (named.Name.Length > 0 || AutomationProperties.GetAutomationId(named).Length > 0 || named is Control))
                                    chain.Add($"{named.GetType().Name}:{(AutomationProperties.GetAutomationId(named) is { Length: > 0 } id ? id : named.Name)}");
                            problems.Add($"[{width}] {(tab.Length > 0 ? tab + " " : "")}{AutomationProperties.GetAutomationId(input)} spans {origin.X:0.#}..{right:0.#} of {scroller.ViewportWidth:0.#} ({string.Join(" < ", chain)})");
                        }
                    }
                    Check(inputs > 0, $"{label} [{width}] {tab} shows inputs to check");
                }
            }
        }
        finally { window.AppWindow.Resize(original); }
        if (tabs.Length > 0) { await InvokeAsync(FindDialogButton(dialog, "CreateUserTab_" + tabs[0])); await Task.Delay(200); }
        Check(problems.Count == 0, label + " keeps every input whole inside its content area" + (problems.Count == 0 ? "" : ": " + string.Join("; ", problems)));
    }

    private static async Task CapturePasswordDialogAsync(Window window, ContentDialog dialog, string name)
    {
        var original = window.AppWindow.Size;
        try
        {
            foreach (var width in new[] { 1440, 560 })
            {
                Resize(window, width, 900);
                await SettledAsync(() => Math.Abs((window.Content.XamlRoot?.Size.Width ?? 0) - width) < 2);
                await CaptureAsync(dialog, $"{name}-{width}.png");
                if (dialog.Content is ScrollViewer { ScrollableHeight: > 8 } scroller)
                {
                    var top = scroller.VerticalOffset;
                    scroller.ChangeView(null, scroller.ScrollableHeight, null, true); await Task.Delay(400);
                    await CaptureAsync(dialog, $"{name}-lower-{width}.png");
                    scroller.ChangeView(null, top, null, true); await Task.Delay(200);
                }
            }
        }
        finally { window.AppWindow.Resize(original); }
    }

    private static async Task CaptureAsync(FrameworkElement element, string name)
    {
        element.UpdateLayout();
        await Task.Delay(250);
        var bitmap = new Microsoft.UI.Xaml.Media.Imaging.RenderTargetBitmap();
        await bitmap.RenderAsync(element);
        Check(bitmap.PixelWidth > 0 && bitmap.PixelHeight > 0, name + " rendered");
        var folder = await Windows.Storage.StorageFolder.GetFolderFromPathAsync(Path.GetFullPath(Program.ResultDirectory));
        var file = await folder.CreateFileAsync(name, Windows.Storage.CreationCollisionOption.ReplaceExisting);
        using var stream = await file.OpenAsync(Windows.Storage.FileAccessMode.ReadWrite);
        var encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8, Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied, (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96,
            System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.ToArray(await bitmap.GetPixelsAsync()));
        await encoder.FlushAsync();
        Program.Log("PASS: " + name + " captured (" + bitmap.PixelWidth + "x" + bitmap.PixelHeight + ")");
    }

    private static bool HasBreakGlassWarning(DependencyObject root) => Descendants(root).OfType<TextBlock>()
        .Any(line => line.Text == "This account can't sign in with a password, so it can't act as break-glass.");

    /// <summary>The Users page family at the widths the owner reviews, drawn from synthetic data and written under the run's result directory.</summary>
    private static async Task ScreenshotsAsync(Window window, AdminUsersPage users, Server server, AdminLivePositionFixtureClock clock)
    {
        var original = window.AppWindow.Size;
        var body = (FrameworkElement)Field(users, "_body")!;
        server.Rich = true;
        // The page body has no background of its own (the shell draws it), and white text would vanish on a bare capture.
        var bodyBackground = (body as Panel)?.Background;
        if (body is Panel bodyPanel) bodyPanel.Background = (Brush)Application.Current.Resources["AppBackgroundBrush"];
        async Task Show(string? id, string tab)
        {
            var request = new AdminRouteRequest(AdminRoute.Users, new Dictionary<string, string> { ["tab"] = tab }) { Segments = id == null ? [] : [id] };
            await CallAsync(users, "LoadAsync", request);
            await SettledAsync(() => Ready(users));
            await Task.Delay(300);
        }
        // Official InitialAvatar: the profile's picture over its initial, and the initial alone when it cannot be opened.
        async Task ProfilePicturesAsync(string tab)
        {
            await SettledAsync(() => ProfilePictureProbe.Faces(body) is { Length: 2 } faces && faces.Count(ProfilePictureProbe.Opened) == 1);
            var faces = ProfilePictureProbe.Faces(body);
            Check(ProfilePictureProbe.Opened(faces[0]) && !ProfilePictureProbe.Opened(faces[1]) && new[] { "K", "G" }.All(initial => Descendants(body).OfType<TextBlock>().Any(text => text.Text == initial)),
                tab + " draws each profile's picture, with the initial where there is none or it fails");
        }
        async Task Shot(string name, int width, int height, double scale = 1)
        {
            Resize(window, width, height);
            await SettledAsync(() => Math.Abs((window.Content.XamlRoot?.Size.Width ?? 0) - width) < 2);
            await Task.Delay(500);
            if (scale != 1)
            {
                SiloPlayer.App.Services.GetRequiredService<AccessibilityService>().ApplySaved(users);
                users.UpdateLayout();
            }
            if (name == "users-list" || scale != 1)
            {
                var tableShown = Descendants(body).OfType<Button>().Any(button => AutomationProperties.GetAutomationId(button) == "UsersSort_username");
                var expectsTable = width >= 1280 * scale;
                Check(tableShown == expectsTable, name + "-" + width + (expectsTable ? " shows the table" : " shows the compact rows"));
                var filters = (Dictionary<string, Control>)Field(users, "_filters")!;
                var searchY = filters["users-search"].TransformToVisual(body).TransformPoint(new(0, 0)).Y;
                var groupY = filters["users-group"].TransformToVisual(body).TransformPoint(new(0, 0)).Y;
                Check(expectsTable ? Math.Abs(groupY - searchY) < 12 : groupY - searchY > 24,
                    name + "-" + width + " places search according to the list layout");
                Check(Descendants(body).OfType<TextBox>().Count(box => box.ActualWidth > 0) == 1 && !Descendants(body).OfType<Button>().Any(button => (button.Content as string ?? AutomationProperties.GetName(button)).Contains("exact identity", StringComparison.OrdinalIgnoreCase)),
                    name + "-" + width + " has one search box and no exact-identity box");
            }
            foreach (var scroller in Descendants(body).OfType<ScrollViewer>().Where(item => item.Content is Grid))
            {
                var table = (Grid)scroller.Content;
                Check(scroller.ExtentWidth <= scroller.ViewportWidth + 1, name + "-" + width + " table fits its card without sideways scrolling");
                Program.Log("NOTE: " + name + "-" + width + " table: scroller " + scroller.ActualWidth.ToString("0.#") + ", grid.Width " + table.Width.ToString("0.#") + ", extent " + scroller.ExtentWidth.ToString("0.#") + ", viewport " + scroller.ViewportWidth.ToString("0.#") +
                    ", columns " + string.Join(" ", table.ColumnDefinitions.Select(column => column.ActualWidth.ToString("0") + "/" + column.MinWidth.ToString("0"))));
            }
            await CaptureAsync(body, name + "-" + width + ".png");
        }
        try
        {
            await Show(null, "users");
            foreach (var width in new[] { 1440, 1280, 1279, 1100, 1024, 800, 560 }) await Shot("users-list", width, width == 1440 ? 900 : width == 1024 ? 768 : 900);
            var accessibility = SiloPlayer.App.Services.GetRequiredService<AccessibilityService>();
            Resize(window, 1440, 900);
            await SettledAsync(() => Math.Abs((window.Content.XamlRoot?.Size.Width ?? 0) - 1440) < 2);
            try
            {
                foreach (var (preference, scale, breakpoint) in new[] { ("large", 1.125, 1440), ("x-large", 1.25, 1600) })
                {
                    accessibility.Apply(preference, "default", false, users);
                    foreach (var width in new[] { 1440, 560, breakpoint - 8, breakpoint }.Distinct())
                    {
                        await Shot("users-list-" + preference, width, 900, scale);
                    }
                    Resize(window, 1440, 900);
                    await SettledAsync(() => Math.Abs((window.Content.XamlRoot?.Size.Width ?? 0) - 1440) < 2);
                }
            }
            finally { accessibility.Apply("default", "default", false, users); }
            // Both directories span wire pages. Searching and paging are entirely local once loaded.
            server.MoreUsers = server.MoreGroups = true;
            await Show(null, "users");
            Resize(window, 1440, 900); await SettledAsync(() => Math.Abs((window.Content.XamlRoot?.Size.Width ?? 0) - 1440) < 2); await Task.Delay(400);
            bool ListText(string value) => Descendants(body).OfType<TextBlock>().Any(text => text.Text == value);
            bool Listed(string id) => Descendants(body).OfType<Button>().Any(button => AutomationProperties.GetAutomationId(button) == "UsersOpen_" + id);
            TextBox Search() => (TextBox)((Dictionary<string, Control>)Field(users, "_filters")!)["users-search"];
            var groups = (ComboBox)((Dictionary<string, Control>)Field(users, "_filters")!)["users-group"];
            Check(FindButton(users, "Public signups on") != null, "the signup status links to Sign-in settings");
            Check(server.DirectoryContinuations == 1 && !Listed("8") && ListText("Showing 1-25 of 28"), "first display page counts the whole directory");
            Check(FindButton(users, "Delete Owner") == null && FindButton(users, "Delete Alice Johnson") != null, "row delete respects owner protection");
            await InvokeAsync(FindButton(users, "Next"));
            await SettledAsync(() => Listed("8"));
            Check(ListText("Showing 26-28 of 28"), "next opens the last display page without manual loading");
            Search().Text = "EXAMPLE.TEST";
            await SettledAsync(() => (string)Field(users, "_search")! == "EXAMPLE.TEST");
            groups.SelectedItem = groups.Items.OfType<ComboBoxItem>().Single(item => item.Content as string == "Books");
            await SettledAsync(() => Listed("8") && !Listed("3"));
            Check(FindButton(users, "Zed Remote") != null, "a later group filters a search with matches on both server pages");
            groups.SelectedIndex = 0;
            Search().Text = "zed.remote@exam";
            await SettledAsync(() => Listed("8") && !Listed("3"));
            Search().Text = " ZED.REMOTE@example.test ";
            await SettledAsync(() => (string)Field(users, "_search")! == " ZED.REMOTE@example.test ");
            Check(Listed("8") && !Listed("3"), "partial and pasted addresses find an account on the next server page");
            Search().Text = "nobody@example.test";
            await SettledAsync(() => !Listed("8") && ListText(AdminUsersText.T("web.admin.users.list.noMatches")));
            Search().Text = "alice";
            await SettledAsync(() => Listed("3"));
            await Task.Delay(500);
            Check(server.IdentityQueries.IsEmpty && server.DirectoryContinuations == 1, "typing sends no identity probes or repeated list reads");
            Search().Text = "";
            await SettledAsync(() => (string)Field(users, "_search")! == "");
            Search().Text = "zed.remote";
            await SettledAsync(() => Listed("8"));
            await InvokeAsync(FindButton(users, "Delete Zed Remote"));
            await SettledAsync(() => Field(users, "_dialog") is ContentDialog);
            var rowConfirm = (ContentDialog)Field(users, "_dialog")!;
            Check(rowConfirm.Title as string == "Delete Zed Remote?" && !rowConfirm.IsPrimaryButtonEnabled, "delete confirmation reads the selected account and requires its name");
            await ConfirmCloseAsync(users, rowConfirm);
            await InvokeAsync(FindButton(users, "Zed Remote"));
            await SettledAsync(() => Ready(users) && ((AdminRouteRequest)Field(users, "_location")!).Segment(0) == "8");
            Check(ListText("Zed Remote") && Descendants(body).OfType<TextBlock>().Any(text => text.Text.Contains("Books", StringComparison.Ordinal)), "later account opens with its own group");
            await InvokeAsync(FindButton(users, "Users"));
            await SettledAsync(() => Ready(users) && Listed("8"));
            Check(Search().Text == "zed.remote", "returning to the list preserves the search");
            Search().Text = "";
            await SettledAsync(() => (string)Field(users, "_search")! == "");

            // A list that is being read again stays on screen, and its links and pager work without waiting for the answer.
            async Task WhileListIsReadAsync(Func<Task> act)
            {
                int GroupReads() => server.Requests.Count(request => request.StartsWith("GET /api/v2/admin/access-groups?", StringComparison.Ordinal));
                var held = server.HoldGroups = new(TaskCreationOptions.RunContinuationsAsynchronously);
                var (groupReads, continuations) = (GroupReads(), server.DirectoryContinuations);
                var load = CallAsync(users, "LoadAsync", Field(users, "_location"));
                try
                {
                    var fresh = typeof(AdminUsersPage).GetMethod("IsFresh", BindingFlags.NonPublic | BindingFlags.Instance)!;
                    await SettledAsync(() => GroupReads() > groupReads && server.DirectoryContinuations > continuations &&
                        (bool)fresh.Invoke(users, ["users"])! && (long)Field(users, "_pendingRender")! == 0);
                    Check(!Ready(users), "the access groups answer is still pending");
                    await act();
                }
                finally { server.HoldGroups = null; held.TrySetResult(); await load; }
                await SettledAsync(() => Ready(users));
            }
            AdminRouteRequest Location() => (AdminRouteRequest)Field(users, "_location")!;
            async Task FilterAsync(string group, string text)
            {
                var filter = (ComboBox)((Dictionary<string, Control>)Field(users, "_filters")!)["users-group"];
                filter.SelectedItem = filter.Items.OfType<ComboBoxItem>().Single(item => item.Content as string == group);
                Search().Text = text;
                await SettledAsync(() => (string)Field(users, "_search")! == text);
            }
            var allGroups = AdminUsersText.T("web.admin.users.list.groupFilterAll");
            await FilterAsync("Books", "REMOTE@example");
            await SettledAsync(() => Listed("8") && !Listed("3"));
            await WhileListIsReadAsync(async () =>
            {
                Check((string)Field(users, "_groupFilter")! == "books" && (string)Field(users, "_search")! == "REMOTE@example" &&
                    Listed("8") && !Listed("3"), "the group and email filters hold while the list is read again");
                await InvokeAsync(FindButton(users, "Zed Remote"));
                await SettledAsync(() => Location().Segment(0) == "8");
            });
            Check(Location().Segment(0) == "8" && ListText("Zed Remote") &&
                Descendants(body).OfType<TextBlock>().Any(text => text.Text.Contains("Books", StringComparison.Ordinal)),
                "a filtered account from a later server page opens while the list is still being read");
            await InvokeAsync(FindButton(users, "Users"));
            await SettledAsync(() => Ready(users) && Listed("8") && !Listed("3"));
            Check(Search().Text == "REMOTE@example" && ((Dictionary<string, Control>)Field(users, "_filters")!)["users-group"] is ComboBox { SelectedItem: ComboBoxItem { Content: "Books" } },
                "returning from that account keeps both filters");
            await FilterAsync(allGroups, "target@example.test");
            await SettledAsync(() => Listed("2") && !Listed("8"));
            await WhileListIsReadAsync(async () =>
            {
                await InvokeAsync(FindButton(users, "Edit Target"));
                await SettledAsync(() => Location().Segment(0) == "2");
            });
            Check(Location().Segment(0) == "2" && Location().Get("tab") == "access", "the row's Edit link opens Access while the list is still being read");
            await InvokeAsync(FindButton(users, "Users"));
            await SettledAsync(() => Ready(users) && Listed("2"));
            await FilterAsync(allGroups, "");
            await SettledAsync(() => ListText("Showing 1-25 of 28"));
            await WhileListIsReadAsync(async () =>
            {
                await InvokeAsync(FindButton(users, "Next"));
                await SettledAsync(() => Listed("8") && ListText("Showing 26-28 of 28"));
            });
            Check((int)Field(users, "_displayPage")! == 1, "the page chosen during the read stays when the answer arrives");
            // The final render replaces the results host. Its template children
            // join the visual tree on the next layout pass, after Ready is true.
            await SettledAsync(() => Listed("8") && ListText("Showing 26-28 of 28"));
            Check((int)Field(users, "_displayPage")! == 1, "the refreshed table still displays the chosen page");
            await InvokeAsync(FindButton(users, "Previous"));
            await SettledAsync(() => ListText("Showing 1-25 of 28"));
            server.FailContinuation = true;
            await Show(null, "users");
            Check(FindButton(users, AdminUsersText.T("admin.native.users.reload")) != null && ListText("Showing 1-25 of 28"),
                "a failed continuation reports the failure and retains the previous whole directory");
            server.FailContinuation = false;
            await Show(null, "users");
            groups = (ComboBox)((Dictionary<string, Control>)Field(users, "_filters")!)["users-group"];
            groups.SelectedItem = groups.Items.OfType<ComboBoxItem>().Single(item => item.Content as string == "Books");
            await SettledAsync(() => Listed("8") && !Listed("3"));
            server.ReadFaultStatus = HttpStatusCode.Forbidden;
            server.ReadFaultPath = "/api/v2/admin/access-groups";
            await Show(null, "users");
            groups = (ComboBox)((Dictionary<string, Control>)Field(users, "_filters")!)["users-group"];
            Check(groups.Items.Count == 2 && groups.SelectedIndex == 0 && Listed("3") && ListText("Showing 1-25 of 28"),
                "a refused group read restores All and the unfiltered first page");
            server.ReadFaultPath = null;
            await Show(null, "users");
            groups = (ComboBox)((Dictionary<string, Control>)Field(users, "_filters")!)["users-group"];
            groups.SelectedItem = groups.Items.OfType<ComboBoxItem>().Single(item => item.Content as string == "Books");
            await SettledAsync(() => Listed("8") && !Listed("3"));
            server.MoreGroups = false;
            await Show(null, "users");
            groups = (ComboBox)((Dictionary<string, Control>)Field(users, "_filters")!)["users-group"];
            Check(groups.SelectedIndex == 0 && Listed("3") && ListText("Showing 1-25 of 28"),
                "removing the selected group restores All and the unfiltered first page");

            async Task<ContentDialog> PrepareRowDelete()
            {
                await InvokeAsync(FindButton(users, "Delete Zed Remote"));
                await SettledAsync(() => Field(users, "_dialog") is ContentDialog { IsLoaded: true });
                var confirm = (ContentDialog)Field(users, "_dialog")!;
                Descendants((DependencyObject)confirm.Content).OfType<TextBox>().Single(box => AutomationProperties.GetAutomationId(box) == "ConfirmTyped").Text = "Zed Remote";
                await SettledAsync(() => confirm.IsPrimaryButtonEnabled);
                return confirm;
            }
            Search().Text = "zed.remote";
            await SettledAsync(() => Listed("8"));
            var vanished = await PrepareRowDelete();
            var confirmationClosed = false;
            vanished.Closed += (_, _) => confirmationClosed = true;
            server.ReadFaultStatus = HttpStatusCode.NotFound;
            server.ReadFaultPath = "/api/v2/admin/users/8";
            await InvokeAsync(DialogButton(window, "PrimaryButton"));
            await SettledAsync(() => confirmationClosed && Field(users, "_dialog") == null && !Listed("8"));
            Check(server.RowDeletes == 0 && Field(users, "_notice") is TextBlock { Visibility: Visibility.Visible, Text.Length: > 0 },
                "a vanished target closes the confirmation with a visible notice and no delete");
            server.ReadFaultPath = null;
            Search().Text = "";
            await SettledAsync(() => Listed("3") && ListText("Showing 1-25 of 27"));

            // Lose the disable reply, then lose the account itself before the dialog's reload.
            var directoryWorkspace = (AdminUsersWorkspace)Field(users, "_workspace")!;
            Search().Text = "target@example.test";
            await SettledAsync(() => Listed("2"));
            await InvokeAsync(FindButton(users, "Delete Target"));
            await SettledAsync(() => DialogButton(window, "SecondaryButton") is { IsEnabled: true });
            server.LoseNextWriteResponse = true;
            await InvokeAsync(DialogButton(window, "SecondaryButton"));
            await SettledAsync(() => directoryWorkspace.OutcomeUnknown);
            server.ReadFaultPath = "/api/v2/admin/users/2";
            await CloseDialogAsync(users, "Lost row disable response");
            await SettledAsync(() => Ready(users) && !directoryWorkspace.NeedsReview);
            Check(!Listed("2") && server.AccountBodies.TryDequeue(out var disableBody) && disableBody["enabled"]?.GetValue<bool>() == false && server.AccountBodies.IsEmpty,
                "the missing account settles Disable instead without replaying it");
            server.ReadFaultPath = null;
            server.ReadFaultStatus = HttpStatusCode.Forbidden;
            server.Target["enabled"] = true;

            // A different account can be changed, whether or not the directory already reflects deletion.
            Search().Text = "zed.remote";
            server.LoseRowDeleteResponse = true;
            foreach (var stale in new[] { false, true })
            {
                server.StaleDirectory = stale;
                if (stale) { server.RemovedRow = false; await Show(null, "users"); }
                await SettledAsync(() => Listed("8"));
                var lostDelete = await PrepareRowDelete();
                await InvokeAsync(DialogButton(window, "PrimaryButton"));
                await SettledAsync(() => directoryWorkspace.OutcomeUnknown && !lostDelete.IsPrimaryButtonEnabled);
                await CloseDialogAsync(users, "Lost row delete response");
                await SettledAsync(() => Ready(users) && !directoryWorkspace.NeedsReview);
                var expected = stale ? 2 : 1;
                Check(!Listed("8") && server.RowDeletes == expected && server.MissingRowReads == expected && FindButton(users, "Add User") is { IsEnabled: true },
                    "list reload verifies the missing account without replaying delete or leaving writes blocked; stale directory: " + stale);
            }

            // A confirmed delete evicts the directory even though the old rows are still painted during review.
            server.LoseRowDeleteResponse = server.StaleDirectory = server.RemovedRow = false;
            await Show(null, "users");
            await SettledAsync(() => Listed("8"));
            await PrepareRowDelete();
            var missingBeforeDelete = server.MissingRowReads;
            var heldReview = server.HoldPostDeleteReview = new(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                await InvokeAsync(DialogButton(window, "PrimaryButton"));
                await SettledAsync(() => server.RemovedRow && Field(users, "_dialog") == null && (bool)Field(users, "_loading")!);
                await InvokeAsync(FindButton(users, "Zed Remote"));
                Check(Location().Segment(0) == null, "the deleted username cannot interrupt the list reload");
                await InvokeAsync(FindButton(users, "Edit Zed Remote"));
                Check(Location().Segment(0) == null && server.MissingRowReads == missingBeforeDelete,
                    "the deleted row's links cannot reopen the account while review is pending");
            }
            finally { server.HoldPostDeleteReview = null; heldReview.TrySetResult(); }
            await SettledAsync(() => Ready(users) && !Listed("8") && ListText(AdminUsersText.T("web.admin.users.list.noMatches")));
            Search().Text = "";
            await SettledAsync(() => (string)Field(users, "_search")! == "");
            server.RemovedRow = server.MoreUsers = server.MoreGroups = false;
            server.EmptyUsers = true; await Show(null, "users"); await Shot("users-list-empty", 1440, 900); server.EmptyUsers = false;
            server.FailUsers = true; await Show(null, "users"); await Shot("users-list-error", 1440, 900); server.FailUsers = false;
            await Show(null, "invitations"); await Shot("users-invitations", 1440, 900);
            Check(Descendants(body).OfType<TextBlock>().Any(text => text.Text == "Access group") && Descendants(body).OfType<TextBlock>().Any(text => text.Text == "Guests"), "the invitations table names each invitation's access group");
            await Shot("users-invitations", 1100, 900); await Shot("users-invitations", 560, 900);
            Check(Descendants(body).OfType<TextBlock>().Any(text => text.Text == "Guests"), "an invitation's card names its access group");

            bool InvitationTextShown(string value) => Descendants(body).OfType<TextBlock>().Any(text => text.Text == value);
            var defaultGroup = AdminUsersText.T("web.admin.settings.invitations.create.defaultGroup", ("name", "Family"));
            var moreGroups = AdminUsersText.T("admin.native.users.loadMoreGroups");
            server.MoreGroups = true;
            await Show(null, "invitations");
            Check(InvitationTextShown("Guests") && InvitationTextShown(defaultGroup) && FindButton(users, moreGroups) == null,
                "all group pages resolve explicit and default memberships without paging invitations");

            server.InvitationRows = """{"id":"inv5","email":"fresh@example.test","role":"user","status":"pending"},{"id":"inv6","email":"named@example.test","role":"user","status":"pending","access_group_id":"g2"}""";
            server.ReadFaultStatus = HttpStatusCode.ServiceUnavailable;
            server.ReadFaultPath = "/api/v2/admin/access-groups";
            await Show(null, "invitations");
            Check(InvitationTextShown("fresh@example.test") && !InvitationTextShown(defaultGroup) && !InvitationTextShown("Guests"),
                "a failed group refresh cannot label fresh invitations from the retained snapshot");
            server.ReadFaultPath = null;
            server.ReadFaultStatus = HttpStatusCode.Forbidden;
            await InvokeAsync(FindButton(users, AdminUsersText.T("admin.native.users.reload")));
            await SettledAsync(() => Ready(users) && InvitationTextShown("Guests") && InvitationTextShown(defaultGroup));
            Check(FindButton(users, moreGroups) == null, "retry reloads all access groups");
            server.MoreGroups = false;
            server.InvitationRows = null;
            await Show(null, "invite-codes"); await Shot("users-invite-codes", 1440, 900); await Shot("users-invite-codes", 560, 900);
            foreach (var tab in new[] { "overview", "profiles", "access", "sign-in", "activity", "downloads", "preferences" })
            {
                await Show("2", tab);
                if (tab is "overview" or "profiles") await ProfilePicturesAsync(tab);
                if (tab == "activity")
                    Check(Descendants((DependencyObject)window.Content).OfType<Border>().Count(badge => AutomationProperties.GetAutomationId(badge) == "TvOriginPill") == 1,
                        "the account's history marks the play started from a Live channel");
                await Shot("users-detail-" + tab, 1440, 900);
                await Shot("users-detail-" + tab, 1024, 768);
                if (tab is "overview" or "profiles" or "access" or "downloads" or "sign-in") await Shot("users-detail-" + tab, 560, 900);
            }
            await LiveStreamLimitsAsync(window, users, server, body, Show, (name, width, height) => Shot(name, width, height));
            await Show("2", "sign-in");
            var review = (AdminUserReview)Field(users, "_review")!;
            var viewerId = review.Viewer["id"]!.DeepClone();
            var viewerOwner = review.Viewer["is_owner"]!.DeepClone();
            var passwordLogin = review.User["password_login"]!.DeepClone();
            var originalRole = review.User["role"]!.DeepClone();
            var originalBreakGlass = review.User["break_glass"]!.DeepClone();
            try
            {
                review.Viewer["id"] = "2"; review.Viewer["is_owner"] = false; review.User["password_login"] = false;
                review.User["role"] = "admin"; review.User["break_glass"] = true;
                typeof(AdminUsersPage).GetMethod("RenderAt", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(users, null);
                foreach (var width in new[] { 1440, 560 })
                {
                    Resize(window, width, 900);
                    await SettledAsync(() => Math.Abs((window.Content.XamlRoot?.Size.Width ?? 0) - width) < 2);
                    await Task.Delay(500);
                    var card = Descendants(body).OfType<FrameworkElement>().First(element => AutomationProperties.GetAutomationId(element) == "UsersSignInPassword");
                    Check(Descendants(card).OfType<TextBlock>().Any(line => line.Text == "Ask the server owner to set a Silo password for your account."), "password card explains the owner-only restriction");
                    Check(HasBreakGlassWarning(card) && FindButton(card, "Configure break-glass") == null, "a non-owner admin sees the break-glass warning but cannot edit break-glass");
                    await CaptureAsync(card, $"users-signin-owner-only-{width}.png");
                }
            }
            finally
            {
                review.Viewer["id"] = viewerId; review.Viewer["is_owner"] = viewerOwner; review.User["password_login"] = passwordLogin;
                review.User["role"] = originalRole; review.User["break_glass"] = originalBreakGlass;
            }
            // Who sets the access group (official #5824): every state of the lines under the Access group value, wide and narrow.
            {
                const string text = "web.admin.users.detail.access.groupManagement.";
                var readerField = typeof(AdminUsersPage).GetField("_groupReader", BindingFlags.NonPublic | BindingFlags.Instance)!;
                string G(string key) => AdminUsersText.T(text + key, ("provider", "Acme SSO"), ("group", "Family"));
                var every = new[] { "managedByRule", "managedFallback", "mappingOff", "pinned", "sourceChanged", "pending", "pin", "unpin", "loadFailed", "retry", "failed" }.Select(G).ToArray();
                bool Has(string line) => Descendants(body).OfType<TextBlock>().Any(block => block.Text == line);
                Button Link(string line) => FindButton(body, line) ?? throw new InvalidOperationException("Missing link: " + line);
                async Task Group(string name, string? capability, Action<Server> state, params string[] keys)
                {
                    server.GroupCapability = capability; server.ResetGroup(); state(server);
                    readerField.SetValue(users, new AdminUsersGroupManagementReader());
                    await Show("2", "access");
                    var shown = keys.Select(G).ToArray();
                    foreach (var line in shown) Check(Has(line), name + " shows: " + line);
                    foreach (var line in every.Except(shown)) Check(!Has(line), name + " does not show: " + line);
                    Check(!Has(AdminUsersText.T("web.admin.users.detail.access.library.noGroup")), name + " keeps the account's group value");
                    await Shot("users-group-" + name, 1440, 900); await Shot("users-group-" + name, 560, 900);
                }
                const string ok = """{"state":"available","allowed":true,"env_declarations":true,"revision":"r1","group_mapping":true}""";
                await Group("rule", ok, _ => { }, "managedByRule", "pin");
                await Group("fallback", ok, s => s.GroupReason = "no_match", "managedFallback", "pin");
                await Group("pinned", ok, s => s.GroupPinned = true, "pinned", "unpin");
                await Group("mapping-off", ok, s => s.GroupManaged = false, "mappingOff", "pin");
                await Group("source-changed", ok, s => s.GroupReason = "source_changed", "sourceChanged", "pin");
                await Group("pending", ok, s => s.GroupPending = true, "managedByRule", "pending", "pin");
                await Group("no-provider", ok, s => s.GroupHasProvider = false);
                Check(server.GroupRequests.Count == 1, "an account with no mapped provider was read once");
                await Group("no-feature", """{"state":"available","allowed":true,"group_mapping":false}""", _ => { });
                Check(server.GroupRequests.IsEmpty, "a server without group_mapping is never asked about the account");
                await Group("older-server", "404", _ => { });
                Check(server.GroupRequests.IsEmpty, "an older server (no capability route) is never asked about the account");
                Check(!Descendants(body).OfType<TextBlock>().Any(block => block.Text.Contains("group rules", StringComparison.OrdinalIgnoreCase)) && ((TextBlock)Field(users, "_notice")!).Text.Length == 0,
                    "an older server shows no group line and no error");
                // A failed read says so and offers a retry; the retry reads again.
                await Group("failed-read", ok, s => s.FailGroupState = true, "loadFailed", "retry");
                server.FailGroupState = false;
                await InvokeAsync(Link(G("retry")));
                await SettledAsync(() => Has(G("managedByRule")));
                Check(!Has(G("loadFailed")) && !Has(G("retry")), "a successful retry replaces the error line");
                // A change is sent once, the link is off while it is in flight, and the page reads again.
                await Group("rule-before-change", ok, _ => { }, "managedByRule", "pin");
                server.GroupWriteArrived = new(TaskCreationOptions.RunContinuationsAsynchronously); server.HoldGroupWrite = new(TaskCreationOptions.RunContinuationsAsynchronously);
                var keep = Link(G("pin"));
                await InvokeAsync(keep);
                await SettledAsync(() => server.GroupWriteArrived.Task.IsCompleted);
                Check(!keep.IsEnabled, "the link is disabled while the change is in flight");
                server.HoldGroupWrite.SetResult();
                await SettledAsync(() => Has(G("pinned")) && Ready(users));
                Check(server.GroupWrites.Count == 1 && server.GroupWrites.Single() == "{\"pinned\":true}", "keeping the group sends {pinned:true} once");
                Check(Has(G("unpin")) && !Has(G("pin")), "after the change the link offers the other choice");
                // A refusal says why under the link, or says the official fallback.
                server.RefuseGroupWrite = "detail";
                await InvokeAsync(Link(G("unpin")));
                const string why = "The provider has not reported this account's groups yet.";
                await SettledAsync(() => Has(why) && Ready(users));
                Check(Has(G("pinned")) && server.GroupWrites.Count == 2, "a refused change leaves the group as it was and was sent once");
                await Shot("users-group-refused", 1440, 900); await Shot("users-group-refused", 560, 900);
                server.RefuseGroupWrite = "empty";
                await InvokeAsync(Link(G("unpin")));
                await SettledAsync(() => Has(G("failed")) && Ready(users));
                Check(!Has(why) && server.GroupWrites.Count == 3, "a refusal with no message says the official fallback, once");
                await Shot("users-group-refused-fallback", 1440, 900); await Shot("users-group-refused-fallback", 560, 900);
                server.GroupCapability = null; server.ResetGroup();
                readerField.SetValue(users, new AdminUsersGroupManagementReader());
            }
            // Normal user vs admin account Requests card and Edit limit dialog (official #5926).
            await Show("2", "access");
            var userRequestsCard = Descendants(body).OfType<FrameworkElement>().First(element => AutomationProperties.GetAutomationId(element) == "UsersAccessRequests");
            var userRequestsText = string.Join(" | ", Descendants(userRequestsCard).OfType<TextBlock>().Select(block => block.Text));
            Check(userRequestsText.Contains("10 per 7 days", StringComparison.Ordinal) && !userRequestsText.Contains("Unlimited", StringComparison.Ordinal),
                "a normal account's Requests card keeps the server limit");
            await Shot("users-access-user", 1440, 900); await Shot("users-access-user", 560, 900);
            await Show("5", "access");
            var adminRequestsCard = Descendants(body).OfType<FrameworkElement>().First(element => AutomationProperties.GetAutomationId(element) == "UsersAccessRequests");
            var adminRequestsText = string.Join(" | ", Descendants(adminRequestsCard).OfType<TextBlock>().Select(block => block.Text));
            Check(adminRequestsText.Contains("Unlimited · Server default", StringComparison.Ordinal) && !adminRequestsText.Contains("2 per 7 days", StringComparison.Ordinal) && !adminRequestsText.Contains("10 per 7 days", StringComparison.Ordinal),
                "an admin account's Requests card shows Unlimited whatever its stored or server limit says");
            await Shot("users-access-admin", 1440, 900); await Shot("users-access-admin", 560, 900);
            Resize(window, 1440, 900);
            await SettledAsync(() => Math.Abs((window.Content.XamlRoot?.Size.Width ?? 0) - 1440) < 2);
            await Task.Delay(600);
            await InvokeAsync(FindButton(users, "Edit limit"));
            await SettledAsync(() => Field(users, "_dialog") is ContentDialog);
            var adminQuotaDialog = (ContentDialog)Field(users, "_dialog")!;
            await Task.Delay(400);
            var adminQuotaIds = Descendants(adminQuotaDialog).OfType<FrameworkElement>().Select(AutomationProperties.GetAutomationId).Where(id => id.Length > 0).ToHashSet();
            Check(adminQuotaIds.Contains("RequestApproval") && !adminQuotaIds.Contains("RequestLimit") && !adminQuotaIds.Contains("RequestLimitMax") && !adminQuotaIds.Contains("RequestLimitWindow"),
                "editing an admin account's request terms keeps Approval and hides the limit field");
            await CapturePasswordDialogAsync(window, adminQuotaDialog, "rich-access-quota-admin");
            adminQuotaDialog.Hide();
            await SettledAsync(() => Field(users, "_dialog") == null && !(bool)Field(users, "_actionBusy")!);
            // The Access card forms over the rich account (a group, overrides, libraries), captured wide and narrow.
            await Show("2", "access");
            foreach (var (button, capture) in new[] { ("Edit Sign-in & role", "rich-access-signin"), ("Edit Library access", "rich-access-library"), ("Edit Playback & streaming", "rich-access-playback"),
                ("Edit Downloads", "rich-access-downloads"), ("Edit Requests", "rich-access-requests"), ("Edit limit", "rich-access-quota") })
            {
                Resize(window, 1440, 900);
                await SettledAsync(() => Math.Abs((window.Content.XamlRoot?.Size.Width ?? 0) - 1440) < 2);
                await Task.Delay(600);
                await InvokeAsync(FindButton(users, button));
                await SettledAsync(() => Field(users, "_dialog") is ContentDialog);
                var shown = (ContentDialog)Field(users, "_dialog")!;
                await Task.Delay(400);
                await CapturePasswordDialogAsync(window, shown, capture);
                shown.Hide();
                await SettledAsync(() => Field(users, "_dialog") == null && !(bool)Field(users, "_actionBusy")!);
            }
            // The Access card forms over the rich account (a group, overrides, libraries), captured wide and narrow.
            await Show("2", "access");
            foreach (var (button, capture) in new[] { ("Edit Sign-in & role", "rich-access-signin"), ("Edit Library access", "rich-access-library"), ("Edit Playback & streaming", "rich-access-playback"),
                ("Edit Downloads", "rich-access-downloads"), ("Edit Requests", "rich-access-requests"), ("Edit limit", "rich-access-quota") })
            {
                Resize(window, 1440, 900);
                await SettledAsync(() => Math.Abs((window.Content.XamlRoot?.Size.Width ?? 0) - 1440) < 2);
                await Task.Delay(600);
                await InvokeAsync(FindButton(users, button));
                await SettledAsync(() => Field(users, "_dialog") is ContentDialog);
                var shown = (ContentDialog)Field(users, "_dialog")!;
                await Task.Delay(400);
                await CapturePasswordDialogAsync(window, shown, capture);
                shown.Hide();
                await SettledAsync(() => Field(users, "_dialog") == null && !(bool)Field(users, "_actionBusy")!);
            }
            // The profile, invitation, invite-code and identity forms over the rich data, captured wide and narrow.
            async Task Capture(string button, string capture, Func<ContentDialog, Task>? prepare = null)
            {
                Resize(window, 1440, 900);
                await SettledAsync(() => Math.Abs((window.Content.XamlRoot?.Size.Width ?? 0) - 1440) < 2);
                await Task.Delay(600);
                await InvokeAsync(FindButton(users, button));
                await SettledAsync(() => Field(users, "_dialog") is ContentDialog);
                var shown = (ContentDialog)Field(users, "_dialog")!;
                await Task.Delay(900);
                if (prepare != null) await prepare(shown);
                await CapturePasswordDialogAsync(window, shown, capture);
                shown.Hide();
                await SettledAsync(() => Field(users, "_dialog") == null && !(bool)Field(users, "_actionBusy")!);
            }
            await Show("2", "profiles");
            await Capture("Add profile", "rich-profile-new");
            await Capture("Edit profile", "rich-profile-edit");
            await Capture("Change PIN", "rich-profile-pin");
            await Show("2", "sign-in");
            await Capture("Link external identity", "rich-identity");
            await Show("2", "preferences");
            await Capture("Edit · synthetic.setting", "rich-setting-edit");
            await Capture("Choose a new device/library/series level", "rich-level");
            await Show(null, "invitations");
            await Capture("Create invitation", "rich-invitation");
            await Show(null, "invite-codes");
            await Capture("Create invite code", "rich-code-create");
            await Capture("Edit", "rich-code-edit");
            await Capture("Top up invite code BETA2026", "rich-code-topup");
            await Capture("Delete invite code BETA2026", "rich-confirm-delete-code");
            await Show(null, "invitations");
            await Capture("Replace with a new link", "rich-confirm-replace-link");
            await Capture("Email a new link", "rich-confirm-email-link");
            await Capture("Revoke this link", "rich-confirm-revoke");
            server.LongSessionLabel = true;
            foreach (var width in new[] { 1440, 560 })
            {
                Resize(window, width, 900);
                await SettledAsync(() => Math.Abs((window.Content.XamlRoot?.Size.Width ?? 0) - width) < 2);
                await Show("2", "sign-in");
                var sessions = Descendants(body).OfType<Border>().Single(card =>
                    Microsoft.UI.Xaml.Automation.AutomationProperties.GetAutomationId(card) == "UsersSignInSessions");
                var sessionButton = Descendants(sessions).OfType<Button>().Single(button =>
                    button.Content is TextBlock label && label.Text.Contains("downstairs living room"));
                var sessionLabel = (TextBlock)sessionButton.Content;
                sessionLabel.FontSize = 28;
                foreach (var line in Descendants(sessions).OfType<TextBlock>().Where(line => line.Text.Contains("IP address at sign-in")))
                    line.FontSize = 24;
                sessions.StartBringIntoView(new BringIntoViewOptions
                {
                    AnimationDesired = false,
                    VerticalAlignmentRatio = width == 560 ? 0 : double.NaN
                });
                await Task.Delay(250);
                window.Content.UpdateLayout();
                var offset = sessionButton.TransformToVisual(sessions).TransformPoint(new(0, 0));
                Check(double.IsNaN(sessionButton.Height) && sessionLabel.TextWrapping == TextWrapping.Wrap &&
                      offset.X >= 0 && offset.Y >= 0 && offset.X + sessionButton.ActualWidth <= sessions.ActualWidth + 1 &&
                      offset.Y + sessionButton.ActualHeight <= sessions.ActualHeight + 1,
                      "Enlarged admin sign out action fits its session card");
                if (width == 560) Check(sessionLabel.ActualHeight > 36, "A long enlarged sign out label wraps on a narrow card");
                await CaptureAsync((FrameworkElement)window.Content, $"sess-admin-{width}-large.png");
            }
            server.LongSessionLabel = false;
            await VerifyWatchingNowAsync(window, users, server, clock, Show);
            await Show("2", "overview"); await Shot("users-detail-overview", 800, 700);
            Check(Descendants(body).OfType<TextBlock>().Any(text => text.Text.StartsWith("Family group", StringComparison.Ordinal)), "Overview names the account's access group as the source of its limits");

            // Right-to-left page (official #5704, #5706): an address reads left to right and sits on the start (right) side; a played title keeps its
            // own direction and its episode code follows it in the page's direction.
            body.FlowDirection = FlowDirection.RightToLeft;
            try
            {
                foreach (var width in new[] { 1440, 560 })
                {
                    Resize(window, width, 900);
                    await SettledAsync(() => Math.Abs((window.Content.XamlRoot?.Size.Width ?? 0) - width) < 2);
                    await Show("2", "overview");
                    window.Content.UpdateLayout();
                    var lines = Descendants(body).OfType<Panel>().Where(panel => panel.GetType().Name == "AdminPriorityLine").ToArray();
                    Check(lines.Length > 0, $"rtl-{width}: a played series row lays its title and episode code out as a priority line");
                    foreach (var line in lines)
                    {
                        var title = (TextBlock)line.Children[0]; var code = (TextBlock)line.Children[1];
                        double LeftEdge(FrameworkElement element) { var map = element.TransformToVisual(null); return Math.Min(map.TransformPoint(new(0, 0)).X, map.TransformPoint(new(element.ActualWidth, 0)).X); } // physical, whichever way the element maps its own x
                        var titleX = LeftEdge(title); var codeX = LeftEdge(code);
                        Check(title.TextReadingOrder == TextReadingOrder.DetectFromContent && code.TextReadingOrder == TextReadingOrder.UseFlowDirection,
                            $"rtl-{width}: the title takes its own direction and the episode code the page's");
                        Check(titleX > codeX, $"rtl-{width}: the title is at the start (right) and its episode code follows it to the left ({titleX:0} > {codeX:0})");
                        Check(code.ActualWidth >= code.DesiredSize.Width - 1, $"rtl-{width}: the episode code is not cut");
                    }
                    await CaptureAsync(body, $"users-rtl-overview-{width}.png");
                    await Show("2", "activity");
                    window.Content.UpdateLayout();
                    var ips = Descendants(body).OfType<TextBlock>().Where(text => text.Text is "192.168.1.20" or "203.0.113.77").ToArray();
                    Check(ips.Length == 2 && ips.All(text => text.FlowDirection == FlowDirection.LeftToRight), $"rtl-{width}: each client address in the IP addresses card reads left to right");
                    foreach (var ip in ips)
                    {
                        DependencyObject? parent = VisualTreeHelper.GetParent(ip);
                        while (parent != null && !(parent is Border { ActualWidth: > 300 })) parent = VisualTreeHelper.GetParent(parent);
                        var card = (FrameworkElement)parent!;
                        // Physical right edges: a right-to-left element maps its own x from the right, so take the larger of the two mapped sides.
                        double RightEdge(FrameworkElement element) { var map = element.TransformToVisual(null); return Math.Max(map.TransformPoint(new(0, 0)).X, map.TransformPoint(new(element.ActualWidth, 0)).X); }
                        var right = RightEdge(ip);
                        var edge = RightEdge(card);
                        Check(edge - right < 40, $"rtl-{width}: the address {ip.Text} sits on the start (right) side of its row ({edge - right:0} from the edge)");
                    }
                    await CaptureAsync(body, $"users-rtl-activity-{width}.png");
                }
            }
            finally { body.FlowDirection = FlowDirection.LeftToRight; }
        }
        finally
        {
            server.Rich = false;
            if (body is Panel restore) restore.Background = bodyBackground;
            window.AppWindow.Resize(original);
            await Task.Delay(300);
        }
    }

    private static Task CallAsync(AdminUsersPage page, string method, params object?[] args) =>
        (Task)typeof(AdminUsersPage).GetMethod(method, BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(page, args)!;

    private static async Task VerifyWatchingNowAsync(Window window, AdminUsersPage users, Server server, AdminLivePositionFixtureClock clock,
        Func<string?, string, Task> show)
    {
        var observedAt = clock.Now.AddSeconds(-10).ToString("O");
        string Row(string id, string title, int position, int duration, bool paused, bool observed)
        {
            var time = observed ? $",\"position_updated_at\":\"{observedAt}\"" : "";
            return $$"""{"session_id":"{{id}}","profile_id":"p2","profile_name":"Primary","media_title":"{{title}}","client_label":"Silo for Windows","effective_play_method":"direct","position_seconds":{{position}},"file_duration":{{duration}},"is_paused":{{(paused ? "true" : "false")}}{{time}} }""";
        }
        server.LivePositionRows = string.Join(",", Row("live", "Live feature", 109, 240, false, true),
            Row("paused", "Paused feature", 180, 600, true, true), Row("legacy", "Older server feature", 240, 600, false, false),
            Row("short", "Short feature", 295, 300, false, true));
        try
        {
            await show("2", "overview");
            FrameworkElement? Card() => Descendants(users).OfType<FrameworkElement>().FirstOrDefault(element =>
                AutomationProperties.GetAutomationId(element) == "UsersWatchingNow");
            await SettledAsync(() => Card()?.IsLoaded == true && AdminLivePositionFixtureClock.IsRunning(users));
            var card = Card() ?? throw new InvalidOperationException("Watching now card did not load");
            TextBlock? Label(string text) => Descendants(card).OfType<TextBlock>().FirstOrDefault(block => block.Text == text);
            var label = Label("1 of 4 min");
            var bars = Descendants(card).OfType<Grid>().Where(grid => grid.Height == 4 && grid.Width == 208).ToArray();
            double Fill(int index) => index < bars.Length && bars[index].Children.LastOrDefault() is Border fill ? fill.Width : -1;
            static double ExpectedFill(int seconds, int duration) => Math.Round(208d * seconds / duration);
            Check(label != null && Fill(0) == ExpectedFill(119, 240) && Label("3 of 10 min") != null &&
                Label("4 of 10 min") != null && Label("5 of 5 min") != null && Fill(3) == 208,
                "Watching now shows the estimate, paused and legacy positions, and the duration cap");
            var reads = server.LivePositionReads;
            clock.Now = clock.Now.AddSeconds(1);
            AdminLivePositionFixtureClock.Tick(users);
            Check(label != null && ReferenceEquals(label, Label("2 of 4 min")) && Fill(0) == ExpectedFill(120, 240),
                "Watching now updates the mounted label and bar on a tick");
            clock.Now = clock.Now.AddMinutes(5);
            AdminLivePositionFixtureClock.Tick(users);
            Check(ReferenceEquals(card, Card()) && server.LivePositionReads == reads && Fill(0) == ExpectedFill(169, 240) &&
                Fill(1) == ExpectedFill(180, 600) && Fill(2) == ExpectedFill(240, 600) && Fill(3) == 208,
                "Watching now caps the estimate at 60 seconds without a read or card rebuild and keeps the other bars fixed");

            foreach (var width in new[] { 1440, 560 })
            {
                Resize(window, width, 900);
                await SettledAsync(() => Math.Abs((window.Content.XamlRoot?.Size.Width ?? 0) - width) < 2 && Card()?.ActualWidth > 0);
                await Task.Delay(250);
                var capture = Card() ?? throw new InvalidOperationException("Watching now card did not survive resize");
                await CaptureAsync(capture, $"users-watching-now-live-position-{width}.png");
            }

            await show("2", "profiles");
            Check(!AdminLivePositionFixtureClock.IsRunning(users), "leaving the Users overview stops its position clock");
        }
        finally
        {
            server.LivePositionRows = null;
            clock.Now = AdminLivePositionFixtureClock.Start;
        }
    }

    private static async Task CreateSaveRefusalChecksAsync(Window window, AdminUsersPage page, Server server)
    {
        foreach (var path in new[] { "/api/v2/admin/users/capabilities", "/api/v2/admin/users/1" })
        {
            Check(FindButton(page, "Target") != null, "Users is populated before the Create user save refusal");
            await InvokeAsync(FindButton(page, "Add User"));
            await SettledAsync(() => Field(page, "_dialog") is ContentDialog);
            var dialog = (ContentDialog)Field(page, "_dialog")!;
            var form = (DependencyObject)dialog.Content;
            T Input<T>(string id) where T : FrameworkElement => Descendants(form).OfType<T>().Single(input => AutomationProperties.GetAutomationId(input) == id);
            Input<TextBox>("CreateUserUsername").Text = "fixture-refused";
            Input<TextBox>("CreateUserEmail").Text = "fixture-refused@example.test";
            Input<PasswordBox>("CreateUserPassword").Password = "Synthetic-Fixture-Password-1!";
            var closed = false;
            dialog.Closed += (_, _) => closed = true;
            var writes = server.Requests.Count(request => request == "POST /api/v2/admin/users");
            server.ReadFaultStatus = HttpStatusCode.Forbidden;
            server.ReadFaultPath = path;
            try
            {
                await InvokeAsync(DialogButton(window, "PrimaryButton"));
                await SettledAsync(() => closed && Field(page, "_dialog") == null);
                Check(!dialog.IsPrimaryButtonEnabled && Field(page, "_review") == null &&
                    ((System.Collections.IDictionary)Field(page, "_rows")!).Count == 0 && FindButton(page, "Target") == null && FindButton(page, "Add User") == null,
                    "Create user preflight refusal closes and disables Save, and evicts the cached list: " + path);
                Check(server.Requests.Count(request => request == "POST /api/v2/admin/users") == writes, "a refused preflight never sends the account create");
            }
            finally { server.ReadFaultPath = null; }
            await InvokeAsync(FindButton(page, "Reload Users"));
            await SettledAsync(() => Ready(page));
        }
    }

    private static async Task ResetSaveRefusalChecksAsync(Window window, AdminUsersPage page, Server server)
    {
        const string path = "/api/v2/admin/users/2";
        // Refuse either the dialog's fresh account read or the write's own preflight read.
        foreach (var skip in new[] { 0, 1 })
        {
            await InvokeAsync(FindButton(page, "Set password"));
            await SettledAsync(() => Field(page, "_dialog") is ContentDialog);
            var dialog = (ContentDialog)Field(page, "_dialog")!;
            Descendants((DependencyObject)dialog.Content).OfType<PasswordBox>().Single().Password = "Synthetic-Fixture-Password-1!";
            await SettledAsync(() => dialog.IsPrimaryButtonEnabled);
            var closed = false;
            dialog.Closed += (_, _) => closed = true;
            var reads = server.Requests.Count(request => request == "GET " + path);
            var writes = server.Writes;
            server.ReadFaultStatus = HttpStatusCode.Forbidden;
            server.ReadFaultSkip = skip;
            server.ReadFaultPath = path;
            try
            {
                await InvokeAsync(DialogButton(window, "PrimaryButton"));
                await SettledAsync(() => closed && Field(page, "_dialog") == null);
                Check(!dialog.IsPrimaryButtonEnabled && Field(page, "_review") == null && FindButton(page, "Set password") == null &&
                    ((System.Collections.IDictionary)Field(page, "_rows")!).Count == 0,
                    "Reset password closes, disables submission and clears cached Users data after a refused read, skip=" + skip);
                Check(server.Requests.Count(request => request == "GET " + path) == reads + skip + 1 && server.Writes == writes,
                    "Reset password does not send a mutation or retry after a refused read, skip=" + skip);
            }
            finally { server.ReadFaultPath = null; server.ReadFaultSkip = 0; }
            await InvokeAsync(FindButton(page, "Reload Users"));
            await SettledAsync(() => Ready(page) && !(bool)Field(page, "_actionBusy")!);
        }
    }

    private static async Task ResetReceiptScopeChecksAsync(Window window, AdminUsersPage page, AdminShellPage shell, Server server)
    {
        var workspace = (AdminUsersWorkspace)Field(page, "_workspace")!;
        RadioButton Option(ContentDialog dialog, string method) => Descendants((DependencyObject)dialog.Content).OfType<RadioButton>()
            .Single(radio => AutomationProperties.GetAutomationId(radio) == "PasswordResetOption_" + method);

        server.LoseNextResetResponse = true;
        await InvokeAsync(FindButton(page, "Email password reset"));
        await SettledAsync(() => Field(page, "_dialog") is ContentDialog);
        var reset = (ContentDialog)Field(page, "_dialog")!;
        await InvokeAsync(DialogButton(window, "PrimaryButton"));
        await SettledAsync(() => workspace.ReceiptReview("2", AdminUsersOperation.ResetLink) != null &&
            Descendants((DependencyObject)reset.Content).OfType<TextBlock>().Any(text => text.Text.Contains("Verify the previous password reset separately", StringComparison.Ordinal)));
        Check(!reset.IsPrimaryButtonEnabled && !Option(reset, "email").IsEnabled && !Option(reset, "link").IsEnabled && Option(reset, "password").IsEnabled,
            "a lost email reset blocks both ways to issue a link for that account but not a temporary password");
        Option(reset, "password").IsChecked = true;
        Descendants((DependencyObject)reset.Content).OfType<PasswordBox>().Single().Password = "Synthetic-Fixture-Password-1!";
        await SettledAsync(() => reset.IsPrimaryButtonEnabled);
        Check(server.ResetBodies.TryDequeue(out _) && server.ResetBodies.IsEmpty, "the lost reset was sent once and was not replayed");
        await CloseDialogAsync(page, "Password reset receipt review");

        server.ShowSecondUser = true;
        try
        {
            await InvokeAsync(FindButton(page, "Users"));
            await SettledAsync(() => Ready(page) && shell.CurrentRequest.Segment(0) == null);
            await CallAsync(page, "LoadAsync", shell.CurrentRequest);
            await InvokeAsync(FindButton(page, "Add User"));
            await CloseDialogAsync(page, "Create user while an account reset receipt is pending");

            await InvokeAsync(FindButton(page, "Other fixture user"));
            await SettledAsync(() => Ready(page) && shell.CurrentRequest.Segment(0) == "3");
            await InvokeAsync(FindButton(page, "Password reset link"));
            await SettledAsync(() => Field(page, "_dialog") is ContentDialog);
            var other = (ContentDialog)Field(page, "_dialog")!;
            Check(other.IsPrimaryButtonEnabled && Option(other, "email").IsEnabled && Option(other, "link").IsEnabled,
                "another account can use either reset-link method while the first account needs verification");
            await CloseDialogAsync(page, "Reset password for another account");

            await InvokeAsync(FindButton(page, "Users"));
            await SettledAsync(() => Ready(page) && shell.CurrentRequest.Segment(0) == null);
            await InvokeAsync(FindButton(page, server.Target.Text("username")));
            await SettledAsync(() => Ready(page) && shell.CurrentRequest.Segment(0) == "2");
            await InvokeAsync(FindButton(page, "I verified the outcome separately…"));
            await SettledAsync(() => Field(page, "_dialog") is ContentDialog);
            await InvokeAsync(DialogButton(window, "PrimaryButton"));
            await SettledAsync(() => !workspace.NeedsReview && Field(page, "_dialog") == null && !(bool)Field(page, "_actionBusy")!);
        }
        finally { server.ShowSecondUser = false; }
    }

    private static async Task DelayedListDraftCheckAsync(AdminUsersPage page, AdminShellPage shell, Server server)
    {
        var held = server.HoldGroups = new(TaskCreationOptions.RunContinuationsAsynchronously);
        server.TallUsers = true;
        var groupReads = server.Requests.Count(request => request.StartsWith("GET /api/v2/admin/access-groups?", StringComparison.Ordinal));
        var load = CallAsync(page, "LoadAsync", shell.CurrentRequest);
        TextBox Filter() => (TextBox)((System.Collections.IDictionary)Field(page, "_filters")!)["users-search"]!;
        var hadFocus = false;
        try
        {
            await SettledAsync(() => server.Requests.Count(request => request.StartsWith("GET /api/v2/admin/access-groups?", StringComparison.Ordinal)) > groupReads &&
                FindButton(page, "Fixture user 00") != null);
            Check(!Ready(page), "Users rows render before the independent groups request completes");
            var input = Filter();
            hadFocus = input.Focus(FocusState.Keyboard);
            input.Text = "Fixture user";
            input.Select(2, 4);
            // The box reports its text on a later turn; the groups answer must not arrive before the page has it.
            await SettledAsync(() => (string)Field(page, "_search")! == "Fixture user");
        }
        finally
        {
            server.HoldGroups = null;
            server.TallUsers = false;
            held.TrySetResult();
            await load;
        }
        var replacement = Filter();
        Check(replacement.Text == "Fixture user" && shell.CurrentRequest.Get("identity") == null && FindButton(page, "Target") == null,
            "groups completion preserves the local search without changing the route");
        Check(!hadFocus || replacement.FocusState == FocusState.Keyboard && replacement.SelectionStart == 2 && replacement.SelectionLength == 4,
            "groups completion preserves the search field's keyboard focus and selection");
        replacement.Text = "";
        await SettledAsync(() => FindButton(page, "Target") != null);
    }

    private static async Task InviteCodeReadChecksAsync(Window window, AdminUsersPage page, AdminShellPage shell, Server server)
    {
        const string codes = "/api/v2/admin/invite-codes";
        const string capabilities = codes + "/capabilities";
        const string reload = "Reload / review current server state";
        await InvokeAsync(FindButton(page, "Invite Codes"));
        await SettledAsync(() => Ready(page) && shell.CurrentRequest.Get("tab") == "invite-codes");
        var workspace = (AdminUsersWorkspace)Field(page, "_workspace")!;
        var epoch = workspace.EpochOf(workspace.Generation);
        bool HasText(string value)
        {
            page.UpdateLayout();
            return Descendants(page).OfType<TextBlock>().Any(text => text.Text == value);
        }
        bool HasCode() => HasText(Server.FixtureCode) && FindButton(page, "Copy code") != null;
        int CollectionReads() => server.Requests.Count(read => read.Split('?')[0] == "GET " + codes);
        async Task Refresh() => await CallAsync(page, "LoadAsync", shell.CurrentRequest);
        try
        {
            foreach (var (path, status) in new[] { (codes, HttpStatusCode.ServiceUnavailable), (capabilities, HttpStatusCode.Forbidden), (codes, HttpStatusCode.Forbidden) })
            {
                server.ReadFaultPath = null;
                await Refresh();
                Check(HasCode(), "allowed invite-code read shows the code and Copy action");
                var collectionReads = CollectionReads();
                server.ReadFaultStatus = status;
                server.ReadFaultPath = path;
                await Refresh();
                var retained = status == HttpStatusCode.ServiceUnavailable;
                Check(epoch != null && workspace.EpochOf(workspace.Generation) == epoch, "invite-code refresh keeps the desktop authority epoch");
                Check(CollectionReads() == collectionReads + (path == codes ? 1 : 0), "capability refusal skips the collection read; collection failure reaches it");
                var rows = (System.Collections.IDictionary)Field(page, "_rows")!;
                Check(rows.Contains("codes") == retained && HasText(Server.FixtureCode) == retained && (FindButton(page, "Copy code") != null) == retained,
                    "only a retryable invite-code refresh failure retains the prior code, snapshot, and Copy action");
            }

            server.ReadFaultPath = null;
            await Refresh();
            server.ReadFaultPath = capabilities;
            await InvokeAsync(FindButton(page, "Create invite code"));
            await SettledAsync(() => !HasText(Server.FixtureCode));
            Check(FindButton(page, "Copy code") == null && Field(page, "_dialog") == null, "editor capability refusal removes protected codes before showing a draft");

            server.ReadFaultPath = null;
            await Refresh();
            var confirmation = CallAsync(page, "DeleteCodeAsync", new JsonObject { ["id"] = "code1", ["code"] = Server.FixtureCode });
            await SettledAsync(() => Field(page, "_dialog") is ContentDialog && DialogButton(window, "PrimaryButton") != null);
            var writes = server.Writes;
            server.ReadFaultPath = codes;
            await InvokeAsync(DialogButton(window, "PrimaryButton"));
            await confirmation;
            Check(!HasText(Server.FixtureCode) && FindButton(page, "Copy code") == null && server.Writes == writes,
                "collection refusal during mutation baseline validation evicts the codes and prevents a write");

            server.ReadFaultPath = null;
            server.SecondCode = "FIXTURE-OLD-PAGE-TWO";
            await Refresh();
            await CallAsync(page, "MoreAsync", "codes");
            Check(HasText("FIXTURE-OLD-PAGE-TWO"), "retained invite codes include page two");
            server.SecondCode = "FIXTURE-NEW-PAGE-TWO";
            await Refresh();
            Check(!HasText("FIXTURE-OLD-PAGE-TWO"), "reload replaces an old page chain even when page one is unchanged");
            await CallAsync(page, "MoreAsync", "codes");
            Check(HasText("FIXTURE-NEW-PAGE-TWO"), "reload restores a continuation that can fetch the changed second page");

            server.SecondCode = null;
            server.LoseCodeWrite = true;
            await Refresh();
            await InvokeAsync(FindButton(page, "Create invite code"));
            await SettledAsync(() => Field(page, "_dialog") is ContentDialog);
            var codeDialog = (ContentDialog)Field(page, "_dialog")!;
            Descendants((DependencyObject)codeDialog.Content).OfType<TextBox>().Single(box => AutomationProperties.GetAutomationId(box) == "InviteCode").Text = "FIXTURE2";
            await InvokeAsync(DialogButton(window, "PrimaryButton"));
            await SettledAsync(() => workspace.OutcomeUnknown && !codeDialog.IsPrimaryButtonEnabled && codeDialog.PrimaryButtonText == "Create");
            // An automatic readback on close is incomplete, so it cannot clear the pending review.
            server.SecondCode = "FIXTURE-PENDING-PAGE-TWO";
            await CloseDialogAsync(page, "Invite-code reconciliation");
            await SettledAsync(() => Ready(page));
            Check(FindButton(page, reload) is { IsEnabled: true }, "the affected list offers explicit reconciliation without a prior load error");
            await InvokeAsync(FindButton(page, "Invitations"));
            await SettledAsync(() => Ready(page) && shell.CurrentRequest.Get("tab") == "invitations");
            await Refresh();
            Check(workspace.OutcomeUnknown, "reloading another list does not reconcile an unknown invite-code write");
            await InvokeAsync(FindButton(page, "Invite Codes"));
            await SettledAsync(() => Ready(page) && shell.CurrentRequest.Get("tab") == "invite-codes");
            server.ReadFaultStatus = HttpStatusCode.ServiceUnavailable;
            server.ReadFaultPath = codes;
            await InvokeAsync(FindButton(page, reload));
            await SettledAsync(() => Ready(page));
            Check(workspace.OutcomeUnknown && FindButton(page, "Create invite code") is { IsEnabled: false } && FindButton(page, reload) != null,
                "a failed reconciliation keeps list mutations blocked and leaves a retry available");
            server.ReadFaultPath = null;
            server.SecondCode = null;
            await InvokeAsync(FindButton(page, reload));
            await SettledAsync(() => Ready(page) && !workspace.NeedsReview);
            Check(server.CodeWrites == 1 && HasText(server.AppliedCode!) && FindButton(page, "Create invite code") is { IsEnabled: true },
                "successful list reconciliation unlocks only a separate explicit action and does not replay the write");
        }
        finally { server.ReadFaultPath = null; server.SecondCode = null; server.LoseCodeWrite = false; server.AppliedCode = null; }
        await InvokeAsync(FindButton(page, "Users"));
        await SettledAsync(() => Ready(page) && shell.CurrentRequest.Get("tab") == "users");
    }

    private static async Task AccountReviewRefusalChecksAsync(AdminUsersPage page, AdminShellPage shell, Server server)
    {
        var workspace = (AdminUsersWorkspace)Field(page, "_workspace")!;
        var epoch = workspace.EpochOf(workspace.Generation);
        server.ReadFaultStatus = HttpStatusCode.Forbidden;
        server.ReadFaultPath = "/api/v2/admin/users/2";
        try
        {
            await InvokeAsync(FindButton(page, "View as user"));
            await SettledAsync(() => Field(page, "_review") == null);
            Check(epoch != null && workspace.EpochOf(workspace.Generation) == epoch && FindButton(page, "View as user") == null && Field(page, "_dialog") == null,
                "a refused editor account review removes cached account actions under the same authority");
            server.ReadFaultPath = null;
            await InvokeAsync(FindButton(page, "Reload Users"));
            await SettledAsync(() => Ready(page));
            server.ReadFaultPath = "/api/v2/admin/users/2";
            await CallAsync(page, "LoadAsync", shell.CurrentRequest);
            Check(Field(page, "_review") == null && ((System.Collections.IDictionary)Field(page, "_rows")!).Count == 0 && FindButton(page, "View as user") == null,
                "a refused page account review also removes the cached review and dependent rows");
        }
        finally { server.ReadFaultPath = null; }
        await InvokeAsync(FindButton(page, "Reload Users"));
        await SettledAsync(() => Ready(page));

        var policy = server.Target["effective_policy"]!.AsObject();
        var permissions = policy["permissions"]!.DeepClone();
        try
        {
            policy["permissions"] = new JsonArray(JsonValue.Create(42));
            await CallAsync(page, "LoadAsync", shell.CurrentRequest);
            Check(Field(page, "_review") == null && FindButton(page, "Reload Users") != null, "a malformed review is not published and leaves a recovery action");
        }
        finally { policy["permissions"] = permissions; }
        await InvokeAsync(FindButton(page, "Reload Users"));
        await SettledAsync(() => Ready(page));
        Check(FindButton(page, "View as user") != null, "Reload reads the corrected account after rejecting malformed data");
    }

    private static async Task FormSaveRefusalChecksAsync(Window window, AdminUsersPage page, AdminShellPage shell, Server server)
    {
        const string accountPath = "/api/v2/admin/users/2";
        var workspace = (AdminUsersWorkspace)Field(page, "_workspace")!;
        var access = new AdminRouteRequest(AdminRoute.Users, new Dictionary<string, string> { ["tab"] = "access" }) { Segments = ["2"] };
        var list = new AdminRouteRequest(AdminRoute.Users);
        foreach (var (route, action) in new[] { (access, "Edit Sign-in & role"), (list, "Add User"), (access, "Set password") })
        {
            await CallAsync(page, "LoadAsync", route);
            await InvokeAsync(FindButton(page, action));
            await SettledAsync(() => Field(page, "_dialog") is ContentDialog);
            var dialog = (ContentDialog)Field(page, "_dialog")!;
            T Input<T>(string id) where T : FrameworkElement => Descendants((DependencyObject)dialog.Content).OfType<T>().Single(input => AutomationProperties.GetAutomationId(input) == id);
            if (action == "Edit Sign-in & role")
                Descendants((DependencyObject)dialog.Content).OfType<TextBox>().Single(box => box.Text == server.Target.Text("username")).Text = "Refused Rename";
            else if (action == "Add User")
            {
                Input<TextBox>("CreateUserUsername").Text = "refused-user";
                Input<TextBox>("CreateUserEmail").Text = "refused-user@example.test";
                Input<PasswordBox>("CreateUserPassword").Password = "Synthetic-Fixture-Password-1!";
            }
            else Input<PasswordBox>("PasswordResetPassword").Password = "Synthetic-Fixture-Password-1!";
            var epoch = workspace.EpochOf(workspace.Generation);
            var writes = server.Writes + server.CreatedBodies.Count;
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            dialog.Closed += (_, _) => closed.TrySetResult();
            try
            {
                server.UsersCapabilityUnavailable = action == "Add User";
                server.ReadFaultPath = action == "Add User" ? null : accountPath;
                await SettledAsync(() => dialog.IsPrimaryButtonEnabled);
                await InvokeAsync(DialogButton(window, "PrimaryButton"));
                await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Check(Field(page, "_review") == null && Field(page, "_dialog") == null && FindButton(page, action) == null && FindButton(page, "Reload Users") != null,
                    action + " closes and removes the protected snapshot after a save-time read refusal");
                Check(epoch != null && workspace.EpochOf(workspace.Generation) == epoch && writes == server.Writes + server.CreatedBodies.Count,
                    action + " does not send a mutation or change authority on preflight refusal");
            }
            finally { server.UsersCapabilityUnavailable = false; server.ReadFaultPath = null; }
        }
        await CallAsync(page, "LoadAsync", shell.CurrentRequest);
    }

    private static async Task ScopedReceiptDialogChecksAsync(Window window, AdminUsersPage page, AdminShellPage shell, Server server)
    {
        var workspace = (AdminUsersWorkspace)Field(page, "_workspace")!;
        await InvokeAsync(FindButton(page, "View as user"));
        await SettledAsync(() => Field(page, "_dialog") is ContentDialog);
        await InvokeAsync(DialogButton(window, "PrimaryButton"));
        await SettledAsync(() => workspace.ReceiptReview("2", AdminUsersOperation.ViewAs) != null && Field(page, "_dialog") is ContentDialog { IsPrimaryButtonEnabled: false });
        await CloseDialogAsync(page, "Lost View as response");
        Check(FindButton(page, "View as user") is { IsEnabled: false }, "the affected View as action remains blocked");

        server.LoseNextResetResponse = true;
        await InvokeAsync(FindButton(page, "Password reset link"));
        await SettledAsync(() => Field(page, "_dialog") is ContentDialog);
        var reset = (ContentDialog)Field(page, "_dialog")!;
        await InvokeAsync(DialogButton(window, "PrimaryButton"));
        await SettledAsync(() => workspace.ReceiptReview("2", AdminUsersOperation.ResetEmail) != null &&
            Texts(reset).Any(text => text.Contains("couldn't confirm", StringComparison.Ordinal)));
        await CloseDialogAsync(page, "Lost password reset response while View as is pending");

        await InvokeAsync(FindButton(page, "Set password"));
        await SettledAsync(() => Field(page, "_dialog") is ContentDialog);
        var password = (ContentDialog)Field(page, "_dialog")!;
        bool ChoiceEnabled(string key) => Descendants((DependencyObject)password.Content).OfType<RadioButton>()
            .Single(radio => AutomationProperties.GetAutomationId(radio) == "PasswordResetOption_" + key).IsEnabled;
        Check(ChoiceEnabled("password") && !ChoiceEnabled("email") && !ChoiceEnabled("link"), "pending reset blocks both receipt methods but not setting a password");
        await CloseDialogAsync(page, "Set password on the account with pending receipts");

        server.ShowSecondUser = true;
        try
        {
            await CallAsync(page, "LoadAsync", new AdminRouteRequest(AdminRoute.Users, new Dictionary<string, string> { ["tab"] = "access" }) { Segments = ["3"] });
            await InvokeAsync(FindButton(page, "Edit Sign-in & role"));
            await CloseDialogAsync(page, "Access editor on another account");
        }
        finally { server.ShowSecondUser = false; }
        await CallAsync(page, "LoadAsync", new AdminRouteRequest(AdminRoute.Users));
        await InvokeAsync(FindButton(page, "Add User"));
        await CloseDialogAsync(page, "Create user with a pending account receipt");

        var receipt = workspace.ReceiptReview("2", AdminUsersOperation.ViewAs);
        var resetReceipt = workspace.ReceiptReview("2", AdminUsersOperation.ResetLink);
        Check(receipt != null && resetReceipt != null && !workspace.NeedsReloadReview, "unrelated editors neither clear the lost receipts nor require a global review");
        workspace.AcceptVerifiedOutcome(workspace.Generation, receipt!);
        workspace.AcceptVerifiedOutcome(workspace.Generation, resetReceipt!);
        await CallAsync(page, "LoadAsync", shell.CurrentRequest);
    }

    private static async Task ScopedReceiptFormChecksAsync(Window window, AdminUsersPage page, AdminShellPage shell, Server server)
    {
        var workspace = (AdminUsersWorkspace)Field(page, "_workspace")!;
        await InvokeAsync(FindButton(page, "View as user"));
        await SettledAsync(() => Field(page, "_dialog") is ContentDialog);
        var viewAsDialog = (ContentDialog)Field(page, "_dialog")!;
        await InvokeAsync(DialogButton(window, "PrimaryButton"));
        await SettledAsync(() => workspace.ReceiptReview("2", AdminUsersOperation.ViewAs) != null &&
            Texts(viewAsDialog).Any(text => text.Contains("verify it separately", StringComparison.Ordinal)));
        await CloseDialogAsync(page, "Lost View-as receipt");
        Check(FindButton(page, "View as user") is { IsEnabled: false } && FindButton(page, "I verified the outcome separately…") != null,
            "a lost View-as receipt blocks only the affected action and offers separate verification");

        await InvokeAsync(FindButton(page, "Users"));
        await SettledAsync(() => Ready(page) && shell.CurrentRequest.Segment(0) == null);
        await InvokeAsync(FindButton(page, "Invite Codes"));
        await SettledAsync(() => Ready(page) && shell.CurrentRequest.Get("tab") == "invite-codes");
        await InvokeAsync(FindButton(page, "Create invite code"));
        await SettledAsync(() => Field(page, "_dialog") is ContentDialog);
        var codeDialog = (ContentDialog)Field(page, "_dialog")!;
        Descendants((DependencyObject)codeDialog.Content).OfType<TextBox>().Single(box => AutomationProperties.GetAutomationId(box) == "InviteCode").Text = "FIXTURE3";
        server.RejectCodeWrite = true;
        try
        {
            await InvokeAsync(DialogButton(window, "PrimaryButton"));
            await SettledAsync(() => Texts(codeDialog).Contains("The server rejected this invite code.") && codeDialog.IsPrimaryButtonEnabled);
            Check(workspace.ReceiptReview("2", AdminUsersOperation.ViewAs) != null && !workspace.NeedsReloadReview,
                "the unrelated invite-code form shows the refusal and stays editable without clearing the lost receipt");
        }
        finally { server.RejectCodeWrite = false; }
        await CloseDialogAsync(page, "Invite-code refusal with a pending View-as receipt");

        await InvokeAsync(FindButton(page, "Users"));
        await SettledAsync(() => Ready(page) && shell.CurrentRequest.Get("tab") == "users");
        await InvokeAsync(FindButton(page, server.Target.Text("username")));
        await SettledAsync(() => Ready(page) && shell.CurrentRequest.Segment(0) == "2");
        await InvokeAsync(FindButton(page, "Password reset link"));
        await SettledAsync(() => Field(page, "_dialog") is ContentDialog);
        var resetDialog = (ContentDialog)Field(page, "_dialog")!;
        RadioButton Option(string method) => Descendants((DependencyObject)resetDialog.Content).OfType<RadioButton>()
            .Single(radio => AutomationProperties.GetAutomationId(radio) == "PasswordResetOption_" + method);
        server.LoseResetResponse = true;
        try
        {
            await InvokeAsync(DialogButton(window, "PrimaryButton"));
            await SettledAsync(() => workspace.ReceiptReview("2", AdminUsersOperation.ResetLink) != null && Option("password").IsEnabled);
            Check(!Option("email").IsEnabled && !Option("link").IsEnabled && !resetDialog.IsPrimaryButtonEnabled,
                "a lost reset receipt blocks link and email for the same account without blocking Set password");
            Option("password").IsChecked = true;
            Descendants((DependencyObject)resetDialog.Content).OfType<PasswordBox>().Single().Password = "Synthetic-Fixture-Password-1!";
            await SettledAsync(() => resetDialog.IsPrimaryButtonEnabled);
            Check(resetDialog.IsPrimaryButtonEnabled, "a valid temporary password is still submittable with a reset receipt pending");
        }
        finally { server.LoseResetResponse = false; }
        await CloseDialogAsync(page, "Lost reset-link receipt");
        Check(FindButton(page, "Password reset link") is { IsEnabled: false }, "the account menu keeps reset links blocked after the dialog closes");
        await InvokeAsync(FindButton(page, "Set password"));
        await CloseDialogAsync(page, "Set password with a pending reset receipt");
    }

    private static async Task ContinuationRetryChecksAsync(AdminUsersPage page, Server server)
    {
        var generation = (long)Field(page, "_generation")!;
        await CallAsync(page, "RowsAsync", "retry-pages", "/api/v2/admin/fixture-pages", generation, false, 100, null, CancellationToken.None);
        for (var index = 0; index < 8; index++) await CallAsync(page, "MoreAsync", "retry-pages");
        var rows = (System.Collections.IDictionary)Field(page, "_rows")!;
        var state = rows["retry-pages"]!;
        var seen = (HashSet<string>)state.GetType().GetProperty("Seen")!.GetValue(state)!;
        Check(seen.Count == 8, "eight accepted continuations consume eight page slots");
        server.FailNextFixturePage = true;
        await CallAsync(page, "MoreAsync", "retry-pages");
        Check(seen.Count == 8 && !seen.Contains("9"), "failed ninth continuation preserves cursor and page budget");
        await CallAsync(page, "MoreAsync", "retry-pages");
        Check(seen.Count == 9 && seen.Contains("9") && server.FixturePageCalls == 11, "retry sends and adopts the same ninth continuation exactly once");
        await CallAsync(page, "MoreAsync", "retry-pages");
        Check(server.FixturePageCalls == 11, "accepted-page bound still blocks a tenth continuation");

        await CallAsync(page, "RowsAsync", "groups", "/api/v2/admin/fixture-pages", generation, false, 100, "editor-fixture", CancellationToken.None);
        var callsBeforeEditor = server.FixturePageCalls;
        server.FailNextFixturePage = true;
        await InvokeAsync(FindButton(page, "Edit limit"));
        var notice = (TextBlock)Field(page, "_notice")!;
        await SettledAsync(() => !(bool)Field(page, "_actionBusy")! && notice.Text == AdminUsersText.T("admin.native.users.choicesFailed"));
        Check(server.FixturePageCalls == callsBeforeEditor + 1 && Field(page, "_dialog") == null,
            "a failed group continuation stops the editor after one attempt and releases the action gate");
    }
    /// <summary>
    /// "View as user" from an account and from its row in the list: the confirmation names the account, the app is handed the session, the admin location to come back
    /// to and the sign-in that asked, and a session the app could not use is signed out again and said so on the page.
    /// </summary>
    private static async Task ViewAsChecksAsync(Window window, AdminUsersPage page, AdminShellPage shell, AuthService auth, Server server)
    {
        var field = typeof(AdminUsersPage).GetField("_enterViewAs", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var enter = field.GetValue(page);
        var handed = new List<(string Access, string User, string Route, long SignIn)>();
        var accepted = false;
        field.SetValue(page, (Func<LoginResponse, string, long, Task<bool>>)((session, route, signIn) =>
        {
            handed.Add((session.AccessToken, session.User.Username, route, signIn));
            return Task.FromResult(accepted);
        }));
        int Logouts() => server.Requests.Count(request => request == "POST /api/v2/auth/logout");
        async Task ConfirmAsync(string button)
        {
            await InvokeAsync(FindButton(page, button));
            await SettledAsync(() => Field(page, "_dialog") is ContentDialog);
            var dialog = (ContentDialog)Field(page, "_dialog")!;
            Check(Texts(dialog).Any(text => text.Contains("Continue as \"Target\"? Actions you take will run as this user.", StringComparison.Ordinal)), button + " names the account and what it means");
            await InvokeAsync(DialogButton(window, "PrimaryButton"));
            await SettledAsync(() => Field(page, "_dialog") == null && !(bool)Field(page, "_actionBusy")!);
        }
        server.ViewAsSession = """{"access_token":"synthetic-target","refresh_token":"synthetic-refresh","expires_in":3600,"user":{"id":"2","username":"Target","role":"user"}}""";
        try
        {
            await ConfirmAsync("View as user");
            Check(handed.SequenceEqual([("synthetic-target", "Target", shell.CurrentRequest.Href, auth.SessionGeneration)]), "the app is handed the session, this account's page and the sign-in that asked");
            await SettledAsync(() => Logouts() == 1);
            Check(((TextBlock)Field(page, "_notice")!).Text == "Could not start viewing as this user.", "a session the app could not use is signed out and said so");

            accepted = true;
            await CallAsync(page, "LoadAsync", new AdminRouteRequest(AdminRoute.Users));
            Check(FindButton(page, "View as user: Target") != null && FindButton(page, "View as user: Owner") == null, "the list offers View as only for accounts the administrator may view as");
            await ConfirmAsync("View as user: Target");
            Check(handed.Count == 2 && handed[1].Route == "/admin/users" && Logouts() == 1, "from the list the administrator comes back to the list, and a session in use stays signed in");
        }
        finally { server.ViewAsSession = null; field.SetValue(page, enter); }
        await CallAsync(page, "LoadAsync", shell.CurrentRequest);
        await SettledAsync(() => Ready(page));
    }
    private static async Task RestoreContentAsync(Window window, UIElement previousContent)
    {
        if (ReferenceEquals(window.Content, previousContent)) return;
        if (window.Content is not DependencyObject root) { window.Content = previousContent; return; }
        foreach (var page in Descendants(root).OfType<AdminUsersPage>())
        {
            if (Field(page, "_dialog") is not ContentDialog { IsLoaded: true } dialog) continue;
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnClosed(ContentDialog sender, ContentDialogClosedEventArgs args) => closed.TrySetResult();
            dialog.Closed += OnClosed;
            try { dialog.Hide(); await closed.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
            finally { dialog.Closed -= OnClosed; }
        }
        var barriers = new Dictionary<FrameworkElement, (TaskCompletionSource Completion, RoutedEventHandler Handler)>();
        foreach (var element in Descendants(root).OfType<FrameworkElement>().Where(element => element.IsLoaded && element is Page or Frame))
        {
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            RoutedEventHandler handler = (_, _) => completion.TrySetResult();
            barriers.Add(element, (completion, handler));
            element.Unloaded += handler;
        }
        try
        {
            window.Content = previousContent;
            await Task.WhenAll(barriers.Values.Select(barrier => barrier.Completion.Task)).WaitAsync(TimeSpan.FromSeconds(5));
            foreach (var element in barriers.Keys) Check(true, "fixture teardown observed actual " + element.GetType().Name + ".Unloaded");
        }
        finally { foreach (var barrier in barriers) barrier.Key.Unloaded -= barrier.Value.Handler; }
    }
    private static bool Ready(AdminUsersPage page) => page.IsLoaded && !(bool)Field(page, "_loading")! && Field(page, "_review") != null;
    private static async Task CloseDialogAsync(AdminUsersPage page, string label)
    {
        await SettledAsync(() => Field(page, "_dialog") is ContentDialog);
        var dialog = (ContentDialog)Field(page, "_dialog")!;
        Check(dialog.XamlRoot == page.XamlRoot && dialog.Content != null, label + " opens a real route-bound dialog");
        dialog.Hide();
        await SettledAsync(() => Field(page, "_dialog") == null && !(bool)Field(page, "_actionBusy")!);
    }
    private static void Check(bool condition, string message)
    {
        Program.Log((condition ? "PASS: " : "FAIL: ") + message);
        if (!condition) throw new InvalidOperationException(message);
    }
    private static async Task SettledAsync(Func<bool> condition)
    {
        for (var attempt = 0; attempt < 200; attempt++) { if (condition()) return; await Task.Delay(25); }
        throw new TimeoutException("The synthetic U1 state did not settle within five seconds.");
    }
    private static async Task InvokeAsync(Button? button, bool requireVisible = true)
    {
        if (button == null) throw new InvalidOperationException("Expected U1 button was not rendered.");
        if (requireVisible && !button.IsLoaded && FlyoutOwners.TryGetValue(button, out var owner) && owner.Flyout is { } menu)
        {
            menu.ShowAt(owner);
            await SettledAsync(() => button.IsLoaded);
        }
        if (requireVisible) { button.StartBringIntoView(); await Task.Delay(50); Check(button.IsLoaded && button.IsEnabled, "requested U1 action is loaded and enabled (" + AutomationProperties.GetName(button) + " loaded=" + button.IsLoaded + " enabled=" + button.IsEnabled + ")"); }
        if (FrameworkElementAutomationPeer.CreatePeerForElement(button) is not Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider peer)
            throw new InvalidOperationException("The U1 button has no invocation provider.");
        peer.Invoke(); await Task.Delay(50);
    }
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Button, Button> FlyoutOwners = new();
    /// <summary>Every button under the root, then the rows of each menu a button opens (menu rows are real buttons, found without opening the menu).</summary>
    private static IEnumerable<Button> AllButtons(DependencyObject root)
    {
        // Scrollers and menus build their templates on the first layout pass; make that happen before the tree is searched.
        if (root is UIElement element) element.UpdateLayout();
        foreach (var button in Descendants(root).OfType<Button>().ToList())
        {
            yield return button;
            if (button.Flyout is Flyout { Content: DependencyObject content })
                foreach (var item in Descendants(content).OfType<Button>().ToList()) { FlyoutOwners.AddOrUpdate(item, button); yield return item; }
        }
    }
    /// <summary>The tab buttons of one strip (by automation id prefix) that keyboard Tab stops on.</summary>
    private static int TabStops(DependencyObject root, string prefix) => AllButtons(root).Count(button =>
        Microsoft.UI.Xaml.Automation.AutomationProperties.GetAutomationId(button).StartsWith(prefix, StringComparison.Ordinal) && button.IsTabStop && button.IsEnabled);
    private static bool Named(Button button, string label) => button.Content as string == label || Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(button) == label;
    private static Button? FindButton(DependencyObject root, string label) => AllButtons(root).FirstOrDefault(button => Named(button, label));
    private static IEnumerable<Button> FindButtons(DependencyObject root, string label) => AllButtons(root).Where(button => Named(button, label)).ToList();
    private static string TabLabel(string tab) => tab switch { "access" => "Access & limits", "sign-in" => "Sign-in", _ => char.ToUpperInvariant(tab[0]) + tab[1..] };
    private static Button FindDialogButton(ContentDialog dialog, string automationId) =>
        Descendants((DependencyObject)dialog.Content).OfType<Button>().First(button => Microsoft.UI.Xaml.Automation.AutomationProperties.GetAutomationId(button) == automationId);
    private static Button? DialogButton(Window window, string name) => window.Content?.XamlRoot is { } root
        ? VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Where(popup => popup.Child != null).SelectMany(popup => Descendants(popup.Child!)).OfType<Button>().FirstOrDefault(button => button.Name == name) : null;
    private static object? Field(object target, string name) => target.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(target);
    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        yield return root;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            foreach (var child in Descendants(VisualTreeHelper.GetChild(root, index))) yield return child;
    }
}
