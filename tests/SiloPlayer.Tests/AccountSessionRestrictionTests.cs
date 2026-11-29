using System.Text.Json;
using SiloPlayer.Core.Models.Auth;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

public sealed class AccountSessionRestrictionTests
{
    private static readonly JsonSerializerOptions Wire = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    [Theory]
    [InlineData("""{"available":true}""", """{"can_unlink":true}""", true)]
    [InlineData("""{"available":true,"revoke_other_sessions":true}""", """{"can_link":true,"can_unlink":true}""", true)]
    [InlineData("""{"available":true,"revoke_other_sessions":false}""", """{"can_link":false,"can_unlink":true}""", false)]
    public void OptionalPermissionsDefaultToAllowed(string sessionsJson, string identitiesJson, bool allowed)
    {
        var sessions = JsonSerializer.Deserialize<LoginSessionCapabilities>(sessionsJson, Wire)!;
        var identities = JsonSerializer.Deserialize<AccountIdentityCollection>(identitiesJson, Wire)!;
        Assert.True(sessions.Available);
        Assert.Equal(allowed, sessions.RevokeOtherSessions);
        Assert.Equal(allowed, identities.CanLink);
        Assert.True(identities.CanUnlink);
    }

    [Fact]
    public void DeviceCodePlaceholdersAreRedactedOnlyForOtherSessionsWithMatchingDates()
    {
        const string list = """
            {"current_session":{"id":"own","current":true,"device_name":"This app","created_at":"2026-11-26T00:00:00Z","expires_at":"2026-12-26T00:00:00Z"},
             "items":[
                {"id":"other","current":false,"device_name":"","ip_address":"","last_seen_at":null,"created_at":"2026-11-26T00:00:00Z","expires_at":"2026-12-26T00:00:00Z"},
                {"id":"named","device_name":"Other device","created_at":"2026-11-26T00:00:00Z","expires_at":"2026-12-26T00:00:00Z"},
                {"id":"registered","device_id":"registered-device","created_at":"2026-11-26T00:00:00Z","expires_at":"2026-12-26T00:00:00Z"},
                {"id":"anonymous","created_at":"2026-11-25T00:00:00Z","expires_at":"2026-12-25T00:00:00Z"}]}
            """;
        var result = JsonSerializer.Deserialize<AuthSessionsResponse>(list, Wire)!;
        var own = Assert.IsType<AuthSession>(result.CurrentSession);
        Assert.True(LoginSessionDisplay.HasRedactedDetails(result.Sessions[0], own));
        Assert.Equal("other", result.Sessions[0].Id);
        Assert.False(LoginSessionDisplay.HasRedactedDetails(own, own));
        Assert.False(LoginSessionDisplay.HasRedactedDetails(result.Sessions[0], null));
        Assert.All(result.Sessions.Skip(1), session => Assert.False(LoginSessionDisplay.HasRedactedDetails(session, own)));
    }

    [Fact]
    public void ReducedRowsAreJudgedAgainstTheirOwnPage()
    {
        // Official #5417: a token refresh between two pages moves the caller's expires_at, and each page's reduced
        // items repeat that page's own current session times.
        const string first = """
            {"current_session":{"id":"own","current":true,"device_name":"This app","created_at":"2026-11-26T00:00:00Z","expires_at":"2026-12-26T00:00:00Z"},
             "items":[
                {"id":"visitor-a","current":false,"device_name":"","ip_address":"","last_seen_at":null,"created_at":"2026-11-26T00:00:00Z","expires_at":"2026-12-26T00:00:00Z"},
                {"id":"moved","current":false,"device_name":"","ip_address":"","last_seen_at":null,"created_at":"2026-11-26T00:00:00Z","expires_at":"2026-12-26T00:00:00Z"},
                {"id":"named","device_name":"Other device","created_at":"2026-11-26T00:00:00Z","expires_at":"2026-12-26T00:00:00Z"}]}
            """;
        const string second = """
            {"items":[
                {"id":"own","current":true,"device_name":"This app","created_at":"2026-11-26T00:00:00Z","expires_at":"2026-12-27T00:00:00Z"},
                {"id":"visitor-b","current":false,"device_name":"","ip_address":"","last_seen_at":null,"created_at":"2026-11-26T00:00:00Z","expires_at":"2026-12-27T00:00:00Z"},
                {"id":"moved","current":false,"device_name":"Brought in full","created_at":"2026-11-20T00:00:00Z","expires_at":"2026-12-20T00:00:00Z"}]}
            """;
        var reduced = new HashSet<string>();
        foreach (var json in new[] { first, second })
        {
            var page = JsonSerializer.Deserialize<AuthSessionsResponse>(json, Wire)!;
            LoginSessionDisplay.MarkReduced(reduced, page.CurrentSession, page.Sessions);
        }

        // The first page's row stays reduced although the second page's current session has another expiry, the
        // second page's row is judged against the current item on its own page, and an id brought in full is cleared.
        Assert.Equal(new[] { "visitor-a", "visitor-b" }, reduced.Order());
        Assert.False(LoginSessionDisplay.HasRedactedDetails(
            JsonSerializer.Deserialize<AuthSessionsResponse>(first, Wire)!.Sessions[0],
            JsonSerializer.Deserialize<AuthSessionsResponse>(second, Wire)!.Sessions[0]));
    }
}
