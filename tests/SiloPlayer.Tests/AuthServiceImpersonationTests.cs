using System.Collections.Concurrent;
using System.Net;
using System.Text;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Auth;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

/// <summary>View as user: the administrator's session is set aside in memory and comes back, and nothing of the viewed account is stored.</summary>
public sealed class AuthServiceImpersonationTests
{
    private const string Server = "https://example.test";
    private const string Route = "/admin/users/2?tab=access";

    [Fact]
    public async Task BeginSignsTheAppInAsTheAccountUnderANewGeneration()
    {
        using var app = new Fixture();
        var before = app.Client.CaptureIdentityContext();
        var generation = app.Auth.SessionGeneration;
        var events = new List<string>();
        app.Auth.LoggedOut += () => events.Add("retired:" + app.Auth.CurrentUser?.Username);
        app.Auth.ViewAsChanged += change => events.Add($"view-as:{change.Active}:{change.ReturnRoute}:{app.Client.AccessToken}");
        app.Auth.UserChanged += () => events.Add("user:" + app.Auth.CurrentUser?.Username);

        Assert.True(await app.BeginAsync());

        Assert.Equal(new[] { "retired:laura", $"view-as:True:{Route}:viewed-access", "user:laura" }, events);
        Assert.True(app.Auth.IsViewingAs);
        Assert.Equal("Owner", app.Auth.ViewAsAdminName);
        Assert.True(app.Auth.CurrentUser!.Impersonation!.Active);
        Assert.NotEqual(generation, app.Auth.SessionGeneration);
        Assert.False(app.Client.IsCurrentIdentityContext(before));
        Assert.Equal("viewed-access", app.Client.AccessToken);
        Assert.Equal("viewed-refresh", app.Auth.RefreshToken);
        Assert.Null(app.Auth.SelectedProfileId);
        Assert.Null(app.Client.ProfileId);
        app.AssertAdministratorIsStored();
        var enrolled = false;
        app.Auth.WithDirectConnectionSession(_ => enrolled = true);
        Assert.False(enrolled);
    }

    [Fact]
    public async Task NothingOfTheViewedAccountReachesTheCredentialStore()
    {
        using var app = new Fixture();
        app.Respond = (request, _) => Task.FromResult(request.RequestUri!.AbsolutePath switch
        {
            "/api/v2/auth/refresh" => Json("""{"access_token":"viewed-access-2","refresh_token":"viewed-refresh-2","expires_in":3600}"""),
            _ => Json("""{"id":"2","username":"laura","role":"user","impersonation":{"active":true,"impersonator_user_id":"1","impersonator_username":"Owner"}}"""),
        });
        await app.BeginAsync();

        app.Auth.SelectProfile("viewed-profile", "viewed-proof", new() { Id = "viewed-profile", Name = "Laura" });
        app.AssertAdministratorIsStored();
        Assert.True(await app.Auth.TryRefreshAsync());
        Assert.Equal("viewed-refresh-2", app.Auth.RefreshToken);
        app.AssertAdministratorIsStored();
        app.Auth.ClearSelectedProfile();
        app.Auth.SelectProfile("viewed-profile");
        app.AssertAdministratorIsStored();
        Assert.True(app.Auth.IsViewingAs);
    }

    [Fact]
    public async Task EndReturnsTheAdministratorWithTheirProfileAndRoute()
    {
        using var app = new Fixture();
        await app.BeginAsync();
        app.Auth.SelectProfile("viewed-profile");
        ViewAsChange? change = null;
        app.Auth.ViewAsChanged += value => change = value;
        string? sent = null;
        app.Respond = async (request, ct) =>
        {
            if (request.RequestUri!.AbsolutePath != "/api/v2/auth/impersonation/end") return Json("""{"id":"1","username":"Owner","role":"admin"}""");
            sent = $"{request.Method} {request.Headers.Authorization?.Parameter} {await request.Content!.ReadAsStringAsync(ct)}";
            return new(HttpStatusCode.NoContent);
        };

        Assert.True(await app.Auth.EndViewAsAsync());

        Assert.Equal("POST viewed-access {}", sent);
        Assert.Equal(new ViewAsChange(false, Route), change);
        app.AssertAdministratorIsBack();
        app.AssertAdministratorIsStored();
        Assert.False(await app.Auth.EndViewAsAsync());
    }

    [Theory]
    [InlineData(409, """{"type":"https://silo.example/problems/conflict","title":"Conflict","status":409}""")]
    [InlineData(400, """{"error":"not_impersonating","message":"No active impersonation session"}""")]
    [InlineData(404, """{"error":"not_found","message":"Not found"}""")]
    public async Task ASessionTheServerNoLongerCountsAsViewingStillReturnsTheAdministrator(int status, string body)
    {
        using var app = new Fixture();
        await app.BeginAsync();
        app.Respond = (request, _) => Task.FromResult(request.RequestUri!.AbsolutePath == "/api/v2/auth/impersonation/end"
            ? Json(body, (HttpStatusCode)status) : Json("""{"id":"1","username":"Owner","role":"admin"}"""));

        Assert.True(await app.Auth.EndViewAsAsync());

        app.AssertAdministratorIsBack();
        // Only a server without the route needs the viewing session signed out another way.
        Assert.Equal(status == 404, app.Requests.Contains("POST /api/v2/auth/logout viewed-access"));
    }

    [Theory]
    [InlineData(500)]
    [InlineData(403)]
    public async Task AnyOtherFailureKeepsTheViewingSession(int status)
    {
        using var app = new Fixture();
        await app.BeginAsync();
        app.Respond = (_, _) => Task.FromResult(Json("""{"error":"unavailable","message":"Try again"}""", (HttpStatusCode)status));

        await Assert.ThrowsAsync<ApiException>(() => app.Auth.EndViewAsAsync());

        Assert.True(app.Auth.IsViewingAs);
        Assert.Equal("viewed-access", app.Client.AccessToken);
        app.AssertAdministratorIsStored();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARefusedViewingSessionReturnsTheAdministratorInsteadOfSigningOut(bool whileEnding)
    {
        using var app = new Fixture();
        await app.BeginAsync();
        var changes = new List<ViewAsChange>();
        app.Auth.ViewAsChanged += changes.Add;
        app.Respond = (request, _) => Task.FromResult(request.Headers.Authorization?.Parameter == "admin-access"
            ? Json("""{"id":"1","username":"Owner","role":"admin"}""")
            : Json("""{"error":"unauthorized","message":"Session ended"}""", HttpStatusCode.Unauthorized));

        if (whileEnding) Assert.False(await app.Auth.EndViewAsAsync());
        else await Assert.ThrowsAnyAsync<Exception>(() => app.Client.GetAsync<Dictionary<string, object?>>("/api/v2/home/layout"));

        Assert.Equal(new ViewAsChange(false, Route), Assert.Single(changes));
        app.AssertAdministratorIsBack();
        app.AssertAdministratorIsStored();
    }

    [Fact]
    public async Task TransientRenewalFailureWhileEndingKeepsViewingUntilRetry()
    {
        using var app = new Fixture();
        await app.BeginAsync();
        app.Respond = (request, _) => Task.FromResult(request.RequestUri!.AbsolutePath == "/api/v2/auth/refresh"
            ? Json("""{"error":"unavailable","message":"Try again"}""", HttpStatusCode.ServiceUnavailable)
            : Json("""{"error":"unauthorized","message":"Expired"}""", HttpStatusCode.Unauthorized));

        await Assert.ThrowsAsync<ApiException>(() => app.Auth.EndViewAsAsync());

        Assert.True(app.Auth.IsViewingAs);
        Assert.Equal("viewed-refresh", app.Auth.RefreshToken);
        Assert.Single(app.Requests, line => line.StartsWith("POST /api/v2/auth/refresh ", StringComparison.Ordinal));
        app.AssertAdministratorIsStored();
        app.Respond = (request, _) => Task.FromResult(request.RequestUri!.AbsolutePath.EndsWith("/end")
            ? new HttpResponseMessage(HttpStatusCode.NoContent) : Json("""{"id":"1","username":"Owner","role":"admin"}"""));
        Assert.True(await app.Auth.EndViewAsAsync());
        app.AssertAdministratorIsBack();
    }

    [Fact]
    public async Task LegacyLogoutUsesTheBearerRenewedByTheEndRequest()
    {
        using var app = new Fixture();
        await app.BeginAsync();
        app.Respond = (request, _) => Task.FromResult(request.RequestUri!.AbsolutePath switch
        {
            "/api/v2/auth/impersonation/end" => request.Headers.Authorization?.Parameter == "viewed-access"
                ? Json("{}", HttpStatusCode.Unauthorized) : Json("{}", HttpStatusCode.NotFound),
            "/api/v2/auth/refresh" => Json("""{"access_token":"viewed-access-2","refresh_token":"viewed-refresh-2","expires_in":3600}"""),
            "/api/v2/account/me" when request.Headers.Authorization?.Parameter == "viewed-access-2" => Json("""{"id":"2","username":"laura","role":"user"}"""),
            "/api/v2/account/me" => Json("""{"id":"1","username":"Owner","role":"admin"}"""),
            _ => new HttpResponseMessage(HttpStatusCode.NoContent),
        });

        Assert.True(await app.Auth.EndViewAsAsync());

        Assert.Equal("POST /api/v2/auth/logout viewed-access-2", Assert.Single(app.Requests, line => line.Contains("logout")));
        app.AssertAdministratorIsBack();
    }

    [Fact]
    public async Task SigningOutWhileViewingLeavesNeitherSession()
    {
        using var app = new Fixture();
        await app.BeginAsync();

        await app.Auth.LogoutAsync();

        Assert.False(app.Auth.IsViewingAs);
        Assert.False(app.Auth.IsLoggedIn);
        Assert.Null(app.Client.AccessToken);
        Assert.True(app.Store.IsEmpty);
        Assert.Equal(new[] { "POST /api/v2/auth/logout viewed-access", "POST /api/v2/auth/logout admin-access" }, app.Requests.Where(line => line.Contains("logout")));
    }

    [Fact]
    public async Task SigningOutRenewsARefusedAdministratorBearerOnlyForRevocation()
    {
        using var app = new Fixture();
        await app.BeginAsync();
        string? refreshBody = null;
        app.Respond = async (request, ct) =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/v2/auth/refresh")
            {
                refreshBody = await request.Content!.ReadAsStringAsync(ct);
                return Json("""{"access_token":"admin-access-2","refresh_token":"admin-refresh-2","expires_in":3600}""");
            }
            return request.Headers.Authorization?.Parameter == "admin-access"
                ? Json("{}", HttpStatusCode.Unauthorized) : new(HttpStatusCode.NoContent);
        };

        await app.Auth.LogoutAsync();

        Assert.Contains("admin-refresh", refreshBody);
        Assert.Equal(new[] { "POST /api/v2/auth/logout viewed-access", "POST /api/v2/auth/logout admin-access",
            "POST /api/v2/auth/refresh ", "POST /api/v2/auth/logout admin-access-2" }, app.Requests);
        Assert.False(app.Auth.IsLoggedIn);
        Assert.Null(app.Client.AccessToken);
        Assert.Null(app.Auth.RefreshToken);
        Assert.True(app.Store.IsEmpty);
    }

    [Fact]
    public async Task ASupersededRequestOrASecondStartChangesNothing()
    {
        using var app = new Fixture();
        var generation = app.Auth.SessionGeneration;
        Assert.False(await app.Auth.BeginViewAsAsync(Fixture.Viewed(), Route, generation - 1));
        Assert.False(await app.Auth.BeginViewAsAsync(new() { AccessToken = "viewed-access", User = new() { Id = "2" } }, Route, generation));
        app.AssertAdministratorIsBack();

        await app.BeginAsync();
        Assert.False(await app.Auth.BeginViewAsAsync(new() { AccessToken = "third", RefreshToken = "third", User = new() { Id = "3" } }, "/admin/users/3", app.Auth.SessionGeneration));
        Assert.Equal("viewed-access", app.Client.AccessToken);
    }

    [Fact]
    public async Task ARenewalInFlightFinishesBeforeTheAdministratorIsSetAside()
    {
        using var app = new Fixture();
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Respond = async (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/v2/auth/refresh")
            {
                asked.TrySetResult();
                await release.Task;
                return Json("""{"access_token":"admin-access-2","refresh_token":"admin-refresh-2","expires_in":3600}""");
            }
            return request.RequestUri.AbsolutePath.EndsWith("/end") ? new(HttpStatusCode.NoContent) : Json("""{"id":"1","username":"Owner","role":"admin"}""");
        };
        var renewal = app.Auth.TryRefreshAsync();
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var begin = app.BeginAsync();
        Assert.False(begin.IsCompleted);
        release.SetResult();
        await renewal;
        Assert.True(await begin.WaitAsync(TimeSpan.FromSeconds(2)));

        Assert.True(await app.Auth.EndViewAsAsync());
        Assert.Equal("admin-refresh-2", app.Auth.RefreshToken);
        Assert.Equal("admin-access-2", app.Client.AccessToken);
        Assert.Equal("admin-refresh-2", app.Store.LoadCredential(Server, "refresh_token"));
    }

    [Fact]
    public async Task SigningInAgainReplacesBothSessions()
    {
        using var app = new Fixture();
        await app.BeginAsync();
        app.Auth.SetTokens("other-access", "other-refresh", 3600);
        Assert.False(app.Auth.IsViewingAs);
        Assert.Equal("other-refresh", app.Store.LoadCredential(Server, "refresh_token"));
        Assert.False(await app.Auth.EndViewAsAsync());
        Assert.Equal("other-access", app.Client.AccessToken);
    }

    [Fact]
    public void PersonalChoicesMadeWhileViewingAreNeverWritten()
    {
        var directory = Directory.CreateTempSubdirectory("silo-view-as-").FullName;
        try
        {
            var service = new SettingsService(directory);
            var settings = service.Load();
            settings.LastProfileId = "admin-profile"; settings.UiTextScale = "large"; settings.HiddenLibraryIds = [7]; settings.PlayerVolume = 80;
            service.Save(settings);

            service.HoldPersonalChoices();
            settings.LastProfileId = "viewed-profile"; settings.LastAppLanguageOverride = "de"; settings.UiTextScale = "default";
            settings.HiddenLibraryIds = []; settings.HomeBannerProfiles.Add("viewed"); settings.PlayerVolume = 40;
            service.Save(settings);

            Assert.Equal("viewed-profile", service.Load().LastProfileId);
            var restarted = new SettingsService(directory).Load();
            Assert.Equal(("admin-profile", (string?)null, "large", 40d), (restarted.LastProfileId, restarted.LastAppLanguageOverride, restarted.UiTextScale, restarted.PlayerVolume));
            Assert.Equal(new[] { 7 }, restarted.HiddenLibraryIds);
            Assert.Empty(restarted.HomeBannerProfiles);

            Assert.True(service.RestorePersonalChoices());
            Assert.False(service.RestorePersonalChoices());
            Assert.Same(settings, service.Load());
            Assert.Equal(("admin-profile", (string?)null, "large", 40d), (settings.LastProfileId, settings.LastAppLanguageOverride, settings.UiTextScale, settings.PlayerVolume));
            Assert.Equal(new[] { 7 }, settings.HiddenLibraryIds);
            Assert.Empty(settings.HomeBannerProfiles);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class Fixture : HttpMessageHandler
    {
        internal readonly MemoryStore Store = new();
        internal readonly SiloApiClient Client;
        internal readonly AuthService Auth;
        internal Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Respond = (_, _) => Task.FromResult(Json("{}"));
        private readonly ConcurrentQueue<string> _requests = new();
        internal string[] Requests => [.. _requests];

        internal Fixture()
        {
            Client = new(new HttpClient(this, disposeHandler: false));
            Client.SetBaseUrl(Server);
            Auth = new(Client, new AuthApi(Client), Store, (_, ct) => Task.Delay(Timeout.InfiniteTimeSpan, ct));
            Client.SetTokenRefresher(ct => Auth.TryRefreshAsync(ct));
            Auth.SetTokens("admin-access", "admin-refresh", 3600);
            Auth.SetCurrentUser(new() { Id = "1", Username = "Owner", Role = "admin" });
            Auth.SelectProfile("admin-profile", "admin-proof", new() { Id = "admin-profile", Name = "Owner", IsPrimary = true });
        }

        internal static LoginResponse Viewed() => new()
        {
            AccessToken = "viewed-access", RefreshToken = "viewed-refresh", ExpiresIn = 3600, User = new() { Id = "2", Username = "laura", Role = "user" },
        };
        internal Task<bool> BeginAsync() => Auth.BeginViewAsAsync(Viewed(), Route, Auth.SessionGeneration);

        internal void AssertAdministratorIsStored()
        {
            Assert.Equal("admin-refresh", Store.LoadCredential(Server, "refresh_token"));
            Assert.Equal("admin-profile", Store.LoadCredential(Server, "profile_id"));
            Assert.Equal("admin-proof", Store.LoadCredential(Server, "profile_token"));
        }

        internal void AssertAdministratorIsBack()
        {
            Assert.False(Auth.IsViewingAs);
            Assert.Null(Auth.ViewAsAdminName);
            Assert.Equal("Owner", Auth.CurrentUser?.Username);
            Assert.Equal("admin-access", Client.AccessToken);
            Assert.Equal("admin-refresh", Auth.RefreshToken);
            Assert.Equal("admin-profile", Auth.SelectedProfileId);
            Assert.True(Auth.SelectedProfile?.IsPrimary);
            Assert.Equal("admin-profile", Client.ProfileId);
            Assert.Equal("admin-proof", Client.ProfileToken);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            _requests.Enqueue($"{request.Method} {request.RequestUri!.AbsolutePath} {request.Headers.Authorization?.Parameter}");
            return Respond(request, cancellationToken);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) Auth.Dispose();
            base.Dispose(disposing);
        }
    }

    private sealed class MemoryStore : ICredentialStore
    {
        private readonly ConcurrentDictionary<string, string> _values = new();
        internal bool IsEmpty => _values.IsEmpty;
        public void SaveCredential(string serverUrl, string key, string value) => _values[serverUrl + "\n" + key] = value;
        public string? LoadCredential(string serverUrl, string key) => _values.GetValueOrDefault(serverUrl + "\n" + key);
        public void DeleteCredential(string serverUrl, string key) => _values.TryRemove(serverUrl + "\n" + key, out _);
        public void DeleteAllForServer(string serverUrl)
        {
            foreach (var key in _values.Keys.Where(key => key.StartsWith(serverUrl + "\n", StringComparison.OrdinalIgnoreCase))) _values.TryRemove(key, out _);
        }
    }
}
