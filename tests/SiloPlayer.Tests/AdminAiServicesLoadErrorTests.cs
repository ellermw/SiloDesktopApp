using System.Net;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Tests;

/// <summary>Official #5145: the AI Services page shows a load error, not a form, when its settings never loaded.</summary>
public sealed class AdminAiServicesLoadErrorTests
{
    [Fact]
    public void ThePageHoldsTheSkeletonUntilTheFirstReadEnds()
    {
        Assert.Equal(AdminAiPageView.Loading, AdminIntegrationPolicy.AiPageView(new AdminIntegrationSettingsState()));
        Assert.Equal(AdminAiPageView.Loading, AdminIntegrationPolicy.AiPageView(new AdminIntegrationSettingsState { Loading = true }));
    }

    [Fact]
    public void AFailedFirstReadShowsTheLoadErrorAndNoForm()
        => Assert.Equal(AdminAiPageView.LoadFailed, AdminIntegrationPolicy.AiPageView(new AdminIntegrationSettingsState { Error = "Could not load settings. Try again." }));

    [Fact]
    public void ARetryShowsTheSkeletonAgainAndALoadedPageTheForm()
    {
        Assert.Equal(AdminAiPageView.Loading, AdminIntegrationPolicy.AiPageView(new AdminIntegrationSettingsState { Loading = true, Error = null }));
        Assert.Equal(AdminAiPageView.Form, AdminIntegrationPolicy.AiPageView(new AdminIntegrationSettingsState { Loaded = true }));
    }

    [Fact]
    public void AFailedReReadAfterALoadKeepsTheForm()
        => Assert.Equal(AdminAiPageView.Form, AdminIntegrationPolicy.AiPageView(new AdminIntegrationSettingsState { Loaded = true, Error = "Could not load settings. Try again." }));

    [Fact]
    public void AProviderListThatNeverLoadedHoldsTheSkeletonAndItsFailedFirstReadShowsTheLoadError()
    {
        // Official #5905: without the provider list every saved provider would read as removed, so the form waits for it too.
        var loaded = new AdminIntegrationSettingsState { Loaded = true };
        Assert.Equal(AdminAiPageView.Loading, AdminIntegrationPolicy.AiPageView(loaded, providersRead: false, providersFailed: false));
        Assert.Equal(AdminAiPageView.LoadFailed, AdminIntegrationPolicy.AiPageView(loaded, providersRead: false, providersFailed: true));
        Assert.Equal(AdminAiPageView.Form, AdminIntegrationPolicy.AiPageView(loaded, providersRead: true, providersFailed: false));
        // A failed re-read after a successful one keeps the form and its drafts.
        Assert.Equal(AdminAiPageView.Form, AdminIntegrationPolicy.AiPageView(loaded, providersRead: true, providersFailed: true));
        // The provider failure shows even while the settings are still being read, and a failed settings read shows whatever the providers did.
        Assert.Equal(AdminAiPageView.LoadFailed, AdminIntegrationPolicy.AiPageView(new AdminIntegrationSettingsState { Loading = true }, providersRead: false, providersFailed: true));
        Assert.Equal(AdminAiPageView.LoadFailed, AdminIntegrationPolicy.AiPageView(new AdminIntegrationSettingsState { Error = "Could not load settings. Try again." }, providersRead: true, providersFailed: false));
        Assert.Equal(AdminAiPageView.Loading, AdminIntegrationPolicy.AiPageView(new AdminIntegrationSettingsState { Loading = true }, providersRead: true, providersFailed: false));
    }

    [Fact]
    public async Task TheControllerWalksTheViewsThroughAFailedFirstReadARetryAndAFailedReRead()
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        var api = new AdminServerSettingsApi(kit.Client);
        using var store = new AdminServerSettingsStore(api, authority, AdminIntegrationsSettings.AllKeys, []);
        using var controller = new AdminIntegrationSettingsController(AdminIntegrationsSettings.AiKeys, api, store, authority, new AdminIntegrationsApi(kit.Client));
        var fail = true;
        kit.Http.Respond = (request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("effective") && fail) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            var response = path.EndsWith("effective") ? AdminMonitorKit.Json("""{"ai.auth_mode":"api_key","ai.chat_model":"saved-model"}""")
                : path.EndsWith("sensitive-status") ? AdminMonitorKit.Json("""{"configured":[],"managed_by_env":[]}""")
                : AdminMonitorKit.Json("""{"keys":[],"prefixes":[]}""");
            response.Headers.ETag = new("\"one\"");
            return Task.FromResult(response);
        };

        await controller.OpenAsync();
        Assert.Equal(AdminAiPageView.LoadFailed, AdminIntegrationPolicy.AiPageView(controller.State));

        fail = false;
        await controller.ReloadAsync(preserveDraft: false);
        Assert.Equal(AdminAiPageView.Form, AdminIntegrationPolicy.AiPageView(controller.State));
        controller.Set("ai.chat_model", "drafted-model");

        fail = true;
        await controller.ReloadAsync(preserveDraft: true);
        Assert.Equal(AdminAiPageView.Form, AdminIntegrationPolicy.AiPageView(controller.State));
        Assert.NotNull(controller.State.Error);
        Assert.Equal("drafted-model", controller.State.Values["ai.chat_model"]);
    }
}
