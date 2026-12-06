using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Tests;

public sealed class AdminIssuesApiTests
{
    private const string Issue = """
        {"id":"i1","category":"subtitles","status":"resolved","report_count":2,
         "target":{"kind":"episode","content_id":"e1","series_id":"s1","season_number":2,"episode_number":5,"title":"Series","episode_title":"Pilot","year":2026},
         "version":{"file_id":"f1","label":"2160p HDR","hdr":true,"resolution":"2160p","video_codec":"hevc","edition":"Extended","edition_key":"extended","part_index":1,"part_total":2},
         "resolution_note":"Fixed","resolved_at":"2026-11-30T12:00:00Z","resolved_by_user_id":"7","numbering":"tvdb",
         "tracker":{"state":"sent","connection_id":"c1","external_id":"123","external_url":"https://tracker.invalid/123","last_error":"Sync delayed","synced_at":"2026-11-29T12:00:00Z"},
         "created_at":"2026-11-28T12:00:00Z","updated_at":"2026-11-30T12:00:00Z","etag":"\"issue-1\""}
        """;

    private const string Activity = """
        {"id":"a1","kind":"status","audience":"report","author":"admin","author_name":"Admin","body":"Fixed","report_id":"r1",
         "status_from":"open","status_to":"resolved","created_at":"2026-11-30T12:00:00Z"}
        """;

    private const string Reports = """
        [{"id":"r1","user_id":"1","profile_id":"p1","reporter_name":"Reporter","description":"Subtitle delayed","position_ms":428000,
          "created_at":"2026-11-29T12:00:00Z","client_observations":{"subtitle_delay_ms":-300,"dropped_frames":8,"decode_engine":"libmpv"},
          "playback_context":{"session_id":"play-1","ended":true,"play_method":"transcode","client_name":"Silo","client_version":"1.2.3",
          "device_platform":"windows","video_decision":"transcode","audio_decision":"copy","target_video_codec":"h264","target_audio_codec":"aac",
          "target_resolution":"1080p","target_bitrate_kbps":7600,"output_container":"mpegts","output_protocol":"hls","hardware_accel":"qsv",
          "tone_map_mode":"hdr_to_sdr","audio_track_index":0,"adaptation_reasons":["bandwidth"],"end_reason":"stop","plan_id":"plan-1",
          "subtitle":{"track_id":"file:42:subtitle:2","language":null,"codec":"subrip","format":"vtt","source":"external","delivery":"hls_rendition","forced":false,"hearing_impaired":true}}},
         {"id":"r2","user_id":"2","profile_id":"p2","reporter_name":"Second reporter","description":"","created_at":"2026-11-29T13:00:00Z"},
         {"id":"r3","user_id":"3","profile_id":"p3","reporter_name":"Third reporter","description":"","created_at":"2026-11-29T14:00:00Z",
          "playback_context":{"session_id":"play-2","ended":false,"subtitle":null}}]
        """;

    private const string Kind = """
        {"plugin_id":"plugin-1","capability_id":"tracker","display_name":"Tracker","description":"Issue tracking",
         "api_key_optional":true,"base_url_optional":false,"matches_reporters_by_email":true,
         "connection_schema":{"key":"settings","title":"Settings","description":"Tracker settings","json_schema":"{}","required":false,
         "admin_form":{"fields":[{"key":"project","label":"Project","type":"string"}],"sections":[],"submit_label":"Save"}}}
        """;

    private const string Connection = """
        {"id":"c1","plugin_id":"plugin-1","capability_id":"tracker","name":"Tracker","base_url":"tracker.local",
         "api_key_set":true,"config":{"project":"demo","weight":2},"secret_config_set":["credential"],"enabled":true,"match_by_email":true,
         "namespace":"demo","request_integration_id":"request-1","last_check_at":"2026-11-30T12:00:00Z","last_check_ok":false,
         "last_check_message":"Unavailable","created_at":"2026-11-29T12:00:00Z","etag":"\"tracker-1\""}
        """;

    private sealed class Harness : IDisposable
    {
        public AdminMonitorKit Kit { get; } = AdminMonitorKit.Create();
        public AdminMonitorAuthority Authority { get; }
        public MonitorAuthorityLease Owner { get; }
        public AdminIssuesApi Api { get; }
        public Harness()
        {
            Authority = new AdminMonitorAuthority(Kit.Client, Kit.Auth);
            Owner = Authority.Capture();
            Api = new AdminIssuesApi(Kit.Client);
        }
        public void Serve(HttpResponseMessage response, string? ifMatch = null)
        {
            Kit.Http.Respond = (request, _) =>
            {
                Assert.Equal(ifMatch, request.Headers.IfMatch.SingleOrDefault()?.ToString());
                return Task.FromResult(response);
            };
        }
        public void Dispose()
        {
            Owner.Dispose();
            Authority.Dispose();
            Kit.Dispose();
        }
    }

    [Fact]
    public async Task QueueEncodesFiltersAndContinuesOnlyWithAUsableNextCursor()
    {
        using var h = new Harness();
        h.Serve(Json("{\"items\":[" + Issue + "],\"page\":{\"has_more\":true,\"next_cursor\":\"next+/=\"}}"));
        var filter = new AdminIssueFilter("resolved", "subtitles", "title & series", "A & B/TV", "u+1", "sent");
        var page = await h.Api.ListQueueAsync(h.Owner, filter, "previous=");
        Assert.Equal("GET /api/v2/admin/issues?status=resolved&category=subtitles&q=A%20%26%20B%2FTV&content_id=title%20%26%20series&user_id=u%2B1&tracker_state=sent&limit=25&cursor=previous%3D",
            Assert.Single(h.Kit.Http.Requests));
        Assert.Equal("next+/=", page.NextCursor);
        var row = Assert.Single(page.Items);
        Assert.Equal(("i1", "subtitles", "resolved", 2L, "tvdb", "\"issue-1\""), (row.Id, row.Category, row.Status, row.ReportCount, row.Numbering, row.ETag));
        Assert.Equal(("Fixed", "7", At(30)), (row.ResolutionNote, row.ResolvedByUserId, row.ResolvedAt));
        Assert.Equal((At(28), At(30)), (row.CreatedAt, row.UpdatedAt));
        Assert.Equal(new AdminIssueTarget { Kind = "episode", ContentId = "e1", SeriesId = "s1", SeasonNumber = 2, EpisodeNumber = 5,
            Title = "Series", EpisodeTitle = "Pilot", Year = 2026 }, row.Target);
        Assert.Equal(new AdminIssueVersion { FileId = "f1", Label = "2160p HDR", Hdr = true, Resolution = "2160p", VideoCodec = "hevc",
            Edition = "Extended", EditionKey = "extended", PartIndex = 1, PartTotal = 2 }, row.Version);
        Assert.Equal(new AdminIssueTracker { State = "sent", ConnectionId = "c1", ExternalId = "123", ExternalUrl = "https://tracker.invalid/123",
            LastError = "Sync delayed", SyncedAt = At(29) }, row.Tracker);

        h.Serve(Json("""{"items":[],"page":{"has_more":true,"next_cursor":"next+/="}}"""));
        Assert.Null((await h.Api.ListQueueAsync(h.Owner, new(), "next+/=")).NextCursor);
        h.Serve(Json("""{"items":[],"page":{"has_more":false,"next_cursor":"ignore"}}"""));
        Assert.Null((await h.Api.ListQueueAsync(h.Owner, new(Search: ""))).NextCursor);
        Assert.Equal("GET /api/v2/admin/issues?status=open&limit=25", h.Kit.Http.Requests.Last());
        h.Serve(Json("""{"items":[]}"""));
        Assert.Null((await h.Api.ListQueueAsync(h.Owner, new())).NextCursor);
    }

    [Fact]
    public async Task CountsKeepInt64ValuesAndTheReportingFlag()
    {
        using var h = new Harness();
        h.Serve(Json("""{"open":2147483648,"resolved":4,"dismissed":1,"enabled":false}"""));
        Assert.Equal(new AdminIssueCounts(2147483648L, 4, 1, false), await h.Api.GetCountsAsync(h.Owner));
        Assert.Equal("GET /api/v2/admin/issues/counts", Assert.Single(h.Kit.Http.Requests));
    }

    [Fact]
    public async Task DetailReadsReportsTimelineAndPlaybackWithOrWithoutASubtitle()
    {
        using var h = new Harness();
        var json = JsonNode.Parse(Issue)!.AsObject();
        json["version"] = null;
        json["reports"] = JsonNode.Parse(Reports);
        json["activity"] = new JsonArray(JsonNode.Parse(Activity));
        h.Serve(Json(json.ToJsonString(), tag: "\"issue-1\""));
        var detail = await h.Api.GetIssueAsync(h.Owner, "i1");
        Assert.Equal("GET /api/v2/admin/issues/i1", Assert.Single(h.Kit.Http.Requests));
        Assert.Equal("\"issue-1\"", detail.ETag);
        Assert.Null(detail.Version);
        Assert.Equal(3, detail.Reports.Count);
        var report = detail.Reports[0];
        Assert.Equal(("r1", "1", "p1", "Reporter", "Subtitle delayed", 428000L), (report.Id, report.UserId, report.ProfileId, report.ReporterName, report.Description, report.PositionMs));
        Assert.Equal(At(29), report.CreatedAt);
        Assert.Equal(new AdminIssueClientObservations(-300, 8, "libmpv"), report.ClientObservations);
        var playback = Assert.IsType<AdminIssuePlayback>(report.PlaybackContext);
        Assert.Equal(("play-1", true, "transcode", "Silo", "1.2.3", "windows"),
            (playback.SessionId, playback.Ended, playback.PlayMethod, playback.ClientName, playback.ClientVersion, playback.DevicePlatform));
        Assert.Equal(("transcode", "copy", "h264", "aac", "1080p", 7600L),
            (playback.VideoDecision, playback.AudioDecision, playback.TargetVideoCodec, playback.TargetAudioCodec, playback.TargetResolution, playback.TargetBitrateKbps));
        Assert.Equal(("mpegts", "hls", "qsv", "hdr_to_sdr", 0L, "stop", "plan-1"),
            (playback.OutputContainer, playback.OutputProtocol, playback.HardwareAccel, playback.ToneMapMode, playback.AudioTrackIndex, playback.EndReason, playback.PlanId));
        Assert.Equal("bandwidth", Assert.Single(playback.AdaptationReasons));
        Assert.Equal(new AdminIssuePlaybackSubtitle("file:42:subtitle:2", null, "subrip", "vtt", "external", "hls_rendition", false, true), playback.Subtitle);
        Assert.Null(detail.Reports[1].PlaybackContext);
        Assert.Null(detail.Reports[1].ClientObservations);
        Assert.Null(detail.Reports[2].PlaybackContext!.Subtitle);
        Assert.Equal(ExpectedActivity, Assert.Single(detail.Activity));
    }

    [Fact]
    public async Task ARelayStateRidesOnTheTimelineEntryAndOnAJoinedReport()
    {
        using var h = new Harness();
        var json = JsonNode.Parse(Issue)!.AsObject();
        json["reports"] = JsonNode.Parse(Reports);
        json["reports"]![1]!["relay_state"] = "failed";
        json["activity"] = new JsonArray(JsonNode.Parse(Activity.Replace("\"author\":\"admin\"", "\"relay_state\":\"sent\",\"author\":\"tracker\"", StringComparison.Ordinal)), JsonNode.Parse(Activity));
        h.Serve(Json(json.ToJsonString(), tag: "\"issue-1\""));
        var detail = await h.Api.GetIssueAsync(h.Owner, "i1");
        Assert.Equal(["sent", null], detail.Activity.Select(entry => entry.RelayState));
        Assert.Equal((null, "failed", null), (detail.Reports[0].RelayState, detail.Reports[1].RelayState, detail.Reports[2].RelayState));
    }

    [Fact]
    public async Task MediaFilesProviderIdsAndTheQueuePreviewAreOptionalAndReadWhenSent()
    {
        using var h = new Harness();
        var json = JsonNode.Parse(Issue)!.AsObject();
        json["reports"] = JsonNode.Parse(Reports);
        json["activity"] = new JsonArray(JsonNode.Parse(Activity));
        h.Serve(Json(json.ToJsonString(), tag: "\"issue-1\""));
        var older = await h.Api.GetIssueAsync(h.Owner, "i1");
        Assert.Null(older.PosterUrl);
        Assert.Null(older.LatestDescription);
        Assert.Null(older.ProviderIds);
        Assert.Null(older.EpisodeProviderIds);
        Assert.Null(older.Files);
        Assert.Null(older.FolderPaths);

        json["poster_url"] = "/api/v2/images/p?sig=1";
        json["latest_description"] = "Subtitle delayed";
        json["provider_ids"] = JsonNode.Parse("""{"tmdb":"95396","imdb":"tt1"}""");
        json["episode_provider_ids"] = JsonNode.Parse("""{"tvdb":"9001"}""");
        json["folder_paths"] = JsonNode.Parse("""["/media/tv/Series"]""");
        json["files"] = JsonNode.Parse("""
            [{"file_id":"42","file_path":"/media/tv/Series/S02E05.mkv","library_name":"TV","label":"2160p HDR","edition":"Extended","resolution":"2160p",
              "hdr":true,"video_codec":"hevc","audio_codec":"eac3","container":"mkv","file_size":4294967296,"present":true},
             {"file_id":"43","file_path":"/media/tv/Series/gone.mkv","hdr":false,"present":false}]
            """);
        h.Serve(Json(json.ToJsonString(), tag: "\"issue-1\""));
        var detail = await h.Api.GetIssueAsync(h.Owner, "i1");
        Assert.Equal(("/api/v2/images/p?sig=1", "Subtitle delayed"), (detail.PosterUrl, detail.LatestDescription));
        Assert.Equal("95396", detail.ProviderIds!["tmdb"]);
        Assert.Equal("9001", detail.EpisodeProviderIds!["tvdb"]);
        Assert.Equal("/media/tv/Series", Assert.Single(detail.FolderPaths!));
        Assert.Equal(2, detail.Files!.Count);
        Assert.Equal(new AdminIssueFile
        {
            FileId = "42", FilePath = "/media/tv/Series/S02E05.mkv", LibraryName = "TV", Label = "2160p HDR", Edition = "Extended",
            Resolution = "2160p", Hdr = true, VideoCodec = "hevc", AudioCodec = "eac3", Container = "mkv", FileSize = 4294967296, Present = true,
        }, detail.Files[0]);
        Assert.Equal((false, null, null), (detail.Files[1].Present, detail.Files[1].FileSize, detail.Files[1].LibraryName));
    }

    [Fact]
    public async Task PosterBytesAreReadFromTheSignedServerPathAndAnUnusablePosterFails()
    {
        using var h = new Harness();
        h.Kit.Http.Respond = (request, _) =>
        {
            Assert.Equal("/api/v2/images/p", request.RequestUri!.AbsolutePath);
            Assert.Equal("?sig=abc", request.RequestUri.Query);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) });
        };
        Assert.Equal(new byte[] { 1, 2, 3 }, await h.Api.PosterBytesAsync(h.Owner, "/api/v2/images/p?sig=abc"));
        h.Kit.Http.Respond = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        await Assert.ThrowsAnyAsync<Exception>(() => h.Api.PosterBytesAsync(h.Owner, "/api/v2/images/p?sig=abc"));
    }

    [Fact]
    public async Task IssueActionsSendOnlyTheirContractMembersAndUseTheCapturedValidator()
    {
        using var h = new Harness();
        var updated = JsonNode.Parse(Issue)!.AsObject();
        updated["etag"] = "\"issue-2\"";
        h.Serve(Json(updated.ToJsonString(), tag: "\"issue-2\""), "\"dialog-issue\"");
        var resolved = await h.Api.UpdateIssueAsync(h.Owner, "i1", "\"dialog-issue\"", new("resolved", "Fixed"));
        Assert.Equal(("i1", "resolved", "\"issue-2\""), (resolved.Id, resolved.Status, resolved.ETag));
        Request(h, "PATCH /api/v2/admin/issues/i1", """{"status":"resolved","note":"Fixed"}""");
        updated["etag"] = "\"issue-3\"";
        updated["status"] = "open";
        updated["resolved_at"] = null;
        updated.Remove("resolved_by_user_id");
        updated.Remove("resolution_note");
        h.Serve(Json(updated.ToJsonString(), tag: "\"issue-3\""), "\"issue-2\"");
        var reopened = await h.Api.UpdateIssueAsync(h.Owner, "i1", "\"issue-2\"", new("open"));
        Assert.Equal(("open", "\"issue-3\""), (reopened.Status, reopened.ETag));
        Assert.Null(reopened.ResolvedAt);
        Request(h, "PATCH /api/v2/admin/issues/i1", """{"status":"open"}""");

        const string replyJson = """
            {"id":"a2","kind":"comment","audience":"reporters","author":"admin","author_name":"Admin","body":"Reply","created_at":"2026-11-30T12:00:00Z"}
            """;
        var expected = ExpectedActivity with { Id = "a2", Kind = "comment", Audience = "reporters", Body = "Reply", ReportId = null, StatusFrom = null, StatusTo = null };
        h.Serve(Json(replyJson, HttpStatusCode.Created));
        Assert.Equal(expected, await h.Api.ReplyAsync(h.Owner, "i1", new("Reply")));
        Request(h, "POST /api/v2/admin/issues/i1/replies", """{"body":"Reply"}""");
        var replyToReport = JsonNode.Parse(replyJson)!.AsObject();
        replyToReport["audience"] = "report";
        replyToReport["report_id"] = "r1";
        h.Serve(Json(replyToReport.ToJsonString(), HttpStatusCode.Created));
        Assert.Equal(expected with { Audience = "report", ReportId = "r1" }, await h.Api.ReplyAsync(h.Owner, "i1", new("Reply", "r1")));
        Request(h, "POST /api/v2/admin/issues/i1/replies", """{"body":"Reply","report_id":"r1"}""");

        h.Serve(new HttpResponseMessage(HttpStatusCode.Accepted));
        await h.Api.ForwardIssueAsync(h.Owner, "i1");
        Request(h, "POST /api/v2/admin/issues/i1/forward");
        h.Serve(new HttpResponseMessage(HttpStatusCode.NoContent), "\"dialog-issue\"");
        await h.Api.DeleteIssueAsync(h.Owner, "i1", "\"dialog-issue\"");
        Request(h, "DELETE /api/v2/admin/issues/i1");
    }

    [Fact]
    public async Task IssueSettingsDistinguishOmittedAndClearedValues()
    {
        using var h = new Harness();
        h.Serve(Json("""{"enabled":true,"active_tracker_connection_id":"c1","etag":"\"settings-1\""}""", tag: "\"settings-1\""));
        Assert.Equal(new AdminIssueSettings(true, "c1", "\"settings-1\""), await h.Api.GetSettingsAsync(h.Owner));
        Request(h, "GET /api/v2/admin/issue-settings");

        h.Serve(Json("""{"enabled":true,"etag":"\"settings-2\""}""", tag: "\"settings-2\""), "\"settings-1\"");
        Assert.Equal(new AdminIssueSettings(true, null, "\"settings-2\""), await h.Api.UpdateSettingsAsync(h.Owner, "\"settings-1\"", new(ActiveTrackerConnectionId: "")));
        Request(h, "PATCH /api/v2/admin/issue-settings", """{"active_tracker_connection_id":""}""");
        h.Serve(Json("""{"enabled":false,"etag":"\"settings-3\""}""", tag: "\"settings-3\""), "\"settings-2\"");
        await h.Api.UpdateSettingsAsync(h.Owner, "\"settings-2\"", new(Enabled: false));
        Request(h, "PATCH /api/v2/admin/issue-settings", """{"enabled":false}""");
    }

    [Fact]
    public async Task TrackerReadsIncludePluginFormStoredSettingsAndTheLatestTest()
    {
        using var h = new Harness();
        h.Serve(Json("{\"items\":[" + Kind + ",{\"plugin_id\":\"plugin-2\",\"capability_id\":\"other\",\"display_name\":\"Other\",\"description\":\"\",\"api_key_optional\":false,\"base_url_optional\":true,\"matches_reporters_by_email\":false,\"connection_schema\":null}]}"));
        var kinds = await h.Api.ListAvailableTrackersAsync(h.Owner);
        Request(h, "GET /api/v2/admin/issue-trackers/available");
        var kind = kinds[0];
        Assert.Equal(("plugin-1", "tracker", "Tracker", "Issue tracking", true, false, true),
            (kind.PluginId, kind.CapabilityId, kind.DisplayName, kind.Description, kind.ApiKeyOptional, kind.BaseUrlOptional, kind.MatchesReportersByEmail));
        var schema = Assert.IsType<AdminPluginConfigSchema>(kind.ConnectionSchema);
        Assert.Equal(("settings", "Settings", "Tracker settings", "{}", false), (schema.Key, schema.Title, schema.Description, schema.JsonSchema, schema.Required));
        Assert.Equal("project", Assert.Single(schema.AdminForm!.Fields).Key);
        Assert.Null(kinds[1].ConnectionSchema);

        h.Serve(Json("{\"items\":[" + Connection + "]}"));
        var connection = Assert.Single(await h.Api.ListTrackerConnectionsAsync(h.Owner));
        Request(h, "GET /api/v2/admin/issue-trackers");
        Assert.Equal(("c1", "plugin-1", "tracker", "Tracker", "tracker.local"), (connection.Id, connection.PluginId, connection.CapabilityId, connection.Name, connection.BaseUrl));
        Assert.Equal((true, true, true, "demo", "request-1"), (connection.ApiKeySet, connection.Enabled, connection.MatchByEmail, connection.Namespace, connection.RequestIntegrationId));
        Assert.Equal("demo", connection.Config["project"].GetString());
        Assert.Equal(2, connection.Config["weight"].GetInt32());
        Assert.Equal("credential", Assert.Single(connection.SecretConfigSet));
        Assert.Equal((At(30), false, "Unavailable", At(29), "\"tracker-1\""),
            (connection.LastCheckAt, connection.LastCheckOk, connection.LastCheckMessage, connection.CreatedAt, connection.ETag));

        h.Serve(Json(Connection.Replace("\"last_check_ok\":false", "\"last_check_ok\":null", StringComparison.Ordinal)
            .Replace("\"last_check_at\":\"2026-11-30T12:00:00Z\"", "\"last_check_at\":null", StringComparison.Ordinal), tag: "\"tracker-1\""));
        var detail = await h.Api.GetTrackerConnectionAsync(h.Owner, "c1");
        Request(h, "GET /api/v2/admin/issue-trackers/c1");
        Assert.Null(detail.LastCheckOk);
        Assert.Null(detail.LastCheckAt);
        Assert.Equal("\"tracker-1\"", detail.ETag);
    }

    [Fact]
    public async Task TheTrackerCommentRelayMembersAreReadAndSentOnlyWhenSet()
    {
        using var h = new Harness();
        h.Serve(Json("{\"items\":[" + Kind.Replace("\"matches_reporters_by_email\":true,", "\"matches_reporters_by_email\":true,\"relays_messages\":true,\"categories\":[\"video\",\"audio\"],", StringComparison.Ordinal) + "," + Kind + "]}"));
        var kinds = await h.Api.ListAvailableTrackersAsync(h.Owner);
        Assert.True(kinds[0].RelaysMessages);
        Assert.Equal(["video", "audio"], kinds[0].TrackerCategories);
        Assert.False(kinds[1].RelaysMessages);
        Assert.Empty(kinds[1].TrackerCategories);

        h.Serve(Json("{\"items\":[" + Connection.Replace("\"match_by_email\":true,", "\"match_by_email\":true,\"relay_comments\":true,\"show_tracker_messages\":false,\"relays_messages\":true,\"categories\":[\"video\"],", StringComparison.Ordinal) + "," + Connection + "]}"));
        var connections = await h.Api.ListTrackerConnectionsAsync(h.Owner);
        Assert.Equal((true, false, true), (connections[0].RelayComments, connections[0].ShowTrackerMessages, connections[0].RelaysMessages));
        Assert.Equal(["video"], connections[0].Categories);
        Assert.Equal((false, false, false, 0), (connections[1].RelayComments, connections[1].ShowTrackerMessages, connections[1].RelaysMessages, connections[1].Categories.Count));

        h.Serve(Json(Connection, HttpStatusCode.Created, "\"tracker-1\""));
        await h.Api.CreateTrackerConnectionAsync(h.Owner, new()
        {
            PluginId = "plugin-1", CapabilityId = "tracker", Name = "Tracker", RelayComments = true, ShowTrackerMessages = false,
        });
        Request(h, "POST /api/v2/admin/issue-trackers",
            """{"plugin_id":"plugin-1","capability_id":"tracker","name":"Tracker","relay_comments":true,"show_tracker_messages":false}""");
        h.Serve(Json(Connection, HttpStatusCode.Created, "\"tracker-1\""));
        await h.Api.CreateTrackerConnectionAsync(h.Owner, new() { PluginId = "plugin-1", CapabilityId = "tracker", Name = "Tracker" });
        Request(h, "POST /api/v2/admin/issue-trackers", """{"plugin_id":"plugin-1","capability_id":"tracker","name":"Tracker"}""");
    }

    [Fact]
    public async Task TrackerWritesPreserveBlankAndNullFieldSemanticsAndAllTestOutcomes()
    {
        using var h = new Harness();
        h.Serve(Json(Connection, HttpStatusCode.Created, "\"tracker-1\""));
        Assert.Equal("c1", (await h.Api.CreateTrackerConnectionAsync(h.Owner, new()
        {
            PluginId = "plugin-1", CapabilityId = "tracker", Name = "Tracker", BaseUrl = "tracker.local",
            Config = new Dictionary<string, JsonElement> { ["project"] = JsonSerializer.SerializeToElement("demo") },
            Enabled = true, MatchByEmail = false, RequestIntegrationId = "request-1",
        })).Id);
        Request(h, "POST /api/v2/admin/issue-trackers",
            """{"plugin_id":"plugin-1","capability_id":"tracker","name":"Tracker","base_url":"tracker.local","config":{"project":"demo"},"enabled":true,"match_by_email":false,"request_integration_id":"request-1"}""");
        h.Serve(Json(Connection.Replace("tracker-1", "tracker-2", StringComparison.Ordinal), tag: "\"tracker-2\""), "\"opened-tracker\"");
        var updated = await h.Api.UpdateTrackerConnectionAsync(h.Owner, "c1", "\"opened-tracker\"", new AdminIssueTrackerConnectionCreate
        {
            PluginId = "plugin-1", CapabilityId = "tracker", ApiKey = "", Enabled = false, RequestIntegrationId = "",
            Config = new Dictionary<string, JsonElement> { ["project"] = JsonSerializer.SerializeToElement<object?>(null) },
            ClearSecrets = ["credential"],
        });
        Assert.Equal("\"tracker-2\"", updated.ETag);
        Request(h, "PATCH /api/v2/admin/issue-trackers/c1",
            """{"api_key":"","enabled":false,"request_integration_id":"","config":{"project":null},"clear_secrets":["credential"]}""");

        h.Serve(Json("""{"ok":true}"""));
        Assert.Equal(new AdminIssueTrackerTestResult(true, null), await h.Api.TestTrackerConnectionAsync(h.Owner, "c1"));
        Request(h, "POST /api/v2/admin/issue-trackers/c1/test");
        h.Serve(Json("""{"ok":false,"message":"Unavailable"}"""));
        Assert.Equal(new AdminIssueTrackerTestResult(false, "Unavailable"), await h.Api.TestTrackerConnectionAsync(h.Owner, "c1"));
        h.Serve(Json("""{"ok":false}"""));
        Assert.Equal(new AdminIssueTrackerTestResult(false, null), await h.Api.TestTrackerConnectionAsync(h.Owner, "c1"));
        h.Serve(new HttpResponseMessage(HttpStatusCode.NoContent), "\"opened-tracker\"");
        await h.Api.DeleteTrackerConnectionAsync(h.Owner, "c1", "\"opened-tracker\"");
        Request(h, "DELETE /api/v2/admin/issue-trackers/c1");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("*")]
    [InlineData(" * ")]
    public async Task EveryGuardedWriteRefusesAMissingOrWildcardETagWithoutSending(string? tag)
    {
        using var h = new Harness();
        foreach (var operation in new Func<Task>[]
        {
            () => h.Api.UpdateIssueAsync(h.Owner, "i1", tag, new("open")),
            () => h.Api.DeleteIssueAsync(h.Owner, "i1", tag),
            () => h.Api.UpdateSettingsAsync(h.Owner, tag, new(Enabled: false)),
            () => h.Api.UpdateTrackerConnectionAsync(h.Owner, "c1", tag, new()),
            () => h.Api.DeleteTrackerConnectionAsync(h.Owner, "c1", tag),
        })
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(operation);
            Assert.Equal("Reload this page before making changes.", error.Message);
        }
        Assert.Empty(h.Kit.Http.Requests);
    }

    [Theory]
    [InlineData("patch-issue", 412, "precondition_failed")]
    [InlineData("patch-issue", 409, "conflict")]
    [InlineData("patch-issue", 428, "precondition_required")]
    [InlineData("patch-issue", 422, "validation_failed")]
    [InlineData("issue", 404, "not_found")]
    [InlineData("issue", 500, "internal_error")]
    [InlineData("queue", 500, "internal_error")]
    [InlineData("more", 429, "rate_limited")]
    [InlineData("counts", 403, "permission_denied")]
    [InlineData("counts", 404, "not_found")]
    [InlineData("reply", 429, "rate_limited")]
    [InlineData("delete-issue", 412, "precondition_failed")]
    [InlineData("delete-issue", 428, "precondition_required")]
    [InlineData("delete-issue", 404, "not_found")]
    [InlineData("forward", 409, "conflict")]
    [InlineData("forward", 409, "capability_disabled")]
    [InlineData("settings", 503, "dependency_unavailable")]
    [InlineData("patch-settings", 412, "precondition_failed")]
    [InlineData("patch-settings", 428, "precondition_required")]
    [InlineData("patch-settings", 422, "validation_failed")]
    [InlineData("kinds", 503, "dependency_unavailable")]
    [InlineData("connections", 403, "permission_denied")]
    [InlineData("connection", 404, "not_found")]
    [InlineData("create-connection", 409, "conflict")]
    [InlineData("create-connection", 401, "authentication_required")]
    [InlineData("patch-connection", 412, "precondition_failed")]
    [InlineData("patch-connection", 428, "precondition_required")]
    [InlineData("delete-connection", 412, "precondition_failed")]
    [InlineData("delete-connection", 428, "precondition_required")]
    [InlineData("delete-connection", 404, "not_found")]
    [InlineData("test-connection", 503, "dependency_unavailable")]
    public async Task ErrorsPreserveTheProblemAndRefreshValidatorWithoutReplayingWrites(string operation, int status, string type)
    {
        using var h = new Harness();
        var guarded = operation.StartsWith("patch-", StringComparison.Ordinal) || operation.StartsWith("delete-", StringComparison.Ordinal);
        var response = Problem(status, type, "\"latest\"");
        if (status == 429) response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(12));
        h.Serve(response, guarded ? "\"seen\"" : null);
        var refreshes = 0;
        h.Kit.Client.SetTokenRefresher(_ => { refreshes++; return Task.FromResult(true); });
        var error = await Assert.ThrowsAsync<ApiException>(() => Send(h, operation));
        Assert.Equal((status, type, "Action refused", "Please review the current issue."), (error.StatusCode, error.ProblemType, error.ProblemTitle, error.ProblemDetail));
        Assert.Equal(status == 429 ? 12.0 : null, error.RetryAfterSeconds);
        Assert.Equal(status == 412 ? "\"latest\"" : null, error.CurrentETag);
        Assert.Equal(status == 412, AdminIssuesApi.IsEditConflict(error));
        Assert.Single(h.Kit.Http.Requests);
        Assert.Equal(0, refreshes);
    }

    [Theory]
    [InlineData("create-connection")]
    [InlineData("patch-connection")]
    public async Task TrackerValidationSeparatesTheFormErrorFromFieldsAndKeepsTheFirstErrorForEachField(string operation)
    {
        using var h = new Harness();
        h.Serve(Problem(422, "validation_failed", fields: """
            [{"location":"body.config.project","code":"missing","detail":"Enter a project."},
             {"location":"body.name","code":"missing","detail":"Enter a name."},
             {"location":"body.base_url","code":"invalid","detail":"Enter an address."},
             {"location":"body.config.project","code":"invalid","detail":"Second detail."},
             {"location":"body","code":"invalid","detail":"The form failed validation."},
             {"location":"body.","code":"invalid","detail":"Empty key."},
             {"location":"path.id","code":"invalid","detail":"Bad path."}]
            """), operation == "patch-connection" ? "\"seen\"" : null);
        var error = await Assert.ThrowsAsync<ApiException>(() => Send(h, operation));
        Assert.Equal(7, error.FieldErrors.Count);
        var fields = AdminIssuesApi.IssueTrackerFieldErrors(error);
        Assert.Equal(3, fields.Count);
        Assert.Equal("Enter a project.", fields["config.project"]);
        Assert.Equal("Enter a name.", fields["name"]);
        Assert.Equal("Enter an address.", fields["base_url"]);
        Assert.Equal("The form failed validation.", AdminIssuesApi.IssueTrackerFormError(error));
    }

    [Fact]
    public async Task CommandsRequireTheirSpecificSuccessStatusAndEscapeOpaqueIds()
    {
        using var h = new Harness();
        h.Serve(new HttpResponseMessage(HttpStatusCode.OK));
        await Assert.ThrowsAsync<InvalidDataException>(() => h.Api.ForwardIssueAsync(h.Owner, "opaque/id & more"));
        Request(h, "POST /api/v2/admin/issues/opaque%2Fid%20%26%20more/forward");
        h.Serve(new HttpResponseMessage(HttpStatusCode.Accepted), "\"seen\"");
        await Assert.ThrowsAsync<InvalidDataException>(() => h.Api.DeleteIssueAsync(h.Owner, "i1", "\"seen\""));
    }

    private static Task Send(Harness h, string operation) => operation switch
    {
        "queue" => h.Api.ListQueueAsync(h.Owner, new()),
        "more" => h.Api.ListQueueAsync(h.Owner, new(), "next"),
        "counts" => h.Api.GetCountsAsync(h.Owner),
        "issue" => h.Api.GetIssueAsync(h.Owner, "i1"),
        "patch-issue" => h.Api.UpdateIssueAsync(h.Owner, "i1", "\"seen\"", new("open")),
        "reply" => h.Api.ReplyAsync(h.Owner, "i1", new("Reply")),
        "delete-issue" => h.Api.DeleteIssueAsync(h.Owner, "i1", "\"seen\""),
        "forward" => h.Api.ForwardIssueAsync(h.Owner, "i1"),
        "settings" => h.Api.GetSettingsAsync(h.Owner),
        "patch-settings" => h.Api.UpdateSettingsAsync(h.Owner, "\"seen\"", new(Enabled: false)),
        "kinds" => h.Api.ListAvailableTrackersAsync(h.Owner),
        "connections" => h.Api.ListTrackerConnectionsAsync(h.Owner),
        "connection" => h.Api.GetTrackerConnectionAsync(h.Owner, "c1"),
        "create-connection" => h.Api.CreateTrackerConnectionAsync(h.Owner, new() { PluginId = "plugin-1", CapabilityId = "tracker" }),
        "patch-connection" => h.Api.UpdateTrackerConnectionAsync(h.Owner, "c1", "\"seen\"", new() { Name = "Tracker" }),
        "delete-connection" => h.Api.DeleteTrackerConnectionAsync(h.Owner, "c1", "\"seen\""),
        "test-connection" => h.Api.TestTrackerConnectionAsync(h.Owner, "c1"),
        _ => throw new ArgumentOutOfRangeException(nameof(operation)),
    };

    private static void Request(Harness h, string expected, string? body = null)
    {
        Assert.Equal(expected, h.Kit.Http.Requests.Last());
        if (body == null)
        {
            Assert.Empty(h.Kit.Http.Bodies.Last());
            return;
        }
        using var actual = JsonDocument.Parse(h.Kit.Http.Bodies.Last()!);
        using var expectedBody = JsonDocument.Parse(body);
        Assert.True(JsonElement.DeepEquals(expectedBody.RootElement, actual.RootElement), "The JSON request must match the wire contract.");
    }

    private static AdminIssueActivity ExpectedActivity => new()
    {
        Id = "a1", Kind = "status", Audience = "report", Author = "admin", AuthorName = "Admin", Body = "Fixed",
        ReportId = "r1", StatusFrom = "open", StatusTo = "resolved", CreatedAt = At(30),
    };

    private static DateTimeOffset At(int day) => new(2026, 11, day, 12, 0, 0, TimeSpan.Zero);

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK, string? tag = null)
    {
        var response = AdminMonitorKit.Json(json, status);
        if (tag != null) response.Headers.ETag = new EntityTagHeaderValue(tag);
        return response;
    }

    private static HttpResponseMessage Problem(int status, string type, string? tag = null, string fields = "[]")
    {
        var response = Json($$"""
            {"type":"https://silo.invalid/docs/api/v2/problems/{{type}}","title":"Action refused",
             "detail":"Please review the current issue.","status":{{status}},"errors":{{fields}}}
            """, (HttpStatusCode)status, tag);
        response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/problem+json");
        return response;
    }
}
