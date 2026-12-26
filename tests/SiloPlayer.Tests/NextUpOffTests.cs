using System.Net;
using System.Text;
using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

public sealed class NextUpOffTests
{
    private const string Seconds = NextUpPromptTiming.SettingKey;
    private const string Enabled = NextUpPromptTiming.EnabledKey;

    [Fact]
    public void IncompleteRefreshKeepsThePreviousChoiceUntilACompleteChoiceArrives()
    {
        ContractEffectiveSettingsResponse response = new() { Settings = [new() { Key = Seconds, Value = JsonSerializer.SerializeToElement(60) }] };
        Assert.Null(NextUpPromptTiming.Resolve(response, true, false, fallback: null));
        Assert.Null(NextUpPromptTiming.Resolve(response, false, false, fallback: null));
        Assert.Equal(0, NextUpPromptTiming.Resolve(response, true, false, fallback: 0));
        response.Settings.Add(new() { Key = Enabled, Value = JsonSerializer.SerializeToElement(true) });
        Assert.Equal(60, NextUpPromptTiming.Resolve(response, true, false, fallback: null));
        response.Settings.RemoveAt(0);
        Assert.Null(NextUpPromptTiming.Resolve(response, true, false, fallback: null));
        response.Settings[0].Value = JsonSerializer.SerializeToElement(false);
        Assert.Null(NextUpPromptTiming.Resolve(response, true, false, fallback: 60));
    }

    [Fact]
    public void Revision33IntroducesOffAndOnlyAnExplicitFalseSuppressesTheCard()
    {
        var capability = new SettingsContractCapabilities { ApiVersion = 1, Revision = 32, SupportsBatchedEffective = true };
        Assert.False(NextUpPromptTiming.SupportsOff(capability));
        Assert.DoesNotContain(DeviceSettingDisplay.ForRevision(32), item => item.Key == Enabled);
        capability.Revision++;
        Assert.True(NextUpPromptTiming.SupportsOff(capability));
        Assert.Contains(DeviceSettingDisplay.ForRevision(33), item => item.Key == Enabled);
        capability.SupportsBatchedEffective = false;
        Assert.False(NextUpPromptTiming.SupportsOff(capability));
        ContractEffectiveSettingsResponse response = new() { Settings = [new() { Key = Seconds, Value = JsonSerializer.SerializeToElement(45) }] };
        Assert.Equal(45, NextUpPromptTiming.Resolve(response, false, false));
        Assert.Equal(30, NextUpPromptTiming.Resolve(response, true, false));
        response.Settings.Add(new() { Key = Enabled, Value = JsonSerializer.SerializeToElement(false) });
        Assert.Null(NextUpPromptTiming.Resolve(response, true, false));
        Assert.Equal(45, NextUpPromptTiming.Resolve(response, true, true));
        Assert.Equal(30, NextUpPromptTiming.Resolve(null, false, false));
        Assert.Equal(30, NextUpPromptTiming.Resolve(null, true, false));
        Assert.Equal(30, NextUpPromptTiming.Resolve(null, true, true));
        response.Settings[1].Value = JsonSerializer.SerializeToElement("false");
        Assert.Equal(30, NextUpPromptTiming.Resolve(response, true, false));
        response.Settings[1].Value = JsonSerializer.SerializeToElement(true);
        Assert.Equal(45, NextUpPromptTiming.Resolve(response, true, false));
    }

    [Fact]
    public async Task ProfileWritesOnlyTheChosenKeysAndClearsTheirCurrentDeviceOverrides()
    {
        var wire = new Wire();
        var api = wire.Api;
        var owner = api.CaptureSettingsContext();
        var overrides = new HashSet<string> { Seconds, Enabled };
        await api.SaveNextUpChoiceAsync(owner, true, "off", overrides);
        Assert.Equal([$"PUT {Enabled} false", $"DELETE {Enabled}"], wire.Calls);
        wire.Calls.Clear();
        await api.SaveNextUpChoiceAsync(owner, true, "0", overrides);
        Assert.Equal([$"PUT {Seconds} 0", $"DELETE {Seconds}", $"PUT {Enabled} true", $"DELETE {Enabled}"], wire.Calls);
        wire.Calls.Clear();
        await api.SaveNextUpChoiceAsync(owner, false, "60", new HashSet<string>());
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => api.SaveNextUpChoiceAsync(owner, false, "off", overrides));
        Assert.Equal([$"PUT {Seconds} 60"], wire.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ATransportCatchUpBetweenWritesKeepsTheOwnersChoiceButAnAccessChangeStopsIt(bool catchUp)
    {
        var wire = new Wire { Hold = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var owner = wire.Api.CaptureSettingsContext();
        var pending = wire.Api.SaveNextUpChoiceAsync(owner, true, "60", new HashSet<string>());
        await wire.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(wire.Client.TryInvalidateAccessContext(owner.Request, out _, transportCatchUp: catchUp));
        wire.Hold.TrySetResult();
        if (catchUp)
        {
            await pending;
            Assert.Equal([$"PUT {Seconds} 60", $"PUT {Enabled} true"], wire.Calls);
        }
        else
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
            Assert.Equal([$"PUT {Seconds} 60"], wire.Calls);
        }
    }

    [Fact]
    public async Task DeviceResetClearsTimeBeforeEnablingAndAHalfSavedChoiceCannotCrossProfiles()
    {
        var wire = new Wire();
        var owner = wire.Api.CaptureSettingsContext();
        var device = new UserDevice { DeviceId = "target", ProfileId = "other" };
        var overrides = new HashSet<string> { Seconds, Enabled };
        await wire.Api.SaveNextUpChoiceAsync(owner, true, null, overrides, device);
        Assert.Equal([$"DELETE {Seconds}", $"DELETE {Enabled}"], wire.Calls);
        Assert.All(wire.Queries, query => Assert.Equal("?scope=profile_device&device_id=target&profile_id=other", query));
        wire.Calls.Clear();
        wire.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = wire.Api.SaveNextUpChoiceAsync(owner, true, "120", overrides, device);
        await wire.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(wire.Api.PendingNextUpSave.IsCompleted);
        await Assert.ThrowsAsync<InvalidOperationException>(() => wire.Api.SaveNextUpChoiceAsync(owner, true, "off", overrides));
        wire.Client.SetProfile("replacement");
        wire.Hold.TrySetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Equal([$"PUT {Seconds} 120"], wire.Calls);
        Assert.True(wire.Api.PendingNextUpSave.IsCompleted);
    }

    [Fact]
    public async Task APreReconnectCapabilityResponseCannotDisableNewerBatchSupport()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wire = new Wire { Hold = release };
        var owner = wire.Api.CaptureSettingsContext();
        var older = wire.Api.GetContractCapabilitiesAsync();
        await wire.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(wire.Client.TryInvalidateAccessContext(owner.Request, out var current, transportCatchUp: true));
        wire.Hold = null;
        wire.Batched = true;
        Assert.True((await wire.Api.GetContractCapabilitiesAsync(current)).SupportsBatchedWrites);
        release.TrySetResult();
        Assert.False((await older).SupportsBatchedWrites);

        await wire.Api.SaveNextUpChoiceAsync(wire.Api.CaptureSettingsContext(), true, "60", new HashSet<string>());

        Assert.Equal(["PUT batch"], wire.Calls);
    }

    [Fact]
    public async Task ACommittedBatchWithTruncatedJsonNotifiesPlaybackWithoutReplaying()
    {
        var wire = new Wire { Batched = true, BatchBody = "{\"items\":[" };
        await wire.Api.GetContractCapabilitiesAsync();
        var notices = new List<string>();
        wire.Api.LocalProfileSettingChanged += notices.Add;

        await wire.Api.SaveNextUpChoiceAsync(wire.Api.CaptureSettingsContext(), true, "60", new HashSet<string>());

        Assert.Equal(["PUT batch"], wire.Calls);
        Assert.Equal([Seconds], notices);
        Assert.True(wire.Api.PendingNextUpSave.IsCompleted);
    }

    [Fact]
    public async Task AServerWithBatchWritesSavesOneChoiceInOneRequest()
    {
        var wire = new Wire { Batched = true };
        await wire.Api.GetContractCapabilitiesAsync();
        wire.Calls.Clear();
        var owner = wire.Api.CaptureSettingsContext();
        var overrides = new HashSet<string> { Seconds, Enabled };
        var notices = new List<string>();
        wire.Api.LocalProfileSettingChanged += notices.Add;

        await wire.Api.SaveNextUpChoiceAsync(owner, true, "60", overrides);
        await wire.Api.SaveNextUpChoiceAsync(owner, true, null, overrides, new UserDevice { DeviceId = "target", ProfileId = "other" });

        Assert.Equal(["PUT batch", "PUT batch"], wire.Calls);
        Assert.Equal(
            [
                $"{Seconds} profile viewer - 60",
                $"{Seconds} profile_device viewer test-device delete",
                $"{Enabled} profile viewer - true",
                $"{Enabled} profile_device viewer test-device delete",
            ], wire.Batches[0]);
        Assert.Equal(
            [$"{Seconds} profile_device other target delete", $"{Enabled} profile_device other target delete"], wire.Batches[1]);
        // The other profile's device is not this player, so only the first save is announced.
        Assert.Equal([Seconds], notices);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.MethodNotAllowed)]
    public async Task AnUnservedBatchRouteFallsBackToTheSingleWrites(HttpStatusCode refusal)
    {
        var wire = new Wire { Batched = true, BatchStatus = refusal };
        await wire.Api.GetContractCapabilitiesAsync();
        wire.Calls.Clear();

        await wire.Api.SaveNextUpChoiceAsync(wire.Api.CaptureSettingsContext(), true, "off", new HashSet<string> { Enabled });

        Assert.Equal(["PUT batch", $"PUT {Enabled} false", $"DELETE {Enabled}"], wire.Calls);
    }

    [Fact]
    public async Task ARefusedBatchSavesNothingAndAnnouncesNothing()
    {
        var wire = new Wire { Batched = true, BatchStatus = HttpStatusCode.UnprocessableEntity };
        await wire.Api.GetContractCapabilitiesAsync();
        wire.Calls.Clear();
        var notices = new List<string>();
        wire.Api.LocalProfileSettingChanged += notices.Add;

        await Assert.ThrowsAsync<ApiException>(() =>
            wire.Api.SaveNextUpChoiceAsync(wire.Api.CaptureSettingsContext(), true, "60", new HashSet<string>()));

        Assert.Equal(["PUT batch"], wire.Calls);
        Assert.Empty(notices);
        Assert.True(wire.Api.PendingNextUpSave.IsCompleted);
    }

    private sealed class Wire : HttpMessageHandler
    {
        public SiloApiClient Client { get; }
        public SettingsApi Api { get; }
        public List<string> Calls { get; } = [];
        public List<string> Queries { get; } = [];
        public bool Batched;
        public HttpStatusCode BatchStatus = HttpStatusCode.OK;
        public string BatchBody = "{\"items\":[]}";
        public List<string[]> Batches { get; } = [];
        public TaskCompletionSource? Hold;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Wire()
        {
            Client = new SiloApiClient(new HttpClient(this));
            Client.SetBaseUrl("https://fixture.invalid");
            Client.SetProfile("viewer");
            Client.SetDeviceMetadata("test-device", "Fixture", "windows");
            Api = new SettingsApi(Client);
        }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            var line = request.Method.Method + " " + uri.Segments.Last();
            if (uri.AbsolutePath.EndsWith("/capabilities"))
            {
                var body = JsonSerializer.Serialize(new { supports_batched_writes = Batched });
                if (Hold is { } hold) { Entered.TrySetResult(); await hold.Task; }
                return new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            }
            if (uri.AbsolutePath.EndsWith("/values/batch"))
            {
                using var batch = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                Batches.Add(batch.RootElement.GetProperty("entries").EnumerateArray().Select(entry => string.Join(" ",
                    entry.GetProperty("key").GetString(), entry.GetProperty("scope").GetString(), entry.GetProperty("profile_id").GetString(),
                    entry.TryGetProperty("device_id", out var device) ? device.GetString() : "-",
                    entry.TryGetProperty("delete", out var clear) && clear.GetBoolean() ? "delete" : entry.GetProperty("value").GetRawText())).ToArray());
                Calls.Add(line);
                return new(BatchStatus) { Content = new StringContent(BatchBody, Encoding.UTF8, "application/json") };
            }
            if (request.Content != null)
            {
                using var doc = JsonDocument.Parse(await request.Content.ReadAsStringAsync(ct));
                line += " " + doc.RootElement.GetProperty("value").GetRawText();
            }
            Queries.Add(uri.Query);
            Calls.Add(line);
            if (Hold != null) { Entered.TrySetResult(); await Hold.Task; }
            return request.Method == HttpMethod.Delete ? new(HttpStatusCode.NoContent) :
                new(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        }
    }
}
