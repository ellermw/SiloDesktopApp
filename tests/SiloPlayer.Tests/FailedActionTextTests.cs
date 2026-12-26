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
            new HttpRequestException("No such host is known. (plex.tv:443)"),
            new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout of 100 seconds elapsing."),
            new JsonException("'<' is an invalid start of a value."),
            new InvalidOperationException("Plex returned an empty PIN response."),
        })
            Assert.Equal(ActionFailed, ApiProblemText.Failure(failure, ActionFailed));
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
