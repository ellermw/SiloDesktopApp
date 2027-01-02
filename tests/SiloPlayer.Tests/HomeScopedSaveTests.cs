using System.Net;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

/// <summary>
/// A Home layout save and the saved overrides its editor never showed (official silo-server #5826): a row an administrator
/// turned off, and a row of a library the profile cannot see, are missing from the settings read, so the editor never holds them.
/// </summary>
public sealed class HomeScopedSaveTests
{
    private static SettingsSectionEntry Server(string id, string title, int position = 0) => new()
    { Id = id, Title = title, DefaultTitle = title, Position = position, SectionType = "recently_added", ItemLimit = 20 };

    // The profile's saved overrides: one for a shown admin row, one for an admin row that is turned off (not shown),
    // one for a profile-built row of a library the profile cannot see right now (not shown), and a removal marker.
    private static readonly RawSectionOverride[] Saved =
    [
        new() { Id = "ov-a", SectionId = "a", Hidden = false },
        new() { Id = "ov-off", SectionId = "off", Hidden = true, Title = "Kept rename" },
        new() { Id = "ov-private", IsUserAdded = true, UserSectionType = "collection", UserTitle = "Private library row", Position = 5 },
        new() { Id = "ov-gone", SectionId = "gone", Removed = true },
    ];

    /// <summary>Reproduces the defect at the write-policy level: the body holds only what the editor showed.</summary>
    [Fact]
    public void ASavedOverrideForAnUnshownRowIsNotInTheBodyAndTheBodyLeavesNothingToKeepIt()
    {
        var shown = Server("a", "A");
        var draft = new List<SettingsSectionEntry> { HomeSectionWritePolicy.Snapshot(shown) };
        draft[0].Hidden = true;

        var body = HomeSectionWritePolicy.Build(draft, Saved, [], [], baseline: [shown]);

        Assert.Equal(["a"], body.Select(row => row.SectionId));
        Assert.DoesNotContain(body, row => row.SectionId == "off");
        Assert.DoesNotContain(body, row => row.Id == "ov-private");
        // On a whole-page save the body is the page, so the server deletes every saved override the body does not carry:
        // "off" and "ov-private" are gone after this save unless the request lists the rows it covers.
    }

    // ---------- the fix: a save that lists the rows it covers ----------

    private static List<SectionOverride> ScopedBody(List<SettingsSectionEntry> draft, SettingsSectionEntry shown, IEnumerable<string> removed, IEnumerable<string> touched, out List<string> listed)
    {
        listed = HomeSectionWritePolicy.ListedIds([shown], draft, touched);
        return HomeSectionWritePolicy.Build(draft, Saved, removed, [], baseline: [shown], listed: listed.ToHashSet());
    }

    [Fact]
    public void AScopedSaveKeepsTheSavedOverridesOfRowsTheEditorNeverShowed()
    {
        var shown = Server("a", "A");
        var draft = new List<SettingsSectionEntry> { HomeSectionWritePolicy.Snapshot(shown) };
        draft[0].Hidden = true;
        // The editor reads the page's removal markers as "removed" rows, shown or not.
        var body = ScopedBody(draft, shown, removed: ["gone"], touched: ["a"], out var listed);

        Assert.Equal(["a"], listed);
        Assert.Equal(["a"], body.Select(row => row.SectionId));          // no marker for "gone": the editor never read that row
        var after = HomeSectionWritePolicy.KeepUnlisted(Saved, listed, body);
        Assert.Equal(["ov-off", "ov-private", "ov-gone"], after.Select(row => row.Id)); // what the server keeps beside the saved row
        Assert.Equal("Kept rename", after[0].Title);
        Assert.True(after[2].Removed);
    }

    [Fact]
    public void AScopedSaveStillSendsTheRemovalMarkerOfARowItListsAndDeletesAListedBuiltRow()
    {
        var shown = Server("a", "A");
        var built = new SettingsSectionEntry { Id = "ov-private", Title = "Private library row", SectionType = "collection", IsCustom = true, Position = 5, ItemLimit = 20 };
        // Both rows were on the page the editor read; the user removes the admin row and deletes the built row.
        var draft = new List<SettingsSectionEntry>();
        var listed = HomeSectionWritePolicy.ListedIds([shown, built], draft, ["a", "ov-private"]);
        var body = HomeSectionWritePolicy.Build(draft, Saved, ["a", "gone"], [], baseline: [shown, built], listed: listed.ToHashSet());

        Assert.Equal(["a", "ov-private"], listed);
        var marker = Assert.Single(body);
        Assert.Equal(("a", true), (marker.SectionId, marker.Removed == true));
        var after = HomeSectionWritePolicy.KeepUnlisted(Saved, listed, body);
        Assert.DoesNotContain(after, row => row.Id == "ov-private");     // a listed built row with no write is deleted
        Assert.Contains(after, row => row.Id == "ov-gone");              // the saved marker of a row never read stays
    }

    [Fact]
    public void WithoutAListedSetEveryRemovalMarkerIsSentAsBefore()
    {
        var shown = Server("a", "A");
        var body = HomeSectionWritePolicy.Build([HomeSectionWritePolicy.Snapshot(shown)], Saved, ["gone"], [], baseline: [shown]);
        Assert.Contains(body, row => row.SectionId == "gone" && row.Removed == true);
    }

    [Fact]
    public void AScopedSaveGivesEveryBuiltRowAnId()
    {
        var shown = Server("a", "A");
        var built = new SettingsSectionEntry { Id = "", Title = "New row", SectionType = "collection", IsCustom = true, Position = 1, ItemLimit = 20 };
        var draft = new List<SettingsSectionEntry> { HomeSectionWritePolicy.Snapshot(shown), built };
        var body = HomeSectionWritePolicy.Build(draft, [], [], [], baseline: [shown], listed: new HashSet<string> { "a" });
        var row = body.Single(row => row.SectionId == null);
        Assert.False(string.IsNullOrEmpty(row.Id));
        Assert.All(body, row => Assert.True(!string.IsNullOrEmpty(row.Id) || !string.IsNullOrEmpty(row.SectionId)));
    }

    [Fact]
    public void ListedIdsAreTheBaselineTheCurrentRowsAndEveryTouchedRowOnceInOrder()
    {
        var one = Server("a", "A"); var two = Server("b", "B", 1); var added = new SettingsSectionEntry { Id = "new", IsCustom = true };
        var listed = HomeSectionWritePolicy.ListedIds([one, two], [one, added], ["b", "deleted", "a", ""]);
        Assert.Equal(["a", "b", "new", "deleted"], listed);
        Assert.Empty(HomeSectionWritePolicy.ListedIds([], [], []));
    }

    [Fact]
    public void TheServerMergeMatchesAnAdminEntryBySectionAndABuiltEntryById()
    {
        RawSectionOverride[] stored =
        [
            new() { Id = "x1", SectionId = "shared" },          // admin entry whose section id equals a built row's id
            new() { Id = "shared", IsUserAdded = true },        // built entry
            new() { Id = "x3", SectionId = "named" },
            new() { Id = "x4", SectionId = "other" },
        ];
        // Listing "shared" drops both kinds (the server refuses that save when both exist on the page; this is the flat-list rule).
        Assert.Equal(["x3", "x4"], HomeSectionWritePolicy.KeepUnlisted(stored, ["shared"], []).Select(row => row.Id));
        // A write names an admin entry by its section and a built entry by its id.
        Assert.Equal(["x1", "shared", "x4"], HomeSectionWritePolicy.KeepUnlisted(stored, [], [new() { Id = "n", SectionId = "named" }]).Select(row => row.Id));
        Assert.Equal(["x1", "x3", "x4"], HomeSectionWritePolicy.KeepUnlisted(stored, [], [new() { Id = "shared" }]).Select(row => row.Id));
        // A present empty list keeps everything it does not name.
        Assert.Equal(["x1", "shared", "x3", "x4"], HomeSectionWritePolicy.KeepUnlisted(stored, [], []).Select(row => row.Id));
    }

    // ---------- a refused save (official #6150) ----------

    private static ApiException Problem(int status, string? type, string? detail = null, params ApiFieldError[] errors)
        => new(type ?? "unknown", detail ?? "The request did not pass validation.", status)
        { ProblemType = type, ProblemDetail = detail, FieldErrors = errors };

    [Fact]
    public void AProblemThatSendingAgainCannotFixIsARefusalAndNothingElseIs()
    {
        Assert.True(HomeSectionWritePolicy.IsSaveRefusal(Problem(422, "validation_failed")));
        Assert.True(HomeSectionWritePolicy.IsSaveRefusal(Problem(403, "permission_denied")));
        Assert.True(HomeSectionWritePolicy.IsSaveRefusal(Problem(409, "conflict")));
        // These may succeed or may already have landed, so the row is not offered again.
        Assert.False(HomeSectionWritePolicy.IsSaveRefusal(Problem(429, "rate_limited")));
        Assert.False(HomeSectionWritePolicy.IsSaveRefusal(Problem(500, "internal_error")));
        Assert.False(HomeSectionWritePolicy.IsSaveRefusal(Problem(503, "dependency_unavailable")));
        Assert.False(HomeSectionWritePolicy.IsSaveRefusal(Problem(422, null)));   // not a problem document
        Assert.False(HomeSectionWritePolicy.IsSaveRefusal(new HttpRequestException("down")));
        Assert.False(HomeSectionWritePolicy.IsSaveRefusal(new TaskCanceledException()));
    }

    [Fact]
    public void ARefusalGivesTheWebsReason()
    {
        // The first field error, whatever its code: the row rules, and the scoped-save refusals too (the web shows theirs).
        Assert.Equal("title is blank", HomeSectionWritePolicy.SaveRefusalReason(Problem(422, "validation_failed", errors:
            [new("body.overrides", "invalid", "  title is blank "), new("body.overrides", "invalid", "second")])));
        Assert.Equal("A write reuses the id of a saved row.", HomeSectionWritePolicy.SaveRefusalReason(Problem(422, "validation_failed", errors:
            [new("body.overrides", "duplicate", "A write reuses the id of a saved row.")])));
        // A permission denial says why in its detail.
        Assert.Equal("Custom rows are off for this profile.", HomeSectionWritePolicy.SaveRefusalReason(Problem(403, "permission_denied", "Custom rows are off for this profile.")));
        // Anything else has no reason to show: the ordinary save-failed text.
        Assert.Null(HomeSectionWritePolicy.SaveRefusalReason(Problem(422, "validation_failed")));
        Assert.Null(HomeSectionWritePolicy.SaveRefusalReason(Problem(422, "validation_failed", errors: [new("body.overrides", "invalid", " ")])));
        Assert.Null(HomeSectionWritePolicy.SaveRefusalReason(Problem(409, "conflict", "Changed elsewhere.")));
        Assert.Null(HomeSectionWritePolicy.SaveRefusalReason(new HttpRequestException("down")));
    }

    [Fact]
    public void TranslatedInterfaceKeepsDistinctReasonsForTheSameFieldCode()
    {
        using var locale = AppStrings.UseForCurrentFlow(new LocaleService().Create(AppLocaleResolution.Resolve("de", [], "en-US")));
        Assert.Equal("de", AppStrings.Language);
        foreach (var detail in new[] { "title is blank", "rule has no value" })
        {
            var error = Problem(422, "validation_failed", errors: [new("body.overrides", "invalid", detail)]);
            Assert.Equal(detail, HomeSectionWritePolicy.SaveRefusalReason(error));
        }
    }

    [Fact]
    public async Task TheServersRefusalOfARowReachesTheEditorWithItsReason()
    {
        var (_, api, wire) = Setup(_ => Json(HttpStatusCode.UnprocessableEntity,
            """{"type":"https://silo.example/docs/api/v2/problems/validation_failed","title":"Validation failed","status":422,"detail":"The request did not pass validation.","errors":[{"location":"body.overrides","code":"invalid","detail":"title is blank"}]}"""));

        var error = await Assert.ThrowsAsync<ApiException>(() => api.UpdateProfileSectionsAsync(new SaveOverridesRequest { Scope = "home", Overrides = [] }));

        Assert.True(HomeSectionWritePolicy.IsSaveRefusal(error));
        Assert.Equal("title is blank", HomeSectionWritePolicy.SaveRefusalReason(error));
        Assert.Single(wire.Requests, request => request.Method == HttpMethod.Put);
    }

    // ---------- the request and the capability read ----------

    private sealed class Wire(Func<Seen, HttpResponseMessage> handle) : HttpMessageHandler
    {
        public readonly List<Seen> Requests = [];
        public int Reads(string path) => Requests.Count(request => request.Method == HttpMethod.Get && request.Path == path);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var seen = new Seen(request.Method, request.RequestUri!.AbsolutePath, request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct));
            lock (Requests) Requests.Add(seen);
            return handle(seen);
        }
    }
    private sealed record Seen(HttpMethod Method, string Path, string Body);
    private const string FlagsPath = "/api/v2/profile/sections/flags";

    private static (SiloApiClient Client, SettingsApi Api, Wire Wire) Setup(Func<Seen, HttpResponseMessage> handle)
    {
        var wire = new Wire(handle);
        var client = new SiloApiClient(new HttpClient(wire));
        client.SetBaseUrl("https://scoped-save.fixture.invalid"); client.SetAccessToken("fixture-access"); client.SetProfile("p1");
        return (client, new SettingsApi(client), wire);
    }
    private static HttpResponseMessage Json(HttpStatusCode status, string json) => new(status) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };

    [Fact]
    public async Task TheFlagIsReadOncePerProfileAndAServerThatReportsItTakesTheScopedSave()
    {
        var (client, api, wire) = Setup(seen => seen.Path == FlagsPath ? Json(HttpStatusCode.OK, """{"allow_profile_custom_sections":true,"home_layout_baseline":true,"scoped_override_replace":true}""") : new(HttpStatusCode.NoContent));
        Assert.True(await api.SupportsScopedSectionSaveAsync());
        Assert.True(await api.SupportsScopedSectionSaveAsync());
        Assert.Equal(1, wire.Reads(FlagsPath));
        client.SetProfile("p2");
        Assert.True(await api.SupportsScopedSectionSaveAsync());
        Assert.Equal(2, wire.Reads(FlagsPath));
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, """{"allow_profile_custom_sections":true}""")]
    [InlineData(HttpStatusCode.OK, """{"allow_profile_custom_sections":true,"home_layout_baseline":true,"scoped_override_replace":false}""")]
    [InlineData(HttpStatusCode.NotFound, """{"title":"Not Found","status":404}""")]
    [InlineData(HttpStatusCode.MethodNotAllowed, """{"title":"Method Not Allowed","status":405}""")]
    [InlineData(HttpStatusCode.NotImplemented, """{"title":"Not Implemented","status":501}""")]
    public async Task AnOlderServerWithoutTheFlagOrTheRouteSavesTheWholePageAndIsNotAskedAgain(HttpStatusCode status, string body)
    {
        var (_, api, wire) = Setup(seen => seen.Path == FlagsPath ? Json(status, body) : new(HttpStatusCode.NoContent));
        Assert.False(await api.SupportsScopedSectionSaveAsync());
        Assert.False(await api.SupportsScopedSectionSaveAsync());
        Assert.Equal(1, wire.Reads(FlagsPath));
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task AFailedFlagReadThrowsAndIsAskedAgainNextTime(HttpStatusCode status)
    {
        var up = false;
        var (_, api, wire) = Setup(seen => seen.Path == FlagsPath
            ? up ? Json(HttpStatusCode.OK, """{"scoped_override_replace":true}""") : Json(status, """{"title":"down"}""")
            : new(HttpStatusCode.NoContent));
        var error = await Assert.ThrowsAsync<ApiException>(() => api.SupportsScopedSectionSaveAsync());
        Assert.Equal((int)status, error.StatusCode);
        up = true;
        Assert.True(await api.SupportsScopedSectionSaveAsync());
        Assert.Equal(2, wire.Reads(FlagsPath));
    }

    [Theory]
    [InlineData("{")]
    [InlineData("null")]
    [InlineData("""{"scoped_override_replace":null}""")]
    public async Task AMalformedFlagsResponseThrowsAndIsAskedAgainNextTime(string body)
    {
        var up = false;
        var (_, api, wire) = Setup(_ => Json(HttpStatusCode.OK, up ? """{"scoped_override_replace":true}""" : body));
        await Assert.ThrowsAnyAsync<System.Text.Json.JsonException>(() => api.SupportsScopedSectionSaveAsync());
        up = true;
        Assert.True(await api.SupportsScopedSectionSaveAsync());
        Assert.Equal(2, wire.Reads(FlagsPath));
    }

    [Fact]
    public async Task ListedIdsGoOutOnlyWhenTheSaveCarriesThem()
    {
        var (_, api, wire) = Setup(_ => new(HttpStatusCode.NoContent));
        var rows = new List<SectionOverride> { new() { Id = "c1", IsUserAdded = true } };
        await api.UpdateProfileSectionsAsync(new SaveOverridesRequest { Scope = "home", Overrides = rows, ListedIds = ["a", "c1"] });
        await api.UpdateProfileSectionsAsync(new SaveOverridesRequest { Scope = "home", Overrides = [], ListedIds = [] });
        await api.UpdateProfileSectionsAsync(new SaveOverridesRequest { Scope = "home", Overrides = rows });
        var bodies = wire.Requests.Where(request => request.Method == HttpMethod.Put).Select(request => System.Text.Json.JsonDocument.Parse(request.Body).RootElement).ToList();
        Assert.Equal(["a", "c1"], bodies[0].GetProperty("listed_ids").EnumerateArray().Select(id => id.GetString()));
        Assert.Equal(System.Text.Json.JsonValueKind.Array, bodies[1].GetProperty("listed_ids").ValueKind);   // [] is a scoped save that lists nothing
        Assert.Equal(0, bodies[1].GetProperty("listed_ids").GetArrayLength());
        Assert.False(bodies[2].TryGetProperty("listed_ids", out _));                                          // the whole-page form, as before
        Assert.All(bodies, body => Assert.True(body.TryGetProperty("overrides", out _)));
    }
}
