using System.Net;
using System.Text;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

// Official #6848: an edit names the locks it sets and clears, so it leaves alone what someone else locked since the item was read.
public sealed class MetadataLockChangeTests
{
    private static MetadataEditState Movie(params int[] locks) => new(new MediaItemDetail { Type = "movie", Title = "Before", Overview = "Words", LockedFields = [.. locks] });

    private static (int[] Lock, int[] Unlock) Change(MetadataEditState state, params int[] shown) => state.LockChange(shown) is var change ? ([.. change.Lock], [.. change.Unlock]) : default;

    [Fact]
    public void ASaveNamesOnlyTheLocksItChanges()
    {
        var state = Movie(3, 99);
        Assert.True(state.LockChange([3, 99]).IsEmpty);
        state.Set("title", "After");
        state.SetLock(2, true);
        state.SetLock(3, false);
        var (set, cleared) = Change(state, 3, 99);
        Assert.Equal([0, 2], set);
        Assert.Equal([3], cleared);
        Assert.Equal(["title"], state.ValueChanges().Keys);
        Assert.Equal([0, 2, 99], state.LockChange([3, 99]).ApplyTo([3, 99]));
    }

    [Fact]
    public void ALockPutBackToWhatIsStoredIsNoChange()
    {
        var state = Movie(1);
        state.SetLock(1, false);
        state.SetLock(1, true);
        state.SetLock(2, true);
        state.SetLock(2, false);
        Assert.True(state.LockChange([1]).IsEmpty);

        var refreshed = new MediaItemDetail { Type = "movie", LockedFields = [2, 14] };
        state.Rebase(refreshed);
        Assert.True(state.EffectiveLocks(refreshed.LockedFields).SetEquals([2, 14]));
        Assert.True(state.LockChange(refreshed.LockedFields).IsEmpty);
        Assert.False(state.HasChanges(refreshed.LockedFields));
    }

    [Fact]
    public void RevertedAutoLockDoesNotClearAnotherCuratorsLockAfterRebase()
    {
        var state = Movie();
        state.Set("title", "After");
        state.SetLock(0, false);
        Assert.True(state.LockChange([]).IsEmpty);

        var refreshed = new MediaItemDetail { Type = "movie", Title = "Before", LockedFields = [0] };
        state.Rebase(refreshed);
        Assert.Contains(0, state.EffectiveLocks(refreshed.LockedFields));
        Assert.True(state.LockChange(refreshed.LockedFields).IsEmpty);
        Assert.Equal("After", state.ValueChanges()["title"]);
    }

    [Fact]
    public void RebaseKeepsEditedValuesAndGenuineLockChanges()
    {
        var state = Movie(0, 3);
        state.Set("title", "After");
        state.SetLock(2, true);
        state.SetLock(2, false);
        state.SetLock(3, false);
        state.SetLock(8, true);
        state.Rebase(new MediaItemDetail { Type = "movie", Title = "Before", LockedFields = [2, 3, 14] });
        var (set, cleared) = Change(state, 2, 3, 14);
        Assert.Equal([0, 8], set);
        Assert.Equal([3], cleared);
        Assert.Equal("After", state.ValueChanges()["title"]);
    }

    [Fact]
    public void AnEditedFieldKeepsItsLockAlsoWhereItIsStored()
    {
        // Someone else may have cleared it since: what this save writes has to stay locked.
        var state = Movie(1);
        state.Set("overview", "Other words");
        Assert.Equal([1], Change(state, 1).Lock);
        state.SetLock(1, false);
        Assert.Equal([1], Change(state, 1).Unlock);
        Assert.Empty(Change(state, 1).Lock);
    }

    [Fact]
    public async Task AServerWithoutTheMembersGetsTheWholeListOnceItHasRefusedThem()
    {
        var bodies = new List<string>();
        using var http = new HttpClient(new Handler(body =>
        {
            bodies.Add(body);
            return body.Contains("lock_fields\"", StringComparison.Ordinal) && !body.Contains("\"locked_fields\"", StringComparison.Ordinal)
                ? (HttpStatusCode.UnprocessableEntity, """{"type":"https://siloserver.org/docs/api/v2/problems/validation_failed","title":"Validation failed","status":422,"errors":[{"location":"body.unlock_fields","code":"unknown_field","message":"unexpected property"}]}""")
                : (HttpStatusCode.OK, """{"content_id":"m","type":"movie","locked_fields":[2]}""");
        }));
        var client = new SiloApiClient(http);
        client.SetBaseUrl("https://silo.invalid");
        var api = new MediaMaintenanceApi(client);
        var reads = 0;
        Task<IReadOnlyCollection<int>> Now(CancellationToken _) { reads++; return Task.FromResult<IReadOnlyCollection<int>>([3, 99]); }
        for (var time = 0; time < 2; time++)
            await api.UpdateMetadataAsync("m", new Dictionary<string, object?> { ["title"] = "After" }, new([0], [3]), Now);
        Assert.Equal(3, bodies.Count); // refused, then whole; the second edit goes the old way at once
        Assert.Equal("""{"title":"After","lock_fields":[0],"unlock_fields":[3]}""", bodies[0]);
        Assert.All(bodies.Skip(1), body => Assert.Equal("""{"title":"After","locked_fields":[0,99]}""", body));
        Assert.Equal(2, reads);
    }

    [Fact]
    public async Task AnyOtherRefusalIsTheEditsOwn()
    {
        var sent = 0;
        using var http = new HttpClient(new Handler(_ =>
        {
            sent++;
            return (HttpStatusCode.UnprocessableEntity, """{"title":"Validation failed","status":422,"errors":[{"location":"body.title","code":"too_long","message":"too long"}]}""");
        }));
        var client = new SiloApiClient(http);
        client.SetBaseUrl("https://silo.invalid");
        await Assert.ThrowsAsync<ApiException>(() => new MediaMaintenanceApi(client).UpdateMetadataAsync("m", new Dictionary<string, object?> { ["title"] = "After" },
            MetadataLockChange.One(0, true), _ => throw new InvalidOperationException("Not asked for.")));
        Assert.Equal(1, sent);
    }

    private sealed class Handler(Func<string, (HttpStatusCode Status, string Body)> answer) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var (status, body) = answer(await request.Content!.ReadAsStringAsync(ct));
            return new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json"), RequestMessage = request };
        }
    }
}
