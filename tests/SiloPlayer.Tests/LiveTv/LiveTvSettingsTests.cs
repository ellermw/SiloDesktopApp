using System.Net;
using System.Text;
using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.LiveTv;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.LiveTv;

namespace SiloPlayer.Tests.LiveTv;

/// <summary>Official #7062: the Live TV buffer and the channel logos in a viewer's Settings and on a device's page.</summary>
public sealed class LiveTvSettingsTests
{
    private const string Full = """{"state":"available","allowed":true,"supported_modes":["scheduled","live"],"live_buffer_default_seconds":5,"revision":"1"}""";

    private static TvPlayCapabilities Document(string json)
        => JsonSerializer.Deserialize<TvPlayCapabilities>(json, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower })!;

    private static SettingsContractCapabilities Contract(int revision, int api = 1, bool batched = true)
        => new() { ApiVersion = api, Revision = revision, SupportsBatchedEffective = batched };

    private static ContractEffectiveSettingEntry Entry(string key, string value, string source)
        => new() { Key = key, Value = JsonDocument.Parse(value).RootElement.Clone(), Source = source };

    [Theory]
    [InlineData(Full, true, 5)]
    [InlineData("""{"state":"available","allowed":true,"supported_modes":["scheduled"],"live_buffer_default_seconds":5}""", true, null)]
    [InlineData("""{"state":"available","allowed":true,"supported_modes":["live"]}""", true, null)]
    [InlineData("""{"state":"available","allowed":false,"supported_modes":["live"],"live_buffer_default_seconds":5}""", false, null)]
    [InlineData("""{"state":"disabled","allowed":false,"supported_modes":["live"],"live_buffer_default_seconds":0}""", false, null)]
    [InlineData("""{"state":"not_configured","allowed":true,"supported_modes":[]}""", false, null)]
    [InlineData("{}", false, null)]
    public void TheCapabilityDocumentDecidesWhatIsOffered(string document, bool available, int? buffer)
    {
        Assert.Equal(available, LiveTvSettings.Available(Document(document)));
        Assert.Equal(buffer, LiveTvSettings.ServerBuffer(Document(document)));
    }

    [Fact]
    public void WithoutADocumentOrTheContractRevisionNothingIsOffered()
    {
        Assert.False(LiveTvSettings.Available(null));
        Assert.Null(LiveTvSettings.ServerBuffer(null));
        Assert.False(LiveTvSettings.LogosSupported(null));
        Assert.False(LiveTvSettings.LogosSupported(Contract(38)));
        Assert.False(LiveTvSettings.LogosSupported(Contract(39, api: 2)));
        Assert.False(LiveTvSettings.LogosSupported(Contract(39, batched: false)));
        Assert.True(LiveTvSettings.LogosSupported(Contract(39)));
        Assert.True(LiveTvSettings.LogosSupported(Contract(40)));
    }

    [Fact]
    public void AStoredAmountThisBuildDoesNotOfferIsShownAndKept()
    {
        Assert.Equal([0, 5, 10], LiveTvSettings.BufferChoices(null));
        Assert.Equal([0, 5, 10], LiveTvSettings.BufferChoices(10));
        Assert.Equal([0, 5, 7, 10], LiveTvSettings.BufferChoices(7));
        Assert.Equal([0, 5, 10, 30], LiveTvSettings.BufferChoices(30));
        Assert.Null(LiveTvSettings.OwnBuffer(null));
        Assert.Null(LiveTvSettings.OwnBuffer(Entry(LiveTvSettings.BufferKey, "5", "default")));
        Assert.Equal(0, LiveTvSettings.OwnBuffer(Entry(LiveTvSettings.BufferKey, "0", "profile")));
        Assert.Equal(7, LiveTvSettings.OwnBuffer(Entry(LiveTvSettings.BufferKey, "7", "profile_device")));
        Assert.True(LiveTvSettings.LogosShown(null));
        Assert.True(LiveTvSettings.LogosShown(Entry(LiveTvSettings.LogosKey, "true", "default")));
        Assert.False(LiveTvSettings.LogosShown(Entry(LiveTvSettings.LogosKey, "false", "profile")));
    }

    [Fact]
    public void AmountsReadAsOnTheWeb()
    {
        Assert.Equal("Automatic", LiveTvSettings.BufferLabel(0));
        Assert.Equal("1 second extra", LiveTvSettings.BufferLabel(1));
        Assert.Equal("5 seconds extra", LiveTvSettings.BufferLabel(5));
        Assert.Equal("Server default (10 seconds extra)", LiveTvSettings.ServerDefaultLabel(10));
        Assert.Equal("Server default (Automatic)", LiveTvSettings.ServerDefaultLabel(0));
    }

    [Fact]
    public async Task AChosenAmountIsSavedForTheProfileAndTheServersDefaultDeletesIt()
    {
        var (api, handler) = Create();
        var context = api.CaptureContext();

        await LiveTvSettings.SaveBufferAsync(api, context, 10, hasDeviceOverride: false);
        var write = Assert.Single(handler.Requests);
        Assert.Equal(("PUT", "/api/v2/settings/values/tv.live_buffer_seconds?scope=profile&profile_id=p1"), (write.Method, write.Path));
        Assert.Equal("""{"value":10}""", write.Body);

        handler.Requests.Clear();
        await LiveTvSettings.SaveBufferAsync(api, context, 0, hasDeviceOverride: true);
        Assert.Equal(["PUT", "DELETE"], handler.Requests.Select(request => request.Method));
        Assert.Equal("""{"value":0}""", handler.Requests[0].Body);
        Assert.Contains("scope=profile_device", handler.Requests[1].Path);

        // Nothing stored to delete is what the choice asks for.
        handler.Requests.Clear();
        handler.DeleteStatus = HttpStatusCode.NotFound;
        await LiveTvSettings.SaveBufferAsync(api, context, null, hasDeviceOverride: false);
        Assert.Equal([("DELETE", "/api/v2/settings/values/tv.live_buffer_seconds?scope=profile&profile_id=p1"),
                ("DELETE", "/api/v2/settings/values/tv.live_buffer_seconds?scope=profile_device&profile_id=p1")],
            handler.Requests.Select(request => (request.Method, request.Path)));
    }

    [Fact]
    public async Task TheLogosSwitchSavesABoolean()
    {
        var (api, handler) = Create();
        await LiveTvSettings.SaveLogosAsync(api, api.CaptureContext(), shown: false, hasDeviceOverride: true);
        Assert.Equal(["PUT", "DELETE"], handler.Requests.Select(request => request.Method));
        Assert.Equal("/api/v2/settings/values/tv.on_screen_logos?scope=profile&profile_id=p1", handler.Requests[0].Path);
        Assert.Equal("""{"value":false}""", handler.Requests[0].Body);
    }

    [Fact]
    public async Task AFailedOverrideClearIsReportedAsAPartialSaveAndDoesNotBlockReads()
    {
        var (api, handler) = Create();
        handler.DeleteStatus = HttpStatusCode.BadRequest;
        var context = api.CaptureContext();
        var error = await Assert.ThrowsAsync<LiveTvOverrideClearException>(() =>
            LiveTvSettings.SaveLogosAsync(api, context, shown: false, hasDeviceOverride: true));
        Assert.IsType<ApiException>(error.InnerException);
        await api.ReadPlaybackSettingsAsync(context, [LiveTvSettings.LogosKey]);
        Assert.Equal(["PUT", "DELETE", "GET"], handler.Requests.Select(request => request.Method));
    }

    [Theory]
    [InlineData(5)]
    [InlineData(null)]
    public async Task DeviceWriteAndReadWaitForBothPartsOfProfileChange(int? seconds)
    {
        var (api, handler) = Create();
        var context = api.CaptureContext();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        handler.FirstResponse = release.Task;
        var profile = LiveTvSettings.SaveBufferAsync(api, context, seconds, hasDeviceOverride: true);
        var device = api.RunDeviceSettingWriteAsync(context, LiveTvSettings.BufferKey, () =>
            api.SetContractSettingValueAsync(context, LiveTvSettings.BufferKey, "profile_device", 10));
        var read = api.ReadPlaybackSettingsAsync(context, [LiveTvSettings.BufferKey]);
        Assert.False(device.IsCompleted);
        Assert.False(read.IsCompleted);
        release.SetResult();
        await Task.WhenAll(profile, device, read);
        Assert.Equal([seconds == null ? "DELETE" : "PUT", "DELETE", "PUT", "GET"], handler.Requests.Select(request => request.Method));
        Assert.Contains("scope=profile_device", handler.Requests[1].Path);
        Assert.Contains("scope=profile_device", handler.Requests[2].Path);
    }

    [Fact]
    public void TheSettingsTypeTableKnowsTheTvKeys()
    {
        Assert.Equal("5", Assert.IsType<JsonElement>(SettingsV2Values.Parse("tv.live_buffer_seconds", "5")).GetRawText());
        Assert.Equal(JsonValueKind.False, Assert.IsType<JsonElement>(SettingsV2Values.Parse("tv.on_screen_logos", "false")).ValueKind);
        Assert.Equal("Europe/Berlin", SettingsV2Values.Parse("tv.timezone", "Europe/Berlin"));
        Assert.Equal("channel-1", SettingsV2Values.Parse("tv.last_channel", "channel-1"));
        Assert.Throws<ArgumentException>(() => SettingsV2Values.Parse("tv.on_screen_logos", "5"));
    }

    [Fact]
    public void ADevicesPageHasTheTvRowsFromRevision39AndOnlyWithTheCapability()
    {
        static string[] Tv(IEnumerable<DeviceSettingDefinition> definitions)
            => definitions.Select(definition => definition.Key).Where(key => key.StartsWith("tv.", StringComparison.Ordinal)).ToArray();

        Assert.Empty(Tv(DeviceSettingDisplay.ForRevision(38)));
        var current = DeviceSettingDisplay.ForRevision(39);
        Assert.Equal([LiveTvSettings.BufferKey, LiveTvSettings.LogosKey], Tv(current));
        Assert.Equal([LiveTvSettings.BufferKey, LiveTvSettings.LogosKey], Tv(LiveTvSettings.DeviceSettings(current, Document(Full))));
        Assert.Equal([LiveTvSettings.LogosKey], Tv(LiveTvSettings.DeviceSettings(current,
            Document("""{"state":"available","allowed":true,"supported_modes":["scheduled"]}"""))));
        var none = LiveTvSettings.DeviceSettings(current, null);
        Assert.Empty(Tv(none));
        Assert.Equal(current.Count - 2, none.Count);

        var buffer = current.Single(definition => definition.Key == LiveTvSettings.BufferKey);
        Assert.Equal(("Live TV buffer", "select", "Picture"), (buffer.Label, buffer.Control, buffer.Group));
        Assert.Equal([("0", "Automatic"), ("5", "5 seconds extra"), ("10", "10 seconds extra")], buffer.Options);
        Assert.True(buffer.AppliesTo("windows"));
        var logos = current.Single(definition => definition.Key == LiveTvSettings.LogosKey);
        Assert.Equal(("Channel logos on screen", "switch", "Picture", "true"), (logos.Label, logos.Control, logos.Group, logos.Default));
        Assert.Equal("Server default", DeviceSettingDisplay.InheritedSource(Entry(LiveTvSettings.BufferKey, "0", "default"), "your"));
        Assert.Equal("App default", DeviceSettingDisplay.InheritedSource(Entry(LiveTvSettings.LogosKey, "true", "default"), "your"));
    }

    [Fact]
    public async Task SettingsSharesThePlayersReadOfTheCapabilityDocument()
    {
        var handler = new Handler { Capability = """{"state":"available","allowed":true,"supported_modes":["scheduled"],"revision":"1"}""" };
        var client = new SiloApiClient(new HttpClient(handler));
        client.SetBaseUrl("https://fixture.invalid");
        client.SetProfile("p1");
        var gate = new TvPlaybackGate(client, new TvPlaybackApi(client));

        Assert.True(LiveTvSettings.Available(await gate.ReadDocumentAsync()));
        Assert.Null(await gate.ReadAsync()); // a profile with scheduled channels only has settings but plays no live ones
        Assert.NotNull(await gate.ReadDocumentAsync());
        Assert.Equal("/api/v2/tv/capabilities", Assert.Single(handler.Requests).Path);
    }

    private static (SettingsApi Api, Handler Handler) Create()
    {
        var handler = new Handler();
        var client = new SiloApiClient(new HttpClient(handler));
        client.SetBaseUrl("https://fixture.invalid");
        client.SetProfile("p1");
        return (new SettingsApi(client), handler);
    }

    private sealed class Handler : HttpMessageHandler
    {
        public List<(string Method, string Path, string Body)> Requests { get; } = [];
        public HttpStatusCode DeleteStatus { get; set; } = HttpStatusCode.NoContent;
        public Task? FirstResponse { get; set; }
        public string Capability { get; set; } = "{}";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.PathAndQuery;
            Requests.Add((request.Method.Method, path, request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct)));
            if (Requests.Count == 1 && FirstResponse != null) await FirstResponse;
            var status = request.Method == HttpMethod.Delete ? DeleteStatus : HttpStatusCode.OK;
            var body = path.EndsWith("/tv/capabilities", StringComparison.Ordinal) ? Capability : "{}";
            return new(status) { Content = new StringContent(status == HttpStatusCode.NoContent ? "" : body, Encoding.UTF8, "application/json") };
        }
    }
}
