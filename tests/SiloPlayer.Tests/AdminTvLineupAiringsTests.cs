using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Tests;

/// <summary>What is on for a page of the Channels list (WebUI <c>useLineupPrograms.ts</c>).</summary>
public sealed class AdminTvLineupAiringsTests
{
    private static readonly DateTimeOffset Noon = new(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);
    private static readonly AdminTvListSettings On = new() { Enabled = true, LiveEnabled = true };
    private static readonly AdminTvChannelFilter Opening = new() { Available = true };

    private static AdminTvListChannel Live(string id, string? number, bool enabled = true, bool present = true, bool source = true) => new()
    {
        Id = id, Number = number, Enabled = enabled, Live = new() { Present = present, Source = new() { Id = "s", Enabled = source } },
    };

    private static AdminTvOnNow Answer(bool more, params AdminTvOnNowItem[] items) => new() { ServerTime = Noon.AddMinutes(15), Items = items, Page = new() { HasMore = more } };
    private static AdminTvOnNowItem Item(string id, string title, int from = 0, int to = 60, AdminTvOnNowSummary? summary = null, int? year = null) => new()
    {
        Channel = new() { Id = id }, Now = new() { Program = new() { Title = title, StartAt = Noon.AddMinutes(from), EndAt = Noon.AddMinutes(to), Year = year }, Summary = summary },
    };

    [Fact]
    public void ThereIsOneReadForThePageOfTheChannelsItCanShow()
    {
        AdminTvListChannel[] rows = [Live("a", "1", enabled: false), Live("b", "2", present: false), Live("c", "3", source: false), Live("d", "5.1"), Live("e", "6")];
        Assert.Equal(new(null, null, "5.1"), AdminTvAiringQuery.For(rows, On, Opening, AdminTvChannelSort.Number));
        // Not in the lineup's order: the window starts at its beginning.
        Assert.Equal(new(null, null, null), AdminTvAiringQuery.For(rows, On, Opening, AdminTvChannelSort.Name));
        Assert.Equal(new(null, null, null), AdminTvAiringQuery.For([Live("x", "A-1")], On, Opening, AdminTvChannelSort.Number));
        Assert.Equal(new("3", null, null), AdminTvAiringQuery.For(rows, On, new() { CollectionId = "3", Q = "news" }, AdminTvChannelSort.Number));
        Assert.Equal(new(null, "news", null), AdminTvAiringQuery.For(rows, On, new() { Q = "news" }, AdminTvChannelSort.Number));
        // A viewer's search takes eight terms.
        Assert.Equal("5.1", AdminTvAiringQuery.For(rows, On, new() { Q = "1 2 3 4 5 6 7 8 9" }, AdminTvChannelSort.Number)!.FromNumber);

        Assert.Null(AdminTvAiringQuery.For(rows, null, Opening, AdminTvChannelSort.Number));
        Assert.Null(AdminTvAiringQuery.For(rows, new() { LiveEnabled = true }, Opening, AdminTvChannelSort.Number));
        // With live channels off, only virtual ones can be on.
        Assert.Null(AdminTvAiringQuery.For(rows, new() { Enabled = true }, Opening, AdminTvChannelSort.Number));
        Assert.NotNull(AdminTvAiringQuery.For([new() { Id = "v", Number = "9", Enabled = true }], new() { Enabled = true }, Opening, AdminTvChannelSort.Number));
    }

    [Fact]
    public void NothingIsOnIsSaidOnlyWhereTheWindowHoldsThePage()
    {
        var fromNumber = new AdminTvAiringQuery(null, null, "1");
        var more = AdminTvLineupAirings.From(Answer(true, Item("a", "Morning Show")));
        Assert.Equal((true, new AdminTvAiring("Morning Show", 0.25)), more.Of("a", fromNumber, Opening));
        // In the lineup's order from the page's first channel, the window surely holds it.
        Assert.Equal((true, null), more.Of("b", fromNumber, Opening));
        // Filtered another way it may not, unless there is no more of it.
        Assert.Equal((false, null), more.Of("b", fromNumber, new() { Enabled = false }));
        Assert.Equal((false, null), more.Of("b", new(null, null, null), Opening));
        var all = AdminTvLineupAirings.From(Answer(false));
        Assert.Equal((true, null), all.Of("b", new("3", null, null), new() { CollectionId = "3" }));
        // A viewer's search does not find all that the administrator's does.
        Assert.Equal((false, null), all.Of("b", new(null, "x", null), new() { Q = "x" }));
    }

    [Fact]
    public void AProgramIsKnownByItsSeriesAndItsYear()
    {
        string? Title(AdminTvOnNowItem item) => AdminTvLineupAirings.From(Answer(false, item)).Of("a", new(null, null, null), Opening).Airing?.Title;
        Assert.Equal("The Glass Horizon (2024)", Title(Item("a", "horizon", summary: new() { Title = "The Glass Horizon", Year = 2024 })));
        Assert.Equal("Low Tide", Title(Item("a", "Pilot", summary: new() { SeriesTitle = "Low Tide", Title = "Pilot" })));
        Assert.Equal("Metropolis (1927)", Title(Item("a", "Metropolis (1927)", year: 1927)));
        // One that has ended, or not begun, is not on.
        Assert.Null(Title(Item("a", "Over", 0, 10)));
        Assert.Null(Title(Item("a", "Later", 20, 60)));
    }
}
