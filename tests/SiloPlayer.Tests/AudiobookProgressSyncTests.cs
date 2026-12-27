using System.Net;
using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

public sealed class AudiobookProgressSyncTests
{
    [Theory]
    [InlineData(120.125, 120125)]
    [InlineData(-1, 0)]
    [InlineData(8000, 7200000)]
    public void SendsGlobalBookPositionAsIntegerMilliseconds(double seconds, long expected)
    {
        var body = JsonSerializer.SerializeToElement(AudiobookProgressSync.Create("book-1", seconds, 7200));
        var item = body.GetProperty("items")[0];
        Assert.Equal(expected, item.GetProperty("position_ms").GetInt64());
        Assert.Equal(7200000, item.GetProperty("duration_ms").GetInt64());
        Assert.True(item.GetProperty("force_overwrite").GetBoolean());
        Assert.False(item.TryGetProperty("position", out _));
        Assert.False(item.TryGetProperty("duration", out _));
    }

    [Fact]
    public async Task ABookIsSavedOnlyByTheProfileThatStartedIt()
    {
        var wire = new SyncWire();
        using var http = new HttpClient(wire);
        var client = new SiloApiClient(http);
        client.SetBaseUrl("https://book-owner.invalid");
        client.BeginAuthenticationSession("synthetic-access");
        client.SetProfile("first", "first-proof");
        var owner = client.CaptureIdentityContext();
        var catalog = new CatalogApi(client);
        await catalog.SyncProgressAsync(owner, AudiobookProgressSync.Create("book-1", 12, 100));

        // The same profile chosen again, with a new PIN proof, keeps listening.
        client.SetProfile("first", "second-proof", keepIdentity: true);
        await catalog.SyncProgressAsync(owner, AudiobookProgressSync.Create("book-1", 13, 100));
        Assert.Equal([("first", "first-proof", 12000L), ("first", "second-proof", 13000L)], wire.Saves);

        // Another profile never inherits the identity, and coming back does not revive it.
        client.SetProfile("second", keepIdentity: true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => catalog.SyncProgressAsync(owner, AudiobookProgressSync.Create("book-1", 14, 100)));
        client.SetProfile("first", "third-proof", keepIdentity: true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => catalog.SyncProgressAsync(owner, AudiobookProgressSync.Create("book-1", 15, 100)));
        Assert.Equal(2, wire.Saves.Count);
    }

    [Fact]
    public async Task FailedItemInSuccessfulBatchIsNotAnAcknowledgement()
    {
        using var http = new HttpClient(new SyncWire { Status = "failure" });
        var client = new SiloApiClient(http);
        client.SetBaseUrl("https://book-owner.invalid");
        client.BeginAuthenticationSession("synthetic-access");
        client.SetProfile("first", "first-proof");
        await Assert.ThrowsAsync<InvalidOperationException>(() => new CatalogApi(client).SyncProgressAsync(
            client.CaptureIdentityContext(), AudiobookProgressSync.Create("book-1", 12, 100)));
    }

    private sealed class SyncWire : HttpMessageHandler
    {
        internal string Status { get; init; } = "success";
        internal List<(string Profile, string Proof, long Position)> Saves { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("/api/v2/sync/progress", request.RequestUri!.AbsolutePath);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var item = body.RootElement.GetProperty("items")[0];
            Assert.Equal("book-1", item.GetProperty("media_item_id").GetString());
            Saves.Add((request.Headers.GetValues("X-Profile-Id").Single(), request.Headers.GetValues("X-Profile-Token").Single(),
                item.GetProperty("position_ms").GetInt64()));
            return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new
                { items = new[] { new { index = 0, media_item_id = "book-1", status = Status } } })) };
        }
    }
}
