using System.Net;
using System.Reflection;
using SiloPlayer.Core.Api;

namespace SiloPlayer.Tests;

public sealed class TitleAllowancesTests
{
    [Fact]
    public async Task TitleAllowanceReadUsesEscapedItemPathAndActingPrimaryProof()
    {
        using var wire = new Wire();
        var client = new SiloApiClient(new HttpClient(wire));
        client.SetBaseUrl("https://allowances.fixture.invalid");
        client.SetProfile("primary", "synthetic-proof");
        var type = typeof(SiloApiClient).Assembly.GetType("SiloPlayer.Core.Api.TitleAllowancesApi");
        Assert.NotNull(type);
        var api = Activator.CreateInstance(type!, client)!;
        var task = (Task)type!.GetMethod("GetTitleProfilesAsync")!.Invoke(api, [client.CaptureContext(), "movie:1/2", CancellationToken.None])!;
        await task;
        Assert.Equal("/api/v2/catalog/items/movie%3A1%2F2/title-allowances", wire.Path);
        Assert.Equal("primary", wire.Profile);
        Assert.Equal("synthetic-proof", wire.Proof);
    }

    /// <summary>Official #5885: a refused allowance is a 422 whose one field error names the reason.</summary>
    [Theory]
    [InlineData("no_maturity_limits", "path.id", "This profile has no rating or age limit to make an exception to.")]
    [InlineData("no_library_access", "path.item_id", "This profile can't see the library this title is in.")]
    [InlineData("not_a_title", "path.item_id", "Only movies and series can be allowed.")]
    [InlineData("collection_not_live", "path.collection_id", "Only a manual collection you created can be allowed as it changes.")]
    [InlineData("invalid", "path.collection_id", "This value isn't valid.")]
    public void ARefusalTheServerExplainsShowsItsReason(string code, string location, string detail)
    {
        using var _ = SiloPlayer.Core.Localization.AppStrings.UseForCurrentFlow(
            new SiloPlayer.Core.Localization.LocaleService().Create(SiloPlayer.Core.Localization.AppLocaleResolution.Resolve("en", [], "en-US")));
        var refusal = new ApiException("validation_failed", "The request is not valid.", 422)
        { ProblemType = "validation_failed", FieldErrors = [new ApiFieldError(location, code, detail)] };
        Assert.Equal(detail, SiloPlayer.Core.Services.TitleAllowanceSession.RefusalText(refusal));
    }

    [Fact]
    public void AnyOtherFailureHasNoNamedReason()
    {
        Assert.Null(SiloPlayer.Core.Services.TitleAllowanceSession.RefusalText(new HttpRequestException("offline")));
        Assert.Null(SiloPlayer.Core.Services.TitleAllowanceSession.RefusalText(new ApiException("validation_failed", "The request is not valid.", 422)));
        Assert.Null(SiloPlayer.Core.Services.TitleAllowanceSession.RefusalText(new ApiException("validation_failed", "The request is not valid.", 422)
        { FieldErrors = [new ApiFieldError("body.collection_id", "required", "collection_id is required")] }));
        Assert.Null(SiloPlayer.Core.Services.TitleAllowanceSession.RefusalText(new ApiException("conflict", "Changed elsewhere.", 409)
        { FieldErrors = [new ApiFieldError("path.id", "no_maturity_limits", "No limit.")] }));
    }

    /// <summary>The allowance dialogs draw each household profile's picture, which the server gives as a path on itself.</summary>
    [Fact]
    public async Task HouseholdPicturesLeaveTheAllowanceSessionAsAbsoluteAddresses()
    {
        var client = new SiloApiClient(new HttpClient(new Household()));
        client.SetBaseUrl("https://allowances.fixture.invalid");
        client.SetProfile("primary", "synthetic-proof");
        var session = new SiloPlayer.Core.Services.TitleAllowanceSession(client, new() { Id = "primary", IsPrimary = true }, () => true);
        Assert.True(await session.LoadAsync());
        Assert.Equal("https://allowances.fixture.invalid/profile-avatars/farm-cow.png", session.AvatarUrl("kid"));
        Assert.Equal(session.AvatarUrl("kid"), Assert.Single(session.LimitedProfiles).AvatarUrl);
        Assert.Null(session.AvatarUrl("primary"));
        Assert.Null(session.AvatarUrl("unknown"));
    }

    private sealed class Household : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(request.RequestUri!.AbsolutePath == "/api/v2/profiles"
                    ? """{"items":[{"id":"primary","name":"Primary","is_primary":true},{"id":"kid","name":"Kid","max_content_rating":"PG","avatar_url":"/profile-avatars/farm-cow.png"}]}"""
                    : """{"state":"available"}"""),
            });
    }

    private sealed class Wire : HttpMessageHandler
    {
        internal string Path = "", Profile = "", Proof = "";
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Path = request.RequestUri!.PathAndQuery;
            Profile = request.Headers.GetValues("X-Profile-Id").Single();
            Proof = request.Headers.GetValues("X-Profile-Token").Single();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"items\":[]}") });
        }
    }
}
