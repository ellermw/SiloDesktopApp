using System.Net;
using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Settings;

namespace SiloPlayer.Tests;

/// <summary>Official #6922: a failed action shows the server's problem text or the action's own sentence.</summary>
public sealed class FailedActionTextTests
{
    private const string ActionFailed = "Failed to start Plex sign-in";

    [Fact]
    public void AnApiProblemShowsTheServersText()
        => Assert.Equal("Plex is not reachable from the server.",
            ApiProblemText.Failure(new ApiException("upstream", "Plex is not reachable from the server.", 502), ActionFailed));

    [Fact]
    public void EverythingElseShowsTheActionsSentence()
    {
        foreach (var failure in new Exception[]
        {
            new ApiException("unknown", "HTTP 502", 502),
            new HttpRequestException("No such host is known. (plex.tv:443)"),
            new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout of 100 seconds elapsing."),
            new JsonException("'<' is an invalid start of a value."),
            new InvalidOperationException("Plex returned an empty PIN response."),
        })
            Assert.Equal(ActionFailed, ApiProblemText.Failure(failure, ActionFailed));
    }

    [Theory]
    [InlineData("<html>Bad gateway</html>", "text/html", ActionFailed)]
    [InlineData("", "text/plain", ActionFailed)]
    [InlineData("{\"detail\":\"\"}", "application/problem+json", ActionFailed)]
    [InlineData("{\"detail\":\"  \",\"title\":\"Upstream unavailable\"}", "application/problem+json", "Upstream unavailable")]
    public async Task ProxyAndBlankProblemsUseViewerText(string body, string mediaType, string expected)
    {
        using var http = new HttpClient(new Response(HttpStatusCode.BadGateway, body, mediaType));
        var client = new SiloApiClient(http);
        client.SetBaseUrl("https://example.test");
        var error = await Assert.ThrowsAsync<ApiException>(() => new NotificationsApi(client).StartDiscordLinkAsync());
        Assert.Equal(expected, ApiProblemText.Failure(error, ActionFailed));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"id\":0,\"code\":\"fixture\"}")]
    [InlineData("{\"id\":1}")]
    [InlineData("{\"id\":1,\"code\":\"  \"}")]
    public async Task InvalidPinCannotStartBrowserApproval(string body)
    {
        using var api = new PlexBrowserAuthApi(new Response(HttpStatusCode.OK, body, "application/json"));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => api.CreatePinAsync());
        Assert.Equal(ActionFailed, ApiProblemText.Failure(error, ActionFailed));
    }

    private sealed class Response(HttpStatusCode status, string body, string mediaType) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, System.Text.Encoding.UTF8, mediaType) });
    }

    [Fact]
    public async Task APlexRefusalNamesTheStatusAndNeverTheBody()
    {
        using var api = new PlexBrowserAuthApi(new Refusal());
        var pin = new PlexBrowserPin { Id = 1, Code = "fixture" };
        foreach (var request in new Func<Task>[]
        {
            () => api.CreatePinAsync(), () => api.CheckPinAsync(pin), () => api.GetServersAsync("fixture"),
        })
        {
            var refused = await Assert.ThrowsAsync<PlexRequestException>(request);
            Assert.Equal("Plex request failed with status 429", refused.Message);
            Assert.Equal("Plex request failed with status 429", ApiProblemText.Failure(refused, ActionFailed));
        }
    }

    private sealed class Refusal : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("<html>secret response body</html>") });
    }
}
