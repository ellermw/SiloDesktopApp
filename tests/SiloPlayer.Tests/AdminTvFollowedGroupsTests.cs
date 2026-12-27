using System.Text.Json.Nodes;
using SiloPlayer.Core.Services.Admin;
using static SiloPlayer.Tests.AdminTvSourcesPump;

namespace SiloPlayer.Tests;

public sealed class AdminTvFollowedGroupsTests
{
    private const string Groups = "GET /sources/s1/groups";
    private const string Lookup = "POST /sources/s1/groups/lookup";
    private static JsonObject Group(string name, int channels, int enabled) => AdminTvSourcesServer.Group(name, channels, enabled);

    private static AdminTvSourcesBench Bench(string[]? followed, params JsonObject[] groups)
    {
        var bench = new AdminTvSourcesBench();
        var names = new JsonArray();
        foreach (var name in followed ?? []) names.Add((JsonNode?)JsonValue.Create(name));
        bench.Server.Sources = [AdminTvSourcesServer.Source("s1", ("new_channels", followed == null ? "off" : "groups"), ("followed_groups", names))];
        bench.Server.On(Groups, _ => AdminTvSourcesServer.Items(groups));
        bench.Server.On(Lookup, call =>
        {
            var found = new JsonArray();
            foreach (var name in call.Body!["groups"]!.AsArray())
                if (groups.FirstOrDefault(group => group["name"]!.GetValue<string>() == name!.GetValue<string>()) is { } group) found.Add((JsonNode)group.DeepClone());
            return AdminTvSourcesServer.Json(new() { ["groups"] = found });
        });
        return bench;
    }

    private static async Task<(AdminTvSourceEditor Page, AdminTvFollowedGroups Groups)> OpenAsync(AdminTvSourcesBench bench)
    {
        var page = await bench.OpenSourceAsync();
        page.SetNewChannels("groups");
        await UntilAsync(() => page.Groups is { IsWaiting: false }, "the groups");
        return (page, page.Groups!);
    }

    [Fact]
    public void FollowingAGroupSaysWhatSavingEnables() => Run(async () =>
    {
        using var bench = Bench(null, Group("", 2, 0), Group("News", 4, 1), Group("Sports", 1200, 0));
        var (page, groups) = await OpenAsync(bench);
        Assert.Equal(new AdminTvFollowedGroupRow("", "Ungrouped channels", false, true, "2 channels, 0 enabled"), groups.Rows[0]);
        Assert.Equal(new AdminTvFollowedGroupRow("News", "News", false, true, "4 channels, 1 enabled"), groups.Rows[1]);
        Assert.False(groups.OffersViews);
        Assert.False(groups.OffersSearch);
        Assert.False(groups.HasPager);
        Assert.Empty(bench.Server.Calls(Lookup));
        groups.Toggle("News", true);
        groups.Toggle("", true);
        Assert.True(groups.HasPreview);
        await UntilAsync(() => groups.TurnsOnText != null, "the count");
        Assert.Equal("Saving will enable 5 channels.", groups.TurnsOnText);
        Assert.Equal("""{"groups":["","News"]}""", bench.Server.Calls(Lookup)[^1].Body!.ToJsonString());
        Assert.Equal(["", "News"], page.Draft!.FollowedGroups);
        // Read again while it is shown: a refresh may bring more.
        var asked = bench.Server.Calls(Lookup).Count;
        await bench.AdvanceUntilAsync(TimeSpan.FromSeconds(11), () => bench.Server.Calls(Lookup).Count > asked, "the count again");
        groups.Toggle("News", false);
        groups.Toggle("", false);
        Assert.Null(groups.TurnsOnText);
        Assert.False(groups.HasPreview);
        page.SetNewChannels("off");
        Assert.Null(page.Groups);
        Assert.False(page.IsDirty);
    });

    [Fact]
    public void AFollowedGroupThatIsNotListedStaysInReachUntilItIsUnfollowed() => Run(async () =>
    {
        var names = new[] { "Kids", "Films", "Music", "Weather", "Local", "Radio", "Travel", "News" };
        using var bench = Bench(["Events", "News"], [.. names.Select(name => Group(name, 2, 0))]);
        var (_, groups) = await OpenAsync(bench);
        Assert.True(groups.OffersSearch);
        Assert.Equal(9, groups.Rows.Count);
        Assert.Equal(new AdminTvFollowedGroupRow("Events", "Events", true, true, "Unlisted"), groups.Rows[0]);
        // All of them are here, so they are searched here.
        groups.SetTyped("EVE");
        Assert.Equal(["Events"], groups.Rows.Select(row => row.Name));
        groups.Toggle("Events", false);
        Assert.Empty(groups.Rows);
        Assert.Equal("No matching groups.", groups.EmptyText);
        Assert.Equal("EVE", groups.Typed);
        groups.SetTyped("");
        Assert.Equal(8, groups.Rows.Count);
        Assert.Single(bench.Server.Calls(Groups));
        Assert.Empty(bench.Server.Calls(Lookup));
    });

    [Fact]
    public void AGroupWhoseChannelsAreAllGoneIsNotListedNow() => Run(async () =>
    {
        var events = Group("Events", 3, 3);
        events["present_count"] = 0;
        using var bench = Bench(["Events"], events);
        var (_, groups) = await OpenAsync(bench);
        Assert.Equal("Unlisted", Assert.Single(groups.Rows).Facts);
    });

    [Fact]
    public void ManyGroupsAreSearchedAndPagedByTheServer() => Run(async () =>
    {
        using var bench = Bench(["News", "Old"], Group("News", 4, 1), Group("Sports", 3, 0));
        bench.Server.On(Groups, call => call.Query.Contains("cursor=more", StringComparison.Ordinal) ? AdminTvSourcesServer.Items([Group("Sports", 3, 0)])
            : call.Query.Contains("q=spo", StringComparison.Ordinal) ? AdminTvSourcesServer.Items([Group("Sports", 3, 0)]) : AdminTvSourcesServer.Items([Group("News", 4, 1)], "more"));
        var (_, groups) = await OpenAsync(bench);
        Assert.True(groups.OffersViews);
        Assert.Equal((true, 1, null, false, true), (groups.HasPager, groups.PageNumber, groups.PageCount, groups.CanGoBack, groups.CanGoNext));
        // A followed group that is on no page yet is not put among them.
        Assert.Equal(["News"], groups.Rows.Select(row => row.Name));
        groups.NextPage();
        // The page before stays until the next is in.
        Assert.True(groups.IsWaiting);
        Assert.Equal(["News"], groups.Rows.Select(row => row.Name));
        await UntilAsync(() => !groups.IsWaiting, "the next page");
        Assert.Equal(["Sports"], groups.Rows.Select(row => row.Name));
        Assert.Equal((2, true, false), (groups.PageNumber, groups.CanGoBack, groups.CanGoNext));
        groups.PreviousPage();
        // It was read a moment ago.
        Assert.False(groups.IsWaiting);
        Assert.Equal(2, bench.Server.Calls(Groups).Count);

        groups.SetTyped("sp");
        groups.SetTyped("spo");
        Assert.True(groups.IsWaiting);
        await bench.AdvanceUntilAsync(TimeSpan.FromMilliseconds(251), () => !groups.IsWaiting, "what was found");
        Assert.Equal(["Sports"], groups.Rows.Select(row => row.Name));
        Assert.Equal("limit=50&q=spo", bench.Server.Calls(Groups)[^1].Query);

        // The followed ones are a view of their own, those that are not listed too.
        groups.ShowFollowed(true);
        Assert.Equal("", groups.Typed);
        await UntilAsync(() => !groups.IsWaiting, "the followed groups");
        Assert.Equal([("News", "4 channels, 1 enabled"), ("Old", "Unlisted")], groups.Rows.Select(row => (row.Name, row.Facts)));
        Assert.False(groups.HasPager);
        groups.Toggle("Old", false);
        await UntilAsync(() => !groups.IsWaiting, "what is left");
        Assert.Equal(["News"], groups.Rows.Select(row => row.Name));
    });

    [Fact]
    public void ASourceFollowsAtMostFiveHundredGroups() => Run(async () =>
    {
        string[] names = [.. Enumerable.Range(0, 501).Select(at => "G" + at.ToString("000", System.Globalization.CultureInfo.InvariantCulture))];
        using var bench = Bench(names[..500], Group("G000", 1, 1), Group("G500", 1, 0));
        var (_, groups) = await OpenAsync(bench);
        Assert.Equal("You can follow up to 500 groups. Unfollow one to add another.", groups.LimitText);
        Assert.False(groups.Rows.Single(row => row.Name == "G500").CanToggle);
        groups.Toggle("G500", true);
        Assert.False(groups.Rows.Single(row => row.Name == "G500").IsFollowed);
        groups.Toggle("G000", false);
        Assert.Null(groups.LimitText);
        Assert.True(groups.Rows.Single(row => row.Name == "G500").CanToggle);
        groups.ShowFollowed(true);
        Assert.Equal((10, true), (groups.PageCount, groups.HasPager));
        groups.NextPage();
        await UntilAsync(() => !groups.IsWaiting, "the second page of the followed");
        Assert.Equal(("G051", "Unlisted"), (groups.Rows[0].Name, groups.Rows[0].Facts));
    });

    [Fact]
    public void GroupsThatCouldNotBeReadAreReadAgain() => Run(async () =>
    {
        using var bench = Bench(["News"], Group("News", 4, 4));
        var works = bench.Server.Routes[Groups];
        bench.Server.On(Groups, _ => AdminTvSourcesServer.Problem(500, "internal", "No."));
        var (_, groups) = await OpenAsync(bench);
        Assert.True(groups.Failed);
        Assert.Null(groups.EmptyText);
        bench.Server.Routes[Groups] = works;
        await groups.RetryAsync();
        Assert.False(groups.Failed);
        Assert.Equal("4 channels, 4 enabled", Assert.Single(groups.Rows).Facts);
    });

    [Fact]
    public void ASearchStaysWithinWhatTheServerTakes()
    {
        Assert.Equal("news", AdminTvFollowedGroups.Bounded("news"));
        Assert.Equal(200, AdminTvFollowedGroups.Bounded(new string('a', 250)).Length);
        // A character is not split: each of these is four bytes, in two parts.
        Assert.Equal(100, AdminTvFollowedGroups.Bounded(string.Concat(Enumerable.Repeat("\U0001F4FA", 60))).Length);
    }
}
