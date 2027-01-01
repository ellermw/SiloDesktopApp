using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using SiloPlayer.Core.Api;

namespace SiloPlayer.Tests;

public sealed class CollectionMembershipTests
{
    [Theory]
    [InlineData(true, true, 0)]
    [InlineData(true, false, 1)]
    [InlineData(false, false, 1)]
    public async Task OnlyOwnManualRowsAreReadAndUnknownMembershipIsChecked(bool advertised, bool marked, int reads)
    {
        using var wire = new Wire(advertised, marked);
        using var http = new HttpClient(wire);
        var client = Client(http);
        var api = new CollectionsApi(client);
        var row = Assert.Single(await api.GetMembershipsAsync(client.CaptureContext(), "a&b", default));
        Assert.Equal("own", row.Id);
        Assert.True(row.Contains);
        Assert.Equal(reads, wire.MemberReads);
    }

    [Fact]
    public async Task PersonalCreationAndImmediateTogglesStayUnderOriginalOwner()
    {
        using var wire = new Wire(true, true);
        using var http = new HttpClient(wire);
        var client = Client(http);
        var api = new CollectionsApi(client);
        var owner = client.CaptureContext();
        var id = await api.CreatePersonalManualAsync(owner, "Weekend", default);
        await api.SetMembershipAsync(owner, id, "a&b", true, default);
        await api.SetMembershipAsync(owner, id, "a&b", false, default);
        client.SetProfile("other");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => api.SetMembershipAsync(owner, id, "a&b", true, default));
        Assert.Equal(new[] { "POST", "PUT", "DELETE" }, wire.Writes);
    }

    [Fact]
    public async Task AdvertisedBatchAppendDoesNotReadMembers()
    {
        using var wire = new Wire(true, true, batch: true);
        using var http = new HttpClient(wire);
        var client = Client(http);
        await new CollectionsApi(client).SetMembershipAsync(client.CaptureContext(), "own", "a&b", true, default);
        Assert.Equal(new[] { "PATCH" }, wire.Writes);
        Assert.Equal(0, wire.MemberReads);
    }

    private static SiloApiClient Client(HttpClient http)
    {
        var client = new SiloApiClient(http);
        client.SetBaseUrl("https://member.invalid");
        client.SetProfile("primary");
        return client;
    }

    private sealed class Wire(bool advertised, bool marked, bool batch = false) : HttpMessageHandler
    {
        internal int MemberReads;
        internal readonly List<string> Writes = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
            var uri = request.RequestUri!;
            if (request.Method == HttpMethod.Get)
            {
                if (uri.AbsolutePath == "/api/v2/collections/capabilities")
                    return advertised ? Json(new { contains_item = true, items_batch = batch }) : new(HttpStatusCode.NotFound);
                if (uri.AbsolutePath == "/api/v2/collections/created/items")
                    return Json(new { items = Array.Empty<object>() });
                if (uri.AbsolutePath == "/api/v2/collections")
                {
                    Assert.Equal(advertised ? "?contains_item=a%26b" : "", uri.Query);
                    return Json(new { items = new object[] {
                        new { id = "own", name = "Mine", creator_profile_id = "primary", collection_type = "manual", contains = marked ? true : (bool?)null },
                        new { id = "smart", name = "Smart", creator_profile_id = "primary", collection_type = "smart" },
                        new { id = "other", name = "Other", creator_profile_id = "other", collection_type = "manual" }
                    } });
                }
                Assert.Equal("/api/v2/collections/own/items", uri.AbsolutePath);
                MemberReads++;
                return Json(new { items = new[] { new { media_item_id = "a&b" } }, total = 1 });
            }
            Writes.Add(request.Method.Method);
            if (request.Method == HttpMethod.Patch)
            {
                Assert.Equal("/api/v2/collections/own/items", uri.AbsolutePath);
                var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
                Assert.Equal("a&b", body.GetProperty("add").EnumerateArray().Single().GetString());
                return new(HttpStatusCode.NoContent);
            }
            if (request.Method == HttpMethod.Post)
            {
                Assert.Equal("/api/v2/collections", uri.AbsolutePath);
                var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
                Assert.Equal("Weekend", body.GetProperty("name").GetString());
                Assert.Equal("manual", body.GetProperty("collection_type").GetString());
                Assert.False(body.GetProperty("is_shared").GetBoolean());
                Assert.False(body.GetProperty("include_in_server_collections").GetBoolean());
                return Json(new { id = "created" });
            }
            Assert.Equal("/api/v2/collections/created/items/a%26b", uri.AbsolutePath);
            if (request.Method == HttpMethod.Put)
                Assert.Equal(0, (await request.Content!.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("position").GetInt32());
            return new(HttpStatusCode.NoContent);
        }
    }
}
