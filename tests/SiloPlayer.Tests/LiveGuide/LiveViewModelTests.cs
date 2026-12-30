using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.LiveTv;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Tv;
using SiloPlayer.Services.LiveTv;
using SiloPlayer.Tests.LiveTv;
using SiloPlayer.ViewModels;

namespace SiloPlayer.Tests.LiveGuide;

/// <summary>The Live page's frame: what it opens on, what narrows it, and what it remembers (WebUI <c>LiveTV.memory.test.tsx</c>, <c>LiveTV.groups.test.tsx</c>).</summary>
public sealed class LiveViewModelTests
{
    private const string Server = "https://issues.invalid";

    private sealed class Page : IDisposable
    {
        private readonly string _folder = Path.Combine(Path.GetTempPath(), "silo-live-" + Guid.NewGuid().ToString("N"));
        public readonly TvHarness H = new();
        public readonly SettingsService Local;
        public int Channels = 12, Favorites = 3;
        public string Collections = Collection("c1", "Kids") + "," + Collection("c2", "News");
        public string Settings = "";
        public int WriteStatus = 204;
        public readonly List<string> Writes = [];

        public Page()
        {
            Local = new SettingsService(_folder);
            H.Client.SetDeviceMetadata("device-1", "PC", "windows");
            H.Respond = request => Task.FromResult(request.Method != HttpMethod.Get ? Write(request)
                : request.Path.EndsWith("/effective") ? TvHarness.Json($$"""{"items":[{{Settings}}],"revision":1}""")
                : request.Path.EndsWith("channels") ? TvHarness.Json(TvJson.Channels(H.Revision, request.Query.ContainsKey("favorites_only") ? Favorites : Channels))
                : request.Path.EndsWith("collections") ? TvHarness.Json($$"""{"items":[{{Collections}}],"uncollected_count":4,"lineup_revision":"{{H.Revision}}"}""")
                : request.Path.EndsWith("groups") ? TvHarness.Json($$"""{"items":[{"name":"Sports","channel_count":5}],"page":{"has_more":false},"lineup_revision":"{{H.Revision}}"}""")
                : TvHarness.Json("""{"state":"available","allowed":true}"""));
        }

        private HttpResponseMessage Write(TvRequest request)
        {
            Writes.Add(request.Method + " " + request.Path);
            return WriteStatus == 204 ? new(System.Net.HttpStatusCode.NoContent) : TvHarness.Problem(WriteStatus, "conflict");
        }

        public static string Collection(string id, string name) => $$"""{"id":"{{id}}","name":"{{name}}","channel_ids":[],"channel_count":2,"hidden":false}""";

        public LiveGuideChoices Kept => LiveGuidePreferences.Get(Local.Load(), Server, "profile-1");
        public void Leave(LiveGuideChoices choices) => LiveGuidePreferences.Set(Local.Load(), Server, "profile-1", choices);

        public LiveViewModel Open(string? address = null, string? docked = null)
        {
            var page = new LiveViewModel(H.Reads, new LivePageSettings(new SettingsApi(H.Client), H.Client), Local, H.Post, Server, "profile-1", dockedChannelId: docked);
            page.Open(LiveBrowse.Parse(address));
            page.Activate();
            H.Pump();
            return page;
        }

        public void Dispose()
        {
            H.Dispose();
            // The page saves in the background. A newer save makes any still on its way a stale one, which writes nothing.
            Local.Save(Local.Load());
            try { Directory.Delete(_folder, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public void HowTheGuideIsDrawnIsRememberedAndAProgramFoundLaterOpensItWithoutBeingAChoiceOfView()
    {
        using var p = new Page();
        p.Leave(new() { View = LiveView.OnNow });
        using var page = p.Open("q=news");
        page.SetCompactRows(true);
        page.SetDetailsPanel(false);
        page.SetColorBy(GuideColorBy.Channel);
        Assert.True(p.Kept is { CompactRows: true, DetailsPanel: false, ColorBy: GuideColorBy.Channel });

        var changes = 0;
        page.Changed += () => changes++;
        page.SetCompactRows(true);
        Assert.Equal(0, changes);
        var at = TvTestClock.Start.AddHours(3);
        page.ShowInGuide("ch-9", at);
        Assert.True(page.Browse is { TargetChannelId: "ch-9", Search: "" } && page.Browse.TargetAt == at);
        Assert.Equal((LiveView.Guide, LiveView.OnNow, 1), (page.View, p.Kept.View, changes));
        // Another time in the guide: the address says no more where it is, and the guide stays.
        page.LeaveTarget();
        page.LeaveTarget();
        Assert.Null(page.Browse.TargetChannelId);
        Assert.Equal((LiveView.Guide, 2), (page.View, changes));
        page.PickView(LiveView.OnNow);
        Assert.Equal(LiveView.OnNow, page.View);
    }

    [Fact]
    public void RetainedPageAndDockKeepEachOthersGuideChoices()
    {
        using var p = new Page();
        using var page = p.Open();
        page.Deactivate();
        using var dock = p.Open(docked: "ch-9");
        dock.SetCompactRows(true);
        dock.Deactivate();
        page.Activate();
        p.H.Pump();
        Assert.True(page.Choices.CompactRows);
        page.SetColorBy(GuideColorBy.Channel);
        Assert.True(p.Kept is { CompactRows: true, ColorBy: GuideColorBy.Channel });

        // Even when both are active, an unrelated edit must not restore a stale snapshot.
        dock.Activate();
        dock.SetDetailsPanel(false);
        dock.PickCollection("c2");
        page.SetColorBy(GuideColorBy.None);
        Assert.True(p.Kept is { CompactRows: true, DetailsPanel: false, ColorBy: GuideColorBy.None, CollectionId: "c2", CollectionName: "News" });
    }

    [Fact]
    public async Task APlainVisitKeepsACollectionUnhiddenAndSelectedInTheDock()
    {
        using var p = new Page { Collections = Page.Collection("c1", "Kids") };
        using var page = p.Open();
        page.Deactivate();
        using var dock = p.Open(docked: "ch-9");
        p.Collections += "," + Page.Collection("c2", "News");
        await dock.SetCollectionHiddenAsync("c2", false);
        p.H.Pump();
        dock.PickCollection("c2");
        Assert.Equal("News", dock.ActiveCollection?.Name);
        dock.Deactivate();

        page.Open(LiveBrowse.Everything);
        Assert.Equal("c2", p.Kept.CollectionId);
        page.Activate();
        p.H.Pump();
        Assert.Equal("News", page.ActiveCollection?.Name);
        Assert.Equal("c2", p.Kept.CollectionId);
    }

    [Fact]
    public void ARefusedSwitchFromHomeDoesNotReopenTheFailedCollection()
    {
        using var p = new Page();
        var kit = new ChannelKit().On("a");
        using var dock = p.Open(kit.Player.GuideAddress.ToString(), docked: "a");
        dock.PickCollection("c2");
        Assert.Equal("c2", p.Kept.CollectionId);
        var start = kit.OnStart;
        kit.OnStart = (id, body) => id == "b" ? Task.FromException<TvPlaySession>(Problems.Limit("server")) : start(id, body);
        kit.Player.Pick("b", dock.Browse);
        dock.Deactivate();
        kit.Show();
        Assert.Equal(["a", "b"], kit.Started);
        using var reopened = p.Open(kit.Player.GuideAddress.ToString(), docked: kit.Player.ChannelId);
        Assert.Equal("a", reopened.FollowedChannelId);
        Assert.True(reopened.Browse.ShowsAll);
        Assert.Equal("c2", p.Kept.CollectionId);
    }

    private sealed class DockTray : ITvChannelTray
    {
        public LiveViewModel? Open;
        public string? FollowingGuide => Open?.Browse.ToString();
        public void Toggle(LiveChannelPlayback channel) => throw new NotSupportedException();
        public void Type(LiveChannelPlayback channel, string digit) => throw new NotSupportedException();
        public void Close() => Open = null;
        public void ChannelChanged(string channelId, LiveBrowse? restore = null)
        {
            Open?.Dock(channelId);
            if (restore != null) Open?.Open(restore);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AGuideReopenedWhileTuningFollowsTheOutcome(bool refused)
    {
        using var p = new Page();
        var tray = new DockTray();
        var kit = new ChannelKit { Tray = tray };
        kit.Player.Start("a", browse: LiveBrowse.Parse("collection=c1"));
        kit.Show();
        using var dock = p.Open(kit.Player.GuideAddress.ToString(), docked: "a");
        tray.Open = dock;
        dock.PickCollection("c2");
        var held = new TaskCompletionSource<TvPlaySession>();
        var start = kit.OnStart;
        kit.OnStart = (id, body) => id == "b" ? held.Task : start(id, body);
        kit.Player.Pick("b", dock.Browse);
        kit.Clock.Flush();
        Assert.Equal(["a", "b"], kit.Started);
        Assert.Equal("c1", kit.Player.Browse.CollectionId);
        tray.Close();
        dock.Deactivate();
        using var reopened = p.Open(kit.Player.GuideAddress.ToString(), docked: kit.Player.ChannelId);
        tray.Open = reopened;
        Assert.Equal(("b", "c2"), (reopened.FollowedChannelId, reopened.Browse.CollectionId));
        if (refused) held.SetException(Problems.Limit("server"));
        else held.SetResult(kit.Session("s2", "b"));
        kit.Show();
        Assert.Equal(refused ? ("a", "c1") : ("b", "c2"), (reopened.FollowedChannelId, reopened.Browse.CollectionId));
        Assert.Equal(kit.Player.Browse.CollectionId, reopened.Browse.CollectionId);
    }

    [Fact]
    public void ARefusalReturnsToTheCollectionOfTheSessionThatBecameReadyDuringTheNextTune()
    {
        var kit = new ChannelKit();
        var startB = new TaskCompletionSource<TvPlaySession>();
        var tuneC = new TaskCompletionSource<TvPlayTune>();
        var tune = kit.OnTune;
        kit.OnTune = id => id == "c" ? tuneC.Task : tune(id);
        kit.OnStart = (id, _) => id == "b" ? startB.Task : Task.FromException<TvPlaySession>(Problems.Limit("server"));
        kit.Player.Start("a", browse: LiveBrowse.Parse("collection=first"));
        kit.Player.Pick("b", LiveBrowse.Parse("collection=second"));
        kit.Clock.Flush();
        Assert.Equal(["b"], kit.Started);
        kit.Player.Pick("c", LiveBrowse.Parse("collection=third"));
        startB.SetResult(kit.Session("s2", "b"));
        kit.Clock.Flush();
        Assert.Equal("third", kit.Player.GuideAddress.CollectionId);
        tuneC.SetResult(new() { Status = "session_required", Mode = "live" });
        kit.Show();
        Assert.Equal(["b", "c"], kit.Started);
        Assert.Equal("b", kit.Player.ChannelId);
        Assert.Equal("s2", kit.Player.Snapshot().Session?.Id);
        Assert.Equal("second", kit.Player.GuideAddress.CollectionId);
    }

    [Theory]
    [InlineData("view")]
    [InlineData("collection")]
    [InlineData("search")]
    [InlineData("program")]
    public void ARefusalFollowsThePlayingChannelWithoutReplacingNewerDockNavigation(string navigation)
    {
        using var p = new Page();
        p.Collections += "," + Page.Collection("c3", "Sports");
        var tray = new DockTray();
        var kit = new ChannelKit
        {
            Tray = tray,
            ShowInGuide = (id, at) => tray.Open = p.Open(LiveBrowse.Everything.ShowInGuide(id, at).ToString(), docked: "b"),
        };
        kit.Player.Start("a", browse: LiveBrowse.Parse("collection=c1"));
        kit.Show();
        var held = new TaskCompletionSource<TvPlaySession>();
        var start = kit.OnStart;
        kit.OnStart = (id, body) => id == "b" ? held.Task : start(id, body);
        kit.Player.Pick("b", LiveBrowse.Parse("collection=c2"));
        kit.Clock.Flush();
        Assert.Equal(["a", "b"], kit.Started);
        if (navigation == "program") kit.Player.ShowInGuide("c", TvTestClock.Start.AddHours(3));
        else tray.Open = p.Open(kit.Player.GuideAddress.ToString(), docked: kit.Player.ChannelId);
        using var dock = tray.Open!;
        if (navigation == "view") dock.PickView(LiveView.OnNow);
        if (navigation == "collection") dock.PickCollection("c3");
        if (navigation == "search") dock.SetSearch("news");
        var before = (dock.View, dock.Browse);
        Assert.Equal("b", dock.FollowedChannelId);
        held.SetException(Problems.Limit("server"));
        kit.Show();
        Assert.Equal("a", dock.FollowedChannelId);
        Assert.Equal(before, (dock.View, dock.Browse));
        Assert.Equal("c1", kit.Player.GuideAddress.CollectionId);
    }

    [Fact]
    public void AWholeLineupTuneReopensOutsideTheSavedCollectionWithoutChangingIt()
    {
        using var p = new Page();
        p.Leave(new() { CollectionId = "c1" });
        var kit = new SiloPlayer.Tests.LiveTv.ChannelKit();
        kit.Player.Start("a", browse: LiveBrowse.Parse("collection=c1"));
        kit.Show();
        var match = LiveBrowse.Everything.ShowInGuide("b", TvTestClock.Start.AddHours(3));
        using var dock = p.Open(match.ToString(), docked: "a");
        kit.Player.Pick("b", LiveBrowse.Parse(dock.Browse.ToString()));
        kit.Show();
        dock.Deactivate();
        using var reopened = p.Open(kit.Player.Browse!.ReopenGuide().ToString(), docked: kit.Player.ChannelId);
        Assert.True(reopened.Browse is { ShowsAll: true, TargetChannelId: null, TargetAt: null, View: LiveView.Guide });
        Assert.Equal("b", reopened.FollowedChannelId);
        Assert.Equal("c1", p.Kept.CollectionId);
    }

    [Fact]
    public void ManualSearchLeavesTheProgramAddressButKeepsTheGuide()
    {
        using var p = new Page();
        using var page = p.Open();
        page.ShowInGuide("ch-9", TvTestClock.Start.AddHours(3));
        page.SetSearch("news");
        Assert.True(page.Browse is { TargetChannelId: null, TargetAt: null, Search: "news", View: LiveView.Guide });
    }

    [Fact]
    public void AVisitOpensOnWhatTheProfileLeftFromItsFirstMomentAndAnAddressWithAFilterStandsAsItIs()
    {
        using var p = new Page();
        p.Leave(new() { Favorites = true, Group = "Sports", Layout = OnNowLayout.List });
        using var page = p.Open();
        Assert.True(page.Browse is { Favorites: true, Group: "Sports", CollectionId: null });
        Assert.Equal(OnNowLayout.List, page.Layout);

        using var linked = p.Open("collection=c2&q=film");
        Assert.True(linked.Browse is { CollectionId: "c2", Favorites: false, Group: null, Search: "film" });
        // A link is not a choice.
        Assert.True(p.Kept.Favorites);
    }

    [Fact]
    public void ACollectionAndAGroupAreOnePickAndFavoritesGoWithAGroupOnly()
    {
        using var p = new Page();
        using var page = p.Open();
        Assert.Equal((12, 3), (page.ChannelCount, page.FavoriteCount));
        page.PickCollection("c1");
        Assert.Equal("Kids", page.PickName);
        page.PickGroup("Sports");
        Assert.True(page.Browse is { CollectionId: null, Group: "Sports" });
        page.PickFavorites();
        Assert.True(page.Browse is { Favorites: true, Group: "Sports" });
        Assert.True(p.Kept is { Favorites: true, Group: "Sports", CollectionId: null });
        page.RemovePick();
        Assert.True(page.Browse is { Favorites: true, Group: null });

        page.PickKind("news");
        page.SetSearch("cup");
        page.ShowAll();
        Assert.True(page.Browse.ShowsAll);
        Assert.Equal("cup", page.Browse.Search);
        Assert.Equal(new LiveGuideChoices { ChannelCount = 12, FavoriteCount = 3, GroupCount = 1 }, p.Kept);
    }

    [Fact]
    public void TheNextVisitOpensWithTheCountsOfTheLastAndPutsThemRight()
    {
        using var p = new Page { Channels = 41 };
        p.Open().Dispose();
        p.Channels = 43;
        p.H.Advance(120);
        using var next = new LiveViewModel(p.H.Reads, new LivePageSettings(new SettingsApi(p.H.Client), p.H.Client), p.Local, p.H.Post, Server, "profile-1");
        // Before anything is asked: the controls have their widths and the lineup its layout.
        Assert.Equal((41, 3, OnNowLayout.Shelves), (next.ChannelCount, next.FavoriteCount, next.Layout));
        Assert.True(next is { HasPicks: true, HasGroups: true });
        next.Activate();
        p.H.Pump();
        Assert.Equal((43, 43), (next.ChannelCount, p.Kept.ChannelCount));

        // The collection it was narrowed to is named before the collections are read.
        next.PickCollection("c1");
        using var narrowed = new LiveViewModel(p.H.Reads, new LivePageSettings(new SettingsApi(p.H.Client), p.H.Client), p.Local, p.H.Post, Server, "profile-1");
        Assert.Equal(("c1", "Kids"), (narrowed.Browse.CollectionId, narrowed.PickName));
        next.PickFavorites();
        Assert.Null(p.Kept.CollectionName);
    }

    [Fact]
    public async Task ReconnectWithTheSameLineupRecoversTheOpenPagesListsAndSettings()
    {
        using var p = new Page { Channels = 41, Settings = """{"key":"tv.timezone","value":"Europe/Berlin","source":"profile"},{"key":"tv.last_channel","value":"ch-7","source":"profile_device"}""" };
        var h = p.H;
        h.Snapshot(h.Revision);
        var online = h.Respond;
        h.Respond = _ => Task.FromResult(TvHarness.Problem(503, "unavailable"));
        using var page = p.Open();
        await h.Rest();
        h.Advance(1.1);
        await h.Until(() => h.Count("channels") == 4 && h.Count("collections") == 2 && h.Count("groups") == 2);
        await h.Rest();
        h.Advance(2.1);
        await h.Until(() => !page.HasPicks && page.FavoritesFailed && h.Reads.Count(TvListFilter.Everything).State.Error != null);
        Assert.Null(page.ChannelCount);
        Assert.Equal(LivePageSettingsValues.None, page.Settings);
        page.SetSearch("cup");
        page.PickKind("news");
        var browse = page.Browse;

        h.Respond = online;
        Assert.True(h.Client.TryInvalidateAccessContext(h.Client.CaptureContext(), out _, transportCatchUp: true));
        h.Snapshot(h.Revision);
        await page.CatchUpAfterReconnectAsync();
        h.Pump();

        Assert.Equal(browse, page.Browse);
        Assert.Equal((41, 3, OnNowLayout.Shelves), (page.ChannelCount, page.FavoriteCount, page.Layout));
        Assert.True(page.HasPicks);
        Assert.Equal("Sports", Assert.Single(page.Groups!).Name);
        Assert.Contains(page.Collections!.Items, collection => collection.Name == "Kids" && collection.ChannelCount > 0);
        Assert.Equal(("Europe/Berlin", "ch-7"), (page.Zone, page.FollowedChannelId));
    }

    [Fact]
    public async Task ReconnectBeforeDockLoadRetriesFailedGroupsEvenWithAFreshCachedAnswer()
    {
        using var p = new Page();
        using var retained = p.Open();
        retained.Deactivate();
        var groups = p.H.Reads.Groups();
        var online = p.H.Respond;
        p.H.Respond = _ => Task.FromResult(TvHarness.Problem(403, "forbidden"));
        await groups.RefreshAsync();
        Assert.NotNull(groups.State.Data);
        Assert.NotNull(groups.State.Error);
        p.H.Respond = online;
        using var dock = new LiveViewModel(p.H.Reads, new LivePageSettings(new SettingsApi(p.H.Client), p.H.Client),
            p.Local, p.H.Post, Server, "profile-1", dockedChannelId: "ch-7");
        await dock.CatchUpAfterReconnectAsync();
        dock.Activate();
        await p.H.Until(() => groups.State.Error == null && !groups.State.IsFetching);
        Assert.Equal(3, p.H.Count("groups"));
    }

    [Fact]
    public async Task ReconnectRetriesAnErrorWithDataButLeavesFreshListsAloneUntilStale()
    {
        using var p = new Page();
        using var page = p.Open();
        var online = p.H.Respond;
        p.H.Respond = _ => Task.FromResult(TvHarness.Problem(403, "forbidden"));
        await p.H.Reads.Groups().RefreshAsync();
        p.H.Respond = online;
        await page.CatchUpAfterReconnectAsync();
        Assert.Null(p.H.Reads.Groups().State.Error);
        Assert.Equal((2, 1, 3), (p.H.Count("channels"), p.H.Count("collections"), p.H.Count("groups")));

        p.H.Advance(61);
        await page.CatchUpAfterReconnectAsync();
        Assert.Equal((4, 2, 4), (p.H.Count("channels"), p.H.Count("collections"), p.H.Count("groups")));
    }

    [Fact]
    public async Task OffRoutePageKeepsACollectionUnhiddenAndSelectedInTheDock()
    {
        using var p = new Page { Collections = Page.Collection("c1", "Kids") };
        using var retained = p.Open();
        retained.Deactivate();
        using var dock = p.Open(docked: "ch-7");
        p.Collections += "," + Page.Collection("c2", "News");
        await dock.SetCollectionHiddenAsync("c2", false);
        p.H.Pump();
        dock.PickCollection("c2");
        Assert.Equal("News", dock.PickName);
        Assert.Single(retained.Collections!.Items);

        dock.Deactivate();
        retained.Open(dock.Browse, dock.Choices);
        retained.Activate();
        p.H.Pump();
        Assert.Equal("News", retained.ActiveCollection?.Name);
        Assert.Equal("c2", p.Kept.CollectionId);
    }

    [Fact]
    public void ACollectionThatIsNoLongerOfferedIsDroppedAndForgotten()
    {
        using var p = new Page();
        p.Leave(new() { CollectionId = "gone" });
        using var page = p.Open();
        Assert.Null(page.Browse.CollectionId);
        Assert.Null(p.Kept.CollectionId);
    }

    [Theory]
    [InlineData("c1", null)]
    [InlineData("c2", "c2")]
    public void LosingACollectionBeforeActivationKeepsTheDockLayoutAndTheSavedLayout(string saved, string? remaining)
    {
        using var p = new Page();
        p.Leave(new() { CollectionId = saved, Layout = OnNowLayout.List });
        using var page = new LiveViewModel(p.H.Reads, new LivePageSettings(new SettingsApi(p.H.Client), p.H.Client), p.Local, p.H.Post, Server, "profile-1");
        var address = LiveBrowse.Parse("collection=c1&q=film&view=on-now");
        page.Open(address, new() { CollectionId = "c1", CollectionName = "Kids", Layout = OnNowLayout.Cards });
        p.Collections = Page.Collection("c2", "News");
        page.Activate();
        p.H.Pump();

        Assert.Equal(address.DropList(), page.Browse);
        Assert.True(page.Choices is { CollectionId: null, CollectionName: null, Layout: OnNowLayout.Cards });
        Assert.Equal(remaining, p.Kept.CollectionId);
        Assert.Equal(OnNowLayout.List, p.Kept.Layout);
    }

    [Fact]
    public void ALongLineupOpensInShelvesAndNoLayoutIsSaidBeforeItIsCounted()
    {
        using var p = new Page { Channels = 41 };
        using var uncounted = new LiveViewModel(p.H.Reads, new LivePageSettings(new SettingsApi(p.H.Client), p.H.Client), p.Local, p.H.Post, Server, "profile-1");
        Assert.Null(uncounted.Layout);
        using var page = p.Open();
        Assert.Equal(OnNowLayout.Shelves, page.Layout);
        page.PickLayout(OnNowLayout.Cards);
        Assert.Equal((OnNowLayout.Cards, OnNowLayout.Cards), (page.Layout, p.Kept.Layout));
    }

    [Fact]
    public async Task HidingTheCollectionInUseLetsTheFilterGoFirstAndBringsItBackWhenTheServerRefuses()
    {
        using var p = new Page();
        using var page = p.Open("collection=c1");
        var hidden = await page.HideActiveCollectionAsync();
        Assert.Equal("Kids", hidden!.Name);
        Assert.Null(page.Browse.CollectionId);
        Assert.Equal(["PUT /api/v2/tv/hidden-collections/c1"], p.Writes);
        await page.SetCollectionHiddenAsync("c1", false);
        Assert.Equal("DELETE /api/v2/tv/hidden-collections/c1", p.Writes[^1]);

        page.PickCollection("c2");
        p.WriteStatus = 409;
        await Assert.ThrowsAsync<ApiException>(page.HideActiveCollectionAsync);
        Assert.Equal("c2", page.Browse.CollectionId);
        Assert.Equal("c2", p.Kept.CollectionId);
        Assert.False(page.IsWritingCollection);
    }

    [Fact]
    public async Task CollectionUndoSurvivesARemakeButNotAViewerChange()
    {
        using var p = new Page();
        var page = p.Open("collection=c1");
        var owner = p.H.Reads.CaptureIdentityContext();
        Assert.NotNull(await page.HideActiveCollectionAsync());
        page.Dispose();
        await page.SetCollectionHiddenAsync("c1", false);
        p.H.Client.SetProfile("profile-2");
        Assert.False(page.IsCurrent());
        await Assert.ThrowsAsync<OperationCanceledException>(() => page.SetCollectionHiddenAsync("c1", false));
        await Assert.ThrowsAsync<OperationCanceledException>(() => p.H.Reads.SetCollectionHiddenAsync(owner, "c1", false));
        Assert.Equal(["PUT /api/v2/tv/hidden-collections/c1", "DELETE /api/v2/tv/hidden-collections/c1"], p.Writes);
    }

    [Fact]
    public async Task AHideThatFinishesUnderAnotherViewerOffersNoUndo()
    {
        using var p = new Page();
        using var page = p.Open("collection=c1");
        var answer = p.H.Respond;
        var gate = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        p.H.Respond = request => request.Path.EndsWith("/collections") ? gate.Task : answer(request);
        var hide = page.HideActiveCollectionAsync();
        Assert.False(hide.IsCompleted);
        p.H.Client.SetProfile("profile-2");
        gate.SetResult(TvHarness.Json("""{"items":[]}"""));
        Assert.Null(await hide);
        Assert.Single(p.Writes);
    }

    [Fact]
    public async Task APostedSettingsReadCannotUndoAZoneSave()
    {
        using var p = new Page { Settings = """{"key":"tv.timezone","value":"UTC","source":"profile"},{"key":"tv.last_channel","value":"ch-7","source":"profile_device"}""" };
        using var page = new LiveViewModel(p.H.Reads, new LivePageSettings(new SettingsApi(p.H.Client), p.H.Client), p.Local, p.H.Post, Server, "profile-1");
        page.Activate();
        await page.SaveZoneAsync(null);
        p.H.Pump();
        Assert.True(page.ZoneMatches(null));
        Assert.Null(page.Settings!.ChosenZone);
        Assert.Equal("ch-7", page.FollowedChannelId);
    }

    [Fact]
    public void AnUnsupportedZoneIsNotAConfirmedDeviceChoice()
    {
        using var p = new Page { Settings = """{"key":"tv.timezone","value":"Unknown/Zone","source":"profile"}""" };
        using var page = p.Open();
        Assert.Equal(TvTimeZones.DeviceZone, page.Zone);
        Assert.False(page.ZoneMatches(null));
    }

    [Fact]
    public void TheZoneAndTheChannelToGoBackToAreTheProfilesOwnAndAPictureBesideThePageComesFirst()
    {
        using var p = new Page { Settings = """{"key":"tv.timezone","value":"Europe/Berlin","source":"profile"},{"key":"tv.last_channel","value":"ch-7","source":"profile_device"}""" };
        using var page = p.Open();
        Assert.Equal(("Europe/Berlin", "ch-7"), (page.Zone, page.FollowedChannelId));
        using var docked = p.Open(docked: "ch-9");
        Assert.Equal("ch-9", docked.FollowedChannelId);
        docked.Dock("ch-2");
        Assert.Equal("ch-2", docked.FollowedChannelId);
    }

    [Fact]
    public void SettingsThatCannotBeReadLeaveThisPcsZoneAndNothingToGoBackTo()
    {
        using var p = new Page();
        var answer = p.H.Respond;
        p.H.Respond = request => request.Path.EndsWith("/effective") ? Task.FromResult(TvHarness.Problem(500, "internal")) : answer(request);
        using var page = p.Open();
        Assert.Equal(LivePageSettingsValues.None, page.Settings);
        Assert.False(page.ZoneMatches(null));
        Assert.Equal(TvTimeZones.DeviceZone, page.Zone);
    }

    [Fact]
    public async Task SavingTheDeviceZoneAfterAFailedReadSucceedsWhenNoOverrideExists()
    {
        using var p = new Page { WriteStatus = 404 };
        var answer = p.H.Respond;
        p.H.Respond = request => request.Path.EndsWith("/effective") ? Task.FromResult(TvHarness.Problem(500, "internal")) : answer(request);
        using var page = p.Open();
        Assert.False(page.ZoneMatches(null));

        await page.SaveZoneAsync(null);

        Assert.Equal(["DELETE /api/v2/settings/values/tv.timezone"], p.Writes);
        Assert.True(page.ZoneMatches(null));
    }
}
