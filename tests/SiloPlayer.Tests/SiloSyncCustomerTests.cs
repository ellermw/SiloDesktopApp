using System.Net;
using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Models.Auth;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

public sealed class SiloSyncCustomerTests
{
    private const string Server = "https://sync-fixture.invalid";
    private const string Device = "0c5f1a52-7e0c-4f0e-9f43-2f1f6f0c7d11";
    private static readonly string FixtureCode = new('A', 43);

    [Theory]
    [InlineData("available", true, false, false, true)]
    [InlineData("available", true, true, true, true)]
    [InlineData("disabled", true, true, false, false)]
    [InlineData("unsupported", false, false, false, false)]
    public async Task EnrollmentAndReturningAccessUseIndependentFlags(string state, bool signIn, bool appCodes,
        bool showEnrollment, bool returningDevices)
    {
        using var transport = new Wire((request, _) =>
        {
            Assert.Equal("/api/v2/auth/keys/capability", request.RequestUri!.AbsolutePath);
            Assert.Null(request.Headers.Authorization);
            return state == "unsupported" ? new(HttpStatusCode.NotFound) :
                Json(new { state, sign_in = signIn, app_codes = appCodes });
        });
        using var http = new HttpClient(transport);
        var client = CreateClient(http);
        var capability = await new SiloSyncApi(client).GetCapabilityAsync(Server);
        Assert.Equal(state != "unsupported", capability.SupportsManagement);
        Assert.Equal(showEnrollment, capability.CanIssueAppCodes);
        Assert.Equal(returningDevices, capability.CanSignBackIn);
    }

    [Fact]
    public async Task ManagementRemainsUsableWithoutEnrollmentAndDoesNotSendAcrossProfileChange()
    {
        var expected = new Queue<(string Method, string Path)>(new[]
        {
            ("GET", "/api/v2/auth/keys"), ("GET", "/api/v2/auth/device/preapprovals"),
            ("POST", $"/api/v2/auth/keys/pending/{Device}/approve"),
            ("DELETE", $"/api/v2/auth/keys/devices/{Device}")
        });
        using var transport = new Wire((request, body) =>
        {
            var next = expected.Dequeue();
            Assert.Equal(next, (request.Method.Method, request.RequestUri!.AbsolutePath));
            Assert.Equal("main-fixture", request.Headers.GetValues("X-Profile-Id").Single());
            if (next.Method == "POST")
            {
                Assert.Equal("{}", body);
                Assert.Equal("new-proof", request.Headers.GetValues("X-Profile-Token").Single());
            }
            if (next.Path.EndsWith("/keys")) return Json(new { devices = new[] { new { id = Device, kind = "app", name = "Fixture App" } } });
            if (next.Path.EndsWith("/preapprovals")) return Json(new { items = new[] { new { id = Device, device_name = "Fixture TV" } } });
            return new(HttpStatusCode.NoContent);
        });
        using var http = new HttpClient(transport);
        var client = CreateClient(http);
        var api = new SiloSyncApi(client);
        var owner = client.CaptureContext();
        Assert.Equal("Fixture App", Assert.Single((await api.GetKeysAsync(owner)).Devices).Name);
        Assert.Equal("Fixture TV", Assert.Single((await api.GetPreapprovalsAsync(owner)).Items).DeviceName);
        await api.ApprovePendingAsync(owner, Device, profileProof: "new-proof");
        await api.RevokeDeviceAsync(owner, Device);
        client.SetProfile("other-fixture");
        await Assert.ThrowsAsync<OperationCanceledException>(() => api.WithdrawPreapprovalAsync(owner, Device));
        Assert.Empty(expected);
    }

    [Theory]
    [InlineData("{\"acceptance_available\":true}", true, false)]
    [InlineData("{\"acceptance_available\":true,\"password_join\":true,\"app_join\":false}", true, false)]
    [InlineData("{\"acceptance_available\":true,\"password_join\":false,\"app_join\":true}", false, true)]
    [InlineData("{\"acceptance_available\":false,\"password_join\":true,\"app_join\":true}", false, false)]
    public void InvitationPreservesTheLegacyPasswordPathAndRequiresAnExplicitAppFlag(string json, bool password, bool app)
    {
        var invitation = JsonSerializer.Deserialize<InvitationLookupResponse>(json,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower })!;
        Assert.Equal(password, invitation.OffersPassword);
        Assert.Equal(app, invitation.OffersAppCode);
    }

    [Fact]
    public async Task InvitationCodeUsesOnlyTheSelectedOriginAndNeverPutsTheCodeOrTokenInALink()
    {
        using var transport = new Wire((request, body) =>
        {
            Assert.Equal(Server + "/api/v2/invitations/app-code", request.RequestUri!.AbsoluteUri);
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Null(request.Headers.Authorization);
            using var document = JsonDocument.Parse(body!);
            Assert.Equal("invitation-fixture", document.RootElement.GetProperty("token").GetString());
            Assert.False(document.RootElement.TryGetProperty("username", out _));
            Assert.False(document.RootElement.TryGetProperty("email", out _));
            return Json(new { code = FixtureCode, server_address = Server, expires_in = 60, link_allowed = true });
        });
        using var http = new HttpClient(transport);
        var code = await new SiloSyncApi(CreateClient(http)).IssueInvitationCodeAsync(Server, "invitation-fixture", null, null);
        var text = code.ScanText();
        Assert.NotNull(text);
        Assert.Matches("^SILOSCANA A{64} [A-P]+$", text);
        Assert.DoesNotContain(":", text);
        Assert.DoesNotContain("/", text);
    }

    [Fact]
    public async Task ClosedEnrollmentStillAllowsPasswordRecoveryWithoutReplayingTheLink()
    {
        var requests = new List<string>();
        using var transport = new Wire((request, body) =>
        {
            Assert.Null(request.Headers.Authorization);
            var path = request.RequestUri!.AbsolutePath;
            requests.Add(path);
            switch (path)
            {
                case "/api/v2/auth/sign-in-links/redeem":
                    Assert.Equal("{\"token\":\"link-fixture\"}", body);
                    return Json(new { set_password_token = "password-fixture", code = FixtureCode, server_address = Server, expires_in = 60 });
                case "/api/v2/auth/keys/capability":
                    return Json(new { state = "available", sign_in = true, app_codes = false });
                case "/api/v2/auth/sign-in-links/set-password":
                    using (var document = JsonDocument.Parse(body!))
                    {
                        Assert.Equal("password-fixture", document.RootElement.GetProperty("token").GetString());
                        Assert.True(document.RootElement.TryGetProperty("new_password", out _));
                    }
                    return new(HttpStatusCode.NoContent);
                default: throw new InvalidOperationException("Unexpected route.");
            }
        });
        using var http = new HttpClient(transport);
        var client = new SiloApiClient(http);
        client.SetBaseUrl(Server);
        using var auth = new AuthService(client, new AuthApi(client));
        var recovery = new PasswordRecovery(auth, client);
        var link = Server + "/sign-in-link#link-fixture";
        Assert.False(PasswordRecovery.TryParseSignInLink("https://other.invalid/sign-in-link#link-fixture", Server, out _));
        Assert.False(PasswordRecovery.TryParseSignInLink(Server + "/sign-in-link/link-fixture", Server, out _));
        var result = await recovery.RedeemSignInLinkAsync(link);
        Assert.True(result.CanSetPassword);
        Assert.Null(result.AppCode);
        await Assert.ThrowsAsync<InvalidOperationException>(() => recovery.RedeemSignInLinkAsync(link));
        await recovery.SetSignInLinkPasswordAsync("synthetic password", "synthetic password");
        await Assert.ThrowsAsync<InvalidOperationException>(() => recovery.SetSignInLinkPasswordAsync("synthetic password", "synthetic password"));
        Assert.Equal(new[] { "/api/v2/auth/sign-in-links/redeem", "/api/v2/auth/keys/capability", "/api/v2/auth/sign-in-links/set-password" }, requests);
    }

    [Fact]
    public void RiskRequiresLiveRecoveryAndOnlyReportedRateLimitBucketsAreWritable()
    {
        var now = DateTimeOffset.UtcNow;
        Assert.False(AppSignInRisk.CanTurnOff(null, now));
        Assert.False(AppSignInRisk.CanTurnOff([new("1", "Fixture account", null)], now));
        Assert.False(AppSignInRisk.CanTurnOff([new("1", "Fixture account", now)], now));
        Assert.True(AppSignInRisk.CanTurnOff([new("1", "Fixture account", now.AddHours(1))], now));
        using var json = JsonDocument.Parse("""{"enabled":true,"global_requests_per_second":1000,"auth_endpoints":{"key_sign_in":{"requests_per_minute":61,"burst":20}}}""");
        var values = AdminRateLimitValues.FromConfig(json.RootElement);
        Assert.True(values.HasField("auth_endpoints.key_sign_in.burst"));
        Assert.Equal(61d, values.Number("auth_endpoints.key_sign_in.requests_per_minute"));
        var endpoints = Assert.IsType<Dictionary<string, object>>(values.ToPatchBody()["auth_endpoints"]);
        Assert.DoesNotContain("key_challenge", endpoints.Keys);
        Assert.DoesNotContain("profile_set", endpoints.Keys);
    }

    private static SiloApiClient CreateClient(HttpClient http)
    {
        var client = new SiloApiClient(http);
        client.SetBaseUrl(Server);
        client.SetAccessToken("synthetic-session");
        client.SetProfile("main-fixture", "old-proof");
        return client;
    }

    private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(value))
    };

    private sealed class Wire(Func<HttpRequestMessage, string?, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => respond(request, request.Content == null ? null : await request.Content.ReadAsStringAsync(ct));
    }
}
