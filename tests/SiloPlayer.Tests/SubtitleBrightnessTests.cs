using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Settings;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

/// <summary>Official #5994 (settings contract revision 32): subtitleBrightness.test.ts, subtitleDynamicRange.test.ts,
/// subtitleBrightness.test.tsx and the three settingsConformance.json cases for <c>playback.subtitle_brightness</c>.</summary>
public sealed class SubtitleBrightnessTests
{
    [Fact]
    public void ParseAcceptsAnObjectAndItsJsonString()
    {
        var expected = new SubtitleBrightness(10, 60, 100);
        Assert.Equal(expected, SubtitleBrightness.Parse("""{"sdr":10,"hdr":60,"dolbyVision":100}"""));
        using var quoted = JsonDocument.Parse(JsonSerializer.Serialize("""{"sdr":10,"hdr":60,"dolbyVision":100}"""));
        Assert.Equal(expected, SubtitleBrightness.Parse(quoted.RootElement));
        Assert.Equal(60, expected.For(SubtitleDynamicRange.Hdr));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("\"bad JSON\"")]
    [InlineData("\"\\\"text\\\"\"")]
    [InlineData("12")]
    [InlineData("[]")]
    [InlineData("{}")]
    public void ParseDefaultsMissingOrMalformedData(string json)
    {
        using var document = JsonDocument.Parse(json);
        Assert.Equal(SubtitleBrightness.Default, SubtitleBrightness.Parse(document.RootElement));
        Assert.Equal(SubtitleBrightness.Default, SubtitleBrightness.Parse("not json"));
        Assert.Equal(SubtitleBrightness.Default, SubtitleBrightness.Parse((string?)null));
    }

    [Theory]
    [InlineData("9")]
    [InlineData("101")]
    [InlineData("50.5")]
    [InlineData("\"50\"")]
    [InlineData("null")]
    [InlineData("1e400")]
    public void ParseDefaultsAnInvalidRange(string hdr)
    {
        Assert.Equal(new SubtitleBrightness(20, 100, 100), SubtitleBrightness.Parse("{\"hdr\":" + hdr + ",\"sdr\":20}"));
    }

    [Fact]
    public void ParseAcceptsAWholeNumberWrittenWithAFraction()
    {
        Assert.Equal(new SubtitleBrightness(50, 100, 100), SubtitleBrightness.Parse("""{"sdr":50.0}"""));
    }

    [Fact]
    public void WireValueCarriesAllThreeRangesWithOfficialNames()
    {
        var json = JsonNode.Parse(new SubtitleBrightness(25, 50, 75).ToJson())!.AsObject();
        Assert.Equal(3, json.Count);
        Assert.Equal(25, (int)json["sdr"]!); Assert.Equal(50, (int)json["hdr"]!); Assert.Equal(75, (int)json["dolbyVision"]!);
    }

    [Fact]
    public void PatchReplacesOnlyEditedRangesAndClampsToBounds()
    {
        var next = new SubtitleBrightness(90, 80, 70).Apply(new Dictionary<SubtitleDynamicRange, int>
            { [SubtitleDynamicRange.Hdr] = 5, [SubtitleDynamicRange.DolbyVision] = 120 });
        Assert.Equal(new SubtitleBrightness(90, 10, 100), next);
    }

    [Theory]
    [InlineData("#FFFFFFFF", -1, "#FF1A1A1A")]
    [InlineData("#FFFFFFFF", 10, "#FF1A1A1A")]
    [InlineData("#AB808080", 50, "#AB404040")]
    [InlineData("#ffffff", 65, "#FFA6A6A6")]
    [InlineData("#80000000", 40, "#80000000")]
    public void ScaleColorMultipliesRgbAndKeepsAlpha(string color, int percent, string expected)
    {
        Assert.Equal(expected, SubtitleBrightnessRendering.ScaleColor(color, percent));
    }

    [Theory]
    [InlineData(100)]
    [InlineData(101)]
    public void FullBrightnessLeavesTheColourUntouched(int percent)
    {
        Assert.Equal("#C8facc15", SubtitleBrightnessRendering.ScaleColor("#C8facc15", percent));
    }

    [Theory]
    [InlineData(100, 1000)]
    [InlineData(50, 214)]
    [InlineData(10, 10)]
    public void ImageSubtitlePeakFollowsTheLightOfTheDimmedValue(int percent, int nits)
    {
        Assert.Equal(nits, SubtitleBrightnessRendering.ImageSubtitlePeak(1000, percent));
    }

    [Theory]
    [InlineData("pq", "pq", null, SubtitleDynamicRange.Hdr)]
    [InlineData("hlg", "hlg", null, SubtitleDynamicRange.Hdr)]
    [InlineData("pq", "pq", 8, SubtitleDynamicRange.DolbyVision)]
    [InlineData("pq", "bt.1886", 5, SubtitleDynamicRange.DolbyVision)]
    [InlineData("pq", "bt.1886", null, SubtitleDynamicRange.Sdr)]
    [InlineData("srgb", "pq", 8, SubtitleDynamicRange.Sdr)]
    [InlineData("gamma2.2", "pq", null, SubtitleDynamicRange.Sdr)]
    [InlineData(null, null, null, SubtitleDynamicRange.Sdr)]
    public void RangeFollowsTheOutputAndThenTheVideo(string? target, string? source, int? profile, SubtitleDynamicRange expected)
    {
        Assert.Equal(expected, SubtitleBrightnessRendering.ResolveRange(target, source, profile));
    }

    [Theory]
    [InlineData(31, 1, true)]
    [InlineData(32, 1, false)]
    [InlineData(32, 2, true)]
    public async Task OlderOrIncompleteContractNeverReadsOrWritesBrightness(int revision, int apiVersion, bool batched)
    {
        var server = new BrightnessServer { Revision = revision, ApiVersion = apiVersion, Batched = batched };
        var (api, context) = server.Connect();
        var snapshot = await api.Subtitles.LoadAsync(context);
        Assert.False(snapshot.SupportsBrightness);
        Assert.Equal(SubtitleBrightness.Default, snapshot.EffectiveBrightness);
        Assert.DoesNotContain(server.Requests, request => request.Contains(SubtitlePreferences.BrightnessKey, StringComparison.Ordinal));
        await Assert.ThrowsAsync<InvalidOperationException>(() => api.Subtitles.SaveBrightnessAsync(snapshot,
            new Dictionary<SubtitleDynamicRange, int> { [SubtitleDynamicRange.Sdr] = 20 }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => api.Subtitles.ResetBrightnessAsync(snapshot));
        Assert.DoesNotContain(server.Requests, request => request.Contains(SubtitlePreferences.BrightnessKey, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Revision32ReadsAndSavesTheProfileRow()
    {
        var server = new BrightnessServer { Profile = new(90, 100, 60) };
        var (api, context) = server.Connect();
        var snapshot = await api.Subtitles.LoadAsync(context);
        Assert.True(snapshot.IsBrightnessReady);
        Assert.Equal(new SubtitleBrightness(90, 100, 60), snapshot.EffectiveBrightness);
        Assert.Equal("profile", snapshot.BrightnessSource);
        Assert.False(snapshot.IsBrightnessDeviceOverride);
        var saved = await api.Subtitles.SaveBrightnessAsync(snapshot, new Dictionary<SubtitleDynamicRange, int> { [SubtitleDynamicRange.DolbyVision] = 30 });
        Assert.Equal(new SubtitleBrightness(90, 100, 30), server.Profile);
        Assert.Null(server.Device);
        Assert.Equal(new SubtitleBrightnessResult(new(90, 100, 30), "profile"), saved);
        Assert.Equal(["PUT playback.subtitle_brightness profile"], server.Writes);
        Assert.Equal(new SubtitleBrightness(90, 100, 30), SubtitleBrightness.Parse(server.LastBody));
        Assert.Equal(3, JsonNode.Parse(server.LastBody!)!.AsObject().Count);
    }

    [Fact]
    public async Task SaveKeepsAnotherClientsChangeMadeAfterTheEditorLoaded()
    {
        var server = new BrightnessServer { Profile = new(90, 100, 60) };
        var (api, context) = server.Connect();
        var snapshot = await api.Subtitles.LoadAsync(context);
        server.Profile = new(90, 40, 60);
        await api.Subtitles.SaveBrightnessAsync(snapshot, new Dictionary<SubtitleDynamicRange, int> { [SubtitleDynamicRange.Sdr] = 25 });
        Assert.Equal(new SubtitleBrightness(25, 40, 60), server.Profile);
    }

    [Fact]
    public async Task AFailedReadBeforeSavingLeavesStoredBrightnessAlone()
    {
        var server = new BrightnessServer { Profile = new(90, 100, 60) };
        var (api, context) = server.Connect();
        var snapshot = await api.Subtitles.LoadAsync(context);
        server.FailEffective = true;
        await Assert.ThrowsAsync<ApiException>(() => api.Subtitles.SaveBrightnessAsync(snapshot,
            new Dictionary<SubtitleDynamicRange, int> { [SubtitleDynamicRange.Sdr] = 25 }));
        Assert.Empty(server.Writes);
        Assert.Equal(new SubtitleBrightness(90, 100, 60), server.Profile);
    }

    [Fact]
    public async Task AnEditWhereADeviceOverrideAppliesGoesIntoThatRowAndKeepsItsOtherRanges()
    {
        var server = new BrightnessServer { Profile = new(90, 100, 60), Device = new(80, 90, 95) };
        var (api, context) = server.Connect();
        var snapshot = await api.Subtitles.LoadAsync(context);
        Assert.True(snapshot.IsBrightnessDeviceOverride);
        var saved = await api.Subtitles.SaveBrightnessAsync(snapshot, new Dictionary<SubtitleDynamicRange, int> { [SubtitleDynamicRange.Sdr] = 25 });
        Assert.Equal(new SubtitleBrightness(90, 100, 60), server.Profile);
        Assert.Equal(new SubtitleBrightness(25, 90, 95), server.Device);
        Assert.Equal("profile_device", saved.Source);
        Assert.Equal(["PUT playback.subtitle_brightness profile_device"], server.Writes);
    }

    [Fact]
    public async Task OverlappingEditsFromTwoEditorsMergeAgainstTheLastSavedValue()
    {
        var server = new BrightnessServer { Profile = new(90, 100, 60), HoldFirstPut = true };
        var (api, context) = server.Connect();
        var settings = await api.Subtitles.LoadAsync(context);
        var player = await api.Subtitles.LoadAsync(context);
        var first = api.Subtitles.SaveBrightnessAsync(settings, new Dictionary<SubtitleDynamicRange, int> { [SubtitleDynamicRange.Sdr] = 25 });
        await server.PutEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = api.Subtitles.SaveBrightnessAsync(player, new Dictionary<SubtitleDynamicRange, int> { [SubtitleDynamicRange.Hdr] = 50 });
        var third = api.Subtitles.SaveBrightnessAsync(settings, new Dictionary<SubtitleDynamicRange, int> { [SubtitleDynamicRange.DolbyVision] = 45 });
        server.PutRelease.SetResult();
        await Task.WhenAll(first, second, third);
        Assert.Equal(new SubtitleBrightness(25, 50, 45), server.Profile);
        Assert.Equal(3, server.Writes.Count);
    }

    [Fact]
    public async Task ResetClearsBothRowsAndReturnsWhatNowApplies()
    {
        var server = new BrightnessServer { Profile = new(90, 100, 60), Device = new(80, 90, 95) };
        var (api, context) = server.Connect();
        var snapshot = await api.Subtitles.LoadAsync(context);
        var reset = await api.Subtitles.ResetBrightnessAsync(snapshot);
        Assert.Equal(["DELETE playback.subtitle_brightness profile", "DELETE playback.subtitle_brightness profile_device"], server.Writes);
        Assert.Equal(new SubtitleBrightnessResult(SubtitleBrightness.Default, "default"), reset);
        server.Writes.Clear();
        await api.Subtitles.ResetBrightnessAsync(snapshot);
        Assert.Equal(2, server.Writes.Count);
    }

    [Fact]
    public async Task QueuedEditsDoNotRunForAProfileThatIsNoLongerActive()
    {
        var server = new BrightnessServer { Profile = new(90, 100, 60), HoldFirstPut = true };
        var (api, context) = server.Connect();
        var snapshot = await api.Subtitles.LoadAsync(context);
        var first = api.Subtitles.SaveBrightnessAsync(snapshot, new Dictionary<SubtitleDynamicRange, int> { [SubtitleDynamicRange.Sdr] = 25 });
        await server.PutEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var queued = api.Subtitles.SaveBrightnessAsync(snapshot, new Dictionary<SubtitleDynamicRange, int> { [SubtitleDynamicRange.Hdr] = 50 });
        server.Client.SetProfile("replacement");
        server.PutRelease.SetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
        Assert.Single(server.Writes);
    }

    // settingsConformance.json revision 32 cases, through the desktop's read of the resolved value.
    [Fact]
    public async Task ConformanceSparseDeviceObjectReplacesTheProfileObject()
    {
        var server = new BrightnessServer { Profile = new SubtitleBrightness(90, 100, 60), DeviceJson = """{"hdr":70}""" };
        var (api, context) = server.Connect();
        var snapshot = await api.Subtitles.LoadAsync(context);
        Assert.Equal("profile_device", snapshot.BrightnessSource);
        Assert.Equal(new SubtitleBrightness(100, 70, 100), snapshot.EffectiveBrightness);
    }

    [Fact]
    public async Task ConformanceProfileValueAppliesWithoutADeviceRow()
    {
        var server = new BrightnessServer { ProfileJson = """{"sdr":90,"dolbyVision":60}""" };
        var (api, context) = server.Connect();
        var snapshot = await api.Subtitles.LoadAsync(context);
        Assert.Equal("profile", snapshot.BrightnessSource);
        Assert.Equal(new SubtitleBrightness(90, 100, 60), snapshot.EffectiveBrightness);
    }

    [Fact]
    public async Task ConformanceSharedDefaultIsFullBrightnessEverywhere()
    {
        var server = new BrightnessServer();
        var (api, context) = server.Connect();
        var snapshot = await api.Subtitles.LoadAsync(context);
        Assert.Equal("default", snapshot.BrightnessSource);
        Assert.False(snapshot.IsBrightnessCustomized);
        Assert.Equal(SubtitleBrightness.Default, snapshot.EffectiveBrightness);
    }

    [Fact]
    public async Task AServerThatOmitsTheKeyLeavesBrightnessNotReadyAndAtFullBrightness()
    {
        var server = new BrightnessServer { OmitBrightness = true };
        var (api, context) = server.Connect();
        var snapshot = await api.Subtitles.LoadAsync(context);
        Assert.True(snapshot.SupportsBrightness);
        Assert.False(snapshot.IsBrightnessReady);
        Assert.Equal(SubtitleBrightness.Default, snapshot.EffectiveBrightness);
    }

    private sealed class BrightnessServer : HttpMessageHandler
    {
        public int Revision = 32, ApiVersion = 1;
        public bool Batched = true, FailEffective, OmitBrightness, HoldFirstPut;
        public SubtitleBrightness? Profile, Device;
        public string? ProfileJson, DeviceJson;
        public List<string> Requests { get; } = [];
        public List<string> Writes { get; } = [];
        public string? LastBody;
        public TaskCompletionSource PutEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource PutRelease { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public SiloApiClient Client { get; private set; } = null!;

        public (SettingsApi Api, ApiRequestContext Context) Connect()
        {
            Client = new SiloApiClient(new HttpClient(this));
            Client.SetBaseUrl("https://brightness.invalid");
            Client.SetProfile("viewer");
            var api = new SettingsApi(Client);
            return (api, api.CaptureContext());
        }

        private string? ProfileValue => Profile?.ToJson() ?? ProfileJson;
        private string? DeviceValue => Device?.ToJson() ?? DeviceJson;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            Requests.Add(request.Method + " " + Uri.UnescapeDataString(uri.PathAndQuery));
            if (uri.AbsolutePath.EndsWith("/contract/capabilities"))
                return Json(JsonSerializer.Serialize(new { api_version = ApiVersion, manifest_revision = Revision, supports_batched_effective = Batched }));
            if (uri.AbsolutePath.EndsWith("/values/effective"))
            {
                if (FailEffective) return new(HttpStatusCode.InternalServerError) { Content = new StringContent("{}") };
                var items = new JsonArray
                {
                    new JsonObject { ["key"] = SubtitlePreferences.AppearanceKey, ["source"] = "default", ["value"] = new JsonObject() },
                    new JsonObject { ["key"] = SubtitlePreferences.OffsetKey, ["source"] = "default", ["value"] = 0 },
                };
                if (uri.Query.Contains("subtitle_brightness") && !OmitBrightness)
                {
                    var (value, source) = DeviceValue is { } device ? (device, "profile_device")
                        : ProfileValue is { } profile ? (profile, "profile")
                        : (SubtitleBrightness.Default.ToJson(), "default");
                    items.Add(new JsonObject { ["key"] = SubtitlePreferences.BrightnessKey, ["source"] = source, ["value"] = JsonNode.Parse(value) });
                }
                return Json(new JsonObject { ["items"] = items }.ToJsonString());
            }
            if (uri.AbsolutePath.Contains("/settings/values/") && request.Method != HttpMethod.Get)
            {
                var key = Uri.UnescapeDataString(uri.AbsolutePath.Split('/').Last());
                var scope = uri.Query.Contains("scope=profile_device") ? "profile_device" : "profile";
                Writes.Add(request.Method + " " + key + " " + scope);
                if (request.Method == HttpMethod.Delete)
                {
                    var existed = scope == "profile" ? ProfileValue != null : DeviceValue != null;
                    if (scope == "profile") { Profile = null; ProfileJson = null; } else { Device = null; DeviceJson = null; }
                    return existed ? new(HttpStatusCode.NoContent) : new(HttpStatusCode.NotFound) { Content = new StringContent("{}") };
                }
                if (HoldFirstPut) { HoldFirstPut = false; PutEntered.SetResult(); await PutRelease.Task; }
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                LastBody = body.RootElement.GetProperty("value").GetRawText();
                var stored = SubtitleBrightness.Parse(body.RootElement.GetProperty("value"));
                if (scope == "profile") { Profile = stored; ProfileJson = null; } else { Device = stored; DeviceJson = null; }
                return Json("{}");
            }
            return Json("""{"items":[]}""");
        }

        private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };
    }
}
