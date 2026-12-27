using System.Globalization;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services.Admin;
using Server = SiloPlayer.Tests.AdminTvCollectionServer;

namespace SiloPlayer.Tests;

public sealed class AdminTvCollectionPreviewTests
{
    private static string Shown(AdminTvCollectionBench bench) => string.Join(' ', bench.Page.Preview.Channels!.Select(channel => channel.Id));

    [Fact]
    public void SavedContentsAreReadFromTheCollectionInItsOrder() => AdminTvCollectionBench.Run(Server.WithOwn(20), async bench =>
    {
        bench.Server.The.Order = "name";
        await bench.OpenAsync();
        var read = Assert.Single(bench.Server.Of(Server.Channels), asked => asked.One("collection_id") == "3");
        Assert.Equal(("true", "true", "name", "50"), (read.One("available"), read.One("listed"), read.One("sort"), read.One("limit")));
        Assert.Equal("c1 c2 c3 c4 c5 c6 c7 c8 c9 c10 c11 c12", Shown(bench));
        Assert.Equal("20 channels \u00B7 as viewers see it, in this order", bench.Page.PreviewFacts);
    });

    [Fact]
    public void ManualOrderShowsItsOwnFirstThenTheGroupsByNumber() => AdminTvCollectionBench.Run(Server.WithGroup(), async bench =>
    {
        bench.Server.The.Channels = ["9", "7"];
        await bench.OpenAsync();
        Assert.Equal("9 7 1 2", Shown(bench));
        bench.Page.MoveChannel(0, 1);
        await bench.SettleAsync();
        Assert.Equal("7 9 1 2", Shown(bench));
        Assert.Equal("With your unsaved changes", bench.Page.PreviewFacts);
        // Sorted by number, a group's channels go between.
        bench.Page.SetOrder("number");
        await bench.SettleAsync();
        Assert.Equal("1 2 7 9", Shown(bench));
    });

    [Fact]
    public void ADisabledOrUnlistedChannelIsNotShown() => AdminTvCollectionBench.Run(Server.WithOwn(0), async bench =>
    {
        bench.Server.Lineup.AddRange([new("a", "On", "3"), new("b", "Off", "1", Enabled: false), new("c", "Gone", "2", "src-1", Listed: false)]);
        bench.Server.The.Channels = ["b", "c", "a"];
        await bench.OpenAsync();
        Assert.Equal("a", Shown(bench));
    });

    [Fact]
    public void AGroupWhoseFirstChannelsAreLeftOutIsReadOnPastThem() => AdminTvCollectionBench.Run(Server.WithOwn(0), async bench =>
    {
        for (var i = 0; i < 70; i++) bench.Server.Lineup.Add(new($"g{i}", $"Channel {i}", (i + 1).ToString(CultureInfo.InvariantCulture), "src-1", "News"));
        bench.Server.The.Groups = [("src-1", "News", "following")];
        bench.Server.The.LeftOut = [.. Enumerable.Range(0, 60).Select(i => $"g{i}")];
        await bench.OpenAsync();
        Assert.Equal(60, bench.Page.Contents.LeftOut.Count);
        bench.Page.PutBack(bench.Page.LeftOut.Rows[0]);
        await bench.SettleAsync();
        Assert.Equal("g0 g60 g61 g62 g63 g64 g65 g66 g67 g68 g69", Shown(bench));
        var reads = bench.Server.Of(Server.Channels).Where(asked => asked.One("source_group") == "News").ToArray();
        Assert.Equal(["50", "200"], reads.Select(asked => asked.One("limit")));
        Assert.Equal((59L, 11L), (bench.Page.Groups[0].Group.LeftOutCount, bench.Page.Groups[0].Group.ChannelCount));
    });

    [Fact]
    public void TheChannelsStayUntilTheNextAnswerAndAnUndoneEditAsksForNothing() => AdminTvCollectionBench.Run(Server.WithOwn(3), async bench =>
    {
        await bench.OpenAsync();
        var gate = new TaskCompletionSource();
        bench.Server.Hold = asked => asked.Op == Server.Channels ? gate.Task : null;
        bench.Page.MoveChannel(0, 1);
        Assert.True(bench.Page.Preview.IsReading);
        Assert.Equal("c1 c2 c3", Shown(bench));
        var before = bench.Server.Asked.Count;
        bench.Page.MoveChannel(1, 0);
        Assert.False(bench.Page.Preview.IsReading);
        Assert.False(bench.Page.IsDirty);
        gate.SetResult();
        await AdminTvPage.RestAsync();
        Assert.Equal("c1 c2 c3", Shown(bench));
        Assert.InRange(bench.Server.Asked.Count, before, before + 1);
    });

    [Fact]
    public void APreviewThatFailsIsReadAgainOnRetry() => AdminTvCollectionBench.Run(Server.WithOwn(3), async bench =>
    {
        bench.Server.The.Order = "number";
        bench.Server.Intercept = asked => asked.One("collection_id") == "3" && asked.Op == Server.Channels ? AdminTvServer.Problem(500, "internal_error", "No.") : null;
        await bench.OpenAsync();
        Assert.True(bench.Page.Preview.Failed);
        Assert.Null(bench.Page.Preview.Channels);
        bench.Server.Intercept = _ => null;
        await bench.Page.Preview.RetryAsync();
        Assert.False(bench.Page.Preview.Failed);
        Assert.Equal("c1 c2 c3", Shown(bench));
    });

    [Fact]
    public void ALongListIsReadOnlyAsFarAsItFillsThePreview() => AdminTvCollectionBench.Run(Server.WithOwn(900), async bench =>
    {
        await bench.OpenAsync();
        int Own() => bench.Server.Of(Server.Channels).Count(asked => asked.One("ids") != null && asked.One("listed") != null);
        Assert.Equal(1, Own());
        // By name any of them can be among the first, so all are read, 200 at a time.
        bench.Page.SetOrder("name");
        bench.Page.RemoveChannel("c1");
        await bench.SettleAsync();
        Assert.Equal(6, Own());
        Assert.StartsWith("c2 c3", Shown(bench));
    });

    [Fact]
    public void ManualPreviewReadsPastAThousandDisabledChannels() => AdminTvCollectionBench.Run(Server.WithOwn(1002), async bench =>
    {
        for (var i = 0; i < 1000; i++) bench.Server.Lineup[i] = bench.Server.Lineup[i] with { Enabled = false };
        await bench.OpenAsync();
        Assert.Equal("c1001 c1002", Shown(bench));
        bench.Page.RemoveChannel("c1001");
        await bench.SettleAsync();
        Assert.Equal("c1002", Shown(bench));
        bench.Page.RemoveChannel("c1002");
        await bench.SettleAsync();
        Assert.Equal("", Shown(bench));
    });

    [Fact]
    public void AThirteenthGroupCanSupplyTheFirstChannel() => AdminTvCollectionBench.Run(Server.WithOwn(0), async bench =>
    {
        bench.Server.The.Order = "number";
        for (var i = 1; i <= 13; i++) bench.Server.Lineup.Add(new($"c{i}", $"Channel {i}", (14 - i).ToString(CultureInfo.InvariantCulture), "src-1", $"Group {i}"));
        await bench.OpenAsync();
        bench.Page.Edit(now => now.WithGroups(Enumerable.Range(1, 12).Select(i => new AdminTvCollectionGroup { SourceId = "src-1", Group = $"Group {i}", ChannelCount = 1 })));
        await bench.SettleAsync();
        Assert.StartsWith("c12 ", Shown(bench));
        bench.Page.Edit(now => now.WithGroups([new() { SourceId = "src-1", Group = "Group 13", ChannelCount = 1 }]));
        await bench.SettleAsync();
        Assert.StartsWith("c13 c12 ", Shown(bench));
    });

    [Fact]
    public void ACyclicGroupCursorFailsAndCanBeRetried() => AdminTvCollectionBench.Run(Server.WithGroup(), async bench =>
    {
        await bench.OpenAsync();
        var reads = 0;
        bench.Server.Intercept = asked => asked.One("source_group") != "News" ? null : AdminTvServer.Json(new()
        {
            ["items"] = new System.Text.Json.Nodes.JsonArray(), ["counts"] = new System.Text.Json.Nodes.JsonObject(),
            ["page"] = new System.Text.Json.Nodes.JsonObject { ["has_more"] = ++reads < 5, ["next_cursor"] = asked.One("cursor") == "A" ? "B" : "A" },
        });
        bench.Page.Groups[0].LeaveOut("1", true);
        await bench.SettleAsync();
        Assert.True(bench.Page.Preview.Failed);
        Assert.Equal(3, reads);
        bench.Server.Intercept = _ => null;
        await bench.Page.Preview.RetryAsync();
        Assert.Equal("2", Shown(bench));
    });

    [Fact]
    public void NumbersAreOrderedAsNumbersAndNoneIsLast()
    {
        static AdminTvListChannel Channel(string name, string? number) => new() { Id = name, Name = name, Number = number };
        var ordered = AdminTvCollectionPreview.Order([Channel("d", null), Channel("c", "10"), Channel("b", "9")], [Channel("a", "2.1"), Channel("e", "")], [], "number");
        Assert.Equal(["a", "b", "c", "d", "e"], ordered.Select(channel => channel.Name));
    }
}
