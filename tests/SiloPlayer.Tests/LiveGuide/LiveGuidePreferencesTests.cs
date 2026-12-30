using System.Text.Json;
using SiloPlayer.Core.Models;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Tv;

namespace SiloPlayer.Tests.LiveGuide;

public sealed class LiveGuidePreferencesTests
{
    private const string Server = "https://silo.invalid";

    private static LiveGuideChoices Get(AppSettings settings, string? profile = "a", string server = Server) => LiveGuidePreferences.Get(settings, server, profile);
    private static bool Set(AppSettings settings, LiveGuideChoices choices, string? profile = "a", string server = Server)
        => LiveGuidePreferences.Set(settings, server, profile, choices);

    [Fact]
    public void TheFirstVisitIsTheGuideWithThePanelOpenAndTheLayoutByTheLineupsSize()
    {
        var choices = Get(new());
        Assert.Equal(new LiveGuideChoices(), choices);
        Assert.Equal((LiveView.Guide, false, true, GuideColorBy.Type), (choices.View, choices.CompactRows, choices.DetailsPanel, choices.ColorBy));
        Assert.Null(choices.Layout);
        Assert.Equal(OnNowLayout.Cards, LiveGuidePreferences.DefaultLayout(40));
        Assert.Equal(OnNowLayout.Shelves, LiveGuidePreferences.DefaultLayout(41));
    }

    // Official #7108: both views are choices to remember now. A record from before, when On Now was not written down, opens on the guide.
    [Fact]
    public void OnNowIsRememberedOnceTheViewerPicksIt()
    {
        var settings = new AppSettings();
        Assert.True(Set(settings, new() { View = LiveView.OnNow }));
        var restarted = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(settings))!;
        Assert.Equal(LiveView.OnNow, Get(restarted).View);
        Assert.True(Set(restarted, new() { View = LiveView.Guide }));
        Assert.Equal(LiveView.Guide, Get(restarted).View);
        restarted.LiveGuideProfiles.Single().View = null;
        Assert.Equal(LiveView.Guide, Get(restarted).View);
    }

    [Fact]
    public void EachProfileOfEachServerKeepsItsOwnAcrossARestart()
    {
        var settings = new AppSettings();
        var chosen = new LiveGuideChoices { View = LiveView.Guide, Layout = OnNowLayout.List, CompactRows = true, DetailsPanel = false, Favorites = true, Group = "Harbor", ColorBy = GuideColorBy.None, ChannelCount = 1204, FavoriteCount = 0, GroupCount = 7 };
        Assert.True(Set(settings, chosen));
        Assert.False(Set(settings, chosen)); // nothing to save
        Assert.True(Set(settings, new() { CollectionId = "col-1", ColorBy = GuideColorBy.Channel }, "b"));

        var restarted = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(settings))!;
        Assert.Equal(chosen, Get(restarted));
        Assert.Equal(chosen, Get(restarted, server: Server + "/"));
        Assert.Equal("col-1", Get(restarted, "b").CollectionId);
        Assert.Equal(new LiveGuideChoices(), Get(restarted, server: "https://other.invalid"));
        // Back to every channel: nothing is brought back next time.
        Set(restarted, chosen with { Favorites = false, Group = null });
        Assert.True(LiveBrowse.Everything.Restore(Get(restarted)).ShowsAll);
    }

    [Fact]
    public void TwelveProfilesAreKeptAndTheOneThatChoseLongestAgoGoes()
    {
        var settings = new AppSettings();
        for (var n = 0; n < 12; n++) Set(settings, new() { CompactRows = true }, $"p{n}");
        Set(settings, new() { CompactRows = true, View = LiveView.OnNow }, "p0");
        Set(settings, new() { CompactRows = true }, "p12");
        Assert.Equal(12, settings.LiveGuideProfiles.Count);
        Assert.True(Get(settings, "p0").CompactRows);
        Assert.False(Get(settings, "p1").CompactRows);
        // A visitor with no profile keeps nothing.
        Assert.False(Set(settings, new() { CompactRows = true }, null));
        Assert.False(Get(settings, null).CompactRows);
        LiveGuidePreferences.Forget(settings, Server);
        Assert.Empty(settings.LiveGuideProfiles);
    }

    [Fact]
    public void WhatThisBuildCannotReadIsNoChoice()
    {
        var directory = Path.Combine(Path.GetTempPath(), "silo-live-prefs-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "settings.json"),
                """{"liveGuideProfiles":[null,{"key":null},{"key":"https://silo.invalid|a","view":"sideways","layout":"wall","colorBy":"rainbow","collection":"c","group":"  ","channels":-1}]}""");
            var settings = new SettingsService(directory).Load();
            Assert.Equal(new LiveGuideChoices { CollectionId = "c" }, Get(settings));
            File.WriteAllText(Path.Combine(directory, "settings.json"), """{"liveGuideProfiles":null}""");
            Assert.Equal(new LiveGuideChoices(), Get(new SettingsService(directory).Load()));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    // ---- where the page is ------------------------------------------------------------------------------------

    [Fact]
    public void APlaceIsTheWebsOwnAddressBothWays()
    {
        const string address = "q=war%20%26%20peace&show=favorites&group=News%20%C3%A9&type=movie&view=grid&channel=ch-1&at=2026-01-02T18%3A00%3A00.000Z";
        var place = LiveBrowse.Parse(address);
        Assert.Equal("war & peace", place.Search);
        Assert.True(place.Favorites);
        Assert.Equal("News \u00e9 movie Guide ch-1", $"{place.Group} {place.Kind} {place.View} {place.TargetChannelId}");
        Assert.Equal(TvTestClock.Start, place.TargetAt);
        Assert.Equal(address, place.ToString());
        Assert.Equal(place, LiveBrowse.Parse("?" + place));
        Assert.Equal("war machine", LiveBrowse.Parse("q=war+machine").Search);
        Assert.Equal("", LiveBrowse.Everything.ToString());
        Assert.Equal(LiveBrowse.Everything, LiveBrowse.Parse(null));
        // What no control could have made: a type nobody knows, half a target, a collection beside a group.
        Assert.Equal(new LiveBrowse { Group = "g" }, LiveBrowse.Parse("type=opera&channel=ch-1&group=g&collection=c&view=sideways"));
    }

    [Fact]
    public void ACollectionAndAGroupAreOnePickAndFavoritesCombineWithAGroupOnly()
    {
        var place = new LiveBrowse { Search = "news", Kind = "news" }.PickCollection("c");
        Assert.Equal("q=news&collection=c&type=news", place.ToString());
        Assert.Equal("q=news&group=g&type=news", place.PickGroup("g").ToString());
        Assert.Equal("q=news&show=favorites&type=news", place.PickFavorites().ToString());
        Assert.Equal("q=news&show=favorites&group=g&type=news", place.PickGroup("g").PickFavorites().ToString());
        Assert.Equal("q=news&collection=d&type=news", place.PickGroup("g").PickFavorites().PickCollection("d").ToString());
        Assert.Equal("q=news&group=g&type=news", place.PickGroup("g").PickFavorites().DropList().ToString());
        // "All channels" in the picker clears a collection too; without one it clears the group alone.
        Assert.Equal("q=news", place.DropPick().ToString());
        Assert.Equal("q=news&show=favorites&type=news", place.PickGroup("g").PickFavorites().DropPick().ToString());
        // "All" clears all four, and leaves the search.
        Assert.Equal("q=news", place.PickGroup("g").PickFavorites().All().ToString());
        Assert.False(place.ShowsAll);
        Assert.True(place.All().ShowsAll);
        Assert.Null(place.PickKind("opera").Kind);
        // A program found for later opens the guide there, out of the search and in what the page is narrowed to.
        Assert.Equal("collection=c&type=news&view=grid&channel=ch-9&at=2026-01-02T18%3A00%3A00.000Z", place.ShowInGuide("ch-9", TvTestClock.Start).ToString());
        Assert.Null(place.ShowInGuide("ch-9", TvTestClock.Start).PickKind("news").TargetChannelId);
    }

    [Fact]
    public void WhatWasLeftComesBackOnAPlainVisitAndNotOverAnAddressThatNamesAFilter()
    {
        var left = new LiveGuideChoices { Favorites = true, Group = "g" };
        Assert.Equal("q=x&show=favorites&group=g", LiveBrowse.Parse("q=x").Restore(left).ToString());
        Assert.Equal("collection=c", LiveBrowse.Parse("collection=c").Restore(left).ToString());
        var target = LiveBrowse.Everything.ShowInGuide("nonfavorite", TvTestClock.Start);
        Assert.Equal(target, LiveBrowse.Parse(target.ToString()).Restore(left));
        var kept = LiveBrowse.Parse("q=x&collection=c&type=news").Keep(left with { CompactRows = true });
        Assert.Equal(new LiveGuideChoices { CollectionId = "c", CompactRows = true }, kept);
    }
}
