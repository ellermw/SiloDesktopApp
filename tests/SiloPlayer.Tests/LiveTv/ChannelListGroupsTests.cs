using System.Globalization;
using System.Text.Json;
using SiloPlayer.Core.Models;
using SiloPlayer.Core.Models.Tv;
using SiloPlayer.Core.Services.LiveTv;
using SiloPlayer.Core.Services.Tv;
using SiloPlayer.Tests.LiveGuide;

namespace SiloPlayer.Tests.LiveTv;

/// <summary>What the player's channel list is narrowed to, the picker of a source's groups, and what a row says.</summary>
public sealed class ChannelListGroupsTests
{
    private static string Entries(ChannelListKit kit) => string.Join(", ", kit.Model.Groups.Select(group => $"{group.Name} {group.Count}"));

    [Fact]
    public void NarrowsToFavoritesAlwaysOfferedAndToEachCollectionByTheServersOwnFilters()
    {
        var server = new ChannelListServer(3);
        server.Collections["c"] = ("Movies", ["ch-3", "ch-1"]);
        using var kit = new ChannelListKit(server, "ch-2");
        Assert.Equal("All 3, Favorites 0, Movies 2", Entries(kit));
        Assert.Equal("all", kit.Model.PressedGroup);
        // The lineup has no groups of its source's: there is no way to them.
        Assert.Equal(0, kit.Model.SourceGroupCount);

        kit.Model.ChooseGroup("favorites");
        server.H.Pump();
        Assert.Equal("No favorite channels", kit.Model.Empty!.Text);
        // The playing channel is no favorite: the list was asked around it, then from its start.
        Assert.Equal(["around=ch-2&favorites_only=true", "favorites_only=true"], kit.Asked[1..]);

        // An arrow moves to the next one and shows it, in the collection's own order.
        kit.View.Focus = "group:favorites";
        Assert.True(kit.Model.PressInGroups("favorites", ChannelListKey.Right));
        server.H.Pump();
        Assert.Equal(("group:collection:c", "collection:c"), (kit.View.Focus, kit.Model.PressedGroup));
        Assert.Equal(["ch-3", "ch-1"], kit.Ids);
        // Past the last there is nothing, and the key is the groups' own all the same.
        Assert.True(kit.Model.PressInGroups("collection:c", ChannelListKey.Right));
        Assert.Equal("collection:c", kit.Model.PressedGroup);
    }

    [Fact]
    public void KeepsASourcesGroupsBehindOneEntryAndShowsTheOnePicked()
    {
        var server = ChannelListServer.Grouped(400);
        server.Groups.AddRange(Enumerable.Range(1, 128).Select(n => ($"Quay {n}", 0)));
        using var kit = new ChannelListKit(server, "ch-2");
        // 130 groups are one entry, with how many there are.
        Assert.Equal((2, 130), (kit.Model.Groups.Count, kit.Model.SourceGroupCount));
        kit.Model.TogglePicker();
        var picker = kit.Model.Picker!;
        Assert.Equal((131, 0, 0), (picker.Count, picker.ChosenPlace, picker.ActivePlace));
        picker.Type("harb");
        kit.Model.ChooseGroup(picker.EnterKey!);
        server.H.Pump();

        // The picker gives way to the list, and the group stands as one entry with the focus.
        Assert.Null(kit.Model.Picker);
        Assert.Equal("All 400, Favorites 0, Harbor 100", Entries(kit));
        Assert.Equal(("source:Harbor", "group:source:Harbor"), (kit.Model.PressedGroup, kit.View.Focus));
        Assert.Equal(["ch-1", "ch-5"], kit.Ids[..2]);
        Assert.Equal(["around=ch-2&group=Harbor", "group=Harbor"], kit.Asked[1..]);
        Assert.Equal(0, kit.View.Top);
        Assert.True(kit.ByGroup);

        // Back to every channel, around the playing one again, and the choice is not kept.
        kit.Model.ChooseGroup("all");
        server.H.Pump();
        Assert.Contains("ch-2", kit.Ids);
        Assert.False(kit.ByGroup);
    }

    [Fact]
    public async Task SaysWhenEveryEntryIsKnownSoThatTheyComeTogether()
    {
        var server = ChannelListServer.Grouped(8);
        var gate = new TaskCompletionSource();
        var answer = server.H.Respond;
        server.H.Respond = async request =>
        {
            if (request.Path == "/api/v2/tv/groups") await gate.Task;
            return await answer(request);
        };
        using var kit = new ChannelListKit(server, "ch-2");
        await kit.Through(() => kit.Ids.Length == 8 && kit.Model.Groups[0].Count == 8);
        // The rows do not wait for the groups.
        Assert.Equal((false, 0), (kit.Model.GroupsSettled, kit.Model.SourceGroupCount));
        gate.SetResult();
        await kit.Through(() => kit.Model.GroupsSettled);
        Assert.Equal(2, kit.Model.SourceGroupCount);
    }

    [Fact]
    public void LeavesThePickerForTheListOnEscapeAndReachesItWithTheArrows()
    {
        using var kit = new ChannelListKit(ChannelListServer.Grouped(8), "ch-2");
        Assert.True(kit.Model.PressInGroups("favorites", ChannelListKey.Right));
        // Moving to it opens nothing.
        Assert.Equal("group:" + ChannelListModel.PickerKey, kit.View.Focus);
        Assert.Null(kit.Model.Picker);
        Assert.False(kit.Model.Escape());
        kit.Model.TogglePicker();
        Assert.NotNull(kit.Model.Picker);
        // The list is out of reach behind it.
        Assert.False(kit.Model.PressInGroups("all", ChannelListKey.Down));
        Assert.True(kit.Model.Escape());
        Assert.Null(kit.Model.Picker);
        Assert.Equal("group:" + ChannelListModel.PickerKey, kit.View.Focus);

        // Typing in the search box closes it too, and the focus stays there.
        kit.Model.TogglePicker();
        kit.Search("c");
        Assert.Null(kit.Model.Picker);
        Assert.Equal("search", kit.View.Focus);
    }

    [Fact]
    public void BesideTheListTheGroupsAreAColumn()
    {
        using var kit = new ChannelListKit(ChannelListServer.Grouped(8), "ch-2");
        Assert.False(kit.Model.PressInRows(ChannelListKey.Left));
        kit.Model.Wide = true;
        kit.Press(ChannelListKey.Left);
        Assert.Equal("group:all", kit.View.Focus);
        Assert.False(kit.Model.PressInGroups("all", ChannelListKey.Left));
        Assert.True(kit.Model.PressInGroups("all", ChannelListKey.Down));
        Assert.Equal("group:favorites", kit.View.Focus);
        Assert.True(kit.Model.PressInGroups("favorites", ChannelListKey.Up));
        Assert.True(kit.Model.PressInGroups("all", ChannelListKey.Right));
        Assert.Equal("ch-2", kit.View.Focus);
        // From right to left the column stands at the right.
        Assert.True(kit.Model.PressInRows(ChannelListKey.Right, rightToLeft: true));
        Assert.Equal("group:all", kit.View.Focus);
    }

    [Fact]
    public void OpensOnThePlayingChannelsGroupForAViewerWhoLastBrowsedByGroup()
    {
        using (var plain = new ChannelListKit(ChannelListServer.Grouped(4_000), "ch-3001"))
            Assert.Equal("all", plain.Model.PressedGroup);

        using (var kit = new ChannelListKit(ChannelListServer.Grouped(4_000), "ch-3001", byGroup: true))
        {
            Assert.Equal(("ch-3001", "source:Harbor"), (kit.View.Focus, kit.Model.PressedGroup));
            // The channel's own read says its group; the list is that group's, around the channel.
            Assert.Equal(["channel_id=ch-3001", "around=ch-3001&group=Harbor"], kit.Server.Asked);
            Assert.Equal(751, kit.Model.Offset + kit.Model.ActiveIndex + 1);
        }

        // What the player knows already is not asked for.
        using var known = new ChannelListKit(ChannelListServer.Grouped(4_000), "ch-3001", byGroup: true, group: "Harbor");
        Assert.Equal(["around=ch-3001&group=Harbor"], known.Server.Asked);
        using var none = new ChannelListKit(ChannelListServer.Grouped(4_000), "ch-3001", byGroup: true, group: "");
        Assert.Equal(("all", 1), (none.Model.PressedGroup, none.Server.Asked.Count));
    }

    [Fact]
    public void FallsBackToAllWhenTheGroupIsNoLongerOneOfTheLineups()
    {
        var server = new ChannelListServer(8, _ => "Gone") { Groups = [("Harbor", 2)] };
        using var kit = new ChannelListKit(server, "ch-2", byGroup: true);
        Assert.Equal(("all", 8), (kit.Model.PressedGroup, kit.Ids.Length));

        // One that goes while it is shown gives way too.
        server.Collections["c"] = ("Movies", ["ch-3"]);
        server.H.Revision = "rev-2";
        server.H.Event("tv.collections_changed", "rev-2");
        server.H.Pump();
        kit.Model.ChooseGroup("collection:c");
        server.H.Pump();
        Assert.Equal(["ch-3"], kit.Ids);
        server.Collections.Clear();
        server.H.Revision = "rev-3";
        server.H.Event("tv.collections_changed", "rev-3");
        server.H.Pump();
        Assert.Equal(("all", 8), (kit.Model.PressedGroup, kit.Ids.Length));
    }

    [Fact]
    public void ThePickerMovesAlongWhatTheTypingLeavesAndPicksNoGroupForASlipOfTheHand()
    {
        TvGroup[] groups = [.. new[] { "Harbor News", "Meadow", "News  Quay", "news" }.Select(name => new TvGroup { Name = name })];
        var picker = new ChannelGroupPicker(groups, "News Quay");
        // It opens on the one in use, whose name is the same to the server.
        Assert.Equal((5, 3, 3), (picker.Count, picker.ChosenPlace, picker.ActivePlace));
        Assert.True(picker.Press(ChannelListKey.End, 10));
        Assert.Equal("source:news", picker.EnterKey);
        Assert.True(picker.Press(ChannelListKey.PageUp, 10));
        Assert.Equal("all", picker.EnterKey);

        picker.Type("news");
        Assert.Equal((4, 2, 1), (picker.Count, picker.ChosenPlace, picker.ActivePlace));
        Assert.Equal("source:Harbor News", picker.EnterKey);
        // Home and End are the box's own once something is typed.
        Assert.False(picker.Press(ChannelListKey.Home, 10));
        Assert.True(picker.Press(ChannelListKey.Down, 10));
        Assert.Equal("source:News  Quay", picker.EnterKey);

        picker.Type("newz");
        Assert.True(picker.NoMatch);
        Assert.Null(picker.EnterKey);
        Assert.Equal(-1, picker.ChosenPlace);
    }

    [Fact]
    public void HowTheListWasBrowsedIsKeptForEachProfileAndThePagesChoicesLeaveItAlone()
    {
        const string server = "https://silo.invalid";
        var settings = new AppSettings();
        Assert.False(LiveGuidePreferences.ListByGroup(settings, server, "a"));
        Assert.False(LiveGuidePreferences.SetListByGroup(settings, server, "a", false));
        Assert.True(LiveGuidePreferences.SetListByGroup(settings, server, "a", true));
        Assert.True(LiveGuidePreferences.Set(settings, server, "a", new() { CompactRows = true }));
        var restarted = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(settings))!;
        Assert.True(LiveGuidePreferences.ListByGroup(restarted, server + "/", "a"));
        Assert.True(LiveGuidePreferences.SetListByGroup(restarted, server, "a", false));
        Assert.True(LiveGuidePreferences.Get(restarted, server, "a").CompactRows);
        Assert.False(LiveGuidePreferences.ListByGroup(restarted, server, "a"));
        Assert.False(LiveGuidePreferences.SetListByGroup(restarted, server, null, true));
    }

    // ---- a row ------------------------------------------------------------------------------------------------

    private static readonly DateTimeOffset Now = TvTestClock.Start;
    private static readonly LiveTimeText Times = new("UTC", "12h", CultureInfo.GetCultureInfo("en-US"));

    private static ChannelListRow Say(TvOnNowItem item, DateTimeOffset? now = null, bool current = false, bool unplayable = false, bool guide = true)
        => ChannelListRow.Of(item, now ?? Now, Times, current, unplayable, guide);

    private static TvOnNowProgram Slot(string title, double from, double to, Func<TvProgram, TvProgram>? with = null)
    {
        var program = new TvProgram { Id = title, Title = title, StartAt = Now.AddMinutes(from), EndAt = Now.AddMinutes(to) };
        return new() { Program = with?.Invoke(program) ?? program };
    }

    [Fact]
    public void ARowSaysWhatIsOnAndHowLongIsLeftAndGoesOnToTheNextByTheClock()
    {
        var item = new TvOnNowItem
        {
            Channel = new() { Id = "ch-1", Name = "News One", Number = "7", Favorite = true },
            Now = Slot("Harbor Lights", -14, 16, program => program with { Year = 2024, IsNew = true }),
            Next = Slot("Late News", 16, 17),
        };
        var row = Say(item, current: true);
        Assert.Equal(("7", "News One", true, true), (row.Number, row.Name, row.Favorite, row.Current));
        Assert.Equal(("Harbor Lights (2024)", LiveMark.New, "16m left"), (row.Program, row.Mark, row.Left));
        Assert.Equal(14d / 30, row.Progress, 6);
        Assert.Null(row.Label);

        var next = Say(item, Now.AddMinutes(16.5));
        Assert.Equal(("Late News", "30s left", LiveMark.None), (next.Program, next.Left, next.Mark));
        // The list has run out: nothing is known, and nothing is said.
        var after = Say(item, Now.AddMinutes(18));
        Assert.Equal(((string?)null, "Nothing scheduled", ""), (after.Program, after.Nothing, after.Left));
    }

    [Fact]
    public void AChannelNobodyCanPlayCountsNothingDownAndOneWithoutAGuideSaysSo()
    {
        var item = new TvOnNowItem { Channel = new() { Id = "ch-1", Name = "News One" }, Now = Slot("Harbor Lights", -14, 16) };
        var row = Say(item, unplayable: true);
        Assert.Equal(("Harbor Lights", "", (DateTimeOffset?)null, true), (row.Program, row.Left, row.EndsAt, row.Unplayable));
        var unlisted = Say(item with { Now = Slot("News One", -14, 16, program => program with { Listing = "none" }) });
        Assert.Equal(((string?)null, "No listings", ""), (unlisted.Program, unlisted.Nothing, unlisted.Left));
    }

    [Fact]
    public void ARowFoundByALaterProgramSaysWhenItIsOn()
    {
        var item = new TvOnNowItem
        {
            Channel = new()
            {
                Id = "ch-1", Name = "News One", Number = "7",
                Matched = new() { By = "upcoming", ProgramTitle = "Harbor Lights", ProgramStartAt = Now.AddHours(3), ProgramEndAt = Now.AddHours(4) },
            },
            Now = Slot("Morning News", -14, 16),
        };
        var row = Say(item);
        Assert.Equal(((string?)null, "Harbor Lights", "9:00 PM", ""), (row.Program, row.LaterTitle, row.LaterTime, row.Left));
        Assert.Equal("7 News One \u00b7 Show Harbor Lights in the guide, 9:00 PM", row.Label);
        Assert.Null(Say(item, guide: false).Label);
        Assert.Equal("Tomorrow 9:00 PM", Say(item with { Channel = item.Channel with { Matched = item.Channel.Matched! with { ProgramStartAt = Now.AddHours(27), ProgramEndAt = Now.AddHours(28) } } }).LaterTime);
        // Once it has begun the row says what is on.
        Assert.Null(Say(item, Now.AddHours(3)).LaterTitle);
        // Found by what is on now, there is nothing later to say.
        Assert.Equal("Morning News", Say(item with { Channel = item.Channel with { Matched = item.Channel.Matched! with { By = "program" } } }).Program);
    }
}
