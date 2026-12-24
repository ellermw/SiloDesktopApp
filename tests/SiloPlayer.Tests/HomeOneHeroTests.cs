using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

/// <summary>A Home or library page has one hero banner (official silo-server #6379).</summary>
public sealed class HomeOneHeroTests
{
    private static SettingsSectionEntry Server(string id, bool featured = false, int position = 0, bool hidden = false) => new()
    { Id = id, Title = id, DefaultTitle = id, Position = position, SectionType = "recently_added", ItemLimit = 20, Featured = featured, Hidden = hidden };

    private static SettingsSectionEntry Own(string id, bool featured = false, int position = 0, bool hidden = false)
    {
        var row = Server(id, featured, position, hidden);
        row.IsCustom = true;
        return row;
    }

    private static List<SettingsSectionEntry> Draft(params SettingsSectionEntry[] rows) => rows.Select(HomeSectionWritePolicy.Snapshot).ToList();

    private static bool? Featured(IEnumerable<SectionOverride> body, string id)
        => body.Single(row => (row.SectionId ?? row.Id) == id).Featured;

    [Fact]
    public void PickingAHeroMakesTheOneBeforeItARegularRowInTheSameSave()
    {
        var baseline = new[] { Server("a", featured: true), Server("b", position: 1), Server("c", position: 2) };
        var draft = Draft(baseline);
        draft[1].Featured = true;

        var lost = HomeSectionWritePolicy.TakeHero(draft, draft[1]);
        var listed = HomeSectionWritePolicy.ListedIds(baseline, draft, lost.Append("b"));
        var body = HomeSectionWritePolicy.Build(draft, [], [], [], baseline: baseline, listed: listed.ToHashSet());

        Assert.Equal(["a"], lost);
        Assert.Equal(["a", "b", "c"], listed);
        Assert.False(Featured(body, "a"));
        Assert.True(Featured(body, "b"));
        Assert.DoesNotContain(body, row => row.SectionId == "c");
    }

    [Fact]
    public void ARegularRowTakesNothingFromTheOthers()
    {
        var draft = Draft(Server("a", featured: true), Server("b", position: 1));

        Assert.Empty(HomeSectionWritePolicy.TakeHero(draft, draft[1]));
        Assert.True(draft[0].Featured);
    }

    // Home never shows a row of collections as the banner, so flagging one must not leave the page without a hero.
    [Fact]
    public void ARowOfCollectionsTakesTheHeroFromNobody()
    {
        var baseline = new[] { Server("a", featured: true), Own("shelf", position: 1) };
        baseline[1].SectionType = HomeRowCollections.SectionType;
        var draft = Draft(baseline);
        draft[1].Featured = true;

        var lost = HomeSectionWritePolicy.TakeHero(draft, draft[1]);
        var body = HomeSectionWritePolicy.Build(draft, [new() { Id = "ov-a", SectionId = "a", Featured = true }], [], [], baseline: baseline);

        Assert.Empty(lost);
        Assert.True(draft[0].Featured);
        Assert.True(Featured(body, "a"));
    }

    [Fact]
    public void AHeroTakesEveryOtherHeroAnOlderServerLeftAndKeepsItsOwn()
    {
        var draft = Draft(Server("a", featured: true), Own("own", featured: true, position: 1), Server("c", featured: true, position: 2));

        Assert.Equal(["a", "c"], HomeSectionWritePolicy.TakeHero(draft, draft[1]));
        Assert.Equal([false, true, false], draft.Select(row => row.Featured));
    }

    [Fact]
    public void ASavedHeroPinTheServerResolvedAwayIsStoredAsARegularRow()
    {
        // Both rows were pinned as the hero; the server shows only b.
        var baseline = new[] { Server("a"), Server("b", featured: true, position: 1), Server("c", position: 2) };
        var saved = new RawSectionOverride[]
        {
            new() { Id = "ov-b", SectionId = "b", Featured = true },
            new() { Id = "ov-c", SectionId = "c", Featured = true },
        };
        var draft = Draft(baseline);
        draft[0].Hidden = true;

        var body = HomeSectionWritePolicy.Build(draft, saved, [], [], baseline: baseline);

        Assert.True(Featured(body, "b"));
        Assert.False(Featured(body, "c"));
    }

    [Theory]
    // Hidden when the page was read, shown by this save: the choice it saved stays.
    [InlineData(true, false)]
    // Shown when the page was read, hidden by this save.
    [InlineData(false, true)]
    public void AHiddenHeroKeepsItsSavedChoice(bool hiddenBefore, bool hiddenNow)
    {
        var baseline = new[] { Server("c", hidden: hiddenBefore) };
        var saved = new RawSectionOverride[] { new() { Id = "ov-c", SectionId = "c", Hidden = hiddenBefore, Featured = true } };
        var draft = Draft(baseline);
        draft[0].Hidden = hiddenNow;

        Assert.True(Featured(HomeSectionWritePolicy.Build(draft, saved, [], [], baseline: baseline), "c"));
    }

    [Fact]
    public void AHiddenAddedHeroKeepsItsSavedChoiceWhenShownAgain()
    {
        var baseline = new[] { Own("mine", hidden: true) };
        var saved = new RawSectionOverride[] { new() { Id = "mine", IsUserAdded = true, SectionType = "recently_added", Title = "mine", Hidden = true, Featured = true } };
        var draft = Draft(baseline);
        draft[0].Hidden = false;

        Assert.True(Featured(HomeSectionWritePolicy.Build(draft, saved, [], [], baseline: baseline), "mine"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ShowingAHiddenHeroKeepsItsChoiceThroughAQueuedToggle(bool custom)
    {
        var baseline = new[] { custom ? Own("c", hidden: true) : Server("c", hidden: true), Server("other", position: 1) };
        var hiddenAtRead = baseline.Where(row => row.Hidden).Select(row => row.Id).ToHashSet();
        var saved = new RawSectionOverride { Id = custom ? "c" : "ov-c", SectionId = custom ? "" : "c", IsUserAdded = custom, Hidden = true, Featured = true };
        var first = Draft(baseline);
        first[0].Hidden = false;
        var write = Assert.Single(HomeSectionWritePolicy.Build(first, [saved], [], [], baseline: baseline, hiddenAtRead: hiddenAtRead));
        Assert.True(write.Featured);

        var queued = Draft(first.ToArray());
        queued[1].Hidden = true;
        var stored = new RawSectionOverride { Id = write.Id!, SectionId = write.SectionId ?? "", IsUserAdded = custom, Hidden = write.Hidden ?? false, Featured = write.Featured };
        var body = HomeSectionWritePolicy.Build(queued, [stored], [], [], baseline: first, hiddenAtRead: hiddenAtRead);
        Assert.True(Featured(body, "c"));
        Assert.True(body.Single(row => row.SectionId == "other").Hidden);
    }

    [Fact]
    public void AnAddedRowThatLostTheHeroStoresThat()
    {
        var baseline = new[] { Own("mine", featured: true), Server("b", position: 1) };
        var draft = Draft(baseline);
        draft[1].Featured = true;
        HomeSectionWritePolicy.TakeHero(draft, draft[1]);

        var body = HomeSectionWritePolicy.Build(draft, [], [], [], baseline: baseline);

        Assert.False(Featured(body, "mine"));
        Assert.True(Featured(body, "b"));
    }

    [Fact]
    public void ARowWithoutASavedChoiceStillFollowsTheServer()
    {
        var baseline = new[] { Server("a", featured: true), Server("b", position: 1) };
        var draft = Draft(baseline);
        draft[1].Hidden = true;

        var only = Assert.Single(HomeSectionWritePolicy.Build(draft, [], [], [], baseline: baseline));

        Assert.Equal("b", only.SectionId);
        Assert.Null(only.Featured);
    }
}
