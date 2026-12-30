using System.Net;
using System.Text;
using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Models.MediaMaintenance;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

public sealed class MetadataArtworkParityTests
{
    [Theory]
    [InlineData("poster", 14)]
    [InlineData("backdrop", 15)]
    [InlineData("logo", 16)]
    [InlineData("still", 17)]
    public void ChangingOneArtworkLockPreservesEveryOtherLock(string slot, int field)
    {
        Assert.Equal(field, ItemArtworkUpload.SlotLock(slot));
        Assert.Equal([0, 10, field, 99], MetadataLockChange.One(field, true).ApplyTo([10, 99, 0]));
        Assert.Equal([0, 10, 99], MetadataLockChange.One(field, false).ApplyTo([10, field, 99, 0]));
    }

    [Fact]
    public void ArtworkReadbackLeavesTheTextDraftAndItsLockIntact()
    {
        var item = new MediaItemDetail { Type = "episode", Title = "Before", LockedFields = [99] };
        var state = new MetadataEditState(item);
        state.Set("title", "Draft");
        item.LockedFields = [17, 99];
        state.Rebase(item);

        Assert.True(state.HasChanges(item.LockedFields));
        var changes = state.Changes(item.LockedFields);
        Assert.Equal("Draft", changes["title"]);
        Assert.Equal(new[] { 0, 17, 99 }, (int[])changes["locked_fields"]!);
        state.DiscardChanges();
        Assert.False(state.HasChanges(item.LockedFields));
        Assert.Equal("Before", state.Fields["title"]);
    }

    [Fact]
    public async Task ListingUsesRepeatedFiltersAndRetainsOpaqueCursorAndStringIds()
    {
        using var wire = new Wire(_ => """
            {"items":[{"content_id":"series-1","type":"series","title":"Show","year":2010,"status":"matched",
            "library_ids":["3","4"],"poster_url":"/api/v2/artwork/show?sig=synthetic","lock_count":2,"missing_artwork":true}],
            "page":{"next_cursor":"opaque/+","has_more":true}}
            """);
        var (client, api) = Create(wire);

        var page = await api.ListMetadataItemsAsync(client.CaptureContext(),
            new(LibraryId: 3, Search: "  Rock & Roll  ", Type: "series", Locked: true, MissingArtwork: true, Limit: 25, Cursor: "a+/="));

        var read = Assert.Single(wire.Requests);
        Assert.Equal(HttpMethod.Get, read.Method);
        Assert.Equal("/api/v2/admin/metadata/items?limit=25&library_id=3&q=Rock%20%26%20Roll&type=series&filter=locked&filter=missing_artwork&cursor=a%2B%2F%3D", read.Path);
        var row = Assert.Single(page.Items);
        Assert.Equal("series-1", row.ContentId);
        Assert.Equal(["3", "4"], row.LibraryIds);
        Assert.Equal(2, row.LockCount);
        Assert.True(row.MissingArtwork);
        Assert.True(page.Page.HasMore);
        Assert.Equal("opaque/+", page.Page.NextCursor);
    }

    [Fact]
    public async Task RetiredListingOwnerCannotSendAnOlderQuery()
    {
        using var wire = new Wire(_ => """{"items":[],"page":{"has_more":false}}""");
        var (client, api) = Create(wire);
        var owner = client.CaptureContext();
        client.InvalidateAccessContext();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => api.ListMetadataItemsAsync(owner, new()));
        Assert.Empty(wire.Requests);
    }

    [Fact]
    public async Task ModernArtworkCapabilitiesAndEpisodeStillWireShapeAreRead()
    {
        using var wire = new Wire(path => path.EndsWith("/capabilities")
            ? """{"item_metadata_reset":true,"metadata_listing":true,"image_slot_locks":true,"episode_stills":true}"""
            : path.Contains("/images?")
                ? """{"items":[{"type":"still","original_url":"file:///still.png","provider_id":"local"}],"current":{"still_url":"local/still"},"page":{"has_more":false}}"""
                : """{"content_id":"episode/1","stored_path":"local/still"}""");
        var (client, api) = Create(wire);

        var capabilities = await api.GetResetCapabilityAsync(client.CaptureContext());
        var list = await api.GetImagesAsync("episode/1");
        await api.ApplyImageAsync("episode/1", "file:///still.png", "still", "local");
        await api.UploadImageAsync(client.CaptureIdentityContext(), "episode/1", "still", [1, 2], "still.png", "image/png");

        Assert.True(capabilities.AtomicReset && capabilities.MetadataListing && capabilities.EpisodeStills);
        Assert.True(capabilities.ImageSlotLocks);
        Assert.Equal("local/still", list.Current.GetProperty("still_url").GetString());
        Assert.Equal("still", Assert.Single(list.Items).GetProperty("type").GetString());
        var apply = wire.Requests[2];
        Assert.Equal("/api/v2/admin/items/episode%2F1/images/apply", apply.Path);
        using var body = JsonDocument.Parse(apply.Body!);
        Assert.Equal("still", body.RootElement.GetProperty("type").GetString());
        Assert.Equal("file:///still.png", body.RootElement.GetProperty("original_url").GetString());
        Assert.Equal("local", body.RootElement.GetProperty("provider_id").GetString());
        Assert.Equal("/api/v2/admin/items/episode%2F1/images/upload", wire.Requests[3].Path);
        Assert.Equal("still", wire.Requests[3].Body);
    }

    [Theory]
    [InlineData("season", "poster", 14)]
    [InlineData("season", "backdrop", 15)]
    [InlineData("episode", "still", 17)]
    public async Task NestedArtworkLockUpdateNamesOnlyThatLock(string type, string slot, int field)
    {
        using var wire = new Wire(_ => "{}");
        var (_, api) = Create(wire);

        await api.UpdateMetadataAsync(type + "/1", new Dictionary<string, object?>(), MetadataLockChange.One(ItemArtworkUpload.SlotLock(slot), true),
            _ => throw new InvalidOperationException("The item's other locks are nobody's business here."));

        var patch = Assert.Single(wire.Requests);
        Assert.Equal(HttpMethod.Patch, patch.Method);
        Assert.Equal($"/api/v2/admin/items/{type}%2F1/metadata", patch.Path);
        using var body = JsonDocument.Parse(patch.Body!);
        var member = Assert.Single(body.RootElement.EnumerateObject());
        Assert.Equal("lock_fields", member.Name);
        Assert.Equal([field], member.Value.EnumerateArray().Select(value => value.GetInt32()).ToArray());
    }

    private static (SiloApiClient Client, MediaMaintenanceApi Api) Create(Wire wire)
    {
        var client = new SiloApiClient(new HttpClient(wire));
        client.SetBaseUrl("https://metadata-contract.invalid");
        return (client, new(client));
    }

    private sealed class Wire(Func<string, string> body) : HttpMessageHandler
    {
        internal List<(HttpMethod Method, string Path, string? Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.PathAndQuery;
            var content = request.Content is MultipartFormDataContent multipart
                ? await multipart.First().ReadAsStringAsync(ct)
                : request.Content == null ? null : await request.Content.ReadAsStringAsync(ct);
            Requests.Add((request.Method, path, content));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body(path), Encoding.UTF8, "application/json") };
        }
    }
}
