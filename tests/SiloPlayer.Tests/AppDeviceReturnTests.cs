using System.Net;
using SiloPlayer.Core.Api;

namespace SiloPlayer.Tests;

public sealed class AppDeviceReturnTests
{
    [Theory]
    [InlineData("available", true)]
    [InlineData("disabled", false)]
    [InlineData("not_configured", false)]
    [InlineData("unsupported", false)]
    public async Task SignInDoesNotDependOnNewEnrollmentAndUsesTheSelectedOrigin(string state, bool expected)
    {
        using var http = new HttpClient(new Wire(HttpStatusCode.OK, state));
        var client = new SiloApiClient(http);
        client.SetBaseUrl("https://another.invalid");
        client.SetAccessToken("test-identity");
        client.SetProfile("fixture", "fixture-proof");
        Assert.Equal(expected, await AppDeviceReturn.AvailableAsync(client, "https://selected.invalid/", default));
    }

    [Theory]
    [InlineData(404)]
    [InlineData(405)]
    [InlineData(501)]
    public async Task OlderServersDoNotGetAWarning(int status)
    {
        using var http = new HttpClient(new Wire((HttpStatusCode)status));
        Assert.False(await AppDeviceReturn.AvailableAsync(new SiloApiClient(http), "https://selected.invalid", default));
    }

    [Fact]
    public async Task AnOutageIsNotEvidenceThatADeviceWillStaySignedOut()
    {
        using var http = new HttpClient(new Wire(HttpStatusCode.ServiceUnavailable));
        var error = await Assert.ThrowsAsync<ApiException>(() =>
            AppDeviceReturn.AvailableAsync(new SiloApiClient(http), "https://selected.invalid", default));
        Assert.Equal(503, error.StatusCode);
    }

    private sealed class Wire(HttpStatusCode status, string state = "") : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("https://selected.invalid/api/v2/auth/keys/capability", request.RequestUri!.AbsoluteUri);
            Assert.Null(request.Headers.Authorization);
            Assert.False(request.Headers.Contains("X-Profile-Id"));
            Assert.False(request.Headers.Contains("X-Profile-Token"));
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent($$"""{"state":"{{state}}","app_codes":false}""")
            });
        }
    }
}
