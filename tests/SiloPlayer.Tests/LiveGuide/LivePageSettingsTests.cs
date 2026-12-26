using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services.Tv;

namespace SiloPlayer.Tests.LiveGuide;

public sealed class LivePageSettingsTests
{
    private static (IssueHarness Http, LivePageSettings Settings) Create(string items)
    {
        var http = new IssueHarness("profile-1");
        http.Client.SetDeviceMetadata("device-1", "PC", "windows");
        http.Wire.Respond = request => request.Method == HttpMethod.Get ? IssueWire.Json($$"""{"items":[{{items}}],"revision":1}""")
            : request.Method == HttpMethod.Delete ? new(System.Net.HttpStatusCode.NoContent)
            : IssueWire.Json("""{"key":"tv.timezone","value":"Europe/Berlin","source":"profile"}""");
        return (http, new LivePageSettings(new SettingsApi(http.Client), http.Client));
    }

    [Fact]
    public async Task TheDefaultZoneIsNoChoiceAndAStoredOneIs()
    {
        var (http, settings) = Create("""{"key":"tv.timezone","value":"UTC","source":"default"},{"key":"tv.last_channel","value":null,"source":"default"}""");
        using var _ = http;
        var values = await settings.GetAsync();
        Assert.Equal(LivePageSettingsValues.None, values);
        Assert.Equal(TvTimeZones.DeviceZone, values.Zone);
        Assert.Equal("/api/v2/settings/values/effective?keys=tv.timezone&keys=tv.last_channel&device_id=device-1&profile_id=profile-1", http.Wire.Calls[0].PathAndQuery);

        var (other, stored) = Create("""{"key":"tv.timezone","value":"UTC","source":"profile"},{"key":"tv.last_channel","value":"ch-7","source":"profile_device"}""");
        using var __ = other;
        Assert.Equal(new LivePageSettingsValues("UTC", "ch-7"), await stored.GetAsync());
    }

    [Fact]
    public async Task AReadStartedBeforeASaveCanStillSupplyTheLastChannel()
    {
        var (http, settings) = Create("");
        using var _ = http;
        var gate = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        http.Wire.RespondAsync = request => request.Method == HttpMethod.Get ? gate.Task : Task.FromResult(http.Wire.Respond(request));
        var prefetch = settings.GetAsync();
        await settings.SaveZoneAsync("Europe/Berlin");
        gate.SetResult(IssueWire.Json("""{"items":[{"key":"tv.timezone","value":"UTC","source":"profile"},{"key":"tv.last_channel","value":"ch-7","source":"profile_device"}],"revision":1}"""));
        Assert.Equal(new LivePageSettingsValues("Europe/Berlin", "ch-7"), await prefetch);
        Assert.Equal("Europe/Berlin", settings.Known!.ChosenZone);
        http.Client.SetProfile("profile-2");
        Assert.Null(settings.Known);
    }

    [Fact]
    public async Task AZoneIsSavedForTheProfileAndFollowingTheDeviceDeletesIt()
    {
        var (http, settings) = Create("");
        using var _ = http;
        await settings.SaveZoneAsync("Europe/Berlin");
        await settings.SaveZoneAsync(null);
        Assert.Equal(["PUT /api/v2/settings/values/tv.timezone?scope=profile&profile_id=profile-1 {\"value\":\"Europe/Berlin\"}",
            "DELETE /api/v2/settings/values/tv.timezone?scope=profile&profile_id=profile-1 "],
            http.Wire.Calls.Select(call => $"{call.Method} {call.PathAndQuery} {call.Body}"));
        Assert.True(LivePageSettings.IsZoneRefused(new ApiException("validation_failed", "No.", 422)));
        Assert.False(LivePageSettings.IsZoneRefused(new ApiException("internal", "No.", 500)));
    }
}
