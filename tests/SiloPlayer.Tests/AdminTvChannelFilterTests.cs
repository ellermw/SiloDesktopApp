using System.Text.Json.Nodes;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Tests;

/// <summary>What the Channels page asks the server for (WebUI <c>channelList.ts</c> <c>channelFilter</c>).</summary>
public sealed class AdminTvChannelFilterTests
{
    private static string Query(AdminTvChannelChoice choice) => string.Join('&', AdminTvChannelFilter.From(choice).ToQuery().Select(pair => pair.Key + "=" + pair.Value));
    private static string Whole(AdminTvChannelChoice choice) => AdminTvChannelFilter.From(choice).ToWhole().ToJsonString();

    [Theory]
    [InlineData(AdminTvChannelState.All, "", """{"all":true}""")]
    [InlineData(AdminTvChannelState.On, "available=true", """{"filter":{"available":true}}""")]
    [InlineData(AdminTvChannelState.Off, "enabled=false", """{"filter":{"enabled":false}}""")]
    [InlineData(AdminTvChannelState.NoRule, "has_rule=false", """{"filter":{"has_rule":false}}""")]
    [InlineData(AdminTvChannelState.SourceOff, "source_enabled=false", """{"filter":{"source_enabled":false}}""")]
    [InlineData(AdminTvChannelState.Shared, "shares_number=true", """{"filter":{"shares_number":true}}""")]
    public void EachStateIsOneMemberAndNoneMeansEveryChannel(AdminTvChannelState state, string query, string whole)
    {
        Assert.Equal(query, Query(new() { State = state }));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(whole), JsonNode.Parse(Whole(new() { State = state }))));
    }

    [Fact]
    public void SourcesGroupsCollectionsAndTheSearchNarrowTogether()
    {
        var all = new AdminTvChannelChoice { State = AdminTvChannelState.All };
        Assert.Equal("kind=scheduled", Query(all with { Origin = AdminTvChannelOrigin.Virtual, Group = "News" }));
        Assert.Equal("kind=live&source_group=News", Query(all with { Origin = AdminTvChannelOrigin.Live, Group = "News" }));
        Assert.Equal("source_id=s1&source_group=News", Query(all with { Origin = AdminTvChannelOrigin.Source("s1"), Group = "News" }));
        Assert.Equal("collection_id=3", Query(all with { Collection = AdminTvChannelCollection.One("3") }));
        Assert.Equal("uncollected=true", Query(all with { Collection = AdminTvChannelCollection.None }));
        Assert.Equal("q=news", Query(all with { Search = "  news " }));
        Assert.Equal("""{"filter":{"q":"news","uncollected":true}}""", Whole(all with { Search = "news", Collection = AdminTvChannelCollection.None }));
    }

    [Fact]
    public void OnlyTheOpeningFilterReadsAsNothingAskedFor()
    {
        Assert.True(AdminTvChannelFilter.From(new()).IsOpening);
        Assert.False(AdminTvChannelFilter.From(new() { Search = "a" }).IsOpening);
        Assert.False(AdminTvChannelFilter.From(new() { State = AdminTvChannelState.All }).IsOpening);
        // They are on now, whatever the list they were picked from was narrowed to.
        Assert.Equal(new AdminTvChannelFilter { Q = "a", SharesNumber = true }, AdminTvChannelFilter.From(new() { Search = "a", State = AdminTvChannelState.Off }).SharingWhenOn());
    }

    [Fact]
    public void ThePageAddressKeepsEveryChoice()
    {
        var route = new AdminRouteRequest(AdminRoute.TvChannels);
        Assert.Equal("/admin/live/channels", new AdminTvChannelChoice().ToRoute(route, AdminTvChannelSort.Number).Href);
        foreach (var state in Enum.GetValues<AdminTvChannelState>())
            foreach (var sort in Enum.GetValues<AdminTvChannelSort>())
            {
                var choice = new AdminTvChannelChoice
                {
                    Search = "city news", State = state, Origin = AdminTvChannelOrigin.Source("src 1"), Group = "US | News", Collection = AdminTvChannelCollection.One("3"),
                };
                Assert.True(AdminRouteCatalog.TryResolve(choice.ToRoute(route, sort).Href, out var resolved));
                Assert.Equal((choice, sort), AdminTvChannelChoice.FromRoute(resolved.Request));
            }
        foreach (var origin in new[] { AdminTvChannelOrigin.All, AdminTvChannelOrigin.Virtual, AdminTvChannelOrigin.Live })
            foreach (var collection in new[] { AdminTvChannelCollection.All, AdminTvChannelCollection.None })
            {
                var choice = new AdminTvChannelChoice { Origin = origin, Collection = collection };
                Assert.Equal((choice, AdminTvChannelSort.Number), AdminTvChannelChoice.FromRoute(choice.ToRoute(route, AdminTvChannelSort.Number)));
            }
        Assert.Equal(new AdminTvChannelChoice(), AdminTvChannelChoice.FromRoute(new AdminRouteRequest(AdminRoute.TvChannels, new Dictionary<string, string> { ["show"] = "??" })).Choice);
    }
}
