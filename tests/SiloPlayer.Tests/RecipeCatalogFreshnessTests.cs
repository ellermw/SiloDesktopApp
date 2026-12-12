using System.Net;
using SiloPlayer.Core.Api;

namespace SiloPlayer.Tests;

public class RecipeCatalogFreshnessTests
{
    private sealed class Clock : TimeProvider
    {
        public long Minutes { get; set; }
        public override long GetTimestamp() => Minutes * 60 * TimestampFrequency;
    }

    private sealed class Catalog : HttpMessageHandler
    {
        public bool Enabled, OmitOnce;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("/api/v2/sections/recipes", request.RequestUri!.AbsolutePath);
            var recipes = Enabled && !OmitOnce
                ? """[{"type":"requested_by_you","presets":[]},{"type":"recently_requested","presets":[]}]""" : "[]";
            OmitOnce = false;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"categories\":[{\"category\":\"library_staples\",\"recipes\":" + recipes + "}]}", System.Text.Encoding.UTF8, "application/json")
            });
        }
    }

    [Fact]
    public async Task ExternalTogglesAndTransientOmissionsExpireEvenWithRepeatedReads()
    {
        var clock = new Clock();
        var server = new Catalog();
        using var http = new HttpClient(server);
        var client = new SiloApiClient(http);
        client.SetBaseUrl("https://catalog.fixture.invalid"); client.SetAccessToken("fixture-access"); client.SetProfile("p1");
        var api = new SettingsApi(client) { RecipeCatalogClock = clock };
        async Task<string[]> Types() => (await api.GetRecipeCatalogAsync()).Categories["library_staples"].Select(row => row.Type).ToArray();
        string[] both = ["requested_by_you", "recently_requested"];

        Assert.Empty(await Types());
        server.Enabled = true;
        clock.Minutes = 4; Assert.Empty(await Types());
        clock.Minutes = 5; Assert.Equal(both, await Types());
        server.OmitOnce = true;
        clock.Minutes = 10; Assert.Empty(await Types());
        clock.Minutes = 15; Assert.Equal(both, await Types());
        server.Enabled = false;
        clock.Minutes = 20; Assert.Empty(await Types());
    }
}
