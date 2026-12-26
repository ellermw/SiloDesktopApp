using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.DirectConnections;
using static SiloPlayer.Tests.DirectConnectionSamples;

namespace SiloPlayer.Tests;

/// <summary>App rule 8: paired and regular speed tests return the receipts their hosts supply.</summary>
public sealed class DirectConnectionProbeTests
{
    private const string MediaPath = "/base/api/v2/stream/bandwidth-probe/fixture";
    private const string RegularReceipt = "rcpt.regular.fixture";
    private const string DirectReceipt = "rcpt.direct.fixture";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(60);

    private sealed class Wire : HttpMessageHandler
    {
        public string? RegularReceiptValue = RegularReceipt;
        public string? ConnectionAnswer;
        public bool RedirectRegular = true;
        public ConcurrentQueue<string> ProbeQueries { get; } = new();
        public ConcurrentQueue<(string Path, IReadOnlyList<string> DeviceIds)> MediaRequests { get; } = new();
        public ConcurrentQueue<JsonElement> Results { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            var path = uri.AbsolutePath;
            if (path.EndsWith("/api/v2/playback/capabilities"))
                return Json("""{"features":["connection_speed_v1","buffering_quality_v1"],"bandwidth_probe_url":"https://silo.example/api/v2/playback/bandwidth-probe?media_path=true"}""");
            if (path.EndsWith("/api/v2/playback/bandwidth-probe"))
            {
                ProbeQueries.Enqueue(uri.Query);
                if (RedirectRegular)
                {
                    var answer = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect);
                    answer.Headers.Location = new Uri("https://silo.example" + MediaPath + "?sig=regular");
                    return answer;
                }
            }
            if (path.EndsWith("/results"))
            {
                Results.Enqueue(JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)).RootElement.Clone());
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            if (path.EndsWith("/api/v2/playback/connection")) return ConnectionAnswer != null ? Json(ConnectionAnswer) : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            MediaRequests.Enqueue((path, request.Headers.TryGetValues("X-Silo-Device-Id", out var ids) ? ids.ToList() : []));
            var media = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new DirectConnectionPacedStream()) };
            if (RegularReceiptValue != null) media.Headers.TryAddWithoutValidation(SiloApiClient.ConnectionReceiptHeader, RegularReceiptValue);
            return media;
        }

        private static HttpResponseMessage Json(string body)
            => new(HttpStatusCode.OK) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
    }

    private sealed class Probe
    {
        public Wire Wire { get; } = new();
        public SiloApiClient Client { get; }
        public PlaybackConnectionService Service { get; }

        public Probe(DirectMediaRouting? routing)
        {
            Client = new SiloApiClient(new HttpClient(Wire));
            Client.SetBaseUrl(ServerUrl);
            Client.SetAccessToken("fixture-access");
            Client.SetProfile("fixture", "fixture-pin");
            Client.SetDeviceMetadata("fixture-device", "fixture", "windows");
            Service = PlaybackConnectionService.For(new PlaybackApi(Client));
            Service.DirectMedia = routing;
        }

        public Task<PlaybackProbeResult> TestAsync() => Service.TestAsync("fixture", false, "ethernet").WaitAsync(Bound);
    }

    private static DirectConnectionPipeResponse PacedGatewayAnswer(string? receipt = DirectReceipt)
        => new(200, "OK", receipt == null ? Array.Empty<(string, string)>() : new[] { (SiloApiClient.ConnectionReceiptHeader, receipt!) }, new byte[128_001],
            TimeSpan.FromMilliseconds(550));

    [Theory]
    [InlineData(null)]
    [InlineData(RegularReceipt)]
    public async Task DirectConnectionDeviceNotEnrolledMeasuresExactlyAsBefore(string? receipt)
    {
        var probe = new Probe(null) { Wire = { RegularReceiptValue = receipt } };
        var result = await probe.TestAsync();
        Assert.True(result.Kbps >= 100);
        Assert.DoesNotContain("media_transport", Assert.Single(probe.Wire.ProbeQueries));
        Assert.Empty(Assert.Single(probe.Wire.MediaRequests).DeviceIds);
        var posted = Assert.Single(probe.Wire.Results);
        if (receipt == null) Assert.False(posted.TryGetProperty("connection_receipt", out _));
        else Assert.Equal(receipt, posted.GetProperty("connection_receipt").GetString());
        Assert.Null(probe.Service.LastDirectProbe);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(RegularReceipt)]
    public async Task DirectConnectionSignedInButNotEnrolledMeasuresExactlyAsBefore(string? receipt)
    {
        await using var rig = new DirectConnectionRoutingRig();
        await rig.SignInAsync();
        var probe = new Probe(rig.Routing) { Wire = { RegularReceiptValue = receipt } };
        await probe.TestAsync();
        Assert.DoesNotContain("media_transport", Assert.Single(probe.Wire.ProbeQueries));
        var posted = Assert.Single(probe.Wire.Results);
        if (receipt == null) Assert.False(posted.TryGetProperty("connection_receipt", out _));
        else Assert.Equal(receipt, posted.GetProperty("connection_receipt").GetString());
        Assert.Empty(rig.Server.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RegularProbeReturnsTheHostsReceiptWhileTheHelperRestarts(bool redirectRegular)
    {
        await using var rig = new DirectConnectionRoutingRig();
        await rig.EnrolledAsync();
        rig.Engine.Raise(new DirectEngineExited(1, true));
        await rig.Service.SettleAsync();
        Assert.Equal(DirectConnectionState.Starting, rig.Service.Status.State);
        Assert.Empty(rig.Api.Withdrawals);
        var probe = new Probe(rig.Routing) { Wire = { RedirectRegular = redirectRegular } };
        var result = await probe.TestAsync();
        Assert.DoesNotContain("media_transport", Assert.Single(probe.Wire.ProbeQueries));
        Assert.Equal(RegularReceipt, result.ConnectionReceipt);
        Assert.Equal(RegularReceipt, Assert.Single(probe.Wire.Results).GetProperty("connection_receipt").GetString());
        Assert.Empty(rig.Server.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DirectConnectionEnrolledDeviceRunsThePairedTestWithReceipts(bool redirectRegular)
    {
        await using var rig = new DirectConnectionRoutingRig();
        await rig.EnrolledAsync();
        rig.Server.Respond = _ => PacedGatewayAnswer();
        var probe = new Probe(rig.Routing);
        probe.Wire.RedirectRegular = redirectRegular;

        var result = await probe.TestAsync();

        Assert.Equal(DirectMediaTransportValues.Regular, result.MediaTransport);
        Assert.False(result.MeasuredDirect);
        Assert.Contains("media_transport=regular", Assert.Single(probe.Wire.ProbeQueries));

        // The regular leg reads its bytes over TCP and names the device so the host returns a receipt.
        var regular = Assert.Single(probe.Wire.MediaRequests);
        Assert.Equal(redirectRegular ? MediaPath : "/base/api/v2/playback/bandwidth-probe", regular.Path);
        Assert.Equal(new[] { "fixture-device" }, regular.DeviceIds);

        // The initial authenticated GET itself returns the Direct bytes and receipt, without a redirect.
        var routed = Assert.Single(rig.Server.Requests);
        Assert.StartsWith("/api/v2/playback/bandwidth-probe?media_path=true&size=", routed.Target);
        Assert.Contains("&media_transport=direct", routed.Target);
        Assert.Equal(GatewayToken, routed.Headers[DirectConnectionGateway.TokenHeader]);
        Assert.Equal("fixture-device", routed.Headers["X-Silo-Device-Id"]);
        Assert.Equal("Bearer fixture-access", routed.Headers["Authorization"]);
        Assert.False(routed.Headers.ContainsKey("X-Profile-Token"));

        var posted = probe.Wire.Results.ToArray();
        Assert.Equal(2, posted.Length);
        Assert.Equal(RegularReceipt, posted[0].GetProperty("connection_receipt").GetString());
        Assert.Equal(DirectReceipt, posted[1].GetProperty("connection_receipt").GetString());
        Assert.NotNull(probe.Service.LastDirectProbe);
        Assert.Equal(DirectMediaTransportValues.Direct, probe.Service.LastDirectProbe!.MediaTransport);
        Assert.True(probe.Service.LastDirectProbe!.MeasuredDirect);
        Assert.DoesNotContain(DirectReceipt, probe.Service.LastDirectProbe.ToString());
    }

    [Fact]
    public async Task DirectConnectionAutomaticTestNeverMeasuresTheDirectPath()
    {
        // The server plans Auto over Direct under a stored probe, never under a playback sample alone (official #6393), so only
        // a test the viewer starts may leave one there.
        await using var rig = new DirectConnectionRoutingRig();
        await rig.EnrolledAsync();
        rig.Server.Respond = _ => PacedGatewayAnswer();
        var clock = new DashboardManualTime();
        var probe = new Probe(null) { Wire = { ConnectionAnswer = """{"connection":"local"}""" } };
        var service = new PlaybackConnectionService(new PlaybackApi(probe.Client), clock) { DirectMedia = rig.Routing };

        var refresh = service.RefreshAsync("fixture", false, "ethernet", true);
        for (var waited = 0; !refresh.IsCompleted && waited < 1500; waited++)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(20);
        }
        await refresh.WaitAsync(Bound);

        Assert.Contains("media_transport=regular", Assert.Single(probe.Wire.ProbeQueries));
        Assert.Equal(RegularReceipt, Assert.Single(probe.Wire.Results).GetProperty("connection_receipt").GetString());
        Assert.Empty(rig.Server.Requests);
        Assert.Null(service.LastDirectProbe);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DirectConnectionEnrolledDeviceNeverPostsWithoutAReceipt(bool tooLong)
    {
        await using var rig = new DirectConnectionRoutingRig();
        await rig.EnrolledAsync();
        var probe = new Probe(rig.Routing);
        probe.Wire.RegularReceiptValue = tooLong ? new string('r', SiloApiClient.MaxConnectionReceiptLength + 1) : null;
        await Assert.ThrowsAsync<ConnectionProbeNotSavedException>(() => probe.TestAsync());
        Assert.Empty(probe.Wire.Results);
        Assert.Empty(rig.Server.Requests);
    }

    [Fact]
    public async Task DirectConnectionDirectLegWithoutAReceiptIsNotPosted()
    {
        await using var rig = new DirectConnectionRoutingRig();
        await rig.EnrolledAsync();
        rig.Server.Respond = _ => PacedGatewayAnswer(receipt: null);
        var probe = new Probe(rig.Routing);
        await probe.TestAsync();
        Assert.Single(rig.Server.Requests);
        Assert.Single(probe.Wire.Results);
        Assert.Null(probe.Service.LastDirectProbe);
    }

    [Fact]
    public async Task DirectConnectionDirectLegServedElsewhereIsNotMeasured()
    {
        await using var rig = new DirectConnectionRoutingRig();
        await rig.EnrolledAsync();
        var probe = new Probe(rig.Routing);
        rig.Server.Respond = _ => DirectConnectionPipeResponse.Answer(307, "Temporary Redirect",
            ("Location", "https://media.example/stream/bandwidth-probe/fixture?sig=proxy"));
        await probe.TestAsync();
        Assert.Contains("media_transport=direct", Assert.Single(rig.Server.Requests).Target);
        Assert.Contains("media_transport=regular", Assert.Single(probe.Wire.ProbeQueries));
        // Only the regular leg reached the media host: a proxy's bytes are never measured as the direct path.
        Assert.Single(probe.Wire.MediaRequests);
        Assert.Single(probe.Wire.Results);
        Assert.Null(probe.Service.LastDirectProbe);
    }

    [Fact]
    public async Task DirectConnectionDirectLegOnAnUnavailablePathFailsQuietly()
    {
        await using var rig = new DirectConnectionRoutingRig();
        await rig.EnrolledAsync();
        rig.Server.Respond = _ => DirectConnectionPipeResponse.Answer(502, "Bad Gateway", (DirectConnectionGateway.ErrorHeader, "path_not_ready"));
        var probe = new Probe(rig.Routing);
        var result = await probe.TestAsync();
        Assert.True(result.Kbps >= 100);
        Assert.Single(rig.Server.Requests);
        Assert.Single(probe.Wire.Results);
        Assert.Null(probe.Service.LastDirectProbe);
    }
}

/// <summary>64,000 bytes, then 64,000 more 550 ms later, then the end 550 ms after that: one whole measured window.</summary>
internal sealed class DirectConnectionPacedStream : Stream
{
    private int _read;

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        if (_read++ == 0) return Math.Min(64000, buffer.Length);
        await Task.Delay(550, ct);
        return _read == 2 ? Math.Min(64000, buffer.Length) : 0;
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => 0; set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Flush() => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
