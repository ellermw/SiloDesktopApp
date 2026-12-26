using System.Net;
using System.Text;
using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

public sealed class CurrentPlaybackQualityTests
{
    [Fact]
    public async Task RejectedCellularKeysFallBackToMainSettingsIncludingBuffering()
    {
        using var scope = new Fixture(); scope.Wire.RejectCellular = true;
        var preferences = await PlaybackQualityPreferences.ReadAsync(scope.Client, "auto", CancellationToken.None, includeBuffering: true, metered: true);
        Assert.Equal("1080p", preferences.Quality); Assert.Equal(3500, preferences.BandwidthCapKbps);
        Assert.Equal("always", preferences.BufferingQualityMode);
        Assert.Equal(2, scope.Wire.CellularReads);
    }
    [Fact]
    public async Task OlderServerRejectingCellularKeysUsesMainSettings()
    {
        using var scope = new Fixture(); scope.Manager.IsMeteredConnection = () => true;
        scope.Wire.ContractRevision = 19;
        scope.Wire.RejectCellular = true;
        var preferences = await scope.Manager.ResolveQualityPreferencesAsync();
        Assert.Equal("1080p", preferences.Quality); Assert.Equal(3500, preferences.BandwidthCapKbps);
        Assert.Equal(0, scope.Wire.CellularReads);
    }

    [Fact]
    public async Task OlderContractWithMissingCellularRowsUsesMainSettingsIncludingBuffering()
    {
        using var scope = new Fixture(); scope.Wire.ContractRevision = 19; scope.Wire.OmitCellular = true;
        var preferences = await PlaybackQualityPreferences.ReadAsync(scope.Client, "2160p", CancellationToken.None, includeBuffering: true, metered: true);
        Assert.Equal("1080p", preferences.Quality);
        Assert.Equal(3500, preferences.BandwidthCapKbps);
        Assert.Equal("always", preferences.BufferingQualityMode);
        Assert.Equal(0, scope.Wire.CellularReads);
    }

    [Theory]
    [InlineData(404)]
    [InlineData(405)]
    [InlineData(501)]
    public async Task MissingContractCapabilitiesUsesMainSettings(int statusCode)
    {
        using var scope = new Fixture(); scope.Wire.ContractStatus = (HttpStatusCode)statusCode;
        var preferences = await PlaybackQualityPreferences.ReadAsync(scope.Client, "2160p", CancellationToken.None, metered: true);
        Assert.Equal("1080p", preferences.Quality);
        Assert.Equal(3500, preferences.BandwidthCapKbps);
        Assert.Equal(0, scope.Wire.CellularReads);
    }

    [Theory]
    [InlineData(429)]
    [InlineData(500)]
    [InlineData(503)]
    public async Task FailedStandaloneContractProbeStartsWithPreparedMainSettings(int statusCode)
    {
        using var scope = new Fixture(); scope.Wire.ContractStatus = (HttpStatusCode)statusCode;
        scope.Manager.IsMeteredConnection = () => true;
        var preferences = await PlaybackQualityPreferences.ReadAsync(scope.Client, "2160p", CancellationToken.None, metered: true);
        await scope.Manager.StartSessionAsync(42, preferences: preferences);
        Assert.Equal("1080p", scope.Wire.Start!.Value.GetProperty("quality_preference").GetString());
        Assert.Equal(3500, scope.Wire.Start.Value.GetProperty("bandwidth_cap_kbps").GetInt32());
        Assert.Equal(0, scope.Wire.CellularReads);
    }

    [Theory]
    [InlineData(429, 0)]
    [InlineData(500, 12.5)]
    [InlineData(503, 57.5)]
    public async Task FailedContractProbeDuringStartDoesNotBypassMeteredSettings(int statusCode, double waitSeconds)
    {
        var clock = new PlaybackStartRetryTests.StartClock();
        using var scope = new Fixture(clock); scope.Wire.ContractStatus = (HttpStatusCode)statusCode;
        scope.Manager.IsMeteredConnection = () => true;
        var error = await Assert.ThrowsAsync<ApiException>(() => scope.Manager.StartSessionAsync(42));
        Assert.Equal(statusCode, error.StatusCode);
        Assert.Equal(waitSeconds, clock.WaitSeconds.Sum());
        Assert.Equal(0, scope.Wire.SettingsReads);
        Assert.Null(scope.Wire.Start);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ContractProbeTransportFailureUsesMainSettingsIncludingBuffering(bool timeout)
    {
        using var scope = new Fixture();
        scope.Wire.ContractFailure = timeout ? new TimeoutException() : new HttpRequestException();
        var preferences = await PlaybackQualityPreferences.ReadAsync(scope.Client, "2160p", CancellationToken.None, includeBuffering: true, metered: true);
        Assert.Equal("1080p", preferences.Quality);
        Assert.Equal(3500, preferences.BandwidthCapKbps);
        Assert.Equal("always", preferences.BufferingQualityMode);
        Assert.Equal(0, scope.Wire.CellularReads);
    }

    [Fact]
    public async Task ContractProbeHttpClientTimeoutUsesMainSettings()
    {
        using var scope = new Fixture();
        scope.Wire.ContractFailure = new TaskCanceledException("Probe timed out.", new TimeoutException());
        var preferences = await PlaybackQualityPreferences.ReadAsync(scope.Client, "2160p", CancellationToken.None, metered: true);
        Assert.Equal("1080p", preferences.Quality);
        Assert.Equal(3500, preferences.BandwidthCapKbps);
        Assert.Equal(0, scope.Wire.CellularReads);
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    public async Task ContractProbeAuthorizationFailureStillAbortsPlayback(int statusCode)
    {
        using var scope = new Fixture(); scope.Wire.ContractStatus = (HttpStatusCode)statusCode;
        scope.Manager.IsMeteredConnection = () => true;
        var error = await Assert.ThrowsAsync<ApiException>(() => scope.Manager.StartSessionAsync(42));
        Assert.Equal(statusCode, error.StatusCode);
        Assert.Equal(0, scope.Wire.SettingsReads);
        Assert.Null(scope.Wire.Start);
    }

    [Fact]
    public async Task ContractProbeCancellationStillAbortsPlayback()
    {
        using var scope = new Fixture(); scope.Wire.ContractFailure = new OperationCanceledException();
        scope.Manager.IsMeteredConnection = () => true;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scope.Manager.StartSessionAsync(42));
        Assert.Equal(0, scope.Wire.SettingsReads);
        Assert.Null(scope.Wire.Start);
    }

    [Theory]
    [InlineData(404)]
    [InlineData(405)]
    [InlineData(501)]
    public async Task MeteredMissingOlderSettingsEndpointUsesLegacyPreferenceWithoutInventingCap(int statusCode)
    {
        using var scope = new Fixture(); scope.Wire.SettingsStatus = (HttpStatusCode)statusCode;
        var preferences = await PlaybackQualityPreferences.ReadAsync(scope.Client, "2160p", CancellationToken.None, metered: true);
        Assert.Equal("2160p", preferences.Quality);
        Assert.Null(preferences.BandwidthCapKbps);
    }

    [Fact]
    public async Task MeteredStartWithoutSettingsEndpointUsesLegacyPreferenceWithoutInventingCap()
    {
        using var scope = new Fixture(); scope.Wire.MissingSettings = true;
        scope.Manager.IsMeteredConnection = () => true;
        await scope.Manager.StartSessionAsync(42);
        Assert.Equal("720p", scope.Wire.Start!.Value.GetProperty("quality_preference").GetString());
        Assert.True(!scope.Wire.Start.Value.TryGetProperty("bandwidth_cap_kbps", out var cap) || cap.ValueKind == JsonValueKind.Null);
    }
    [Fact]
    public async Task MeteredStartUsesCellularQualityAndBitrate()
    {
        using var scope = new Fixture();
        scope.Manager.IsMeteredConnection = () => true;
        await scope.Manager.StartSessionAsync(42);
        Assert.Equal("720p", scope.Wire.Start!.Value.GetProperty("quality_preference").GetString());
        Assert.Equal(2000, scope.Wire.Start.Value.GetProperty("bandwidth_cap_kbps").GetInt32());
    }

    [Fact]
    public async Task NetworkChangeDuringSettingsReadResolvesCurrentConnection()
    {
        using var scope = new Fixture();
        var metered = false;
        scope.Manager.IsMeteredConnection = () => metered;
        scope.Wire.BeforeSettingsReply = () => metered = true;
        await scope.Manager.StartSessionAsync(42);
        Assert.Equal("720p", scope.Wire.Start!.Value.GetProperty("quality_preference").GetString());
        Assert.Equal(2, scope.Wire.SettingsReads);
    }

    [Fact]
    public async Task MissingCellularRowsUseContractDefaultsRatherThanMainLimit()
    {
        using var scope = new Fixture(); scope.Wire.OmitCellular = true;
        scope.Manager.IsMeteredConnection = () => true;
        var preferences = await scope.Manager.ResolveQualityPreferencesAsync();
        Assert.Equal("auto", preferences.Quality);
        Assert.Equal(10000, preferences.BandwidthCapKbps);
    }
    [Fact]
    public async Task ConnectionTransitionsUseIndependentQualityPairs()
    {
        using var scope = new Fixture(); var metered = false;
        scope.Manager.IsMeteredConnection = () => metered;
        var main = await scope.Manager.ResolveQualityPreferencesAsync();
        metered = true; var cellular = await scope.Manager.ResolveQualityPreferencesAsync();
        metered = false; var restored = await scope.Manager.ResolveQualityPreferencesAsync();
        Assert.Equal(("1080p", (int?)3500), (main.Quality, main.BandwidthCapKbps));
        Assert.Equal(("720p", (int?)2000), (cellular.Quality, cellular.BandwidthCapKbps));
        Assert.Equal((main.Quality, main.BandwidthCapKbps), (restored.Quality, restored.BandwidthCapKbps));
    }

    [Fact]
    public async Task ExplicitUncappedCellularValueDoesNotReuseMainOrDefaultBitrate()
    {
        using var scope = new Fixture(); scope.Manager.IsMeteredConnection = () => true;
        scope.Wire.CellularCap = null; scope.Wire.CellularQuality = "hd";
        var preferences = await scope.Manager.ResolveQualityPreferencesAsync();
        Assert.Equal("720p", preferences.Quality); Assert.Null(preferences.BandwidthCapKbps);
    }
    [Fact]
    public async Task CanonicalQualityAndCapReachStartAndRemainThroughManualQualityChange()
    {
        using var scope = new Fixture();
        await scope.Manager.StartSessionAsync(42);
        Assert.Equal("1080p", scope.Wire.Start!.Value.GetProperty("quality_preference").GetString());
        Assert.Equal("1080p", scope.Manager.QualityPreference);
        Assert.Equal("auto", scope.Manager.CurrentSession!.ActiveQuality); // Direct source delivery does not claim a transcoded tier.
        Assert.Equal(3500, scope.Wire.Start.Value.GetProperty("bandwidth_cap_kbps").GetInt32());
        await scope.Manager.ReplanQualityAsync("auto", 17);
        Assert.Equal("auto", scope.Wire.Replan!.Value.GetProperty("quality_preference").GetString());
        Assert.Equal(3500, scope.Wire.Replan.Value.GetProperty("bandwidth_cap_kbps").GetInt32());
    }

    [Theory]
    [InlineData("original")]
    [InlineData("source")]
    [InlineData("max")]
    public async Task RetiredSourceAliasesSendAuto(string alias)
    {
        using var scope = new Fixture();
        await scope.Manager.StartSessionAsync(42, qualityPreference: alias);
        Assert.Equal("auto", scope.Wire.Start!.Value.GetProperty("quality_preference").GetString());
    }

    [Fact]
    public async Task MissingOlderSettingsEndpointUsesLegacyPreferenceWithoutInventingCap()
    {
        using var scope = new Fixture(); scope.Wire.MissingSettings = true;
        await scope.Manager.StartSessionAsync(42);
        Assert.Equal("720p", scope.Wire.Start!.Value.GetProperty("quality_preference").GetString());
        Assert.True(!scope.Wire.Start.Value.TryGetProperty("bandwidth_cap_kbps", out var cap) || cap.ValueKind == JsonValueKind.Null);
    }

    [Fact]
    public async Task RetiredProfileCannotStartPlaybackAfterSettingsReply()
    {
        using var scope = new Fixture();
        scope.Wire.BeforeSettingsReply = () => scope.Client.SetProfile("replacement");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scope.Manager.StartSessionAsync(42));
        Assert.Null(scope.Wire.Start);
    }

    [Fact]
    public async Task SourceMetadataIdentifiesCroppedTierWithoutOriginalMenuRung()
    {
        using var scope = new Fixture(); scope.Wire.Cropped = true;
        var result = await scope.Manager.StartSessionAsync(42, qualityPreference: "2160p-medium");
        Assert.Equal("2160p-medium", result.ActiveQuality);
    }

    [Fact]
    public void Revision20DeviceEditorsIncludeCellularPairAndExcludeOriginal()
    {
        var definitions = DeviceSettingDisplay.ForRevision(20);
        Assert.Contains(definitions, d => d.Key == "playback.cellular_preferred_quality");
        Assert.Contains(definitions, d => d.Key == "playback.cellular_max_bitrate_kbps");
        Assert.DoesNotContain(definitions.Single(d => d.Key == "playback.preferred_quality").Options, option => option.Value == "original");
        Assert.DoesNotContain(DeviceSettingDisplay.ForRevision(19), d => d.Key.StartsWith("playback.cellular_", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ResolvedPreferencesAreReusedForVersionChoiceAndStart()
    {
        using var scope = new Fixture();
        var preferences = await scope.Manager.ResolveQualityPreferencesAsync();
        var best = scope.Manager.SelectBestVersion([new() { FileId = 1, Resolution = "720p" }, new() { FileId = 2, Resolution = "1080p" }], preferences.Quality);
        Assert.Equal(2, best!.FileId);
        await scope.Manager.StartSessionAsync(best.FileId, preferences: preferences);
        Assert.Equal(1, scope.Wire.SettingsReads);
        await scope.Manager.ReplanAudioAsync(1, 20);
        Assert.Equal(3500, scope.Wire.Replan!.Value.GetProperty("bandwidth_cap_kbps").GetInt32());
    }

    [Fact]
    public void SharedQualityOptionsKeepServerNamesAndSkipMenusWithoutFixedTiers()
    {
        Assert.Empty(PlaybackQualityPreferences.MenuOptions([]));
        Assert.Empty(PlaybackQualityPreferences.MenuOptions([new() { Label = "original", PreservesSource = true }]));
        var options = PlaybackQualityPreferences.MenuOptions([new() { Label = "original", PreservesSource = true }, new() { Label = "1080p-medium", DisplayName = "Full HD" }]);
        Assert.Equal(new[] { "auto", "1080p-medium" }, options.Select(option => option.Label));
        Assert.Equal("Full HD", options[1].DisplayName);
    }

    private sealed class Fixture : IDisposable
    {
        public readonly Wire Wire = new();
        public readonly SiloApiClient Client;
        public readonly PlaybackManager Manager;
        private readonly AuthService _auth;
        public Fixture(TimeProvider? clock = null)
        {
            Client = new(new HttpClient(Wire)); Client.SetBaseUrl("https://quality-fixture.invalid");
            _auth = new(Client, new AuthApi(Client));
            _auth.SetCurrentUser(new() { Id = "fixture", Role = "user" });
            _auth.SelectProfile("fixture", profile: new() { Id = "fixture", QualityPreference = "720p" });
            Manager = new(new PlaybackApi(Client) { StartRetryClock = clock ?? TimeProvider.System }, new CatalogApi(Client), _auth, Client);
        }
        public void Dispose() { Manager.Dispose(); _auth.Dispose(); }
    }

    private sealed class Wire : HttpMessageHandler
    {
        public JsonElement? Start, Replan;
        public bool MissingSettings, Cropped, OmitCellular, RejectCellular;
        public string CellularQuality = "720p";
        public int? CellularCap = 2000;
        public int SettingsReads, CellularReads;
        public int ContractRevision = 20;
        public HttpStatusCode? ContractStatus, SettingsStatus;
        public Exception? ContractFailure;
        public Action? BeforeSettingsReply;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/v2/settings/contract/capabilities")
            {
                if (ContractFailure is { } failure) throw failure;
                return ContractStatus is { } contractStatus
                    ? new(contractStatus) { Content = new StringContent("{}") }
                    : Json(JsonSerializer.Serialize(new { api_version = 1, manifest_revision = ContractRevision, supports_batched_effective = true }));
            }
            if (path == "/api/v2/settings/values/effective")
            {
                SettingsReads++;
                if (request.RequestUri!.Query.Contains("cellular", StringComparison.Ordinal))
                {
                    CellularReads++;
                    if (RejectCellular) return new(HttpStatusCode.UnprocessableEntity) { Content = new StringContent("{}") };
                }
                if (SettingsStatus is { } settingsStatus) return new(settingsStatus) { Content = new StringContent("{}") };
                BeforeSettingsReply?.Invoke();
                if (MissingSettings) return new(HttpStatusCode.NotFound) { Content = new StringContent("{}") };
                return Json(OmitCellular
                    ? """{"items":[{"key":"playback.preferred_quality","value":"1080p"},{"key":"playback.max_bitrate_kbps","value":3500},{"key":"playback.buffering_quality_mode","value":"always"}]}"""
                    : JsonSerializer.Serialize(new { items = new object[] {
                        new { key = "playback.buffering_quality_mode", value = "always" },
                        new { key = "playback.preferred_quality", value = "1080p" },
                        new { key = "playback.max_bitrate_kbps", value = 3500 },
                        new { key = "playback.cellular_preferred_quality", value = CellularQuality },
                        new { key = "playback.cellular_max_bitrate_kbps", value = CellularCap } } }));
            }
            if (path == "/api/v2/playback/capabilities")
                return Json("""{"allowed":true,"state":"available","protocol_versions":[3],"features":["fixed_media_file_v1"],"installation_id":"11111111-1111-4111-8111-111111111111"}""");
            if (path == "/api/v2/playback/start" || path.EndsWith("/replan", StringComparison.Ordinal))
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                if (path.EndsWith("/start", StringComparison.Ordinal)) Start = body.RootElement.Clone(); else Replan = body.RootElement.Clone();
                var decision = """{"protocol_version":3,"outcome":"playable","session_id":"session","playback_plan":{"plan_id":"plan","plan_attempt_key":"plan-key","session_id":"session","delivery":"original_http","stream":{"url":"/stream"},"source":{"media_file_id":42,"height":1540,"bitrate_kbps":20000},"timeline":{"can_seek_anywhere":true},"available_qualities":[{"label":"2160p-medium","height":2160,"bitrate_kbps":25000}],"effective_recipe":{}}}""";
                if (Cropped) decision = decision.Replace("original_http", "server_transcode_hls").Replace("\"effective_recipe\":{}", "\"effective_recipe\":{\"height\":1540,\"bitrate_kbps\":3500}");
                return Json(decision);
            }
            return Json("""{"outcome":"applied"}""");
        }
        private static HttpResponseMessage Json(string value) => new(HttpStatusCode.OK) { Content = new StringContent(value, Encoding.UTF8, "application/json") };
    }
}
