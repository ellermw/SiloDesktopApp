using System.Net;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Tests;

/// <summary>
/// Server collections' "Your lists" (official silo-server c6a1d241a #5535 at 5d0006f6b): the admin capability flag and the
/// acting-admin read of the lists of the account that owns the server's MDBList API key.
/// </summary>
public sealed class AdminMDBListAccountListsTests
{
    [Fact]
    public async Task ServerKeyListsAreReadFromTheAdminRouteBehindTheirCapability()
    {
        using var kit = AdminMonitorKit.Create(); using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth); using var owner = authority.Capture();
        var api = new AdminCollectionsApi(kit.Client);
        kit.Http.Respond = (request, _) => Task.FromResult(request.RequestUri!.AbsolutePath.EndsWith("/capabilities")
            ? AdminCollectionsTests.Tagged("{\"state\":\"available\",\"imports\":true,\"import_sources\":[\"mdblist\"],\"mdblist_search\":true,\"mdblist_account_lists\":true}")
            : AdminCollectionsTests.Tagged("{\"configured\":true,\"items\":[{\"name\":\"Server picks\",\"url\":\"https://mdblist.com/lists/owner/picks\",\"media_types\":[\"show\"],\"items\":12,\"private\":true,\"dynamic\":false,\"owned\":false}]}"));
        var capabilities = await api.CapabilitiesAsync(owner);
        Assert.True(capabilities.MdblistAccountLists);
        var lists = await api.MdbListAccountListsAsync(owner, default);
        Assert.Equal("GET /api/v2/admin/collections/mdblist/lists", kit.Http.Requests.Last());
        Assert.True(lists.Configured);
        var list = Assert.Single(lists.Items);
        Assert.Equal("Server picks", list.Name); Assert.Equal(["show"], list.MediaTypes); Assert.Equal(12, list.Items);
        Assert.True(list.Private); Assert.False(list.Owned);
        var pick = MDBListAccountLists.Pick(list);
        Assert.Equal("https://mdblist.com/lists/owner/picks/json", pick.Mdblist!.Url);
        Assert.Equal("tv", pick.MediaKind);
    }

    // Requests › Discover and the server collection editor say, under the MDBList link, when a private list works.
    [Fact]
    public void ServerScopeLinkHelpUsesTheOfficialWording()
    {
        Assert.Equal("Private lists work too if the server's MDBList API key belongs to the account that owns them.",
            SiloPlayer.Core.Localization.AppStrings.English("web.collections.templateGallery.pasteLinkPrivateServer"));
        foreach (var page in new[] { "AdminRequestsPage.Discover.cs", "AdminCollectionsPage.Editor.cs" })
            Assert.Contains("\"web.collections.templateGallery.pasteLinkPrivateServer\"", File.ReadAllText(Path.Combine(TestRepository.Root, "src", "SiloPlayer", "Views", "Admin", page)));
    }

    [Fact]
    public async Task AnOlderServerOrAnUnrecognizedAnswerOffersNoLists()
    {
        using var kit = AdminMonitorKit.Create(); using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth); using var owner = authority.Capture();
        var api = new AdminCollectionsApi(kit.Client);
        kit.Http.Respond = (request, _) => Task.FromResult(request.RequestUri!.AbsolutePath.EndsWith("/capabilities")
            ? AdminCollectionsTests.Tagged("{\"state\":\"available\",\"imports\":true,\"import_sources\":[\"mdblist\"],\"mdblist_search\":true}")
            : AdminCollectionsTests.Tagged("{\"configured\":true}"));
        Assert.False((await api.CapabilitiesAsync(owner)).MdblistAccountLists);
        await Assert.ThrowsAsync<InvalidDataException>(() => api.MdbListAccountListsAsync(owner, default));
    }
}
