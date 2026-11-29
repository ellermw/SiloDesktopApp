using System.Net;
using System.Text;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Collections;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

/// <summary>
/// "Your lists" in the Synced list MDBList picker (official silo-server 03c384603 #5534 and c6a1d241a #5535 at
/// 5d0006f6b): the profile's capability flags, its own-lists read, the pick it makes and the view it opens on.
/// </summary>
public sealed class MDBListAccountListsTests
{
    private const string Lists = """
        {"configured":true,"items":[
          {"name":"Weekend picks","url":"https://mdblist.com/lists/me/weekend","media_types":["movie"],"items":42,"private":true,"dynamic":false,"owned":true},
          {"name":"Shows I liked","url":"https://mdblist.com/lists/other/shows","media_types":["show"],"items":7,"private":false,"dynamic":true,"owned":false},
          {"name":"Everything","url":"https://mdblist.com/lists/me/all","media_types":["movie","show"],"items":1,"private":false,"dynamic":false,"owned":true}]}
        """;

    [Fact]
    public async Task ProfileCapabilitiesCarryTheAccountListFlags()
    {
        var api = new CollectionsApi(Client(_ => Json("""{"mdblist_search":true,"mdblist_account_lists":false,"mdblist_account_lists_connectable":true}""")));
        var capabilities = await api.GetCollectionCapabilitiesAsync();
        Assert.True(capabilities.MdblistSearch);
        Assert.False(capabilities.MdblistAccountLists);
        Assert.True(capabilities.MdblistAccountListsConnectable);
        var older = await new CollectionsApi(Client(_ => Json("""{"mdblist_search":true}"""))).GetCollectionCapabilitiesAsync();
        Assert.False(older.MdblistAccountLists);
        Assert.False(older.MdblistAccountListsConnectable);
    }

    [Fact]
    public async Task MyListsAreReadFromTheProfileRouteWithEveryField()
    {
        string? asked = null;
        var api = new CollectionsApi(Client(request => { asked = request.Method + " " + request.RequestUri!.PathAndQuery; return Json(Lists); }));
        var response = await api.GetMyMDBListListsAsync();
        Assert.Equal("GET /api/v2/collections/import/mdblist/mine", asked);
        Assert.True(response.Configured);
        Assert.Equal(3, response.Items.Count);
        var weekend = response.Items[0];
        Assert.Equal("Weekend picks", weekend.Name);
        Assert.Equal("https://mdblist.com/lists/me/weekend", weekend.Url);
        Assert.Equal(["movie"], weekend.MediaTypes);
        Assert.Equal(42, weekend.Items);
        Assert.True(weekend.Private); Assert.False(weekend.Dynamic); Assert.True(weekend.Owned);
        Assert.False(response.Items[1].Owned); Assert.True(response.Items[1].Dynamic);
    }

    [Fact]
    public async Task AnUnconfiguredOrUnrecognizedAnswerIsNotAListOfLists()
    {
        var empty = await new CollectionsApi(Client(_ => Json("""{"configured":false,"items":[]}"""))).GetMyMDBListListsAsync();
        Assert.False(empty.Configured); Assert.Empty(empty.Items);
        await Assert.ThrowsAsync<InvalidDataException>(() => new CollectionsApi(Client(_ => Json("""{"configured":true}"""))).GetMyMDBListListsAsync());
        await Assert.ThrowsAsync<InvalidDataException>(() => new CollectionsApi(Client(_ => Json("""{"configured":true,"items":{}}"""))).GetMyMDBListListsAsync());
    }

    [Theory]
    [InlineData("movie", "movie")]
    [InlineData("show", "tv")]
    [InlineData("movie,show", "mixed")]
    [InlineData("", "mixed")]
    [InlineData("book", "mixed")]
    public void APickFollowsTheListsJsonFeedWithItsKind(string mediaTypes, string kind)
    {
        var list = new MDBListAccountList { Name = "Weekend picks", Url = "https://mdblist.com/lists/me/weekend", MediaTypes = mediaTypes.Split(',', StringSplitOptions.RemoveEmptyEntries).ToList(), Private = true };
        var pick = MDBListAccountLists.Pick(list);
        Assert.Equal("mdblist", pick.Source);
        Assert.Equal("https://mdblist.com/lists/me/weekend/json", pick.Mdblist!.Url);
        Assert.Equal("https://mdblist.com/lists/me/weekend/json", MDBListAccountLists.Feed(list));
        Assert.Equal(kind, pick.MediaKind);
        Assert.Equal("Weekend picks", pick.Title);
        Assert.Equal("", pick.Description);
        Assert.Equal("mdblist-account:https://mdblist.com/lists/me/weekend", pick.Id);
        Assert.True(MDBListAccountLists.IsPickId(pick.Id));
        // The pick goes through the same import validation as a pasted link.
        Assert.True(CollectionImportPolicy.IsMDBListUrl(pick.Mdblist.Url));
    }

    [Theory]
    [InlineData(null, MDBListPickerView.Own)]
    [InlineData("", MDBListPickerView.Own)]
    [InlineData("mdblist-account:https://mdblist.com/lists/me/weekend", MDBListPickerView.Own)]
    [InlineData("mdblist:12", MDBListPickerView.Browse)]
    [InlineData("popular-movies", MDBListPickerView.Browse)]
    public void APickMadeWhileBrowsingReopensThereAndAnythingElseStartsOnOwnLists(string? selected, MDBListPickerView expected)
        => Assert.Equal(expected, MDBListAccountLists.InitialView(selected));

    [Fact]
    public void TheSwitchIsOfferedUntilTheAccountTurnsOutToHaveNoLists()
    {
        var some = new[] { new MDBListAccountList { Name = "A", Url = "https://mdblist.com/lists/me/a" } };
        Assert.False(MDBListAccountLists.OffersOwnLists(false, some));
        Assert.True(MDBListAccountLists.OffersOwnLists(true, null)); // still loading, or the read failed
        Assert.True(MDBListAccountLists.OffersOwnLists(true, some));
        Assert.False(MDBListAccountLists.OffersOwnLists(true, []));
        Assert.Equal(MDBListPickerView.Browse, MDBListAccountLists.Showing(false, MDBListPickerView.Own));
        Assert.Equal(MDBListPickerView.Own, MDBListAccountLists.Showing(true, MDBListPickerView.Own));
        Assert.Equal(MDBListPickerView.Browse, MDBListAccountLists.Showing(true, MDBListPickerView.Browse));
    }

    [Fact]
    public void TypingFiltersOwnListsByNameIgnoringCase()
    {
        MDBListAccountList[] lists = [new() { Name = "Weekend Picks", Url = "a" }, new() { Name = "Shows I liked", Url = "b" }];
        Assert.Equal(["Weekend Picks"], MDBListAccountLists.Filter(lists, "  weekend ").Select(list => list.Name));
        Assert.Equal(2, MDBListAccountLists.Filter(lists, " ").Count);
        Assert.Empty(MDBListAccountLists.Filter(lists, "zzz"));
    }

    [Fact]
    public async Task ConnectingOrDisconnectingAProviderSignalsCollectionsToReadAgain()
    {
        var fail = false;
        var api = new WatchProvidersApi(Client(request =>
        {
            if (fail) return new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("""{"message":"bad key"}""", Encoding.UTF8, "application/json") };
            if (request.RequestUri!.AbsolutePath.EndsWith("/settings")) { var settings = Json("{}"); settings.Headers.ETag = new("\"s1\""); return settings; }
            return Json("""{"provider":"mdblist","connected":true}""");
        }));
        var signals = 0; api.ConnectionsChanged += (_, _) => signals++;
        await api.ConnectApiKeyAsync("mdblist", "key");
        Assert.Equal(1, signals);
        await api.DeleteConnectionAsync("mdblist");
        Assert.Equal(2, signals);
        await api.UpdateConnectionAsync("mdblist", new Dictionary<string, object?>());
        Assert.Equal(2, signals);
        fail = true;
        await Assert.ThrowsAnyAsync<Exception>(() => api.ConnectApiKeyAsync("mdblist", "bad"));
        await Assert.ThrowsAnyAsync<Exception>(() => api.DeleteConnectionAsync("mdblist"));
        Assert.Equal(2, signals);
    }

    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    private static SiloApiClient Client(Func<HttpRequestMessage, HttpResponseMessage> handle)
    {
        var client = new SiloApiClient(new HttpClient(new Handler(handle)));
        client.SetBaseUrl("https://mdblist-account-lists.invalid");
        return client;
    }
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> handle) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(handle(request));
    }
}
