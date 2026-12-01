using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

public sealed class EpisodeOrderTests
{
    private const string Item = "/api/v2/admin/items/item-1";
    private const string Order = Item + "/episode-order";
    private const string Seasons = Item + "/custom-seasons";
    private const string Posters = Seasons + "/posters";
    private const string Job = "/api/v2/admin/jobs/item-refresh-1";
    private const string SentETag = "\"order-2\"";
    private const string NewETag = "\"order-3\"";
    private static readonly EpisodeOrderChoice Dvd = new("tvdb", "dvd");
    private static readonly CustomSeasonsSave Arrangement = new("tvdb", "", "", [
        new(1, "Arc one", "", ["tvdb:85173"]), new(0, "", "", []),
    ]);
    private static readonly JsonSerializerOptions SnakeCase = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReadsChoiceAndOptionalProvidersWithETag(bool withOrders)
    {
        using var wire = new Wire(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal(Order + "?orders=" + (withOrders ? "true" : "false"), request.RequestUri!.PathAndQuery);
            return OrderResponse(withOrders ? OrderFixture : Replace(OrderFixture, "providers", "[]"));
        });
        var result = Assert.IsType<ApiResponse<AdminEpisodeOrder>>(await wire.Api.GetEpisodeOrderAsync(wire.Owner, "item-1", withOrders));
        Assert.Equal(SentETag, result.ETag);
        Assert.False(result.Body.Inherited);
        Assert.Equal("tvdb", result.Body.LibraryProvider);
        Assert.Equal("DVD Order", result.Body.OrderName);
        Assert.Equal(Dvd, result.Body.Choice);
        Assert.Equal(withOrders ? 2 : 0, result.Body.Providers.Count);
        if (withOrders)
        {
            var provider = result.Body.Providers[0];
            Assert.True(provider.Supported);
            Assert.False(provider.Failed);
            Assert.True(provider.Orders[0].IsDefault);
            Assert.Equal(new EpisodeOrderOption("dvd", "DVD Order", "dvd", null, 10, 0, false), provider.Orders[1]);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadsStoredOrFreshSeasonsWithEscapedBaseAndETag(bool startOver)
    {
        using var wire = new Wire(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal(Seasons + (startOver ? "?start_over=true&provider=tmdb&order_id=group%2Fone%26two&file_order=order" : ""),
                request.RequestUri!.PathAndQuery);
            return OrderResponse(SeasonsFixture);
        });
        var basis = startOver ? new EpisodeOrderChoice("tmdb", "group/one&two", "order", "custom") : null;
        var result = Assert.IsType<ApiResponse<AdminCustomSeasons>>(await wire.Api.GetCustomSeasonsAsync(wire.Owner, "item-1", basis));
        Assert.Equal(SentETag, result.ETag);
        Assert.True(result.Body.Saved);
        Assert.Equal(new("tvdb", "", "", "custom"), result.Body.Choice);
        Assert.Equal("tvdb", result.Body.StructureProvider);
        Assert.Equal(2, result.Body.FileCount);
        Assert.Equal(1, result.Body.MatchedFiles);
        Assert.Single(result.Body.UnmatchedFiles);
        Assert.Equal(new EpisodeOrderFileFit("", 1, 1, 1), Assert.Single(result.Body.FileOrderFits));
        Assert.Collection(result.Body.Seasons,
            season =>
            {
                Assert.Equal("Arc one", season.Title);
                Assert.Equal("Season 1", season.ProviderTitle);
                Assert.Equal(new CustomSeasonEpisode("tvdb:85173", "Children of the Gods", 1, 1, null,
                    "Stargate SG-1 - S01E01.mkv", false, null), Assert.Single(season.Episodes));
            },
            season => { Assert.Equal(0, season.Number); Assert.Empty(season.Episodes); });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SavesFixtureBodyOnceThenFollowsJobWithoutPollingTooSoon(bool arrangement)
    {
        var accepted = false;
        var polls = 0;
        var sinceLastPoll = new Stopwatch();
        using var wire = new Wire(request =>
        {
            if (request.Method == HttpMethod.Put)
            {
                Assert.Equal(arrangement ? Seasons : Order, request.RequestUri!.AbsolutePath);
                Assert.Equal(SentETag, Assert.Single(request.Headers.IfMatch).ToString());
                AssertBody(request, arrangement
                    ? """{"provider":"tvdb","order_id":"","file_order":"","seasons":[{"number":1,"title":"Arc one","overview":"","episodes":["tvdb:85173"]},{"number":0,"title":"","overview":"","episodes":[]}]}"""
                    : """{"provider":"tvdb","order_id":"dvd","file_order":"","layout":"seasons"}""");
                return Queued(arrangement);
            }

            Assert.True(accepted);
            Assert.Equal(Job, request.RequestUri!.PathAndQuery);
            Assert.True(sinceLastPoll.Elapsed >= TimeSpan.FromMilliseconds(1400), "Retry-After: 0 must not bypass the poll delay.");
            sinceLastPoll.Restart();
            return JobResponse(++polls == 1 ? "running" : "succeeded");
        });
        var result = await Save(wire, arrangement, receipt =>
        {
            Assert.False(accepted);
            Assert.Equal("item_refresh", receipt.Job.Kind);
            Assert.Equal("queued", receipt.Job.State);
            Assert.False(receipt.Job.Terminal);
            Assert.Equal(Job, receipt.Location?.OriginalString);
            Assert.Equal(0, receipt.RetryAfterSeconds);
            accepted = true;
            sinceLastPoll.Start();
        });
        Assert.Equal(EpisodeOrderSaveOutcome.Applied, result.Outcome);
        Assert.True(result.Job?.Succeeded);
        Assert.Equal(2, polls);
        Assert.Single(wire.Seen, request => request.Method == HttpMethod.Put);
    }

    [Fact]
    public async Task RenumberWaitBudgetExpiresBeforeALongRetryHint()
    {
        using var wire = new Wire(request =>
        {
            Assert.Equal(HttpMethod.Put, request.Method);
            var response = Queued(false);
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(10));
            return response;
        });
        var api = new EpisodeOrderApi(wire.Client, new(wire.Client), TimeSpan.FromMilliseconds(50));

        var result = await api.SaveEpisodeOrderAndWaitAsync(wire.Owner, "item-1", SentETag, Dvd)
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(EpisodeOrderSaveOutcome.RenumberUnconfirmed, result.Outcome);
        Assert.Equal("queued", result.Job?.State);
        Assert.Single(wire.Seen, request => request.Method == HttpMethod.Put);
        Assert.DoesNotContain(wire.Seen, request => request.RequestUri!.AbsolutePath == Job);
    }

    [Fact]
    public async Task CustomSeasonPosterIsAnOptionalReferenceOnSave()
    {
        var save = Arrangement with
        {
            Seasons = [Arrangement.Seasons[0] with { Poster = new("upload://sha256:ab12") }],
        };
        using var wire = new Wire(request =>
        {
            if (request.Method == HttpMethod.Get) return JobResponse("succeeded");
            AssertBody(request, """{"provider":"tvdb","order_id":"","file_order":"","seasons":[{"number":1,"title":"Arc one","overview":"","episodes":["tvdb:85173"],"poster":{"source":"upload://sha256:ab12"}}]}""");
            return Queued(true);
        });
        Assert.Equal(EpisodeOrderSaveOutcome.Applied,
            (await wire.Api.SaveCustomSeasonsAndWaitAsync(wire.Owner, "item-1", SentETag, save)).Outcome);
    }

    [Fact]
    public async Task UploadsMultipartImageAndReturnsReferenceAndUrl()
    {
        using var wire = new Wire(request =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal(Posters, request.RequestUri!.PathAndQuery);
            var multipart = Assert.IsType<MultipartFormDataContent>(request.Content);
            Assert.Equal("multipart/form-data", multipart.Headers.ContentType?.MediaType);
            var image = Assert.Single(multipart);
            Assert.Equal("image", image.Headers.ContentDisposition?.Name?.Trim('"'));
            Assert.Equal("season.png", image.Headers.ContentDisposition?.FileName?.Trim('"'));
            Assert.Equal("image/png", image.Headers.ContentType?.MediaType);
            Assert.Equal(new byte[] { 137, 80, 78, 71 }, image.ReadAsByteArrayAsync().GetAwaiter().GetResult());
            return Json("""{"poster":{"source":"upload://sha256:ab12"},"poster_url":"/api/v2/artwork/poster"}""");
        });
        Assert.Equal(new CustomSeasonPosterUploaded(new("upload://sha256:ab12"), "/api/v2/artwork/poster"),
            await wire.UploadAsync());
    }

    [Theory]
    [InlineData(413, "payload_too_large", null)]
    [InlineData(415, "unsupported_media_type", null)]
    [InlineData(422, "validation_failed", "body.image")]
    [InlineData(409, "capability_not_configured", null)]
    public async Task PreservesPosterRefusalWithoutRetry(int status, string code, string? field)
    {
        using var wire = new Wire(_ => Problem(status, code, field));
        var error = await Assert.ThrowsAsync<ApiException>(wire.UploadAsync);
        Assert.Equal(status, error.StatusCode);
        Assert.Equal(code, error.ProblemType);
        Assert.Equal(field, error.ErrorLocation);
        Assert.Single(wire.Seen, request => request.Method == HttpMethod.Post);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"episode_ordering":false}""")]
    public async Task MissingOrFalseCapabilityDoesNotSendItemRequests(string capability)
    {
        using var wire = new Wire(_ => throw new InvalidOperationException("Feature route should not be called."), () => Json(capability));
        Assert.Null(await wire.Api.GetEpisodeOrderAsync(wire.Owner, "item-1", true));
        Assert.Null(await wire.Api.GetCustomSeasonsAsync(wire.Owner, "item-1"));
        Assert.Null(await wire.UploadAsync());
        Assert.Equal(EpisodeOrderSaveOutcome.NotSupported, (await Save(wire, false)).Outcome);
        Assert.Equal(EpisodeOrderSaveOutcome.NotSupported, (await Save(wire, true)).Outcome);
        Assert.Equal(5, wire.Seen.Count);
    }

    [Theory]
    [InlineData(404)]
    [InlineData(405)]
    public async Task MissingFeatureRoutesAreUnsupportedEvenWhenCapabilityCannotBeRead(int status)
    {
        using var wire = new Wire(_ => Problem(status, "not_found"), () => Problem(403, "permission_denied"));
        Assert.Null(await wire.Api.GetEpisodeOrderAsync(wire.Owner, "item-1", false));
        Assert.Null(await wire.Api.GetCustomSeasonsAsync(wire.Owner, "item-1"));
        Assert.Null(await wire.UploadAsync());
        Assert.Equal(EpisodeOrderSaveOutcome.NotSupported, (await Save(wire, false)).Outcome);
        Assert.Equal(EpisodeOrderSaveOutcome.NotSupported, (await Save(wire, true)).Outcome);
    }

    [Fact]
    public async Task CuratorCanReadOrderAndWrongTypeKeepsItsFieldError()
    {
        using var wire = new Wire(request => request.RequestUri!.AbsolutePath == Order
            ? OrderResponse(OrderFixture)
            : Problem(422, "validation_failed", "path.id", "only a series has an episode order"),
            () => Problem(403, "permission_denied"));
        Assert.NotNull(await wire.Api.GetEpisodeOrderAsync(wire.Owner, "item-1", false));
        var error = await Assert.ThrowsAsync<ApiException>(() => wire.Api.GetEpisodeOrderAsync(wire.Owner, "episode-1", false));
        Assert.Equal("path.id", error.ErrorLocation);
        Assert.Equal("only a series has an episode order", Assert.Single(error.FieldErrors).Detail);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StaleWriteReturnsTheNewValidatorForAnExplicitRetry(bool arrangement)
    {
        using var wire = new Wire(request =>
        {
            Assert.Equal(HttpMethod.Put, request.Method);
            return Assert.Single(request.Headers.IfMatch).ToString() == SentETag
                ? WithETag(Problem(412, "precondition_failed"), NewETag)
                : Problem(428, "precondition_required");
        });
        var conflict = await Save(wire, arrangement);
        Assert.Equal(EpisodeOrderSaveOutcome.Conflict, conflict.Outcome);
        Assert.Equal(NewETag, conflict.CurrentETag);
        Assert.Single(wire.Seen, request => request.Method == HttpMethod.Put);
    }

    [Theory]
    [InlineData(false, 409, "conflict", null, "The series has no indexed files")]
    [InlineData(false, 409, "conflict", null, "A metadata refresh is already queued or running")]
    [InlineData(false, 422, "validation_failed", "body", "custom layout without an arrangement")]
    [InlineData(false, 422, "validation_failed", "body", "provider differs from the arrangement")]
    [InlineData(true, 422, "validation_failed", "body", "poster source was not uploaded for this series")]
    [InlineData(false, 428, "precondition_required", null, "Missing validator")]
    [InlineData(false, 401, "token_refresh_required", null, "Sign in again")]
    public async Task RefusedSavePreservesProblemAndNeverReplays(
        bool arrangement, int status, string code, string? field, string detail)
    {
        using var wire = new Wire(request => request.Method == HttpMethod.Put
            ? Problem(status, code, field, detail) : OrderResponse(OrderFixture));
        wire.Client.SetTokenRefresher(_ => throw new InvalidOperationException("The write must not be replayed."));
        var result = await Save(wire, arrangement);
        Assert.Equal(EpisodeOrderSaveOutcome.Refused, result.Outcome);
        var error = Assert.IsType<ApiException>(result.Error);
        Assert.Equal(status, error.StatusCode);
        Assert.Equal(code, error.ProblemType);
        Assert.Equal(field, error.ErrorLocation);
        Assert.Equal(detail, error.Message);
        Assert.Single(wire.Seen, request => request.Method == HttpMethod.Put);
        Assert.Single(wire.Seen, request => request.RequestUri!.PathAndQuery == Order + "?orders=false");
    }

    [Theory]
    [InlineData(500, NewETag, true, EpisodeOrderSaveOutcome.SavedNotApplied)]
    [InlineData(409, NewETag, true, EpisodeOrderSaveOutcome.SavedNotApplied)]
    [InlineData(500, SentETag, true, EpisodeOrderSaveOutcome.SaveFailed)]
    [InlineData(500, NewETag, false, EpisodeOrderSaveOutcome.SaveFailed)]
    public async Task ReconcilesAFailedWriteOnlyIfTheValidatorAndChoiceConfirmIt(
        int errorStatus, string validator, bool sameChoice, EpisodeOrderSaveOutcome expected)
    {
        using var wire = new Wire(request => request.Method == HttpMethod.Put
            ? Problem(errorStatus, "conflict") : OrderResponse(
                sameChoice ? OrderFixture : OrderFixture.Replace("\"order_id\": \"dvd\"", "\"order_id\": \"\""), validator));
        var result = await Save(wire, false);
        Assert.Equal(expected, result.Outcome);
        Assert.Equal(expected == EpisodeOrderSaveOutcome.SavedNotApplied ? NewETag : null, result.CurrentETag);
    }

    [Theory]
    [InlineData(false, false, EpisodeOrderSaveOutcome.SavedNotApplied)]
    [InlineData(true, false, EpisodeOrderSaveOutcome.SaveFailed)]
    [InlineData(false, true, EpisodeOrderSaveOutcome.SaveFailed)]
    public async Task ReconcilesArrangementOnlyWhenNonEmptySeasonKeysMatchAtTheSameRevision(
        bool wrongKeys, bool changedAfterRead, EpisodeOrderSaveOutcome expected)
    {
        using var wire = new Wire(request =>
        {
            if (request.Method == HttpMethod.Put) return Problem(500, "internal_error");
            if (request.RequestUri!.AbsolutePath == Order)
                return OrderResponse(Replace(OrderFixture, "choice", """{"provider":"tvdb","order_id":"","file_order":"","layout":"custom"}"""), NewETag);
            return OrderResponse(wrongKeys ? SeasonsFixture.Replace("tvdb:85173", "tvdb:other") : SeasonsFixture,
                changedAfterRead ? "\"order-4\"" : NewETag);
        });
        var send = Arrangement with { Seasons = [Arrangement.Seasons[0], new(2, "Empty", "", [])] };
        var result = await wire.Api.SaveCustomSeasonsAndWaitAsync(wire.Owner, "item-1", SentETag, send);
        Assert.Equal(expected, result.Outcome);
        Assert.Single(wire.Seen, request => request.RequestUri!.PathAndQuery == Seasons && request.Method == HttpMethod.Get);
    }

    [Theory]
    [InlineData("failed", EpisodeOrderSaveOutcome.RenumberFailed)]
    [InlineData("canceled", EpisodeOrderSaveOutcome.RenumberFailed)]
    [InlineData("forbidden", EpisodeOrderSaveOutcome.RenumberUnconfirmed)]
    [InlineData("missing", EpisodeOrderSaveOutcome.RenumberUnconfirmed)]
    public async Task AcceptanceIsPreservedWhenRenumberingFailsOrCannotBeConfirmed(string state, EpisodeOrderSaveOutcome expected)
    {
        using var wire = new Wire(request => request.Method == HttpMethod.Put ? Queued(false)
            : state == "forbidden" ? Problem(403, "permission_denied")
            : state == "missing" ? Problem(404, "not_found") : JobResponse(state));
        var result = await Save(wire, false);
        Assert.Equal(expected, result.Outcome);
        Assert.Equal("item-refresh-1", result.Job?.Id);
        Assert.Equal(state == "failed" ? "refresh failed" : null, result.Job?.Failure?.Detail);
        Assert.DoesNotContain(wire.Seen, request => request.RequestUri!.PathAndQuery == Order + "?orders=false");
    }

    [Fact]
    public async Task AcceptedSaveSurvivesTransportRetirementButNotProfileReplacement()
    {
        using var reconnect = new Wire(request => request.Method == HttpMethod.Put ? Queued(false) : JobResponse("succeeded"));
        var applied = await Save(reconnect, false, receipt => Assert.True(
            reconnect.Client.TryInvalidateAccessContext(reconnect.Owner, out _, transportCatchUp: true)));
        Assert.Equal(EpisodeOrderSaveOutcome.Applied, applied.Outcome);

        using var replacement = new Wire(_ => Queued(false));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Save(replacement, false, _ => replacement.Client.SetProfile("other")));
        Assert.DoesNotContain(replacement.Seen, request => request.RequestUri!.AbsolutePath == Job);
    }

    [Fact]
    public void DraftRoundTripsTheCanonicalWireChoicesAndNormalizesNamedFilesWithoutAnOrder()
    {
        foreach (var library in EpisodeOrderText.Providers)
        foreach (var source in new[] { "", "tvdb", "tmdb" })
        foreach (var layout in new[] { "seasons", "absolute", "custom" })
        foreach (var order in source == "" ? new[] { "" } : new[] { "", "dvd" })
        {
            var structure = source == "" ? library : source;
            var files = order == "" ? new[] { "", EpisodeOrderText.OtherProvider(structure) }
                : new[] { "", EpisodeOrderText.OtherProvider(structure), "order" };
            foreach (var fileOrder in files)
            {
                var choice = new EpisodeOrderChoice(source, order, fileOrder, layout);
                Assert.Equal(choice, EpisodeOrderDraft.DraftOf(choice, library).ChoiceOf(library));
            }
        }

        var draft = new EpisodeOrderDraft("library", "leftover", "order", "seasons");
        Assert.Equal("tmdb", draft.Normalized("tmdb").Files);
        Assert.Equal(new EpisodeOrderChoice(), draft.ChoiceOf("tmdb"));
        Assert.Equal("tvdb", new EpisodeOrderDraft("tvdb", "", "order", "absolute").Normalized("tmdb").Files);
        Assert.True(EpisodeOrderDraft.SameBase(Dvd, Dvd with { Layout = "absolute" }));
        Assert.False(EpisodeOrderDraft.SameBase(Dvd, Dvd with { FileOrder = "tmdb" }));
    }

    [Fact]
    public void CatalogNamesOrdersLayoutsAndArrangedSeasons()
    {
        using var locale = AppStrings.UseForCurrentFlow(LocaleService.Shared.Create(
            AppLocaleResolution.Resolve(null, ["en-US"], "en-US")));
        var state = JsonSerializer.Deserialize<AdminEpisodeOrder>(OrderFixture, SnakeCase)!;
        const string dvd = "TVDB \u201cDVD Order\u201d";
        Assert.Equal(dvd, EpisodeOrderText.EpisodeOrderSummary(state));
        Assert.Equal(dvd, EpisodeOrderText.ChosenOrderLabel(state, EpisodeOrderDraft.DraftOf(Dvd, "tvdb"), "tvdb"));
        Assert.Equal("TVDB aired order", EpisodeOrderText.ChosenOrderLabel(state, new("library", "", "tvdb", "seasons"), "tvdb"));
        Assert.Equal(dvd + " · one season", EpisodeOrderText.EpisodeOrderSummary(state with { Choice = Dvd with { Layout = "absolute" } }));
        Assert.Equal(dvd + " · arranged by hand · files named in TMDB aired order", EpisodeOrderText.EpisodeOrderSummary(
            state with { Choice = Dvd with { Layout = "custom", FileOrder = "tmdb" } }));
        Assert.Equal("TMDB aired order (library default)", EpisodeOrderText.EpisodeOrderSummary(
            state with { Inherited = true, LibraryProvider = "tmdb", Choice = new() }));
        Assert.Equal(dvd, EpisodeOrderText.EpisodeOrderSummary(state with { Choice = Dvd with { FileOrder = "order" } }));
        Assert.Equal("TVDB \u201cunknown\u201d", EpisodeOrderText.EpisodeOrderLabel("tvdb", "unknown"));

        var seasons = JsonSerializer.Deserialize<AdminCustomSeasons>(SeasonsFixture, SnakeCase)!;
        var arranged = ArrangeSeasons.ArrangedOf(seasons);
        var season = Assert.Single(arranged.Seasons);
        Assert.Equal("Arc one", season.Title);
        Assert.Equal("tvdb:85173", Assert.Single(season.EpisodeKeys));
        Assert.Empty(arranged.Specials);
        Assert.Equal("Season 2 · Abydos Arc", ArrangeSeasons.SeasonLabel(2, "Abydos Arc"));
        Assert.Equal("Season 2", ArrangeSeasons.SeasonLabel(2, "Season 2"));
        Assert.Equal("Specials", ArrangeSeasons.SeasonLabel(0, "Own title"));
    }

    [Fact]
    public void SuggestionsKeepFirstCountTieAndPreferCurrentNamingForTitleTies()
    {
        var fits = JsonSerializer.Deserialize<AdminCustomSeasons>(SeasonsFixture, SnakeCase)! with
        {
            FileOrderFits = [new("tmdb", 2, 2, 1), new("order", 2, 2, 1), new("", 1, 1, 1)],
        };
        Assert.Equal("tmdb", EpisodeOrderText.SuggestedFiles(fits, "tvdb", "tvdb"));
        Assert.Null(EpisodeOrderText.SuggestedFiles(fits, "tmdb", "tvdb"));
        Assert.Null(EpisodeOrderText.SuggestedFiles(fits with { MatchedFiles = 2 }, "tvdb", "tvdb"));
        Assert.Equal("order", EpisodeOrderText.BestTitledFiles(fits, "order", "tvdb"));
        Assert.Equal("tvdb", EpisodeOrderText.BestTitledFiles(fits, "tvdb", "tvdb"));
        Assert.Equal("tmdb", EpisodeOrderText.BestTitledFiles(fits, "other", "tvdb"));
        Assert.Equal("", EpisodeOrderText.FitOf(fits, "tvdb", "tvdb")?.FileOrder);
        Assert.Equal(1, EpisodeOrderText.TitleMismatches(EpisodeOrderText.FitOf(fits, "tmdb", "tvdb")));
        Assert.Null(EpisodeOrderText.BestTitledFiles(fits with { FileOrderFits = [new("", 1, 1, 0)] }, "tvdb", "tvdb"));
    }

    private static Task<EpisodeOrderSaveResult> Save(Wire wire, bool arrangement, Action<EpisodeOrderJobReceipt>? accepted = null)
        => arrangement ? wire.Api.SaveCustomSeasonsAndWaitAsync(wire.Owner, "item-1", SentETag, Arrangement, accepted)
            : wire.Api.SaveEpisodeOrderAndWaitAsync(wire.Owner, "item-1", SentETag, Dvd, accepted);

    private static HttpResponseMessage Queued(bool arrangement)
    {
        var response = Json(Fixture(arrangement ? "admin_custom_seasons_saved" : "admin_episode_order_saved"), 202);
        response.Headers.Location = new Uri(Job, UriKind.Relative);
        response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.Zero);
        return response;
    }

    private static HttpResponseMessage JobResponse(string state)
    {
        var response = Json(JsonSerializer.Serialize(new
        {
            id = "item-refresh-1", kind = "item_refresh", state, terminal = state != "running",
            failure = state == "failed" ? new { detail = "refresh failed" } : null,
        }));
        response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.Zero);
        return response;
    }

    private static HttpResponseMessage Problem(int status, string code, string? field = null, string? detail = null)
        => Json(JsonSerializer.Serialize(new
        {
            type = "https://fixture.invalid/docs/api/v2/problems/" + code,
            detail = detail ?? code, errors = field == null ? [] : new[] { new { location = field, code = "invalid", detail } },
        }), status, "application/problem+json");

    private static HttpResponseMessage Json(string text, int status = 200, string mediaType = "application/json")
        => new((HttpStatusCode)status) { Content = new StringContent(text, Encoding.UTF8, mediaType) };

    private static HttpResponseMessage OrderResponse(string body, string etag = SentETag) => WithETag(Json(body), etag);

    private static HttpResponseMessage WithETag(HttpResponseMessage response, string etag)
    {
        response.Headers.ETag = new EntityTagHeaderValue(etag);
        return response;
    }

    private static void AssertBody(HttpRequestMessage request, string expected)
    {
        using var actual = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
        using var want = JsonDocument.Parse(expected);
        Assert.True(JsonElement.DeepEquals(want.RootElement, actual.RootElement), actual.RootElement.GetRawText());
    }

    private static string Replace(string json, string field, string value)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(json)!.AsObject();
        node[field] = System.Text.Json.Nodes.JsonNode.Parse(value);
        return node.ToJsonString();
    }

    // Contract fixtures from Silo-Server/silo-server bc17dc056d587d20a1387c4c00b782c1e77a8e36.
    private static string OrderFixture => Fixture("admin_episode_order_read");
    private static string SeasonsFixture => Fixture("admin_custom_seasons_read");

    private static string Fixture(string name)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !Directory.Exists(Path.Combine(directory.FullName, "src", "SiloPlayer.Core")))
            directory = directory.Parent;
        return File.ReadAllText(Path.Combine(directory!.FullName, "tests", "SiloPlayer.Tests", "Fixtures", "EpisodeOrderV2", name + ".json"));
    }

    private sealed class Wire : HttpMessageHandler
    {
        private readonly HttpClient _http;
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _route;
        private readonly Func<HttpResponseMessage> _capability;
        public SiloApiClient Client { get; }
        public EpisodeOrderApi Api { get; }
        public ApiRequestContext Owner { get; }
        public List<(HttpMethod Method, Uri? RequestUri)> Seen { get; } = [];

        public Wire(Func<HttpRequestMessage, HttpResponseMessage> route, Func<HttpResponseMessage>? capability = null)
        {
            _route = route;
            _capability = capability ?? (() => Json("""{"episode_ordering":true}"""));
            _http = new HttpClient(this, disposeHandler: false);
            Client = new(_http);
            Client.SetBaseUrl("https://episode-order.fixture.invalid");
            Client.SetProfile("profile-1");
            Owner = Client.CaptureContext();
            Api = new(Client, new(Client));
        }

        public Task<CustomSeasonPosterUploaded?> UploadAsync()
            => Api.UploadCustomSeasonPosterAsync(Owner, "item-1", "season.png", [137, 80, 78, 71], "image/png");

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Seen.Add((request.Method, request.RequestUri));
            Assert.Equal("profile-1", Assert.Single(request.Headers.GetValues("X-Profile-Id")));
            return Task.FromResult(request.RequestUri!.AbsolutePath == "/api/v2/libraries/capabilities" ? _capability() : _route(request));
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _http.Dispose();
            base.Dispose(disposing);
        }
    }
}
