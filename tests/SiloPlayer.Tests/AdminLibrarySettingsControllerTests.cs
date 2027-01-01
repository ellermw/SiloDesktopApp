using System.Net;
using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using R = SiloPlayer.Core.Services.Admin.AdminLibrarySettingsRules;

namespace SiloPlayer.Tests;

public sealed class AdminLibrarySettingsControllerTests
{
    private const string EffectiveJson = """
        {"catalog.scope_versions_to_library":"false","metadata.fallback_language":"en","scanner.realtime_monitoring":"false",
         "scanner.workers":"4","matcher.workers":"8","metadata.image_workers":"0","metadata.person_refresh_per_minute":"120",
         "matcher.batch_size":"500","access.unrated_content":"hide","catalog.extra_rating_sources":"rt_critic,letterboxd",
         "subtitles.auto_sync":"true","subtitles.sync_execution":"transcode_nodes_only","subtitles.sync_node_capacity":"2",
         "branding.server_name":"Unowned"}
        """;

    private sealed class Harness : IDisposable
    {
        internal readonly AdminMonitorKit Kit = AdminMonitorKit.Create();
        internal readonly AdminMonitorAuthority Authority;
        internal readonly AdminServerSettingsApi SettingsApi;
        internal readonly AdminLibrarySettingsApi LibraryApi;
        internal readonly AdminMonitorApi MonitorApi;
        internal readonly AdminServerSettingsStore Store;
        internal readonly AdminLibrarySettingsController Controller;
        internal string Effective = EffectiveJson;
        internal string Capability = """{"revision":"r1","state":"available","allowed":true,"plugin_declared_sources":true}""";
        internal string Sources = """{"items":[{"source":"imdb","label":"IMDb","name":"IMDb","always_shown":true},{"source":"rt_critic","label":"Rotten Tomatoes critics","name":"RT","always_shown":false,"provider":"MDBList"}]}""";
        internal string Nodes = """{"items":[{"id":"1","name":"node","type":"transcode","enabled":true,"healthy":true}],"page":{"has_more":false}}""";
        internal string Sensitive = """{"configured":[],"managed_by_env":[]}""";
        internal string ProfileLanguages = """{"languages":[]}""";
        internal HttpStatusCode ProfileLanguagesStatus = HttpStatusCode.OK;
        internal TaskCompletionSource<HttpResponseMessage>? HeldProfileLanguages;
        internal readonly TaskCompletionSource ProfileLanguagesRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal HttpStatusCode CapabilityStatus = HttpStatusCode.OK, SourcesStatus = HttpStatusCode.OK, NodesStatus = HttpStatusCode.OK;
        internal HttpStatusCode SensitiveStatus = HttpStatusCode.OK, EffectiveStatus = HttpStatusCode.OK;
        internal Func<HttpRequestMessage, Task<HttpResponseMessage>>? Write;

        internal Harness()
        {
            Authority = new AdminMonitorAuthority(Kit.Client, Kit.Auth);
            SettingsApi = new AdminServerSettingsApi(Kit.Client);
            LibraryApi = new AdminLibrarySettingsApi(Kit.Client);
            MonitorApi = new AdminMonitorApi(Kit.Client);
            Store = new AdminServerSettingsStore(SettingsApi, Authority, AdminLibrarySettingsController.Keys, []);
            Controller = new AdminLibrarySettingsController(SettingsApi, LibraryApi, MonitorApi, Store, Authority);
            Kit.Http.Respond = (request, _) =>
            {
                if (request.Method != HttpMethod.Get)
                    return Write?.Invoke(request) ?? Task.FromResult(AdminMonitorKit.Json("{}", HttpStatusCode.InternalServerError));
                var path = request.RequestUri!.AbsolutePath;
                if (path == "/api/v2/admin/settings/profile-metadata-languages" && HeldProfileLanguages is { } held)
                {
                    ProfileLanguagesRequested.TrySetResult();
                    return held.Task;
                }
                HttpResponseMessage response = path switch
                {
                    "/api/v2/admin/settings/effective" => AdminMonitorKit.Json(Effective, EffectiveStatus),
                    "/api/v2/admin/settings/sensitive-status" => AdminMonitorKit.Json(Sensitive, SensitiveStatus),
                    "/api/v2/admin/settings/profile-metadata-languages" => AdminMonitorKit.Json(ProfileLanguages, ProfileLanguagesStatus),
                    "/api/v2/admin/settings/restart-keys" => AdminMonitorKit.Json("""{"keys":[],"prefixes":[]}"""),
                    "/api/v2/admin/rating-sources/capabilities" => AdminMonitorKit.Json(Capability, CapabilityStatus),
                    "/api/v2/admin/rating-sources" => AdminMonitorKit.Json(Sources, SourcesStatus),
                    "/api/v2/admin/nodes" => AdminMonitorKit.Json(Nodes, NodesStatus),
                    _ => AdminMonitorKit.Json("{}", HttpStatusCode.NotFound),
                };
                response.Headers.ETag = new("\"one\"");
                return Task.FromResult(response);
            };
        }

        internal string[] Writes => Kit.Http.Requests.Where(request => request.StartsWith("PUT ", StringComparison.Ordinal)).ToArray();
        public void Dispose() { Controller.Dispose(); Store.Dispose(); Authority.Dispose(); Kit.Dispose(); }
    }

    private static HttpResponseMessage Saved(string values, string etag = "\"two\"")
    {
        var response = AdminMonitorKit.Json($$"""{"values":{{values}},"restart_required":false}""");
        response.Headers.ETag = new(etag);
        return response;
    }

    [Fact]
    public async Task LoadProjectsOnlyOwnedSettingsAndLoadsConditionalFeeds()
    {
        using var h = new Harness();
        await h.Controller.OpenAsync();
        var state = h.Controller.State;
        Assert.True(state.Loaded);
        Assert.Equal(R.Keys.Order(), state.Values.Keys.Order());
        Assert.DoesNotContain("branding.server_name", state.Values.Keys);
        Assert.True(state.RatingSourcesSupported);
        Assert.True(state.RatingSourcesLoaded);
        Assert.Equal("rt_critic", Assert.Single(state.RatingSources.Where(source => !source.AlwaysShown)).Source);
        Assert.True(state.NodesKnown);
        Assert.True(state.TranscodeNodeAvailable);
        Assert.Empty(state.DirtyKeys);
    }

    // Official #6235 and #6855: the two General toggles exist only where the effective settings carry their keys.
    [Fact]
    public async Task AnOlderServerOffersNeitherNewGeneralSettingAndANewerOneSavesThemByKey()
    {
        using (var older = new Harness())
        {
            await older.Controller.OpenAsync();
            Assert.Equal([R.ShowUnavailableEpisodes, R.LocalizedTitles, R.SavedLanguages], older.Controller.State.UnreportedKeys);
        }
        using var h = new Harness
        {
            Effective = EffectiveJson.Replace("\"branding.server_name\"", "\"catalog.show_unavailable_episodes\":\"true\",\"metadata.localized_titles\":\"false\",\"branding.server_name\""),
        };
        string? body = null;
        h.Write = async request =>
        {
            body = await request.Content!.ReadAsStringAsync();
            return Saved("""{"catalog.show_unavailable_episodes":"false","metadata.localized_titles":"true"}""");
        };
        await h.Controller.OpenAsync();
        Assert.Equal([R.SavedLanguages], h.Controller.State.UnreportedKeys);
        h.Controller.Set(R.ShowUnavailableEpisodes, "false");
        h.Controller.Set(R.LocalizedTitles, "true");
        await h.Controller.SaveAsync();
        Assert.Contains("\"catalog.show_unavailable_episodes\":\"false\"", body);
        Assert.Contains("\"metadata.localized_titles\":\"true\"", body);
        Assert.DoesNotContain("scope_versions_to_library", body);
        Assert.Empty(h.Controller.State.DirtyKeys);
        Assert.Equal([R.SavedLanguages], h.Controller.State.UnreportedKeys);
    }

    // A conflict or unknown-outcome reload keeps drafts, and can reach a node without one of the new keys.
    [Theory]
    [InlineData("catalog.show_unavailable_episodes", "metadata.localized_titles")]
    [InlineData("metadata.localized_titles", "catalog.show_unavailable_episodes")]
    public async Task APreservedReloadDropsTheDraftOfASettingTheServerNoLongerReports(string dropped, string kept)
    {
        var values = new Dictionary<string, string> { ["catalog.show_unavailable_episodes"] = "true", ["metadata.localized_titles"] = "false" };
        var draft = new Dictionary<string, string> { ["catalog.show_unavailable_episodes"] = "false", ["metadata.localized_titles"] = "true" };
        string With(params string[] keys) => EffectiveJson.Replace("\"branding.server_name\"",
            string.Concat(keys.Select(key => $"\"{key}\":\"{values[key]}\",")) + "\"branding.server_name\"");
        using var h = new Harness { Effective = With(dropped, kept) };
        var bodies = new List<string>();
        h.Write = async request =>
        {
            bodies.Add(await request.Content!.ReadAsStringAsync());
            return bodies.Count == 1
                ? AdminMonitorKit.Json("""{"type":"precondition_failed","status":412}""", HttpStatusCode.PreconditionFailed)
                : Saved("{}");
        };
        await h.Controller.OpenAsync();
        h.Controller.Set(dropped, draft[dropped]);
        h.Controller.Set(kept, draft[kept]);
        h.Controller.Set(R.MatcherWorkers, "12");
        await h.Controller.SaveAsync();
        Assert.True(h.Controller.State.Conflict);

        h.Effective = With(kept);
        await h.Controller.ReloadAsync(preserveDraft: true);
        Assert.Equal([dropped, R.SavedLanguages], h.Controller.State.UnreportedKeys);
        Assert.Empty(h.Controller.State.DirtyKeys);
        Assert.Single(bodies);
        h.Controller.Set(kept, draft[kept]);
        h.Controller.Set(R.MatcherWorkers, "12");
        Assert.Equal(new[] { kept, R.MatcherWorkers }.Order(), h.Controller.State.DirtyKeys.Order());
        // The hidden row cannot be edited either.
        h.Controller.Set(dropped, draft[dropped]);
        Assert.Equal(new[] { kept, R.MatcherWorkers }.Order(), h.Controller.State.DirtyKeys.Order());

        await h.Controller.SaveAsync();
        using var sent = JsonDocument.Parse(bodies[^1]);
        var written = sent.RootElement.GetProperty("values").EnumerateObject().ToDictionary(value => value.Name, value => value.Value.GetString()!);
        Assert.Equal(new Dictionary<string, string> { [kept] = draft[kept], [R.MatcherWorkers] = "12" }.OrderBy(pair => pair.Key), written.OrderBy(pair => pair.Key));
    }

    private const string ProfileLanguagesRoute = "GET /api/v2/admin/settings/profile-metadata-languages";

    private static string WithSavedLanguages(string value) => EffectiveJson.Replace("\"branding.server_name\"",
        $"\"metadata.saved_languages\":\"{value}\",\"metadata.localized_titles\":\"true\",\"branding.server_name\"");

    // Official #6879: the saved-languages choice replaces the titles switch, whose stored row the server may still report.
    [Fact]
    public async Task AServerWithSavedLanguagesRetiresTheTitlesSwitchAndReadsProfileLanguagesWithTheSettings()
    {
        using (var older = new Harness())
        {
            await older.Controller.OpenAsync();
            Assert.DoesNotContain(older.Kit.Http.Requests, request => request == ProfileLanguagesRoute);
            Assert.Empty(older.Controller.State.ProfileLanguages);
            older.Controller.Set(R.SavedLanguages, "fr");
            Assert.Empty(older.Controller.State.DirtyKeys);
        }
        using var h = new Harness { Effective = WithSavedLanguages(""), ProfileLanguages = """{"languages":["fr","de"]}""" };
        string? body = null;
        h.Write = async request =>
        {
            body = await request.Content!.ReadAsStringAsync();
            return Saved("""{"metadata.saved_languages":"de,fr"}""");
        };
        await h.Controller.OpenAsync();
        Assert.Single(h.Kit.Http.Requests, request => request == ProfileLanguagesRoute);
        Assert.Equal(["fr", "de"], h.Controller.State.ProfileLanguages);
        Assert.Equal([R.ShowUnavailableEpisodes, R.LocalizedTitles], h.Controller.State.UnreportedKeys);
        h.Controller.Set(R.LocalizedTitles, "false");
        Assert.Empty(h.Controller.State.DirtyKeys);

        h.Controller.Set(R.SavedLanguages, R.JoinSavedLanguages(h.Controller.State.ProfileLanguages));
        await h.Controller.SaveAsync();
        using var sent = JsonDocument.Parse(body!);
        Assert.Equal(["metadata.saved_languages=de,fr"], sent.RootElement.GetProperty("values").EnumerateObject()
            .Select(value => value.Name + "=" + value.Value.GetString()));
        Assert.Empty(h.Controller.State.DirtyKeys);
    }

    [Fact]
    public async Task PendingSuggestionsDoNotBlockEditingAndCannotReplaceANewerReload()
    {
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var h = new Harness { Effective = WithSavedLanguages(""), HeldProfileLanguages = pending };
        var opening = h.Controller.OpenAsync();
        await h.ProfileLanguagesRequested.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(h.Controller.State.Loaded);
        Assert.False(h.Controller.State.Loading);
        Assert.True(h.Controller.State.ProfileLanguagesLoading);
        h.Controller.Set(R.ScannerWorkers, "12");
        h.Controller.Set(R.SavedLanguages, R.AllLanguages);
        Assert.Equal("12", h.Controller.State.Values[R.ScannerWorkers]);
        Assert.Equal("all", h.Controller.State.Values[R.SavedLanguages]);

        h.HeldProfileLanguages = null;
        h.ProfileLanguages = """{"languages":["nb"]}""";
        await h.Controller.ReloadAsync(preserveDraft: true);
        Assert.False(h.Controller.State.ProfileLanguagesLoading);
        Assert.Equal(["nb"], h.Controller.State.ProfileLanguages);
        pending.SetResult(AdminMonitorKit.Json("""{"languages":["fr"]}"""));
        await opening;
        Assert.Equal(["nb"], h.Controller.State.ProfileLanguages);
        Assert.Equal("12", h.Controller.State.Values[R.ScannerWorkers]);
        Assert.Equal("all", h.Controller.State.Values[R.SavedLanguages]);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.MethodNotAllowed)]
    [InlineData(HttpStatusCode.NotImplemented)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task AProfileLanguageReadThatFailsOffersNoSuggestionsAndKeepsTheSettings(HttpStatusCode status)
    {
        using var h = new Harness { Effective = WithSavedLanguages("all"), ProfileLanguagesStatus = status };
        await h.Controller.OpenAsync();
        Assert.True(h.Controller.State.Loaded);
        Assert.Null(h.Controller.State.Error);
        Assert.False(h.Controller.State.ProfileLanguagesLoading);
        Assert.Empty(h.Controller.State.ProfileLanguages);
        Assert.Equal("all", h.Controller.State.Values[R.SavedLanguages]);
    }

    [Fact]
    public async Task OlderServerHidesRatingsAndTransientNodeFailureLeavesNodeModesReachable()
    {
        using var h = new Harness { CapabilityStatus = HttpStatusCode.NotFound, NodesStatus = HttpStatusCode.ServiceUnavailable };
        await h.Controller.OpenAsync();
        Assert.False(h.Controller.State.RatingSourcesSupported);
        Assert.False(h.Controller.State.RatingSourcesLoaded);
        Assert.DoesNotContain(h.Kit.Http.Requests, request => request == "GET /api/v2/admin/rating-sources");
        Assert.False(h.Controller.State.NodesKnown);
        Assert.False(h.Controller.State.TranscodeNodeAvailable);
        Assert.True(h.Controller.State.Loaded);
    }

    [Fact]
    public async Task RatingListFailureKeepsTheSupportedGroupWithItsOwnRecoveryState()
    {
        using var h = new Harness { SourcesStatus = HttpStatusCode.ServiceUnavailable };
        await h.Controller.OpenAsync();
        Assert.True(h.Controller.State.RatingSourcesSupported);
        Assert.True(h.Controller.State.RatingSourcesError);
        Assert.Empty(h.Controller.State.RatingSources);
        Assert.True(h.Controller.State.Loaded);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnsupportedRatingsDropOnlyTheirDraftOnPreservedReload(bool missingEndpoint)
    {
        using var h = new Harness();
        await h.Controller.OpenAsync();
        h.Controller.SetRatingSource("rt_critic", false);
        h.Controller.Set(R.MatcherWorkers, "12");
        h.Write = _ => Task.FromResult(AdminMonitorKit.Json("""{"type":"precondition_failed","status":412}""", HttpStatusCode.PreconditionFailed));
        await h.Controller.SaveAsync();
        Assert.True(h.Controller.State.Conflict);

        if (missingEndpoint) h.CapabilityStatus = HttpStatusCode.NotFound;
        else h.Capability = """{"revision":"r1","state":"available","allowed":true,"plugin_declared_sources":false}""";
        await h.Controller.ReloadAsync(preserveDraft: true);
        Assert.False(h.Controller.State.RatingSourcesSupported);
        Assert.False(h.Controller.State.RatingSourcesError);
        Assert.Equal("rt_critic,letterboxd", h.Controller.State.Values[R.ExtraRatingSources]);
        h.Controller.SetRatingSource("rt_critic", false);
        h.Controller.Set(R.ExtraRatingSources, "invalid source");
        Assert.Equal([R.MatcherWorkers], h.Controller.State.DirtyKeys);
        Assert.Empty(h.Controller.State.Errors);

        string? body = null;
        h.Write = async request => { body = await request.Content!.ReadAsStringAsync(); return Saved("{}"); };
        await h.Controller.SaveAsync();
        Assert.Contains(R.MatcherWorkers, body);
        Assert.DoesNotContain(R.ExtraRatingSources, body);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RatingReadFailureKeepsTheDraftForReviewButDoesNotSubmitIt(bool listFailure)
    {
        using var h = new Harness();
        await h.Controller.OpenAsync();
        h.Controller.SetRatingSource("rt_critic", false);
        h.Controller.Set(R.MatcherWorkers, "12");
        h.Write = _ => Task.FromResult(AdminMonitorKit.Json("""{"type":"precondition_failed","status":412}""", HttpStatusCode.PreconditionFailed));
        await h.Controller.SaveAsync();
        Assert.True(h.Controller.State.Conflict);

        if (listFailure) h.SourcesStatus = HttpStatusCode.ServiceUnavailable;
        else h.CapabilityStatus = HttpStatusCode.ServiceUnavailable;
        await h.Controller.ReloadAsync(preserveDraft: true);
        Assert.False(h.Controller.State.Conflict);
        Assert.True(h.Controller.State.RatingSourcesError);
        Assert.True(h.Controller.State.RatingDraftUnavailable);
        h.Controller.SetRatingSource("rt_critic", true);
        Assert.Equal("letterboxd", h.Controller.State.Values[R.ExtraRatingSources]);
        await h.Controller.SaveAsync();
        Assert.Single(h.Writes);

        h.SourcesStatus = h.CapabilityStatus = HttpStatusCode.OK;
        await h.Controller.ReloadAsync(preserveDraft: true);
        Assert.False(h.Controller.State.RatingDraftUnavailable);
        Assert.Equal("letterboxd", h.Controller.State.Values[R.ExtraRatingSources]);
        Assert.Equal([R.ExtraRatingSources, R.MatcherWorkers], h.Controller.State.DirtyKeys.Order());
        h.Write = _ => Task.FromResult(Saved("{}"));
        await h.Controller.SaveAsync();
        Assert.Equal(2, h.Writes.Length);
        Assert.Empty(h.Controller.State.DirtyKeys);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedEffectiveReloadAfterRejectionStillEnforcesEnvironmentStatus(bool statusFails)
    {
        using var h = new Harness
        {
            Effective = EffectiveJson.Replace("\"branding.server_name\"", "\"metadata.localized_titles\":\"false\",\"branding.server_name\""),
        };
        await h.Controller.OpenAsync();
        h.Controller.Set(R.LocalizedTitles, "true");
        h.Write = _ => Task.FromResult(AdminMonitorKit.Json("""{"type":"validation_failed","status":422}""", HttpStatusCode.UnprocessableEntity));
        await h.Controller.SaveAsync();
        Assert.NotNull(h.Controller.State.Error);
        Assert.False(h.Controller.State.Conflict || h.Controller.State.OutcomeUnknown);
        Assert.Equal([R.LocalizedTitles], h.Controller.State.DirtyKeys);

        h.EffectiveStatus = HttpStatusCode.ServiceUnavailable;
        h.Sensitive = """{"configured":[],"managed_by_env":["metadata.localized_titles"]}""";
        if (statusFails) h.SensitiveStatus = HttpStatusCode.ServiceUnavailable;
        await h.Controller.ReloadAsync(preserveDraft: true);
        Assert.True(h.Controller.State.Loaded);
        Assert.NotNull(h.Controller.State.Error);
        Assert.Equal(statusFails, h.Controller.State.SensitiveStatusError);
        Assert.Equal(!statusFails, h.Controller.State.EnvManaged.IsManaged(R.LocalizedTitles));
        h.Controller.Set(R.LocalizedTitles, statusFails ? "false" : "true");
        Assert.Equal(statusFails ? "true" : "false", h.Controller.State.Values[R.LocalizedTitles]);
        Assert.Equal(statusFails, h.Controller.State.DirtyKeys.Contains(R.LocalizedTitles));
        await h.Controller.SaveAsync();
        Assert.Single(h.Writes);
    }

    [Fact]
    public async Task FailedManagedStatusLocksEveryKeyUntilAReloadSucceeds()
    {
        using var h = new Harness { SensitiveStatus = HttpStatusCode.ServiceUnavailable };
        await h.Controller.OpenAsync();
        Assert.True(h.Controller.State.Loaded);
        Assert.True(h.Controller.State.SensitiveStatusError);
        Assert.Empty(h.Controller.State.ManagedByEnv);
        h.Controller.Set(R.ScannerWorkers, "12");
        h.Controller.RestoreWorkerDefaults();
        h.Controller.SetRatingSource("rt_critic", false);
        Assert.Equal("4", h.Controller.State.Values[R.ScannerWorkers]);
        Assert.Empty(h.Controller.State.DirtyKeys);
        await h.Controller.SaveAsync();
        Assert.Empty(h.Writes);

        h.SensitiveStatus = HttpStatusCode.OK;
        h.Sensitive = """{"configured":[],"managed_by_env":["scanner.workers"]}""";
        await h.Controller.ReloadAsync(preserveDraft: true);
        Assert.False(h.Controller.State.SensitiveStatusError);
        Assert.Equal([R.ScannerWorkers], h.Controller.State.ManagedByEnv);
        h.Controller.Set(R.ScannerWorkers, "12");
        h.Controller.Set(R.MatcherWorkers, "12");
        Assert.Equal([R.MatcherWorkers], h.Controller.State.DirtyKeys);

        // A later failed status read keeps the draft staged but does not write it.
        h.SensitiveStatus = HttpStatusCode.ServiceUnavailable;
        await h.Controller.ReloadAsync(preserveDraft: true);
        Assert.True(h.Controller.State.SensitiveStatusError);
        Assert.Equal("12", h.Controller.State.Values[R.MatcherWorkers]);
        Assert.Equal([R.MatcherWorkers], h.Controller.State.DirtyKeys);
        await h.Controller.SaveAsync();
        Assert.Empty(h.Writes);
    }

    [Fact]
    public async Task RestoreDefaultsAndRatingToggleStageOneGuardedSettingsWrite()
    {
        using var h = new Harness();
        await h.Controller.OpenAsync();
        h.Controller.RestoreWorkerDefaults();
        h.Controller.SetRatingSource("rt_critic", false);
        h.Controller.SetRatingSource("kinopoisk", true);
        Assert.Equal([R.ExtraRatingSources, R.ScannerWorkers], h.Controller.State.DirtyKeys.Order());
        string? validator = null, body = null;
        h.Write = async request =>
        {
            validator = request.Headers.IfMatch.Single().ToString();
            body = await request.Content!.ReadAsStringAsync();
            return Saved("""{"scanner.workers":"8","catalog.extra_rating_sources":"letterboxd,kinopoisk"}""");
        };

        await h.Controller.SaveAsync();

        Assert.Equal("\"one\"", validator);
        Assert.Equal(["PUT /api/v2/admin/settings"], h.Writes);
        using var json = JsonDocument.Parse(body!);
        var values = json.RootElement.GetProperty("values");
        Assert.Equal("8", values.GetProperty(R.ScannerWorkers).GetString());
        Assert.Equal("letterboxd,kinopoisk", values.GetProperty(R.ExtraRatingSources).GetString());
        Assert.Empty(h.Controller.State.DirtyKeys);
    }

    [Fact]
    public async Task InvalidNumberNeverReachesTheServerAndARepairCanSave()
    {
        using var h = new Harness();
        await h.Controller.OpenAsync();
        h.Controller.Set(R.ImageWorkers, "257");
        Assert.Equal(AdminLibrarySettingProblem.OutOfRange, h.Controller.State.Errors[R.ImageWorkers].Problem);
        await h.Controller.SaveAsync();
        Assert.Empty(h.Writes);
        h.Controller.Set(R.ImageWorkers, "16");
        h.Write = _ => Task.FromResult(Saved("""{"metadata.image_workers":"16"}"""));
        await h.Controller.SaveAsync();
        Assert.Single(h.Writes);
    }

    [Fact]
    public async Task ConflictAndUnknownOutcomeRetainDraftAndNeverReplay()
    {
        using var h = new Harness();
        await h.Controller.OpenAsync();
        h.Controller.Set(R.MatcherWorkers, "12");
        h.Write = _ => Task.FromResult(AdminMonitorKit.Json("""{"type":"precondition_failed","status":412}""", HttpStatusCode.PreconditionFailed));
        await h.Controller.SaveAsync(); await h.Controller.SaveAsync();
        Assert.True(h.Controller.State.Conflict);
        Assert.Single(h.Writes);
        Assert.Equal("12", h.Controller.State.Values[R.MatcherWorkers]);

        h.Effective = EffectiveJson.Replace("\"matcher.workers\":\"8\"", "\"matcher.workers\":\"10\"");
        await h.Controller.ReloadAsync(preserveDraft: true);
        Assert.False(h.Controller.State.Conflict);
        Assert.Equal("10", h.Controller.State.PersistedValues[R.MatcherWorkers]);
        Assert.Equal("10", h.Controller.State.Values[R.MatcherWorkers]);
        Assert.Empty(h.Controller.State.DirtyKeys);
        h.Controller.Set(R.MatcherWorkers, "12");
        h.Write = _ => Task.FromException<HttpResponseMessage>(new HttpRequestException());
        await h.Controller.SaveAsync(); await h.Controller.SaveAsync();
        Assert.True(h.Controller.State.OutcomeUnknown);
        Assert.Equal(2, h.Writes.Length);
    }

    [Fact]
    public async Task LateEditSurvivesAcknowledgementAndAuthorityRetirementClearsAllData()
    {
        using var h = new Harness();
        await h.Controller.OpenAsync();
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Write = _ => pending.Task;
        h.Controller.Set(R.MatcherBatchSize, "600");
        var save = h.Controller.SaveAsync();
        h.Controller.Set(R.MatcherBatchSize, "700");
        pending.SetResult(Saved("""{"matcher.batch_size":"600"}"""));
        await save;
        Assert.Equal("600", h.Controller.State.PersistedValues[R.MatcherBatchSize]);
        Assert.Equal("700", h.Controller.State.Values[R.MatcherBatchSize]);
        Assert.Equal([R.MatcherBatchSize], h.Controller.State.DirtyKeys);
        h.Kit.Auth.SetCurrentUser(new() { Id = "1", Username = "former-admin", Role = "user" });
        Assert.Empty(h.Controller.State.Values);
        Assert.Empty(h.Controller.State.RatingSources);
    }

    private const string WorkersManaged = """{"configured":[],"managed_by_env":["scanner.workers"],"managed_by_env_vars":{"scanner.workers":"SILO_SCANNER_WORKERS"}}""";
    private const string WorkersNote = "Set by SILO_SCANNER_WORKERS in the server’s environment.";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AReloadThatFindsAKeyManagedDropsItsDraftAndAFailedStatusReadAfterwardsKeepsItManagedAndOutOfTheSave(bool statusThenFails)
    {
        using var h = new Harness();
        h.Write = _ => Task.FromResult(Saved("""{"matcher.workers":"12"}"""));
        await h.Controller.OpenAsync();
        h.Controller.Set(R.ScannerWorkers, "12");
        h.Controller.Set(R.MatcherWorkers, "12");
        Assert.Equal(2, h.Controller.State.DirtyKeys.Count);

        h.Sensitive = WorkersManaged;
        await h.Controller.ReloadAsync(preserveDraft: true);
        Assert.Equal([R.MatcherWorkers], h.Controller.State.DirtyKeys);
        Assert.Equal("4", h.Controller.State.Values[R.ScannerWorkers]);
        Assert.Equal(WorkersNote, h.Controller.State.EnvManaged.Note(R.ScannerWorkers));
        if (statusThenFails)
        {
            h.SensitiveStatus = HttpStatusCode.ServiceUnavailable;
            await h.Controller.ReloadAsync(preserveDraft: true);
            Assert.True(h.Controller.State.Loaded);
            Assert.True(h.Controller.State.SensitiveStatusError);
            Assert.Equal([R.ScannerWorkers], h.Controller.State.ManagedByEnv);
            Assert.Equal(WorkersNote, h.Controller.State.EnvManaged.Note(R.ScannerWorkers));
            // A failed read locks the page's writes until a reload succeeds, the managed key included.
            await h.Controller.SaveAsync();
            Assert.Empty(h.Writes);
            h.SensitiveStatus = HttpStatusCode.OK;
            await h.Controller.ReloadAsync(preserveDraft: true);
        }
        h.Controller.Set(R.ScannerWorkers, "12");
        Assert.Equal([R.MatcherWorkers], h.Controller.State.DirtyKeys);

        await h.Controller.SaveAsync();
        Assert.Equal([R.MatcherWorkers], EnvBodies.PutKeys(h.Kit));
    }

    [Fact]
    public async Task OpeningLibrarySettingsAgainStartsFromNothingWhateverTheLastServerManaged()
    {
        using var h = new Harness { Sensitive = WorkersManaged };
        await h.Controller.OpenAsync();
        Assert.True(h.Controller.State.EnvManaged.IsManaged(R.ScannerWorkers));
        h.Controller.Suspend();
        h.SensitiveStatus = HttpStatusCode.ServiceUnavailable;
        await h.Controller.OpenAsync();
        Assert.True(h.Controller.State.Loaded);
        Assert.Empty(h.Controller.State.EnvManaged.Keys);
        Assert.Empty(h.Controller.State.ManagedByEnv);
    }
}
