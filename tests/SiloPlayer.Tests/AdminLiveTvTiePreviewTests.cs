using System.Text.Json;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Tests;

public sealed class AdminLiveTvTiePreviewTests
{
    private static readonly IReadOnlyList<AdminLiveTvSource> Sources = [new() { Id = "src-1", Name = "Antenna" }];

    private static AdminLiveTvStreams Streams(string tied = "\"in-1\",\"in-2\"", string kidsName = "Kids") =>
        JsonSerializer.Deserialize<AdminLiveTvStreams>($$"""
        {"ingests":[{"id":"in-1","started_at":"2026-12-10T19:00:00Z"},{"id":"in-2","started_at":"2026-12-10T20:30:00Z"}],
         "viewers":[{"ingest_id":"in-1","channel_name":"Movies"},{"ingest_id":"in-1","channel_name":"Movies"},{"ingest_id":"in-2","channel_name":"{{kidsName}}"}],
         "first_to_stop":[{"source_id":"src-1","tied_ingest_ids":[{{tied}}],"fewest_viewers_ingest_id":"in-2","oldest_ingest_id":"in-1"}]}
        """, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower })!;

    [Fact]
    public void TheServerSaysWhichOfTheTiedChannelsWouldStop()
    {
        var tie = AdminLiveTvTiePreview.TiedNow(Streams(), Sources)!;
        Assert.Equal("Antenna", tie.Source);
        Assert.Equal(["Movies", "Kids"], tie.Channels.Select(channel => channel.Name));
        Assert.Equal([2, 1], tie.Channels.Select(channel => channel.Viewers));
        Assert.Equal("in-2", tie.StopsId(AdminLiveTvSettings.FewestViewers));
        Assert.Equal("Kids stops because it has the fewest viewers.", AdminLiveTvTiePreview.Why(tie, AdminLiveTvSettings.FewestViewers));
        Assert.Equal("Movies stops because it started first. This interrupts 2 viewers.", AdminLiveTvTiePreview.Why(tie, AdminLiveTvSettings.Oldest));
    }

    [Fact]
    public void NothingIsShownAsTiedUnlessEveryChannelOfTheTieIsNamed()
    {
        Assert.Null(AdminLiveTvTiePreview.TiedNow(Streams("\"in-1\""), Sources));
        Assert.Null(AdminLiveTvTiePreview.TiedNow(Streams("\"in-1\",\"in-9\""), Sources));
        Assert.Null(AdminLiveTvTiePreview.TiedNow(Streams(kidsName: ""), Sources));
        Assert.Null(AdminLiveTvTiePreview.TiedNow(Streams(), []));
        Assert.Null(AdminLiveTvTiePreview.TiedNow(null, Sources));
    }

    [Fact]
    public void TheExampleStopsTheQuieterOrTheEarlierChannel()
    {
        var example = AdminLiveTvTiePreview.Example(TimeZoneInfo.Utc);
        Assert.Null(example.Source);
        Assert.Equal(["Channel A", "Channel B"], example.Channels.Select(channel => channel.Name));
        Assert.Equal([3, 1], example.Channels.Select(channel => channel.Viewers));
        Assert.Equal((19, 0), (example.Channels[0].StartedAt.Hour, example.Channels[0].StartedAt.Minute));
        Assert.Equal((20, 30), (example.Channels[1].StartedAt.Hour, example.Channels[1].StartedAt.Minute));
        Assert.Equal("Channel B stops because it has the fewest viewers.", AdminLiveTvTiePreview.Why(example, AdminLiveTvSettings.FewestViewers));
        Assert.Equal("Channel A stops because it started first. This interrupts 3 viewers.", AdminLiveTvTiePreview.Why(example, AdminLiveTvSettings.Oldest));
    }

    [Fact]
    public void ChannelsWithEquallyManyViewersSayThatTheFirstStartedStops()
    {
        var tie = new AdminLiveTvTie("Antenna", [new("a", "One", 1, default), new("b", "Two", 1, default)], "a", "a");
        Assert.Equal("One stops because it started first. The number of viewers is the same.",
            AdminLiveTvTiePreview.Why(tie, AdminLiveTvSettings.FewestViewers));
        Assert.Equal("One stops because it started first. This interrupts 1 viewer.", AdminLiveTvTiePreview.Why(tie, AdminLiveTvSettings.Oldest));
    }

    [Fact]
    public void CountsInTheQuestionReadAsSentences()
    {
        Assert.Equal("7 of 11 accounts will lose access to Live.",
            AdminLiveTvSettingsText.Counted("access.settings.lose", 7, ("total_text", "11"), ("label", "Live")));
        Assert.Equal("1 administrator keeps access automatically.", AdminLiveTvSettingsText.Counted("access.settings.keepAdmins", 1));
        Assert.Equal("Automatic", AdminLiveTvSettingsText.BufferLabel(0));
        Assert.Equal("5 seconds extra", AdminLiveTvSettingsText.BufferLabel(5));
    }
}
