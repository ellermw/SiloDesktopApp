using System.Net;
using System.Text;
using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models;
using SiloPlayer.Core.Services.HomeOnNow;

namespace SiloPlayer.Tests;

/// <summary>Home's On Now rows (official #7062, #7071): placing, editing, the wire contract and the held places.</summary>
public sealed class HomeOnNowLayoutTests
{
    private sealed record Row(string Id, string? After);

    private static string Lay(string[] sections, params Row[] rows)
        => string.Join(",", HomeOnNowLayout.Merge(sections, section => section, rows, row => row.After)
            .Select(slot => slot.Section ?? "[" + slot.Row!.Id + "]"));

    [Fact]
    public void RowsStandAfterTheSectionTheyNameInTheGivenOrder()
        => Assert.Equal("a,[one],[two],b,[three]", Lay(["a", "b"], new("one", "a"), new("three", "b"), new("two", "a")));

    [Fact]
    public void ARowWithNoSectionOrAMissingOneStandsAtTheTop()
        => Assert.Equal("[one],[two],a,b", Lay(["a", "b"], new("one", null), new("two", "gone")));
}

public sealed class HomeOnNowSourceTests
{
    [Fact]
    public void TheSourceChoosesTheReadFilterAndTheSeeAllAddress()
    {
        Assert.Equal(("favorites_only=true", "view=on-now&show=favorites"), Both(HomeOnNowSource.From("favorites", "x", "y")));
        Assert.Equal(("collection_id=news%201", "view=on-now&collection=news%201"), Both(HomeOnNowSource.From("collection", "news 1", "y")));
        Assert.Equal(("group=Kids%20%26%20Co", "view=on-now&group=Kids%20%26%20Co"), Both(HomeOnNowSource.From("group", "x", "Kids & Co")));
        Assert.Equal("favorites", HomeOnNowSource.From("something-new", null, null).Kind);
    }

    [Fact]
    public void ACollectionOrGroupWithoutItsNameIsNotComplete()
    {
        Assert.False(HomeOnNowSource.From("collection", " ", null).Complete);
        Assert.False(HomeOnNowSource.From("group", null, null).Complete);
        Assert.True(HomeOnNowSource.From("favorites", null, null).Complete);
    }

    private static (string, string) Both(HomeOnNowSource source) => (source.Query(), source.Browse());
}

public sealed class HomeOnNowEditTests
{
    [Theory]
    [InlineData("on-now:r", "c", 2)]
    [InlineData("on-now:r", "b", 1)]
    [InlineData("c", "on-now:r", 1)]
    [InlineData("a", "on-now:r", 0)]
    public void DropTargetsThePlaceBeforeTheNamedRow(string source, string target, int expected)
        => Assert.Equal(expected, HomeOnNowEditing.BeforeIndex(["a", "on-now:r", "b", "c"], source, target));

    private static HomeOnNowEditRow Row(string id, string? after, bool own = true)
        => new(id, id, id, new HomeOnNowSource(HomeOnNowSource.Favorites), 10, after, own, Shown: true, Available: true);

    [Fact]
    public void AMovedRowTakesTheSectionAboveItInTheNewOrder()
    {
        var placed = HomeOnNowEditing.Place(["a", "b", "on-now:r"], [Row("r", "a")]);
        Assert.Equal("b", Assert.Single(placed!).After);
        Assert.Null(Assert.Single(HomeOnNowEditing.Place(["on-now:r", "a", "b"], [Row("r", "a")])!).After);
    }

    [Fact]
    public void AnOrderThatChangesNoRowIsNoWrite()
    {
        var rows = new[] { Row("r", "a"), Row("s", null) };
        Assert.Null(HomeOnNowEditing.Place(["on-now:s", "a", "on-now:r", "b"], rows));
        // Only the sections moved, and each row went with its own.
        Assert.Null(HomeOnNowEditing.Place(["on-now:s", "b", "a", "on-now:r"], rows));
    }

    [Fact]
    public void TwoRowsAfterOneSectionKeepTheOrderTheViewerGaveThem()
    {
        var placed = HomeOnNowEditing.Place(["a", "on-now:t", "on-now:r"], [Row("r", "a"), Row("t", "a")]);
        Assert.Equal(["t", "r"], placed!.Select(row => row.Id!));
    }

    [Fact]
    public void RemovingDeletesTheProfilesOwnRowAndHidesTheServers()
    {
        var rows = new[] { Row("mine", "a"), Row("servers", "a", own: false) };
        Assert.Equal("servers", Assert.Single(HomeOnNowEditing.Remove(rows, "on-now:mine")).Id);
        var hidden = HomeOnNowEditing.Remove(rows, "on-now:servers");
        Assert.Equal(2, hidden.Count);
        Assert.False(hidden.Single(row => row.Id == "servers").Shown);
    }

    [Fact]
    public void AnOwnRowIsWrittenWholeWithOnlyItsSourcesNameAndTheServersOnlyByPlace()
    {
        var own = new HomeOnNowEditRow("r1", "r1", "News", HomeOnNowSource.From("group", "ignored", "News"), 90, null, true, false, true).ToWrite();
        Assert.Equal(["after", "group", "hidden", "id", "item_limit", "own", "source", "title"], own.Keys.Order());
        Assert.Equal(50, own["item_limit"]);
        Assert.Null(own["after"]);
        Assert.Equal(true, own["hidden"]);
        var servers = Row("s", "a", own: false).ToWrite();
        Assert.Equal(["after", "hidden", "id", "own"], servers.Keys.Order());
    }

    [Fact]
    public void ANewRowGoesAfterTheLastSectionWithoutAnId()
    {
        var row = HomeOnNowEditRow.New(" On Now ", new HomeOnNowSource(HomeOnNowSource.Favorites), 0, "last");
        Assert.Null(row.Id);
        Assert.Equal(("On Now", 1, "last", true), (row.Title, row.ItemLimit, row.After, row.Own));
        Assert.False(row.ToWrite().ContainsKey("id"));
    }
}

public sealed class HomeOnNowApiTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("W/\"v1\"")]
    [InlineData("*")]
    public async Task EditingRequiresAStrongValidatorButViewingDoesNot(string? validator)
    {
        var wire = new HomeOnNowWire { Validator = validator };
        var api = wire.Api();
        var context = api.Client.CaptureContext();
        Assert.Single((await api.GetRowsAsync(context, editing: false)).Items);
        await Assert.ThrowsAsync<InvalidDataException>(() => api.GetRowsAsync(context, editing: true));
    }

    [Fact]
    public async Task GroupPickerFollowsEveryAdvancingCursor()
    {
        var wire = new HomeOnNowWire();
        var api = wire.Api();
        var page = 0;
        wire.Reply = path =>
        {
            Assert.Equal("/api/v2/tv/groups?limit=1000" + (page == 0 ? "" : "&cursor=" + page), path);
            page++;
            return JsonSerializer.Serialize(new
            {
                items = new[] { new { name = "Group " + page, channel_count = 1 } },
                page = new { has_more = page < 51, next_cursor = page.ToString() }, lineup_revision = "1"
            });
        };
        var groups = await api.GetGroupNamesAsync(api.Client.CaptureContext());
        Assert.Equal("Group 51", groups[^1]);
    }

    [Fact]
    public async Task AServerWithoutLiveTvIsNoCapabilityAndAsksOnce()
    {
        var wire = new HomeOnNowWire { Capabilities = null };
        var store = new HomeOnNowStore(wire.Api());
        var context = store.Api.Client.CaptureContext();
        Assert.Null(await store.GetCapabilitiesAsync(context));
        Assert.Null(await store.GetCapabilitiesAsync(context));
        Assert.Single(wire.Requests);
    }

    [Fact]
    public async Task TheReplaceSendsIfMatchAndTheRowsAndTakesANoContentAnswer()
    {
        var wire = new HomeOnNowWire();
        var api = wire.Api();
        var read = await api.GetRowsAsync(api.Client.CaptureContext(), editing: true);
        Assert.Equal("\"v1\"", read.ETag);
        Assert.Equal("/api/v2/tv/home-rows?editing=true", wire.Requests[0].Path);
        var rows = read.Items.Select(HomeOnNowEditRow.From).Select(row => row.ToWrite()).ToList();
        await api.ReplaceRowsAsync(api.Client.CaptureContext(), rows, read.ETag!);
        var put = wire.Requests[^1];
        Assert.Equal(("PUT", "/api/v2/tv/home-rows", "\"v1\""), (put.Method, put.Path, put.IfMatch));
        using var body = JsonDocument.Parse(put.Body!);
        var sent = body.RootElement.GetProperty("items")[0];
        Assert.Equal("favorites", sent.GetProperty("source").GetString());
        // "after" is required by the server, also when it is the top of the page.
        Assert.Equal(JsonValueKind.Null, sent.GetProperty("after").ValueKind);
        Assert.False(sent.TryGetProperty("collection_id", out _));
    }

    [Fact]
    public async Task ARowChangedElsewhereIsA412()
    {
        var wire = new HomeOnNowWire { PutStatus = HttpStatusCode.PreconditionFailed };
        var api = wire.Api();
        var error = await Assert.ThrowsAsync<ApiException>(() => api.ReplaceRowsAsync(api.Client.CaptureContext(), [], "\"old\""));
        Assert.Equal(412, error.StatusCode);
    }

    [Fact]
    public async Task TheOnNowReadCarriesTheFilterLimitAndPictureWidth()
    {
        var wire = new HomeOnNowWire();
        var api = wire.Api();
        var page = await api.GetOnNowAsync(api.Client.CaptureContext(), HomeOnNowSource.From("collection", "c1", null), 90, 444);
        Assert.Equal("/api/v2/tv/on-now?limit=50&collection_id=c1&backdrop_width=444", wire.Requests[0].Path);
        Assert.Equal("ch-1", page.Items[0].Channel.Id);
        Assert.Equal(7, page.Position!.Total);
    }
}

public sealed class HomeOnNowHintTests
{
    [Fact]
    public void PlacesAreKeptPerProfileAndForgottenWithTheirServer()
    {
        var settings = new AppSettings();
        var places = new[] { new HomeOnNowPlace { Id = "r", After = "a" } };
        Assert.True(HomeOnNowHint.Set(settings, "https://one.invalid", "p1", places));
        Assert.False(HomeOnNowHint.Set(settings, "https://one.invalid/", "p1", places));
        Assert.Equal("a", Assert.Single(HomeOnNowHint.Get(settings, "https://one.invalid", "p1")).After);
        Assert.Empty(HomeOnNowHint.Get(settings, "https://one.invalid", "p2"));
        HomeOnNowHint.Forget(settings, "https://one.invalid");
        Assert.Empty(HomeOnNowHint.Get(settings, "https://one.invalid", "p1"));
        Assert.False(HomeOnNowHint.Set(settings, "https://one.invalid", "p1", []));
    }
}

public sealed class HomeOnNowCardTextTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 26, 20, 0, 0, TimeSpan.Zero);

    private static HomeOnNowSlot Slot(string title, int start, int end, HomeOnNowSummary? summary = null)
        => new() { Program = new() { Title = title, StartAt = Now.AddMinutes(start), EndAt = Now.AddMinutes(end) }, Summary = summary };

    [Fact]
    public void AnEpisodeIsHeadedByItsSeriesWithItsNumberAndTimeLeft()
    {
        var item = new HomeOnNowItem
        {
            Now = Slot("Raw", -30, 45, new() { Type = "episode", Title = "Landfall", SeriesTitle = "The Long Voyage", SeasonNumber = 2, EpisodeNumber = 5, Year = 2024 }),
            Next = Slot("News", 45, 60),
        };
        var text = HomeOnNowCardText.Describe(item, Now);
        Assert.Equal("The Long Voyage (2024)", text.Heading);
        Assert.Equal("S2:E5 \u00b7 Landfall", text.SecondLine);
        Assert.Equal("45m left", text.Left);
        Assert.Equal(0.4, text.Progress, 3);
        Assert.Equal("News", text.NextHeading);
    }

    [Fact]
    public void AnEndedProgramStopsCountingAndAnUnlistedChannelStillPlays()
    {
        var ended = HomeOnNowCardText.Describe(new() { Now = Slot("Old", -60, -1) }, Now);
        Assert.True(ended.Ended);
        Assert.Null(ended.Left);
        var item = new HomeOnNowItem { Now = Slot("x", -5, 5) };
        item.Now.Program.Listing = "none";
        var unlisted = HomeOnNowCardText.Describe(item, Now);
        Assert.Equal((true, true, "No listings"), (unlisted.Plays, unlisted.Unlisted, unlisted.Heading));
        var off = HomeOnNowCardText.Describe(new HomeOnNowItem { Reason = "no_program" }, Now);
        Assert.Equal((false, "Nothing is on right now"), (off.Plays, off.Heading));
    }

    [Theory]
    [InlineData("(ABC 12) | Nature Hour", "NH")]
    [InlineData("ZZ | Daily News | HD", "DN")]
    [InlineData("UK: Sports", "SP")]
    [InlineData("News", "NE")]
    [InlineData("|||", "?")]
    public void AChannelsInitialsComeFromWhatTellsItApart(string name, string initials)
        => Assert.Equal(initials, HomeOnNowChannelLook.Monogram(name));

    [Fact]
    public void AColourIsStableByNameAndAnUnknownOneIsNone()
    {
        Assert.Null(HomeOnNowChannelLook.Color("chartreuse"));
        Assert.NotEqual("slate", HomeOnNowChannelLook.PlaceholderColor("Anything"));
        Assert.Equal(HomeOnNowChannelLook.PlaceholderColor("Movies"), HomeOnNowChannelLook.PlaceholderColor("Movies"));
    }

    [Fact]
    public void ARowIsReadAgainWhenAProgramEndsButNotMoreThanEveryTwentySeconds()
    {
        var items = new[] { new HomeOnNowItem { Now = Slot("a", -10, 3) }, new HomeOnNowItem { Now = Slot("b", -10, 30) } };
        Assert.Equal(Now.AddMinutes(3).AddSeconds(1), HomeOnNowRefresh.NextRead(items, TimeSpan.Zero, Now));
        Assert.Equal(Now.AddSeconds(20), HomeOnNowRefresh.NextRead([new() { Now = Slot("c", -10, 0) }], TimeSpan.Zero, Now));
        Assert.Equal(Now.AddMinutes(5), HomeOnNowRefresh.NextRead([new()], TimeSpan.Zero, Now));
    }

    [Fact]
    public void ALogosPixelsGiveItsToneAndItsColour()
    {
        var red = new byte[] { 0, 0, 0, 0, 220, 20, 20, 255, 220, 20, 20, 255, 0, 0, 0, 0 };
        var palette = HomeOnNowLogoPalette.Of(red);
        Assert.Equal("dark", palette.Tone);
        Assert.Equal(0xdc1414u, palette.Color);
        Assert.Null(HomeOnNowLogoPalette.Of(new byte[] { 255, 255, 255, 255 }).Tone);
    }
}

/// <summary>The rows of Home: which are read, what is held, and what a change to the lineup reads again.</summary>
public sealed class HomeOnNowRowsTests
{
    private static HomeOnNowHomeRows Rows(HomeOnNowWire wire, AppSettings settings, bool canPlay = true)
        => new(new HomeOnNowStore(wire.Api()), () => settings, _ => { }, () => canPlay);

    [Fact]
    public async Task FailedRefreshKeepsCardsOnlyForTheSameQuery()
    {
        var wire = new HomeOnNowWire();
        var rows = Rows(wire, new AppSettings());
        await rows.ActivateAsync();
        var feed = Assert.Single(rows.Rows);
        await rows.ReadItemsAsync(feed, 300);
        var cards = feed.Items;
        wire.RowList = """{"items":[{"id":"r1","title":"Renamed","after":"s1","source":"favorites","item_limit":12}]}""";
        await rows.RefreshAsync();
        wire.Reply = path => path.Contains("/on-now?") ? "null" : null;
        await rows.ReadItemsAsync(feed, 300);
        Assert.Same(cards, feed.Items);
        Assert.False(feed.Failed);
        wire.RowList = """{"items":[{"id":"r1","source":"group","group":"News","item_limit":12}]}""";
        await rows.RefreshAsync();
        await rows.ReadItemsAsync(feed, 300);
        Assert.Null(feed.Items);
        Assert.True(feed.Failed);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, true)]
    [InlineData(HttpStatusCode.OK, false)]
    [InlineData(HttpStatusCode.NotFound, false)]
    [InlineData(HttpStatusCode.Conflict, false)]
    [InlineData(HttpStatusCode.BadRequest, false)]
    public async Task LateReadCannotReplaceAnEditedSource(HttpStatusCode status, bool empty)
    {
        var settings = new AppSettings();
        var wire = new HomeOnNowWire();
        var rows = Rows(wire, settings);
        await rows.ActivateAsync();
        var feed = Assert.Single(rows.Rows);
        await rows.ReadItemsAsync(feed, 300);
        var gate = wire.HoldNext("/api/v2/tv/on-now");
        wire.OnNowStatus = status;
        if (empty) wire.OnNow = """{"items":[]}""";
        var old = rows.ReadItemsAsync(feed, 300);
        await gate.Started.WaitAsync(TimeSpan.FromSeconds(5));
        wire.RowList = """{"items":[{"id":"r1","title":"News","source":"collection","collection_id":"c1","item_limit":6}]}""";
        rows.Store.NoteRowsWritten();
        await rows.ActivateAsync();
        Assert.Same(feed, Assert.Single(rows.Rows));
        Assert.True(feed.Held);
        Assert.Null(feed.Items);
        Assert.Equal(0, feed.Total);
        Assert.Single(HomeOnNowHint.Get(settings, "https://on-now.invalid", "p1"));
        Assert.True(rows.NeedsRead(feed));
        wire.OnNowStatus = HttpStatusCode.OK;
        wire.OnNow = """{"items":[{"channel":{"id":"news"}}]}""";
        await rows.ReadItemsAsync(feed, 300);
        Assert.Contains("limit=6&collection_id=c1", wire.Requests[^1].Path);
        gate.Release();
        await old;
        Assert.Equal("news", Assert.Single(feed.Items!).Channel.Id);
        Assert.False(feed.Gone || feed.Failed || rows.NeedsRead(feed));
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, true)]
    [InlineData(HttpStatusCode.OK, false)]
    [InlineData(HttpStatusCode.BadRequest, false)]
    public async Task InvalidationDuringAReadGetsOneFollowUpEvenWithoutATimer(HttpStatusCode status, bool empty)
    {
        var wire = new HomeOnNowWire { OnNowStatus = status };
        if (empty) wire.OnNow = """{"items":[]}""";
        var rows = Rows(wire, new AppSettings());
        await rows.ActivateAsync();
        var feed = Assert.Single(rows.Rows);
        Task? followUp = null;
        rows.ItemsInvalidated += () => { if (rows.NeedsRead(feed)) followUp = rows.ReadItemsAsync(feed, 300); };
        var gate = wire.HoldNext("/api/v2/tv/on-now");
        var old = rows.ReadItemsAsync(feed, 300);
        await gate.Started.WaitAsync(TimeSpan.FromSeconds(5));
        await rows.ReloadAsync();
        await rows.ReloadAsync();
        Assert.Null(followUp);
        wire.OnNowStatus = HttpStatusCode.OK;
        wire.OnNow = """{"items":[{"channel":{"id":"new"}}]}""";
        gate.Release();
        await old;
        Assert.NotNull(followUp);
        await followUp!;
        Assert.Equal("new", Assert.Single(feed.Items!).Channel.Id);
        Assert.Equal(2, wire.Requests.Count(request => request.Path.Contains("/on-now?")));
    }

    [Fact]
    public async Task AccessChangeRetiresCardsAndFlightsButTransportCatchUpDoesNot()
    {
        var wire = new HomeOnNowWire();
        var rows = Rows(wire, new AppSettings());
        await rows.ActivateAsync();
        var feed = Assert.Single(rows.Rows);
        await rows.ReadItemsAsync(feed, 300);
        var client = rows.Api.Client;
        Assert.True(client.TryInvalidateAccessContext(client.CaptureContext(), out _, transportCatchUp: true));
        await rows.ActivateAsync();
        Assert.Same(feed, Assert.Single(rows.Rows));
        var gate = wire.HoldNext("/api/v2/tv/on-now");
        var old = rows.ReadItemsAsync(feed, 300);
        await gate.Started.WaitAsync(TimeSpan.FromSeconds(5));
        wire.Capabilities = """{"state":"available","allowed":false,"home_rows":false}""";
        client.InvalidateAccessContext();
        Assert.False(rows.OwnerCurrent);
        await rows.ActivateAsync();
        gate.Release();
        await old;
        Assert.Null(feed.Items);
        Assert.False(rows.Live);
        Assert.Empty(rows.Rows);
    }

    [Fact]
    public async Task FirstSnapshotRecoversAFailedLoadAndZoneTimeoutKeepsTheRows()
    {
        var wire = new HomeOnNowWire { Reply = _ => "not json" };
        var rows = Rows(wire, new AppSettings());
        await rows.ActivateAsync();
        Assert.Empty(rows.Rows);
        wire.Reply = path => path.Contains("/settings/") ? throw new TaskCanceledException() : null;
        await rows.HandleTvAsync(null, default);
        Assert.Single(rows.Rows);
        Assert.Equal(TimeZoneInfo.Local, rows.Zone);
    }

    [Fact]
    public async Task CatchUpBetweenCapabilityAndRowsUsesANewRequestContext()
    {
        var wire = new HomeOnNowWire();
        var rows = Rows(wire, new AppSettings());
        var client = rows.Api.Client;
        wire.Reply = path =>
        {
            if (path.EndsWith("/capabilities", StringComparison.Ordinal))
            {
                wire.Reply = null;
                Assert.True(client.TryInvalidateAccessContext(client.CaptureContext(), out _, transportCatchUp: true));
            }
            return null;
        };
        await rows.ActivateAsync();
        Assert.Single(rows.Rows);
    }

    [Fact]
    public async Task LiveWritesAndGuideFramesInvalidateACachedHome()
    {
        var wire = new HomeOnNowWire();
        var rows = Rows(wire, new AppSettings());
        await rows.ActivateAsync();
        var feed = Assert.Single(rows.Rows);
        await rows.ReadItemsAsync(feed, 300);
        await rows.Store.Tv.SetFavoriteAsync("ch-1", true);
        await rows.ActivateAsync();
        Assert.True(rows.NeedsRead(feed));
        await rows.ReadItemsAsync(feed, 300);
        rows.Store.Tv.Apply(SiloPlayer.Core.Services.Tv.TvFrameKind.Event, "tv.guide_changed", "1");
        await rows.ActivateAsync();
        Assert.True(rows.NeedsRead(feed));
    }

    [Fact]
    public async Task TimedOutFavoriteTurnsBackAndRequiresReconciliation()
    {
        var wire = new HomeOnNowWire { Reply = path => path.Contains("/favorites/") ? throw new TaskCanceledException() : null };
        var rows = Rows(wire, new AppSettings());
        await rows.ActivateAsync();
        var feed = Assert.Single(rows.Rows);
        await rows.ReadItemsAsync(feed, 300);
        Assert.False(await rows.SetFavoriteAsync("ch-1", true));
        Assert.False(Assert.Single(feed.Items!).Channel.Favorite);
        Assert.True(rows.NeedsRead(feed));
    }

    [Fact]
    public async Task RapidFavoriteClicksAreOrderedAndReadsKeepThePendingChoice()
    {
        var wire = new HomeOnNowWire();
        var rows = Rows(wire, new AppSettings());
        await rows.ActivateAsync();
        var feed = Assert.Single(rows.Rows);
        await rows.ReadItemsAsync(feed, 300);
        var gate = wire.HoldNext("/api/v2/tv/favorites/");
        var first = rows.SetFavoriteAsync("ch-1", true);
        await gate.Started.WaitAsync(TimeSpan.FromSeconds(5));
        await rows.ReadItemsAsync(feed, 300);
        Assert.True(Assert.Single(feed.Items!).Channel.Favorite);
        var second = rows.SetFavoriteAsync("ch-1", false);
        Assert.False(Assert.Single(feed.Items!).Channel.Favorite);
        Assert.DoesNotContain(wire.Requests, request => request.Method == "DELETE");
        gate.Release();
        await Task.WhenAll(first, second);
        Assert.Equal(["PUT", "DELETE"], wire.Requests.Where(r => r.Path.Contains("/favorites/")).Select(r => r.Method));
        Assert.False(Assert.Single(feed.Items!).Channel.Favorite);
    }

    [Fact]
    public async Task ABuildThatCannotPlayAChannelAsksNothing()
    {
        var wire = new HomeOnNowWire();
        var rows = Rows(wire, new AppSettings(), canPlay: false);
        await rows.ActivateAsync();
        Assert.Empty(rows.Rows);
        Assert.Empty(wire.Requests);
    }

    [Fact]
    public async Task ARowWithCardsIsHeldFromTheStartNextTime()
    {
        var settings = new AppSettings();
        var wire = new HomeOnNowWire();
        var first = Rows(wire, settings);
        await first.ActivateAsync();
        var row = Assert.Single(first.Rows);
        Assert.False(row.Held);
        await first.ReadItemsAsync(row, 300);
        Assert.Equal(7, row.Total);

        var second = Rows(new HomeOnNowWire(), settings);
        second.Open();
        var held = Assert.Single(second.Rows);
        Assert.Equal((true, "r1"), (held.Held, held.Id));
        Assert.Null(held.Info);
    }

    [Fact]
    public async Task ARowWithNoChannelsIsGoneAndNotHeld()
    {
        var settings = new AppSettings();
        var wire = new HomeOnNowWire();
        var rows = Rows(wire, settings);
        await rows.ActivateAsync();
        await rows.ReadItemsAsync(rows.Rows[0], 300);
        wire.OnNow = """{"items":[],"lineup_revision":"2","server_time":"2026-12-26T20:00:00Z"}""";
        await rows.ReloadAsync();
        Assert.True(rows.NeedsRead(rows.Rows[0]));
        await rows.ReadItemsAsync(rows.Rows[0], 300);
        Assert.True(rows.Rows[0].Gone);
        Assert.Empty(HomeOnNowHint.Get(settings, "https://on-now.invalid", "p1"));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, false)]
    [InlineData(HttpStatusCode.Conflict, false)]
    [InlineData(HttpStatusCode.InternalServerError, true)]
    public async Task ARefusedRowIsNotDrawnAndAFailedOneSaysSo(HttpStatusCode status, bool failed)
    {
        var wire = new HomeOnNowWire { OnNowStatus = status };
        var rows = Rows(wire, new AppSettings());
        await rows.ActivateAsync();
        var row = rows.Rows[0];
        await rows.ReadItemsAsync(row, 300);
        Assert.Equal((failed, !failed), (row.Failed, row.Gone));
        Assert.False(rows.NeedsRead(row));
    }

    [Fact]
    public async Task AServerWithoutHomeRowsOrLiveTvShowsNone()
    {
        foreach (var capabilities in new[] { """{"state":"available","allowed":true,"home_rows":false}""", """{"state":"disabled","allowed":false,"home_rows":false}""", null })
        {
            var wire = new HomeOnNowWire { Capabilities = capabilities };
            var rows = Rows(wire, new AppSettings());
            await rows.ActivateAsync();
            Assert.Empty(rows.Rows);
            Assert.DoesNotContain(wire.Requests, request => request.Path.Contains("home-rows"));
        }
    }

    [Fact]
    public async Task TheFirstSnapshotReadsNothingAndAGuideChangeReadsAgain()
    {
        var wire = new HomeOnNowWire();
        var rows = Rows(wire, new AppSettings());
        await rows.ActivateAsync();
        var requests = wire.Requests.Count;
        using var data = JsonDocument.Parse("""{"lineup_revision":"1"}""");
        await rows.HandleTvAsync(null, data.RootElement);
        await rows.HandleTvAsync("tv.collections_changed", data.RootElement);
        Assert.Equal(requests, wire.Requests.Count);
        await rows.HandleTvAsync("tv.guide_changed", data.RootElement);
        Assert.Contains(wire.Requests.Skip(requests), request => request.Path == "/api/v2/tv/home-rows");
    }

    [Fact]
    public async Task ARefusedStarTurnsBack()
    {
        var wire = new HomeOnNowWire { FavoriteStatus = HttpStatusCode.Forbidden };
        var rows = Rows(wire, new AppSettings());
        await rows.ActivateAsync();
        await rows.ReadItemsAsync(rows.Rows[0], 300);
        Assert.False(await rows.SetFavoriteAsync("ch-1", true));
        Assert.False(rows.Rows[0].Items![0].Channel.Favorite);
        Assert.Contains(wire.Requests, request => request is { Method: "PUT", Path: "/api/v2/tv/favorites/ch-1" });
    }
}

internal sealed class HomeOnNowWire : HttpMessageHandler
{
    internal string? Validator = "\"v1\"";
    internal string RowList = """{"items":[{"id":"r1","title":"Now","source":"favorites","item_limit":12,"after":null,"own":true,"hidden":false,"available":true}]}""";
    internal Func<string, string?>? Reply;
    private Func<string, Task>? _hold;

    internal (Task Started, Action Release) HoldNext(string prefix)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _hold = path =>
        {
            if (!path.StartsWith(prefix, StringComparison.Ordinal)) return Task.CompletedTask;
            _hold = null;
            started.SetResult();
            return release.Task.WaitAsync(TimeSpan.FromSeconds(10));
        };
        return (started.Task, release.SetResult);
    }

    internal sealed record Request(string Method, string Path, string? Body, string? IfMatch);
    internal readonly List<Request> Requests = [];
    internal string? Capabilities = """{"state":"available","allowed":true,"home_rows":true}""";
    internal HttpStatusCode PutStatus = HttpStatusCode.NoContent;
    internal HttpStatusCode OnNowStatus = HttpStatusCode.OK;
    internal HttpStatusCode FavoriteStatus = HttpStatusCode.NoContent;
    internal string OnNow = """
        {"items":[{"channel":{"id":"ch-1","name":"Movies","mode":"scheduled","tags":[],"favorite":false,"listed":true}}],
         "position":{"offset":0,"total":7},"lineup_revision":"1","server_time":"2026-12-26T20:00:00Z"}
        """;

    internal HomeOnNowApi Api()
    {
        var client = new SiloApiClient(new HttpClient(this));
        client.SetBaseUrl("https://on-now.invalid");
        client.SetProfile("p1");
        return new HomeOnNowApi(client);
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var path = request.RequestUri!.PathAndQuery;
        Requests.Add(new(request.Method.Method, path, request.Content == null ? null : await request.Content.ReadAsStringAsync(ct),
            request.Headers.TryGetValues("If-Match", out var match) ? match.First() : null));
        if (Reply?.Invoke(path) is { } reply) return Json(reply);
        if (path == "/api/v2/tv/capabilities") return Capabilities == null ? new(HttpStatusCode.NotFound) : Json(Capabilities);
        if (path.StartsWith("/api/v2/tv/home-rows", StringComparison.Ordinal))
        {
            if (request.Method == HttpMethod.Put) return new(PutStatus);
            var rows = Json(RowList);
            if (Validator != null) rows.Headers.TryAddWithoutValidation("ETag", Validator);
            return rows;
        }
        if (path.StartsWith("/api/v2/tv/on-now", StringComparison.Ordinal) || path.StartsWith("/api/v2/tv/favorites/", StringComparison.Ordinal))
        {
            var response = path.Contains("/favorites/") ? new HttpResponseMessage(FavoriteStatus)
                : OnNowStatus == HttpStatusCode.OK ? Json(OnNow) : new HttpResponseMessage(OnNowStatus);
            if (_hold != null) await _hold(path);
            return response;
        }
        if (path.StartsWith("/api/v2/settings/values/effective", StringComparison.Ordinal))
            return Json("""{"items":[{"key":"tv.timezone","value":"UTC","source":"default"}],"revision":39}""");
        return new(HttpStatusCode.NotFound);
    }

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
}
