using System.Net;
using System.Net.Http.Headers;
using SiloPlayer.Core.Services.DirectConnections;
using static SiloPlayer.Tests.DirectConnectionSamples;

namespace SiloPlayer.Tests;

/// <summary>App rule 5's one media handler, against a real in-process named pipe speaking HTTP/1.1.</summary>
public sealed class DirectConnectionMediaHandlerTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);
    private const string MediaUrl = "https://silo.example/base/api/v2/stream/1111aaaa/segment-3.ts?start=12&token=abc";

    private sealed class Rig : IAsyncDisposable
    {
        public DirectConnectionPipeHttpServer Server { get; } = new();
        public DirectConnectionRegularHandler Regular { get; } = new();
        public DirectMediaSessionTransport Transport { get; }
        public HttpClient Http { get; }
        private readonly DirectConnectionGatewayClient _client;

        public Rig(long generation = 5)
        {
            _client = new DirectConnectionGatewayClient(Server.Gateway(generation));
            Transport = new DirectMediaSessionTransport(null, _client, new Uri(ServerUrl), generation);
            Http = new HttpClient(Transport.CreateHandler(Regular)) { Timeout = Bound };
        }

        public int PipeRequests => Server.Requests.Count;

        public async ValueTask DisposeAsync()
        {
            Http.Dispose();
            _client.Dispose();
            await Server.DisposeAsync();
        }
    }

    [Fact]
    public async Task DirectConnectionHandlerSendsTheTokenAndStripsTheBasePath()
    {
        await using var rig = new Rig();
        using var response = await rig.Http.GetAsync(MediaUrl).WaitAsync(Bound);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("gateway-body", await response.Content.ReadAsStringAsync());
        var seen = Assert.Single(rig.Server.Requests);
        Assert.Equal("GET", seen.Method);
        Assert.Equal("/api/v2/stream/1111aaaa/segment-3.ts?start=12&token=abc", seen.Target);
        Assert.Equal("HTTP/1.1", seen.Version);
        Assert.Equal(GatewayToken, seen.Headers[DirectConnectionGateway.TokenHeader]);
        Assert.Empty(rig.Regular.Requests);
    }

    [Fact]
    public async Task DirectConnectionHandlerKeepsTheLogicalUrlVersionAndHeaders()
    {
        await using var rig = new Rig();
        var logical = new Uri(MediaUrl);
        using var request = new HttpRequestMessage(HttpMethod.Get, logical)
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };
        using var response = await rig.Http.SendAsync(request).WaitAsync(Bound);
        Assert.Same(request, response.RequestMessage);
        Assert.Equal(logical, response.RequestMessage!.RequestUri);
        Assert.Equal(HttpVersion.Version20, request.Version);
        Assert.Equal(HttpVersionPolicy.RequestVersionOrLower, request.VersionPolicy);
        Assert.False(request.Headers.Contains(DirectConnectionGateway.TokenHeader));
    }

    [Fact]
    public async Task DirectConnectionHandlerCarriesARangeRequestAndThePartialAnswer()
    {
        await using var rig = new Rig();
        rig.Server.Respond = r => new DirectConnectionPipeResponse(206, "Partial Content",
            [("Content-Range", "bytes 100-109/5000"), ("Accept-Ranges", "bytes")], "0123456789"u8.ToArray());
        using var request = new HttpRequestMessage(HttpMethod.Get, MediaUrl);
        request.Headers.Range = new RangeHeaderValue(100, 109);
        using var response = await rig.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead).WaitAsync(Bound);
        Assert.Equal(HttpStatusCode.PartialContent, response.StatusCode);
        Assert.Equal(100L, response.Content.Headers.ContentRange!.From);
        Assert.Equal(5000L, response.Content.Headers.ContentRange!.Length);
        Assert.Equal("0123456789", await response.Content.ReadAsStringAsync());
        Assert.Equal("bytes=100-109", Assert.Single(rig.Server.Requests).Headers["Range"]);
    }

    [Fact]
    public async Task DirectConnectionHandlerSendsHeadThroughTheGateway()
    {
        await using var rig = new Rig();
        using var response = await rig.Http.SendAsync(new HttpRequestMessage(HttpMethod.Head, MediaUrl)).WaitAsync(Bound);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("HEAD", Assert.Single(rig.Server.Requests).Method);
    }

    [Fact]
    public async Task DirectConnectionHandlerFollowsNoRedirect()
    {
        await using var rig = new Rig();
        rig.Server.Respond = _ => DirectConnectionPipeResponse.Answer(302, "Found", ("Location", "https://other.example/elsewhere"));
        using var response = await rig.Http.GetAsync(MediaUrl).WaitAsync(Bound);
        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        Assert.Equal(new Uri(MediaUrl), response.RequestMessage!.RequestUri);
        Assert.Single(rig.Server.Requests);
        Assert.Empty(rig.Regular.Requests);
        Assert.False(rig.Transport.IsUnavailable);
    }

    [Theory]
    [InlineData("path_not_ready")]
    [InlineData("pin_mismatch")]
    [InlineData("stopping")]
    public async Task DirectConnectionGatewayErrorMakesThePathUnavailable(string error)
    {
        await using var rig = new Rig(generation: 7);
        rig.Server.Respond = _ => DirectConnectionPipeResponse.Answer(502, "Bad Gateway", (DirectConnectionGateway.ErrorHeader, error));
        var raised = new List<string>();
        rig.Transport.Unavailable += (_, reason) => raised.Add(reason);

        var failure = await Assert.ThrowsAsync<DirectMediaPathUnavailableException>(() => rig.Http.GetAsync(MediaUrl).WaitAsync(Bound));
        Assert.Equal(error, failure.Reason);
        Assert.Equal(7, failure.GatewayGeneration);
        Assert.Equal(error, DirectMediaPathClassifier.Classify(failure));
        Assert.True(rig.Transport.IsUnavailable);
        Assert.Equal(error, rig.Transport.UnavailableReason);
        Assert.DoesNotContain(GatewayToken, failure.ToString());

        // No fetcher retries it, and nothing touches the pipe again: later requests fail at once.
        var again = await Assert.ThrowsAsync<DirectMediaPathUnavailableException>(() => rig.Http.GetAsync(MediaUrl).WaitAsync(Bound));
        Assert.Equal(error, again.Reason);
        Assert.Equal(1, rig.PipeRequests);
        Assert.Equal(new[] { error }, raised);
    }

    [Fact]
    public async Task DirectConnectionMisdirectedAnswerMakesThePathUnavailable()
    {
        await using var rig = new Rig();
        rig.Server.Respond = _ => DirectConnectionPipeResponse.Answer(421, "Misdirected Request");
        var failure = await Assert.ThrowsAsync<DirectMediaPathUnavailableException>(() => rig.Http.GetAsync(MediaUrl).WaitAsync(Bound));
        Assert.Equal(DirectMediaPathClassifier.Misdirected, failure.Reason);
        Assert.True(rig.Transport.IsUnavailable);
    }

    [Theory]
    [InlineData(502, "upstream_timeout")]
    [InlineData(502, "upstream_failed")]
    [InlineData(503, "busy")]
    [InlineData(502, null)]
    public async Task DirectConnectionOtherGatewayFailuresAreOrdinaryAnswers(int status, string? error)
    {
        await using var rig = new Rig();
        rig.Server.Respond = _ => error == null
            ? DirectConnectionPipeResponse.Answer(status, "Failed")
            : DirectConnectionPipeResponse.Answer(status, "Failed", (DirectConnectionGateway.ErrorHeader, error));
        using var response = await rig.Http.GetAsync(MediaUrl).WaitAsync(Bound);
        Assert.Equal(status, (int)response.StatusCode);
        Assert.False(rig.Transport.IsUnavailable);
        using var next = await rig.Http.GetAsync(MediaUrl).WaitAsync(Bound);
        Assert.Equal(2, rig.PipeRequests);
    }

    [Theory]
    [InlineData("GET", "https://other.example/base/api/v2/stream/1")]
    [InlineData("GET", "https://cdn.silo.example/base/api/v2/stream/1")]
    [InlineData("GET", "http://silo.example/base/api/v2/stream/1")]
    [InlineData("GET", "https://silo.example:8443/base/api/v2/stream/1")]
    [InlineData("GET", "https://silo.example/other/api/v2/stream/1")]
    [InlineData("GET", "https://silo.example/basement/api/v2/stream/1")]
    [InlineData("GET", "https://silo.example/base")]
    [InlineData("GET", "https://silo.example/base/api/v2/auth/refresh")]
    [InlineData("GET", "https://silo.example/base/api/v2/direct-connections/enroll")]
    [InlineData("GET", "https://silo.example/base/api/v2/capabilities")]
    [InlineData("GET", "https://silo.example/base/api/v2/system/identity")]
    [InlineData("POST", "https://silo.example/base/api/v2/stream/1")]
    [InlineData("PUT", "https://silo.example/base/api/v2/stream/1")]
    public async Task DirectConnectionRequestsOutsideTheMediaRouteUseTheRegularHandler(string method, string url)
    {
        await using var rig = new Rig();
        using var response = await rig.Http.SendAsync(new HttpRequestMessage(new HttpMethod(method), url)).WaitAsync(Bound);
        Assert.Equal("regular-body", await response.Content.ReadAsStringAsync());
        var regular = Assert.Single(rig.Regular.Requests);
        Assert.Equal(new Uri(url), regular.Uri);
        Assert.Equal(0, rig.Server.Connections);
        Assert.Empty(rig.Server.Requests);
    }

    [Fact]
    public async Task DirectConnectionUnavailableTransportStillServesUnroutedRequests()
    {
        await using var rig = new Rig();
        rig.Transport.MarkUnavailable(DirectMediaPathClassifier.Stopping);
        await Assert.ThrowsAsync<DirectMediaPathUnavailableException>(() => rig.Http.GetAsync(MediaUrl).WaitAsync(Bound));
        using var other = await rig.Http.GetAsync("https://other.example/x").WaitAsync(Bound);
        Assert.Equal(HttpStatusCode.OK, other.StatusCode);
        Assert.Equal(0, rig.Server.Connections);
    }

    [Fact]
    public async Task DirectConnectionHandlerReusesPipeConnections()
    {
        await using var rig = new Rig();
        for (var i = 0; i < 6; i++)
        {
            using var response = await rig.Http.GetAsync(MediaUrl + "&n=" + i).WaitAsync(Bound);
            Assert.Equal("gateway-body", await response.Content.ReadAsStringAsync());
        }
        Assert.Equal(6, rig.PipeRequests);
        Assert.Equal(1, rig.Server.Connections);
    }

    [Fact]
    public async Task DirectConnectionHandlersOfOneGenerationShareThePool()
    {
        await using var rig = new Rig();
        using var second = new HttpClient(rig.Transport.CreateHandler(new DirectConnectionRegularHandler())) { Timeout = Bound };
        using (var a = await rig.Http.GetAsync(MediaUrl).WaitAsync(Bound)) await a.Content.ReadAsStringAsync();
        using (var b = await second.GetAsync(MediaUrl).WaitAsync(Bound)) await b.Content.ReadAsStringAsync();
        Assert.Equal(1, rig.Server.Connections);
    }

    [Fact]
    public async Task DirectConnectionHandlerReplacesACallersTokenHeader()
    {
        await using var rig = new Rig();
        using var request = new HttpRequestMessage(HttpMethod.Get, MediaUrl);
        request.Headers.TryAddWithoutValidation(DirectConnectionGateway.TokenHeader, "forged");
        using var response = await rig.Http.SendAsync(request).WaitAsync(Bound);
        Assert.Equal(GatewayToken, Assert.Single(rig.Server.Requests).Headers[DirectConnectionGateway.TokenHeader]);
    }

    [Fact]
    public async Task DirectConnectionUnreachableGatewayMakesThePathUnavailable()
    {
        var gateway = new DirectConnectionGateway(DirectEngineHost.NewPipeName(), GatewayToken, Environment.ProcessId, 3, ServerUrl);
        using var client = new DirectConnectionGatewayClient(gateway);
        var transport = new DirectMediaSessionTransport(null, client, new Uri(ServerUrl), 3);
        using var http = new HttpClient(transport.CreateHandler(new DirectConnectionRegularHandler())) { Timeout = Bound };
        var failure = await Assert.ThrowsAsync<DirectMediaPathUnavailableException>(() => http.GetAsync(MediaUrl).WaitAsync(Bound));
        Assert.Equal(DirectMediaPathClassifier.GatewayUnreachable, failure.Reason);
        Assert.True(transport.IsUnavailable);
        Assert.DoesNotContain(GatewayToken, failure.ToString());
    }

    [Fact]
    public async Task DirectConnectionTransportWithoutAGatewayIsUnavailableAtOnce()
    {
        var transport = new DirectMediaSessionTransport(null, null, new Uri(ServerUrl), 0);
        Assert.True(transport.IsUnavailable);
        var regular = new DirectConnectionRegularHandler();
        using var http = new HttpClient(transport.CreateHandler(regular));
        var failure = await Assert.ThrowsAsync<DirectMediaPathUnavailableException>(() => http.GetAsync(MediaUrl).WaitAsync(Bound));
        Assert.Equal(DirectMediaPathClassifier.GatewayUnavailable, failure.Reason);
        Assert.Empty(regular.Requests);
    }

    [Fact]
    public void DirectConnectionGatewayClientNeverShowsItsToken()
    {
        var gateway = new DirectConnectionGateway(DirectEngineHost.NewPipeName(), GatewayToken, Environment.ProcessId, 2, ServerUrl);
        using var client = new DirectConnectionGatewayClient(gateway);
        Assert.DoesNotContain(GatewayToken, client.ToString());
    }

    [Fact]
    public void DirectConnectionHandlerDisposesTheRegularHandlerItOwns()
    {
        var transport = new DirectMediaSessionTransport(null, null, new Uri(ServerUrl), 0);
        var owned = new DirectConnectionRegularHandler();
        transport.CreateHandler(owned).Dispose();
        Assert.True(owned.Disposed);
        var borrowed = new DirectConnectionRegularHandler();
        transport.CreateHandler(borrowed, disposeRegular: false).Dispose();
        Assert.False(borrowed.Disposed);
    }

    // ---- The address test and the classifier on their own ----

    [Theory]
    [InlineData("https://silo.example/base", "https://silo.example/base/api/v2/stream/1", "/api/v2/stream/1")]
    [InlineData("https://silo.example/base/", "https://silo.example/base/api/v2/stream/1?x=1", "/api/v2/stream/1?x=1")]
    [InlineData("https://silo.example", "https://silo.example/api/v2/stream/1", "/api/v2/stream/1")]
    [InlineData("https://SILO.example/base", "https://silo.EXAMPLE/base/hls/a.m3u8", "/hls/a.m3u8")]
    [InlineData("https://silo.example/base", "https://silo.example/base/api/v2/authority/x", "/api/v2/authority/x")]
    // Everything a plan names (official #6391): segments, subtitles, their fonts and the burned-in artifact's source.
    [InlineData("https://silo.example/base", "https://silo.example/base/api/v2/playback/transcode/s/segment/seg_1.m4s", "/api/v2/playback/transcode/s/segment/seg_1.m4s")]
    [InlineData("https://silo.example/base", "https://silo.example/base/api/v2/stream/s/subtitles/0.vtt?file_id=42&token=t", "/api/v2/stream/s/subtitles/0.vtt?file_id=42&token=t")]
    [InlineData("https://silo.example/base", "https://silo.example/base/api/v2/stream/s/subtitles/0/fonts?st=r", "/api/v2/stream/s/subtitles/0/fonts?st=r")]
    [InlineData("https://silo.example/base", "https://silo.example/base/api/v2/auth", null)]
    [InlineData("https://silo.example/base", "https://silo.example/base/api/v2/auth/token", null)]
    [InlineData("https://silo.example/base", "https://silo.example/base/api/v2/users/me", null)]
    [InlineData("https://silo.example/base", "https://silo.example/base/auth/login", null)]
    [InlineData("https://silo.example/base", "https://silo.example/base/", null)]
    [InlineData("https://silo.example/base", "https://user:pw@silo.example/base/api/v2/stream/1", null)]
    [InlineData("https://silo.example/base", "https://silo.example/base/api/v2/stream/1#frag", null)]
    [InlineData("http://silo.example/base", "http://silo.example/base/api/v2/stream/1", null)]
    [InlineData("https://silo.example/base", "https://silo.example/Base/api/v2/stream/1", null)]
    public void DirectConnectionRouteMapsOnlyMediaUnderTheSavedBase(string saved, string url, string? expected)
        => Assert.Equal(expected, DirectMediaRoute.GatewayTarget(new Uri(saved), HttpMethod.Get, new Uri(url)));

    [Fact]
    public void DirectConnectionRouteRefusesRelativeUrlsAndOtherMethods()
    {
        var saved = new Uri(ServerUrl);
        Assert.Null(DirectMediaRoute.GatewayTarget(saved, HttpMethod.Get, new Uri("/base/api/v2/stream/1", UriKind.Relative)));
        Assert.Null(DirectMediaRoute.GatewayTarget(saved, HttpMethod.Get, null));
        Assert.Null(DirectMediaRoute.GatewayTarget(saved, HttpMethod.Delete, new Uri(ServerUrl + "/api/v2/stream/1")));
        Assert.Equal("/api/v2/stream/1", DirectMediaRoute.GatewayTarget(saved, HttpMethod.Head, new Uri(ServerUrl + "/api/v2/stream/1")));
    }

    [Fact]
    public void DirectConnectionClassifierFindsTheGatewayExceptionInTheChain()
    {
        var inner = new DirectConnectionGatewayException("gateway_process_mismatch");
        var wrapped = new HttpRequestException("connect failed", new IOException("io", inner));
        Assert.Equal("gateway_process_mismatch", DirectMediaPathClassifier.Classify(wrapped));
        Assert.True(DirectMediaPathClassifier.IsUnavailable(wrapped));
        Assert.Null(DirectMediaPathClassifier.Classify(new HttpRequestException("plain")));
        Exception unavailable = new DirectMediaPathUnavailableException("stopping", 1);
        Assert.False(unavailable is IOException or HttpRequestException);
    }

    [Fact]
    public void DirectConnectionClassifierReadsOnlyTheThreeUnavailableErrors()
    {
        static HttpResponseMessage With(HttpStatusCode status, string? error)
        {
            var response = new HttpResponseMessage(status);
            if (error != null) response.Headers.TryAddWithoutValidation(DirectConnectionGateway.ErrorHeader, error);
            return response;
        }
        Assert.Equal("path_not_ready", DirectMediaPathClassifier.Classify(With(HttpStatusCode.BadGateway, "path_not_ready")));
        Assert.Equal("misdirected", DirectMediaPathClassifier.Classify(With(HttpStatusCode.MisdirectedRequest, null)));
        Assert.Null(DirectMediaPathClassifier.Classify(With(HttpStatusCode.ServiceUnavailable, "stopping")));
        Assert.Null(DirectMediaPathClassifier.Classify(With(HttpStatusCode.BadGateway, "upstream_failed")));
        Assert.Null(DirectMediaPathClassifier.Classify(With(HttpStatusCode.OK, null)));
    }
}
