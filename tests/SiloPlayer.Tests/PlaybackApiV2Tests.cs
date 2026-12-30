using System.Net;
using System.Text;
using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

public sealed class PlaybackApiV2Tests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MultipartStartReplanAndReplacementUseTheNegotiatedTimeline(bool advertised)
    {
        var handler = new FixtureHandler { AdvertiseMultipart = advertised, ReplaceOnReplan = true };
        using var http = new HttpClient(handler);
        var client = new SiloApiClient(http); client.SetBaseUrl("https://example.test");
        using var auth = new AuthService(client, new AuthApi(client));
        using var manager = new PlaybackManager(new PlaybackApi(client), new CatalogApi(client), auth, client);
        var first = new FileVersion { FileId = 41, Duration = 300 };
        var second = new FileVersion { FileId = 42, Duration = 180 };
        manager.UseWatchDetail(new()
        {
            Type = "movie", Versions = [first, second], UserData = new() { PositionSeconds = 312.5, Played = true },
            PlaybackVariants = [new() { Parts =
                [new() { PartIndex = 2, Versions = [second] }, new() { PartIndex = 1, Versions = [first] }] }],
        });

        var start = await manager.StartSessionAsync(first.FileId, 312.5, videoStartIntent: VideoStartIntent.Resume);
        Assert.Equal(second.FileId, start.MediaFileId);
        Assert.Equal(12.5, start.Position);
        Assert.Equal(advertised, manager.UsesMultipartTimeline);
        await manager.ReplanSeekAsync(21);
        var replacement = await manager.StartReplacementSessionAsync(second.FileId, 25);
        Assert.Equal(second.FileId, replacement.MediaFileId);
        await manager.StopSessionAsync(28, true);

        var features = advertised
            ? """["playback_plan_v3","plan_invalidated_v1","subrip_sidecar_v1","multipart_item_timeline_v1"]"""
            : """["playback_plan_v3","plan_invalidated_v1","subrip_sidecar_v1"]""";
        var starts = handler.Requests.Where(request => request.Path.EndsWith("/start")).Select(request => request.Body).ToArray();
        Assert.Equal(3, starts.Length);
        Assert.All(starts, startBody => Assert.Equal(features, startBody.GetProperty("client_features").GetRawText()));
        Assert.Equal("\"41\"", starts[0].GetProperty("file_id").GetRawText());
        if (advertised) Assert.False(starts[0].TryGetProperty("start_position", out _));
        else Assert.Equal("312.5", starts[0].GetProperty("start_position").GetRawText());
        Assert.Equal("21", starts[1].GetProperty("start_position").GetRawText());
        Assert.Equal("25", starts[2].GetProperty("start_position").GetRawText());
        Assert.All(starts.Skip(1), startBody => Assert.Equal("\"42\"", startBody.GetProperty("file_id").GetRawText()));
        var replan = Assert.Single(handler.Requests.Where(request => request.Path.EndsWith("/replan"))).Body;
        Assert.Equal(advertised ? """["playback_plan_v3","multipart_item_timeline_v1"]""" : """["playback_plan_v3"]""",
            replan.GetProperty("client_features").GetRawText());
        Assert.Equal("21", replan.GetProperty("position_seconds").GetRawText());
        var final = Assert.Single(handler.Requests.Where(request => request.Method == HttpMethod.Delete &&
            request.Path.EndsWith("/" + replacement.SessionId))).Body;
        Assert.Equal("28", final.GetProperty("position").GetRawText());
        Assert.True(final.GetProperty("is_paused").GetBoolean());
    }

    [Theory]
    [InlineData(false, VideoStartIntent.FromStart, "42", 0)]
    [InlineData(true, VideoStartIntent.FromStart, "41", 0)]
    [InlineData(false, VideoStartIntent.FilePosition, "42", 17)]
    [InlineData(true, VideoStartIntent.FilePosition, "42", 17)]
    public async Task MultipartExplicitStartUsesTheRequestedFileClock(bool advertised, VideoStartIntent intent, string file, double position)
    {
        var handler = new FixtureHandler { AdvertiseMultipart = advertised };
        using var http = new HttpClient(handler);
        var client = new SiloApiClient(http); client.SetBaseUrl("https://example.test");
        using var auth = new AuthService(client, new AuthApi(client));
        using var manager = new PlaybackManager(new PlaybackApi(client), new CatalogApi(client), auth, client);
        var first = new FileVersion { FileId = 41 };
        var second = new FileVersion { FileId = 42 };
        manager.UseWatchDetail(new()
        {
            Versions = [first, second], PlaybackVariants = [new() { Parts =
                [new() { PartIndex = 2, Versions = [second] }, new() { PartIndex = 1, Versions = [first] }] }],
        });
        await manager.StartSessionAsync(second.FileId, position, forceStartPosition: true, videoStartIntent: intent);
        var start = Assert.Single(handler.Requests.Where(request => request.Path.EndsWith("/start"))).Body;
        Assert.Equal(file, start.GetProperty("file_id").GetString());
        Assert.Equal(position, start.GetProperty("start_position").GetDouble());
        await manager.StopSessionAsync();
    }

    [Fact]
    public async Task MultipartFileRewriteDropsTheOriginalFilesTrackIndices()
    {
        var handler = new FixtureHandler { AdvertiseMultipart = true };
        var api = CreateApi(handler);
        var request = new PlaybackStartRequestV3
        {
            FileId = 42, StartPosition = 0, AudioTrackIndex = 3, SubtitleTrackIndex = 4,
            ClientFeatures = [PlaybackStartRequestV3.MultipartTimelineFeature], MultipartStart = (41, 0),
        };
        await api.StartPlaybackV3Async(request);
        var start = Assert.Single(handler.Requests.Where(entry => entry.Path.EndsWith("/start"))).Body;
        Assert.Equal("41", start.GetProperty("file_id").GetString());
        Assert.False(start.TryGetProperty("audio_track_index", out _));
        Assert.False(start.TryGetProperty("subtitle_track_index", out _));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task EveryStartOfAChannelsProgramSaysSoAndNoOtherStartDoes(bool channel, bool pinned)
    {
        var handler = new FixtureHandler { FixedSource = true, AdvertiseMultipart = true, ReplaceOnReplan = true };
        using var http = new HttpClient(handler);
        var client = new SiloApiClient(http); client.SetBaseUrl("https://example.test");
        using var auth = new AuthService(client, new AuthApi(client));
        using var manager = new PlaybackManager(new PlaybackApi(client), new CatalogApi(client), auth, client)
            { ForChannel = channel, SourceVersionPinned = pinned };
        manager.UseWatchDetail(new() { Type = "movie", Versions = [new() { FileId = 42 }], UserData = new() { PositionSeconds = 900 } });
        await manager.StartSessionAsync(42, 2045.25, forceStartPosition: true, videoStartIntent: VideoStartIntent.FilePosition);
        // The server asks for a new session in place of the replan, and then the player asks for one.
        await manager.ReplanSeekAsync(2100);
        await manager.StartReplacementSessionAsync(42, 2150);
        await manager.StopSessionAsync();

        var starts = handler.Requests.Where(entry => entry.Path.EndsWith("/start")).Select(entry => entry.Body).ToArray();
        Assert.Equal(3, starts.Length);
        Assert.Equal([2045.25, 2100, 2150], starts.Select(start => start.GetProperty("start_position").GetDouble()));
        // A replacement requested by the seek replan always keeps the accepted file.
        Assert.Equal([!pinned, false, !pinned], starts.Select(start => start.GetProperty("allow_alternate_versions").GetBoolean()));
        Assert.All(starts, start =>
        {
            Assert.Equal(channel, start.TryGetProperty("origin", out var origin));
            Assert.Equal(channel, start.TryGetProperty("progress_persistence", out var progress));
            if (!channel) return;
            Assert.Equal("tv", origin.GetString());
            Assert.Equal("client", progress.GetString());
            Assert.DoesNotContain(start.GetProperty("client_features").EnumerateArray(), feature => feature.GetString() == PlaybackStartRequestV3.MultipartTimelineFeature);
        });
    }

    [Fact]
    public async Task ClientPersistedAudiobookStartKeepsItsPositionAndOmitsMultipartFeature()
    {
        var handler = new FixtureHandler { AdvertiseMultipart = true };
        using var http = new HttpClient(handler);
        var client = new SiloApiClient(http); client.SetBaseUrl("https://example.test");
        using var auth = new AuthService(client, new AuthApi(client));
        using var manager = new PlaybackManager(new PlaybackApi(client), new CatalogApi(client), auth, client);
        manager.UseWatchDetail(new() { Type = "audiobook", Versions =
            [new() { FileId = 42, PresentationPartIndex = 2, PresentationPartTotal = 2 }] });
        await manager.StartSessionAsync(42, 29, disableProgressPersistence: true, videoStartIntent: VideoStartIntent.Resume);
        var start = Assert.Single(handler.Requests.Where(entry => entry.Path.EndsWith("/start"))).Body;
        Assert.Equal("\"42\"", start.GetProperty("file_id").GetRawText());
        Assert.Equal("29", start.GetProperty("start_position").GetRawText());
        Assert.Equal("client", start.GetProperty("progress_persistence").GetString());
        Assert.DoesNotContain(start.GetProperty("client_features").EnumerateArray(),
            token => token.GetString() == PlaybackStartRequestV3.MultipartTimelineFeature);
        await manager.StopSessionAsync();
    }

    [Fact]
    public async Task NegotiatedStartKeepsMultipartProgressWhileTheEffectiveFileIsOutsideTheScopedInventory()
    {
        var handler = new FixtureHandler { AdvertiseMultipart = true };
        using var http = new HttpClient(handler);
        var client = new SiloApiClient(http); client.SetBaseUrl("https://example.test");
        using var auth = new AuthService(client, new AuthApi(client));
        using var manager = new PlaybackManager(new PlaybackApi(client), new CatalogApi(client), auth, client);
        manager.UseWatchDetail(new() { Type = "movie", PreparedLibraryId = 73, Versions =
            [new() { FileId = 41, PresentationPartIndex = 1, PresentationPartTotal = 2 }] });
        var start = await manager.StartSessionAsync(41, 312.5, videoStartIntent: VideoStartIntent.Resume);
        Assert.Equal(42, start.MediaFileId);
        Assert.True(manager.UsesMultipartTimeline);
        Assert.False(manager.IsFinalMultipartPart);
        await manager.StopSessionAsync();
    }

    [Fact]
    public async Task InterruptedStartRetriesTheIdenticalAttemptAndBody()
    {
        var handler = new FixtureHandler { InterruptFirstStart = true };
        await CreateApi(handler).StartPlaybackV3Async(new PlaybackStartRequestV3 { FileId = 42 });
        var starts = handler.Requests.Where(r => r.Path.EndsWith("/start")).ToArray();
        Assert.Equal(2, starts.Length);
        Assert.Equal(starts[0].Body.GetRawText(), starts[1].Body.GetRawText());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AccessRefreshDuringStartRetryRetainsTheInitiatingIdentity(bool scoped)
    {
        var handler = new FixtureHandler { InterruptFirstStart = true };
        using var http = new HttpClient(handler);
        var client = new SiloApiClient(http); client.SetBaseUrl("https://example.test"); client.SetProfile("profile-1");
        var owner = client.CaptureIdentityContext();
        handler.FirstStartSent = () => client.InvalidateAccessContext();
        var decision = await new PlaybackApi(client).StartPlaybackV3Async(new() { FileId = 42, ProfileId = "profile-1" },
            expectedIdentityContext: scoped ? owner : null);
        Assert.NotNull(decision.PlaybackPlan);
        var starts = handler.Requests.Where(r => r.Path.EndsWith("/start")).ToArray();
        Assert.Equal(2, starts.Length);
        Assert.Equal(starts[0].Body.GetRawText(), starts[1].Body.GetRawText());
        Assert.All(handler.StartProfiles, profile => Assert.Equal("profile-1", profile));
    }

    [Fact]
    public async Task OrdinaryManagerStartSurvivesAccessRefreshDuringCapabilityPreparation()
    {
        var handler = new FixtureHandler();
        using var http = new HttpClient(handler);
        var client = new SiloApiClient(http); client.SetBaseUrl("https://example.test");
        using var auth = new AuthService(client, new AuthApi(client));
        using var manager = new PlaybackManager(new PlaybackApi(client), new CatalogApi(client), auth, client);
        var preferences = new PlaybackQualityPreferences(client.CaptureContext(), "auto", null);
        handler.CapabilityReturned = () => client.InvalidateAccessContext();
        await manager.StartSessionAsync(42, preferences: preferences);
        Assert.NotNull(manager.CurrentSession);
        Assert.Single(handler.Requests.Where(r => r.Path.EndsWith("/start")));
        await manager.StopSessionAsync();
    }

    [Fact]
    public async Task ScopedApiStartSurvivesAccessRefreshBeforeEntry()
    {
        var handler = new FixtureHandler();
        using var http = new HttpClient(handler);
        var client = new SiloApiClient(http); client.SetBaseUrl("https://example.test"); client.SetProfile("profile-1");
        client.SetAccessToken("fixture-before-refresh");
        var owner = client.CaptureIdentityContext();
        client.InvalidateAccessContext(); client.SetAccessToken("fixture-after-refresh");
        var decision = await new PlaybackApi(client).StartPlaybackV3Async(new() { FileId = 42, ProfileId = "profile-1" },
            expectedIdentityContext: owner);
        Assert.NotNull(decision.PlaybackPlan);
        Assert.Single(handler.Requests.Where(r => r.Path.EndsWith("/start")));
        Assert.Equal("profile-1", Assert.Single(handler.StartProfiles));
        Assert.Equal("fixture-after-refresh", Assert.Single(handler.StartTokens));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScopedManagerStartSurvivesAccessRefreshAtStartBoundary(bool afterPreparedReads)
    {
        var handler = new FixtureHandler();
        using var http = new HttpClient(handler);
        var client = new SiloApiClient(http); client.SetBaseUrl("https://example.test");
        using var auth = new AuthService(client, new AuthApi(client));
        auth.SelectProfile("profile-1", profile: new() { Id = "profile-1" });
        using var manager = new PlaybackManager(new PlaybackApi(client), new CatalogApi(client), auth, client);
        var owner = client.CaptureIdentityContext();
        var preferences = afterPreparedReads
            ? await manager.ResolveQualityPreferencesAsync(expectedContext: client.CaptureContext())
            : new PlaybackQualityPreferences(client.CaptureContext(), "auto", null);
        void RefreshAccess()
        {
            client.InvalidateAccessContext(); client.SetAccessToken("fixture-after-refresh");
        }
        if (afterPreparedReads) RefreshAccess();
        else handler.CapabilityReturned = RefreshAccess;
        await manager.StartSessionAsync(42, preferences: preferences, expectedIdentityContext: owner);
        Assert.NotNull(manager.CurrentSession);
        Assert.Single(handler.Requests.Where(r => r.Path.EndsWith("/start")));
        Assert.Single(handler.Requests.Where(r => r.Path.EndsWith("/capabilities")));
        Assert.Equal("profile-1", Assert.Single(handler.StartProfiles));
        Assert.Equal("fixture-after-refresh", Assert.Single(handler.StartTokens));
        await manager.StopSessionAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScopedManagerStartRejectsProfileDepartureAfterPreparation(bool returnToOriginalProfile)
    {
        var handler = new FixtureHandler();
        using var http = new HttpClient(handler);
        var client = new SiloApiClient(http); client.SetBaseUrl("https://example.test");
        using var auth = new AuthService(client, new AuthApi(client));
        auth.SelectProfile("profile-1", profile: new() { Id = "profile-1" });
        using var manager = new PlaybackManager(new PlaybackApi(client), new CatalogApi(client), auth, client);
        var owner = client.CaptureIdentityContext();
        var preferences = await manager.ResolveQualityPreferencesAsync(expectedContext: client.CaptureContext());
        client.SetProfile("replacement");
        if (returnToOriginalProfile) client.SetProfile("profile-1");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => manager.StartSessionAsync(42,
            preferences: preferences, expectedIdentityContext: owner));
        Assert.DoesNotContain(handler.Requests, r => r.Path.EndsWith("/start"));
        Assert.Single(handler.Requests.Where(r => r.Path.EndsWith("/capabilities")));
        Assert.Null(manager.CurrentSession);
    }

    [Fact]
    public async Task NonTransportCancellationIsNotRetriedAsAmbiguousDelivery()
    {
        var handler = new FixtureHandler { FirstStartSent = () => throw new OperationCanceledException("Owner changed.") };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CreateApi(handler).StartPlaybackV3Async(new() { FileId = 42 }));
        Assert.Single(handler.Requests.Where(r => r.Path.EndsWith("/start")));
    }

    [Fact]
    public async Task InstallationChangeRefreshesCapabilitiesAndCreatesNewAttempt()
    {
        var handler = new FixtureHandler { ChangeInstallationOnFirstStart = true };
        await CreateApi(handler).StartPlaybackV3Async(new PlaybackStartRequestV3 { FileId = 42 });
        var starts = handler.Requests.Where(r => r.Path.EndsWith("/start")).ToArray();
        Assert.Equal(2, starts.Length);
        Assert.NotEqual(starts[0].Body.GetProperty("playback_attempt_id").GetString(), starts[1].Body.GetProperty("playback_attempt_id").GetString());
        Assert.Equal(2, handler.Requests.Count(r => r.Path.EndsWith("/capabilities")));
    }

    [Fact]
    public async Task FixedSourceCapabilityPreventsAlternateVersionSubstitution()
    {
        var handler = new FixtureHandler { FixedSource = true };
        await CreateApi(handler).StartPlaybackV3Async(new PlaybackStartRequestV3 { FileId = 42 });
        Assert.False(handler.Requests.Last().Body.GetProperty("allow_alternate_versions").GetBoolean());
    }

    [Fact]
    public async Task StaleCapabilityResponseCannotStartOnADifferentServer()
    {
        var handler = new FixtureHandler();
        var client = new SiloApiClient(new HttpClient(handler));
        client.SetBaseUrl("https://example.test");
        handler.CapabilityReturned = () => client.SetBaseUrl("https://replacement.test");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new PlaybackApi(client).StartPlaybackV3Async(new PlaybackStartRequestV3 { FileId = 42 }));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task SubtitleMutationsUseStringIdsAndUnwrapTheJobEnvelope()
    {
        var handler = new FixtureHandler();
        var api = CreateApi(handler);
        await api.SearchSubtitlesAsync(42, ["eng"]);
        await api.DownloadSubtitleAsync(42, new SubtitleSearchResult { SubtitleId = "sub-1", Provider = "provider", Language = "eng" });
        var job = await api.GetSubtitleAiJobAsync(42);
        Assert.True(job.Id > 0);
        foreach (var request in handler.Requests.Where(r => r.Method == HttpMethod.Post))
            Assert.Equal("42", request.Body.GetProperty("media_file_id").GetString());
        Assert.False(handler.Requests[1].Body.TryGetProperty("format", out _));
    }

    [Fact]
    public async Task StartReadsInstallationAndUsesStringIdsWithTheOfficialDecisionFixture()
    {
        var handler = new FixtureHandler();
        var api = CreateApi(handler);
        var decision = await api.StartPlaybackV3Async(new PlaybackStartRequestV3 { FileId = 42, ProfileId = "profile-1" });
        Assert.Equal(42, decision.PlaybackPlan!.EffectiveMediaFileId);
        Assert.StartsWith("/api/v2/stream/", decision.PlaybackPlan.Stream.Url);
        Assert.Equal("/api/v2/playback/capabilities", handler.Requests[0].Path);
        var start = handler.Requests.Single(r => r.Path.EndsWith("/start"));
        Assert.Equal("42", start.Body.GetProperty("file_id").GetString());
        Assert.Equal(Installation, start.Body.GetProperty("installation_id").GetString());
    }

    [Fact]
    public async Task ProgressAndStopCarryIncreasingSequencesAndStableStopIdentity()
    {
        var handler = new FixtureHandler();
        var api = CreateApi(handler);
        var decision = await api.StartPlaybackV3Async(new PlaybackStartRequestV3 { FileId = 42 });
        var session = decision.SessionId!;
        await api.ReportProgressAsync(session, 120, false);
        await api.ReportProgressAsync(session, 60, true);
        await api.StopPlaybackAsync(session);
        await api.StopPlaybackAsync(session);
        var samples = handler.Requests.Where(r => r.Path.EndsWith("/progress")).ToArray();
        Assert.True(samples[1].Body.GetProperty("sequence").GetInt64() > samples[0].Body.GetProperty("sequence").GetInt64());
        var stops = handler.Requests.Where(r => r.Method == HttpMethod.Delete).ToArray();
        Assert.Equal(stops[0].Body.GetRawText(), stops[1].Body.GetRawText());
        Assert.True(Guid.TryParse(stops[0].Body.GetProperty("stop_id").GetString(), out _));
        Assert.Equal(60, stops[0].Body.GetProperty("position").GetDouble());
        Assert.Equal(Installation, stops[0].Body.GetProperty("installation_id").GetString());
    }

    [Fact]
    public async Task UnconfiguredPlaybackDoesNotSendAStart()
    {
        var handler = new FixtureHandler { Unconfigured = true };
        var api = CreateApi(handler);
        await Assert.ThrowsAsync<InvalidOperationException>(() => api.StartPlaybackV3Async(new PlaybackStartRequestV3 { FileId = 42 }));
        Assert.DoesNotContain(handler.Requests, r => r.Path.EndsWith("/start"));
    }

    private const string Installation = "11111111-1111-4111-8111-111111111111";
    [Theory]
    [InlineData("profile")]
    [InlineData("profile-return")]
    [InlineData("server")]
    [InlineData("server-return")]
    [InlineData("login")]
    [InlineData("logout")]
    [InlineData("pin-revoked")]
    public async Task RealIdentityChangesRejectOldPlaybackBeforeSendingProgress(string change)
    {
        var handler = new FixtureHandler();
        var client = new SiloApiClient(new HttpClient(handler));
        client.SetBaseUrl("https://example.test"); client.BeginAuthenticationSession("fixture-token"); client.SetProfile("profile", "fixture-pin");
        var api = new PlaybackApi(client);
        var started = await api.StartPlaybackV3Async(new() { FileId = 42 });
        switch (change)
        {
            case "profile": client.SetProfile("other"); break;
            case "profile-return": client.SetProfile("other"); client.SetProfile("profile", "fixture-pin"); break;
            case "server": client.SetBaseUrl("https://other.test"); break;
            case "server-return": client.SetBaseUrl("https://other.test"); client.SetBaseUrl("https://example.test"); break;
            case "login": client.BeginAuthenticationSession("new-fixture-token"); break;
            case "logout": client.ClearAuth(); break;
            case "pin-revoked":
                var read = client.CaptureContext();
                Assert.True(client.TryClearProfile(new(read.AuthenticationGeneration, read.RequestContextGeneration, "profile"))); break;
            default: throw new ArgumentOutOfRangeException(nameof(change), change, "Unknown identity change fixture.");
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => api.ReportProgressAsync(started.SessionId!, 60, false));
        Assert.DoesNotContain(handler.Requests, request => request.Path.EndsWith("/progress"));
    }

    private static PlaybackApi CreateApi(FixtureHandler handler)
    {
        var client = new SiloApiClient(new HttpClient(handler));
        client.SetBaseUrl("https://example.test");
        return new PlaybackApi(client);
    }

    private sealed class FixtureHandler : HttpMessageHandler
    {
        public bool Unconfigured { get; init; }
        public bool InterruptFirstStart { get; init; }
        public bool ChangeInstallationOnFirstStart { get; init; }
        public bool FixedSource { get; init; }
        public bool AdvertiseMultipart { get; init; }
        public bool ReplaceOnReplan { get; init; }
        public Action? CapabilityReturned { get; set; }
        public Action? FirstStartSent { get; set; }
        public List<string?> StartProfiles { get; } = [];
        public List<string?> StartTokens { get; } = [];
        public List<(HttpMethod Method, string Path, JsonElement Body)> Requests { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = request.Content == null ? "{}" : await request.Content.ReadAsStringAsync(ct);
            Requests.Add((request.Method, path, JsonDocument.Parse(body).RootElement.Clone()));
            if (path.EndsWith("/start"))
            {
                StartProfiles.Add(request.Headers.TryGetValues("X-Profile-Id", out var profiles) ? profiles.Single() : null);
                StartTokens.Add(request.Headers.Authorization?.Parameter);
            }
            if (path.EndsWith("/start") && Requests.Count(r => r.Path.EndsWith("/start")) == 1)
            {
                FirstStartSent?.Invoke();
                if (InterruptFirstStart) throw new HttpRequestException("Connection interrupted after dispatch");
                if (ChangeInstallationOnFirstStart) return new(HttpStatusCode.Conflict)
                {
                    Content = new StringContent("""{"type":"https://siloserver.org/docs/api/v2/problems/installation_changed","status":409,"detail":"Installation changed"}""", Encoding.UTF8, "application/problem+json")
                };
            }
            if (ReplaceOnReplan && path.EndsWith("/replan"))
                return new(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"outcome":"adaptation_unavailable","terminal":{"reason":"replacement_required","retryable":true}}""",
                        Encoding.UTF8, "application/json")
                };
            var fixture = path switch
            {
                "/api/v2/playback/capabilities" => Unconfigured ? "playback_capability_unconfigured" : "playback_capability_available",
                "/api/v2/playback/start" => "playback_start_opaque_ids",
                "/api/v2/subtitles/search" => "subtitles_search_partial",
                "/api/v2/subtitles/download" => "subtitle_download",
                "/api/v2/subtitles/ai/jobs/42" => "subtitle_ai_job_opaque_id",
                _ when path.EndsWith("/progress") => "playback_progress_applied",
                _ when request.Method == HttpMethod.Delete => "playback_stop_completed",
                _ => null
            };
            if (fixture == null) return new(HttpStatusCode.NotFound);
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "tests", "SiloPlayer.Tests", "Fixtures", "PlaybackV2"))) dir = dir.Parent;
            var json = File.ReadAllText(Path.Combine(dir!.FullName, "tests", "SiloPlayer.Tests", "Fixtures", "PlaybackV2", fixture + ".json"));
            if (path.EndsWith("/capabilities"))
            {
                if (FixedSource) json = json.Replace("\"sequenced_progress_v1\"", "\"sequenced_progress_v1\",\"fixed_media_file_v1\"");
                if (AdvertiseMultipart) json = json.Replace("\"sequenced_progress_v1\"", "\"sequenced_progress_v1\",\"multipart_item_timeline_v1\"");
                CapabilityReturned?.Invoke();
            }
            if (ReplaceOnReplan && path.EndsWith("/start"))
            {
                var startCount = StartProfiles.Count;
                json = json.Replace(Installation, $"11111111-1111-4111-8111-{startCount:D12}");
            }
            return new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }
}
