using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Tests;

public sealed class AdminTvCollectionContentsTests
{
    private static readonly AdminTvCollectionGroup News = new() { SourceId = "src-1", Group = "News", ChannelCount = 2 };
    private static readonly AdminTvCollectionGroup Sports = new() { SourceId = "src-1", Group = "Sports", ChannelCount = 4 };
    private static AdminTvCollectionContents With(string own, string leftOut, params AdminTvCollectionGroup[] groups) => new(own.Select(id => id.ToString()).ToArray(), groups, leftOut.Select(id => id.ToString()).ToArray());
    private static string Own(AdminTvCollectionContents contents) => string.Concat(contents.ChannelIds);

    [Fact]
    public void AddedChannelsJoinAtTheEndOnceAndAreNoLongerLeftOut()
    {
        var now = With("ab", "cd", News).WithOwn(["b", "c", "e", "e"]);
        Assert.Equal("abce", Own(now));
        Assert.Equal(["d"], now.LeftOut);
    }

    [Fact]
    public void AGroupKeptAlreadyIsNotAddedTwice()
    {
        var now = With("", "", News).WithGroups([News with { ChannelCount = 9 }, Sports, Sports]);
        Assert.Equal([News, Sports], now.Groups);
    }

    [Fact]
    public void EndingASyncKeepsTodaysChannelsButTheOnesLeftOut()
    {
        var now = With("9", "13", News, Sports).WithoutGroup(News.Key, ["1", "2"], keep: true);
        Assert.Equal("92", Own(now));
        Assert.Equal([Sports], now.Groups);
        // "3" is left out of the other group and stays so.
        Assert.Equal(["3"], now.LeftOut);
    }

    [Fact]
    public void WithNoGroupLeftNothingIsLeftOut()
    {
        var now = With("9", "13", News).WithoutGroup(News.Key, [], keep: false);
        Assert.Equal("9", Own(now));
        Assert.Empty(now.Groups);
        Assert.Empty(now.LeftOut);
    }

    [Fact]
    public void LeavingOutAndPuttingBackMoveTheCountsOfItsGroup()
    {
        var before = With("", "", News, Sports);
        var now = before.WithLeftOut("1", News.Key, true);
        Assert.Equal(["1"], now.LeftOut);
        Assert.Equal([1, 4], now.Groups.Select(group => group.ChannelCount));
        Assert.Equal([1, 0], now.Groups.Select(group => group.LeftOutCount));
        Assert.Same(now, now.WithLeftOut("1", News.Key, true));
        var back = now.WithLeftOut("1", News.Key, false);
        Assert.Equal(before.Groups, back.Groups);
        Assert.True(before.SameAs(back));
        // One whose group is not known changes no count.
        Assert.Equal(before.Groups, before.WithLeftOut("1", null, true).Groups);
    }

    [Fact]
    public void WhatAGroupCountsIsNoEditButTheOrderIs()
    {
        Assert.True(With("ab", "xy", News).SameAs(With("ab", "yx", News with { ChannelCount = 7, State = "group_missing" })));
        Assert.False(With("ab", "").SameAs(With("ba", "")));
        Assert.False(With("ab", "", News).SameAs(With("ab", "", Sports)));
        Assert.False(With("ab", "x", News).SameAs(With("ab", "", News)));
    }

    [Fact]
    public void AChannelMovesToItsPlaceAndNowhereElse()
    {
        Assert.Equal("bcda", Own(With("abcd", "").WithMoved(0, 3)));
        Assert.Equal("dabc", Own(With("abcd", "").WithMoved(3, 0)));
        var same = With("abcd", "");
        Assert.Same(same, same.WithMoved(1, 4));
        Assert.Same(same, same.WithMoved(-1, 2));
        Assert.Equal("bd", Own(same.WithoutOwn(new HashSet<string> { "a", "c" })));
    }

    [Fact]
    public void OnlyChangedDetailsAreWritten()
    {
        var stored = new AdminTvCollectionRecord { Name = "Kids", DefaultVisible = true, ChannelOrder = "manual" };
        var form = AdminTvCollectionDetails.Of(stored);
        Assert.Equal("{}", form.PatchOf(stored).ToJsonString());
        Assert.False((form with { Name = " Kids " }).Differs(stored));
        Assert.Equal("""{"name":"Desk","default_visible":false,"channel_order":"name"}""", new AdminTvCollectionDetails(" Desk ", false, "name").PatchOf(stored).ToJsonString());
    }
}
