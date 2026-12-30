using System.Net;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Tests;

public sealed class AdminIntegrationSettingsControllerTests
{
    [Fact]
    public async Task SelectingChatGptTakesBackOnlyTheDraftProvider()
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        var api = new AdminServerSettingsApi(kit.Client);
        using var store = new AdminServerSettingsStore(api, authority, AdminIntegrationsSettings.AllKeys, []);
        using var controller = new AdminIntegrationSettingsController(AdminIntegrationsSettings.AiKeys, api, store, authority, new AdminIntegrationsApi(kit.Client));
        kit.Http.Respond = (request, _) =>
        {
            if (!request.RequestUri!.AbsolutePath.EndsWith("effective")) return Task.FromResult(Read(request));
            var response = AdminMonitorKit.Json("""{"ai.auth_mode":"api_key","ai.text_provider_id":"saved","ai.service_tier":"priority"}""");
            response.Headers.ETag = new("\"one\"");
            return Task.FromResult(response);
        };
        await controller.OpenAsync();
        controller.SelectTextProvider("another");
        controller.Set("ai.service_tier", "ultrafast");
        controller.SelectTextProvider(null);
        Assert.Equal("chatgpt", controller.State.Values["ai.auth_mode"]);
        Assert.Equal("saved", controller.State.Values["ai.text_provider_id"]);
        Assert.Equal(["ai.auth_mode", "ai.service_tier"], controller.State.DirtyKeys.Order());
        controller.SelectTextProvider("saved");
        Assert.Equal(["ai.service_tier"], controller.State.DirtyKeys);
    }

    [Theory]
    [InlineData(false, "other", "after", true)]
    [InlineData(true, "other", "after", true)]
    [InlineData(false, "one", "intermediate", true)]
    [InlineData(true, "one", "intermediate", true)]
    [InlineData(false, null, null, true)]
    [InlineData(true, null, null, true)]
    [InlineData(false, "one", "after", false)]
    [InlineData(true, "one", "after", false)]
    public async Task ChatGptAccountChangesAdvanceDraftOnlyAcrossTheExactTransition(bool login, string? before, string? after, bool conflict)
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        var api = new AdminServerSettingsApi(kit.Client);
        var integrations = new AdminIntegrationsApi(kit.Client);
        using var store = new AdminServerSettingsStore(api, authority, AdminIntegrationsSettings.AllKeys, []);
        using var controller = new AdminIntegrationSettingsController(AdminIntegrationsSettings.AiKeys, api, store, authority, integrations);
        var changed = false;
        string? submittedTag = null;
        kit.Http.Respond = (request, _) =>
        {
            if (request.Method == HttpMethod.Post)
            {
                changed = true;
                var response = login ? new HttpResponseMessage(HttpStatusCode.NoContent) : AdminMonitorKit.Json("""{"accounts":[]}""");
                if (before != null) response.Headers.Add("X-Silo-Settings-Before-ETag", $"\"{before}\"");
                if (after != null) response.Headers.Add("X-Silo-Settings-After-ETag", $"\"{after}\"");
                return Task.FromResult(response);
            }
            if (request.Method == HttpMethod.Put)
            {
                submittedTag = request.Headers.IfMatch.Single().ToString();
                return Task.FromResult(WithTag(AdminMonitorKit.Json("""{"values":{"ai.auth_mode":"chatgpt","ai.max_concurrent_jobs":"3"},"restart_required":false}""")));
            }
            if (!request.RequestUri!.AbsolutePath.EndsWith("/effective", StringComparison.Ordinal)) return Task.FromResult(Read(request));
            var snapshot = AdminMonitorKit.Json(changed && conflict
                ? """{"ai.auth_mode":"api_key","ai.max_concurrent_jobs":"4"}"""
                : """{"ai.auth_mode":"api_key","ai.max_concurrent_jobs":"2"}""");
            snapshot.Headers.ETag = new(changed ? "\"after\"" : "\"one\"");
            return Task.FromResult(snapshot);
        };
        await controller.OpenAsync();
        controller.SelectTextProvider(null);
        controller.Set("ai.max_concurrent_jobs", "3");
        using var lease = controller.CaptureAction();
        var transition = login
            ? await integrations.CompleteChatGptLoginAsync(lease, "http://127.0.0.1:51121/auth/callback?state=s&code=c")
            : (await integrations.SelectChatGptAccountAsync(lease, "account-2")).Transition;
        await controller.ReloadAfterChatGptAsync(transition);
        Assert.Equal(conflict, controller.State.Conflict);
        Assert.Equal("2", controller.State.PersistedValues["ai.max_concurrent_jobs"]);
        Assert.Equal("3", controller.State.Values["ai.max_concurrent_jobs"]);
        await controller.SaveAsync();
        if (conflict) Assert.DoesNotContain(kit.Http.Requests, entry => entry.StartsWith("PUT", StringComparison.Ordinal));
        else Assert.Equal("\"after\"", submittedTag);
    }

    private static AdminIntegrationSettingsController Understory(AdminMonitorKit kit, AdminMonitorAuthority authority, AdminServerSettingsStore store, string effective, List<string>? puts = null)
    {
        kit.Http.Respond = async (request, _) =>
        {
            if (request.Method == HttpMethod.Put) puts?.Add(await request.Content!.ReadAsStringAsync());
            var response = request.Method == HttpMethod.Put ? AdminMonitorKit.Json("""{"values":{"understory.enabled":"true"},"restart_required":false}""")
                : request.RequestUri!.AbsolutePath.EndsWith("effective") ? AdminMonitorKit.Json(effective) : Read(request);
            response.Headers.ETag = new("\"one\"");
            return response;
        };
        return new(AdminIntegrationsSettings.AiKeys, new AdminServerSettingsApi(kit.Client), store, authority, new AdminIntegrationsApi(kit.Client));
    }

    [Fact]
    public async Task UnderstorysModelFollowsTheSavedTextProvider()
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        using var store = new AdminServerSettingsStore(new AdminServerSettingsApi(kit.Client), authority, AdminIntegrationsSettings.AllKeys, []);
        using var controller = Understory(kit, authority, store,
            """{"ai.text_provider_id":"saved","understory.enabled":"true","understory.chat_model":"own","understory.reasoning_effort":"high","understory.service_tier":""}""");
        await controller.OpenAsync();
        string[] Model() => [.. AdminIntegrationsSettings.UnderstoryModelKeys.Select(key => controller.State.Values[key])];

        foreach (var other in new[] { null, "another", "" })
        {
            controller.SelectTextProvider(other);
            Assert.Equal(["", "", ""], Model());
            Assert.Equal(["understory.chat_model", "understory.reasoning_effort"], controller.State.DirtyKeys.Where(key => key.StartsWith("understory.")).Order());
            // No saved mode reads as an API key, so the saved provider brings the model back, over an edit too.
            controller.Set(AdminIntegrationsSettings.UnderstoryModel, "edited");
            controller.SelectTextProvider("saved");
            Assert.Equal(["own", "high", ""], Model());
            Assert.DoesNotContain(controller.State.DirtyKeys, key => key.StartsWith("understory."));
        }
    }

    [Fact]
    public async Task UnderstoryIsWrittenOnlyToAServerThatHasIt()
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        using var store = new AdminServerSettingsStore(new AdminServerSettingsApi(kit.Client), authority, AdminIntegrationsSettings.AllKeys, []);
        var puts = new List<string>();
        using (var older = Understory(kit, authority, store, """{"ai.text_provider_id":"saved"}""", puts))
        {
            await older.OpenAsync();
            Assert.False(AdminIntegrationsSettings.UnderstoryShown(older.State.PersistedValues));
            older.Set(AdminIntegrationsSettings.Understory, "true"); older.Set(AdminIntegrationsSettings.UnderstoryModel, "own");
            older.SelectTextProvider("another"); older.SelectTextProvider("saved");
            Assert.DoesNotContain(older.State.DirtyKeys, key => key.StartsWith("understory."));
        }
        using var current = Understory(kit, authority, store, """{"ai.text_provider_id":"saved","understory.enabled":"false"}""", puts);
        await current.OpenAsync();
        Assert.True(AdminIntegrationsSettings.UnderstoryShown(current.State.PersistedValues));
        current.Set(AdminIntegrationsSettings.Understory, "true");
        await current.SaveAsync();
        Assert.Contains("\"understory.enabled\":\"true\"", Assert.Single(puts));
        Assert.Empty(current.State.DirtyKeys);
    }

    [Fact]
    public void UnderstorysCheckAsksItsOwnModelAtTheTextProvider()
    {
        var state = new AdminIntegrationSettingsState
        {
            Values = new Dictionary<string, string> { ["understory.chat_model"] = " own ", ["understory.reasoning_effort"] = "high", ["understory.service_tier"] = "" },
            DirtyKeys = ["ai.text_provider_id", "understory.chat_model", "subtitle_ai.enabled"],
        };
        var (values, dirty) = AdminIntegrationPolicy.UnderstoryCheck(new Dictionary<string, string>
        {
            ["ai.text_provider_id"] = "provider", ["ai.auth_mode"] = "api_key", ["ai.chat_model"] = "text", ["ai.reasoning_effort"] = "low", ["ai.service_tier"] = "priority",
        }, state);
        Assert.Equal(("provider", "api_key", "own", "high", ""), (values["ai.text_provider_id"], values["ai.auth_mode"], values["ai.chat_model"], values["ai.reasoning_effort"], values["ai.service_tier"]));
        Assert.Equal(["ai.chat_model", "ai.reasoning_effort", "ai.service_tier", "ai.text_provider_id"], dirty.Order());
    }

    [Fact]
    public void ServiceTierKeepsAnEditAndOffersSavedValueWithoutCapabilities()
    {
        Assert.False(AdminIntegrationPolicy.ShowServiceTier(false, false, true, null));
        Assert.False(AdminIntegrationPolicy.ShowServiceTier(false, true, true, ["default"]));
        Assert.True(AdminIntegrationPolicy.ShowServiceTier(false, false, true, ["default"]));
        Assert.True(AdminIntegrationPolicy.ShowServiceTier(true, true, false, null));
        Assert.Equal(["", "priority", "ultrafast"], AdminIntegrationPolicy.ServiceTierChoices(null, "priority", "ultrafast"));
        Assert.Equal(["", "priority", "ultrafast"], AdminIntegrationPolicy.ServiceTierChoices(["default", "priority", "priority"], "priority", "ultrafast"));
    }

    [Fact]
    public async Task SaveUsesStrongEtagAndRetainsAnEditMadeWhileTheFirstWriteIsInFlight()
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        var api = new AdminServerSettingsApi(kit.Client);
        using var store = new AdminServerSettingsStore(api, authority, AdminIntegrationsSettings.AllKeys, AdminIntegrationsSettings.Secrets);
        using var controller = new AdminIntegrationSettingsController(AdminIntegrationsSettings.RecommendationKeys, api, store, authority, new AdminIntegrationsApi(kit.Client));
        kit.Http.Respond = (request, _) => Task.FromResult(Read(request));
        await controller.OpenAsync();

        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        kit.Http.Respond = (request, _) => request.Method == HttpMethod.Put ? pending.Task : Task.FromResult(Read(request));
        controller.Set("recommendations.embedding_model", "first");
        var save = controller.SaveAsync();
        controller.Set("recommendations.embedding_model", "later");
        var response = AdminMonitorKit.Json("""{"values":{"recommendations.embedding_model":"first"},"restart_required":false}""");
        response.Headers.ETag = new("\"two\""); pending.SetResult(response);
        await save;

        Assert.Equal("later", controller.State.Values["recommendations.embedding_model"]);
        Assert.Equal("first", controller.State.PersistedValues["recommendations.embedding_model"]);
        Assert.Contains("recommendations.embedding_model", controller.State.DirtyKeys);
    }

    [Fact]
    public async Task EnvironmentManagedCompatibilityKeyCannotBeStagedOrWritten()
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        var api = new AdminServerSettingsApi(kit.Client);
        using var store = new AdminServerSettingsStore(api, authority, AdminIntegrationsSettings.AllKeys, AdminIntegrationsSettings.Secrets);
        using var controller = new AdminIntegrationSettingsController(AdminIntegrationsSettings.CompatibilityKeys, api, store, authority, new AdminIntegrationsApi(kit.Client));
        kit.Http.Respond = (request, _) => Task.FromResult(request.RequestUri!.AbsolutePath.EndsWith("sensitive-status")
            ? AdminMonitorKit.Json("""{"configured":[],"managed_by_env":["jellyfin_compat.enabled"]}""") : Read(request));
        await controller.OpenAsync();

        controller.Set("jellyfin_compat.enabled", "true");
        await controller.SaveAsync();

        Assert.Empty(controller.State.DirtyKeys);
        Assert.DoesNotContain(kit.Http.Requests, entry => entry.StartsWith("PUT", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FieldCommitWritesOnlyThatFieldAndPreservesOtherDrafts()
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        var api = new AdminServerSettingsApi(kit.Client);
        using var store = new AdminServerSettingsStore(api, authority, AdminIntegrationsSettings.AllKeys, []);
        using var controller = new AdminIntegrationSettingsController(AdminIntegrationsSettings.RecommendationKeys, api, store, authority, new AdminIntegrationsApi(kit.Client));
        kit.Http.Respond = (request, _) => Task.FromResult(Read(request));
        await controller.OpenAsync();
        controller.Set("recommendations.embedding_model", "staged");
        controller.Set("recommendations.diversity_lambda", "0.8");
        kit.Http.Respond = async (request, token) =>
        {
            using var body = System.Text.Json.JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var values = body.RootElement.GetProperty("values");
            Assert.Single(values.EnumerateObject());
            Assert.Equal("0.8", values.GetProperty("recommendations.diversity_lambda").GetString());
            return WithTag(AdminMonitorKit.Json("""{"values":{"recommendations.diversity_lambda":"0.8"},"restart_required":false}"""));
        };
        await controller.SaveFieldsAsync(["recommendations.diversity_lambda"]);
        Assert.Equal("staged", controller.State.Values["recommendations.embedding_model"]);
        Assert.Contains("recommendations.embedding_model", controller.State.DirtyKeys);
        Assert.DoesNotContain("recommendations.diversity_lambda", controller.State.DirtyKeys);
    }

    [Fact]
    public async Task ConflictBlocksReplaysAndReloadCanPreserveThenDiscardTheDraft()
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        var api = new AdminServerSettingsApi(kit.Client);
        using var store = new AdminServerSettingsStore(api, authority, AdminIntegrationsSettings.AllKeys, []);
        using var controller = new AdminIntegrationSettingsController(AdminIntegrationsSettings.RecommendationKeys, api, store, authority, new AdminIntegrationsApi(kit.Client));
        kit.Http.Respond = (request, _) => Task.FromResult(request.Method == HttpMethod.Put
            ? AdminMonitorKit.Json("{}", HttpStatusCode.PreconditionFailed) : Read(request));
        await controller.OpenAsync();
        controller.Set("recommendations.embedding_model", "private draft");
        await controller.SaveAsync();
        Assert.True(controller.State.Conflict);
        await controller.SaveAsync();
        Assert.Single(kit.Http.Requests.Where(entry => entry.StartsWith("PUT", StringComparison.Ordinal)));
        await controller.ReloadAsync(true);
        Assert.False(controller.State.Conflict);
        Assert.Equal("private draft", controller.State.Values["recommendations.embedding_model"]);
        await controller.ReloadAsync(false);
        Assert.Empty(controller.State.DirtyKeys);
        controller.Suspend();
        Assert.Empty(controller.State.Values);
        Assert.Null(controller.State.Owner);
    }

    [Fact]
    public async Task MixedCompatibilitySavePatchesFirstAndReReadsTheCanonicalGuardBeforeGenericPut()
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        var api = new AdminServerSettingsApi(kit.Client);
        using var store = new AdminServerSettingsStore(api, authority, AdminIntegrationsSettings.AllKeys, []);
        using var controller = new AdminIntegrationSettingsController(AdminIntegrationsSettings.CompatibilityKeys, api, store, authority, new AdminIntegrationsApi(kit.Client));
        var patched = false;
        kit.Http.Respond = async (request, token) =>
        {
            if (request.Method == HttpMethod.Patch)
            {
                patched = true;
                return AdminMonitorKit.Json("{}");
            }
            if (request.Method == HttpMethod.Put)
            {
                Assert.True(patched);
                Assert.Equal("\"after-patch\"", Assert.Single(request.Headers.IfMatch).ToString());
                using var body = System.Text.Json.JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
                Assert.False(body.RootElement.GetProperty("values").TryGetProperty("jellyfin_compat.enabled", out _));
                return WithTag(AdminMonitorKit.Json("""{"values":{"audiobookshelf_compat.enabled":"true"},"restart_required":false}"""));
            }
            if (patched && request.RequestUri!.AbsolutePath.EndsWith("/effective", StringComparison.Ordinal))
            {
                var response = AdminMonitorKit.Json("""{"jellyfin_compat.enabled":"true"}""");
                response.Headers.ETag = new("\"after-patch\"");
                return response;
            }
            return Read(request);
        };
        await controller.OpenAsync();
        controller.Set("jellyfin_compat.enabled", "true");
        controller.Set("audiobookshelf_compat.enabled", "true");
        await controller.SaveAsync();
        Assert.True(patched);
        Assert.Empty(controller.State.DirtyKeys);
    }

    [Theory]
    [InlineData("jellyfin_compat.server_id", "generated-server-id")]
    [InlineData("jellyfin_compat.web_dir", "/synthetic/current")]
    public async Task CompatibilityIdentityAndManagedDirectoryRemainReadOnly(string key, string value)
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        var api = new AdminServerSettingsApi(kit.Client);
        using var store = new AdminServerSettingsStore(api, authority, AdminIntegrationsSettings.AllKeys, []);
        using var controller = new AdminIntegrationSettingsController(AdminIntegrationsSettings.CompatibilityKeys, api, store, authority, new AdminIntegrationsApi(kit.Client));
        kit.Http.Respond = (request, _) =>
        {
            if (!request.RequestUri!.AbsolutePath.EndsWith("/effective", StringComparison.Ordinal)) return Task.FromResult(Read(request));
            var response = AdminMonitorKit.Json(System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string> { [key] = value }));
            response.Headers.ETag = new("\"one\"");
            return Task.FromResult(response);
        };
        await controller.OpenAsync();
        Assert.True(controller.State.Values.TryGetValue(key, out var loaded));
        Assert.Equal(value, loaded);
        controller.Set(key, "untrusted replacement");
        Assert.Empty(controller.State.DirtyKeys);
        await controller.SaveAsync();
        Assert.DoesNotContain(kit.Http.Requests, request => request.StartsWith("PUT", StringComparison.Ordinal) || request.StartsWith("PATCH", StringComparison.Ordinal));
    }

    private static HttpResponseMessage WithTag(HttpResponseMessage response)
    {
        response.Headers.ETag = new("\"controller-after\"");
        return response;
    }

    private static HttpResponseMessage Read(HttpRequestMessage request)
    {
        var response = request.RequestUri!.AbsolutePath switch
        {
            var path when path.EndsWith("effective") => AdminMonitorKit.Json("""{"recommendations.enabled":"true","recommendations.embedding_model":"baseline","jellyfin_compat.enabled":"false"}"""),
            var path when path.EndsWith("sensitive-status") => AdminMonitorKit.Json("""{"configured":[],"managed_by_env":[]}"""),
            _ => AdminMonitorKit.Json("""{"keys":[],"prefixes":[]}"""),
        };
        response.Headers.ETag = new("\"one\""); return response;
    }
}
