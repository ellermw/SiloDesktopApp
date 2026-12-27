using System.Net;
using System.Text.Json.Nodes;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Core.Services.Tv;

namespace SiloPlayer.Tests;

public sealed class AdminLiveTvSettingsControllerTests
{
    private const string Settings = "/api/v2/admin/tv/settings";

    [Fact]
    public async Task OnlyChangedMembersAreSentAgainstTheReadValidator()
    {
        using var h = new Harness();
        await h.OpenAsync();
        Assert.Equal("30", h.State.MinutesText);
        Assert.True(h.State.Timeshifting);
        Assert.False(h.State.CanSave);

        h.Controller.SetShowSourceGroups(false);
        h.Controller.SetMinutes("12");
        Assert.Equal(2, h.State.Changes);
        await h.Controller.SaveAsync();

        Assert.Equal("""{"show_source_groups":false,"timeshift_window_seconds":720}""", Assert.Single(h.Server.Patches).Body);
        Assert.Equal("\"s1\"", h.Server.Patches[0].IfMatch);
        Assert.Equal(0, h.State.Changes);
        Assert.Equal("12", h.State.MinutesText);
        Assert.Equal(["Live settings saved."], h.Notices);
        // Rewind changed, so the viewer's own Live answer is read again.
        Assert.Equal(1, h.ViewerChanges);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SavingEitherSwitchUpdatesTheMonitorWithoutLeavingSettings(bool master)
    {
        using var h = new Harness();
        await h.OpenAsync();
        using var demand = h.Monitor.AcquireReads();
        await h.Monitor.EnsureAsync();
        Assert.True(h.Monitor.Current.On);
        void Set(bool enabled)
        {
            if (master) h.Controller.SetEnabled(enabled);
            else h.Controller.SetLiveEnabled(enabled);
        }
        Set(false);
        await h.Controller.SaveAsync();
        Assert.False(h.Monitor.Current.On);
        Set(true);
        await h.Controller.SaveAsync();
        Assert.True(h.Monitor.Current.On);
        h.Controller.SetMinutes("12");
        h.Server.Change("live_enabled", false);
        await h.Controller.SaveAsync();
        Assert.True(h.State.Reloaded);
        Assert.False(h.Monitor.Current.On);
    }

    [Fact]
    public async Task AFieldSetBackToItsStoredValueIsNoEdit()
    {
        using var h = new Harness();
        await h.OpenAsync();
        h.Controller.SetEnabled(false);
        h.Controller.SetEnabled(true);
        h.Controller.SetTimeshift(false);
        h.Controller.SetTimeshift(true);
        h.Controller.SetMinutes("31");
        h.Controller.SetMinutes("30");
        h.Controller.SetTieBreak(AdminLiveTvSettings.FewestViewers);
        h.Controller.SetAccessMode(AdminLiveTvSettings.Everyone);
        h.Controller.SetShowSourceGroups(true);
        Assert.Equal(0, h.State.Changes);
        Assert.Null(h.State.Base);
        await h.Controller.SaveAsync();
        Assert.Empty(h.Server.Patches);
    }

    [Theory]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("61")]
    [InlineData("1.5")]
    [InlineData("ten")]
    public async Task RewindTakesAWholeNumberFromOneToSixty(string text)
    {
        using var h = new Harness();
        await h.OpenAsync();
        h.Controller.SetMinutes(text);
        Assert.True(h.State.Edits.InvalidMinutes);
        Assert.Equal(text, h.State.MinutesText);
        Assert.True(h.State.Timeshifting);
        Assert.False(h.State.CanSave);
        await h.Controller.SaveAsync();
        Assert.Empty(h.Server.Patches);
    }

    [Fact]
    public async Task RewindTurnedOnFromOffStagesThirtyMinutesAndOffSendsZero()
    {
        using var h = new Harness();
        h.Server.Settings["timeshift_window_seconds"] = 0;
        await h.OpenAsync();
        Assert.False(h.State.Timeshifting);
        h.Controller.SetTimeshift(true);
        Assert.Equal("30", h.State.MinutesText);
        Assert.Equal(1800, h.State.Edits.ToPatch()["timeshift_window_seconds"]);
        h.Controller.SetTimeshift(false);
        Assert.Equal(0, h.State.Changes);

        h.Server.Settings["timeshift_window_seconds"] = 90;
        using var other = new Harness(h.Server);
        await other.OpenAsync();
        // Stored seconds are shown as minutes rounded up.
        Assert.Equal("2", other.State.MinutesText);
        other.Controller.SetTimeshift(false);
        Assert.Equal(0, other.State.Edits.ToPatch()["timeshift_window_seconds"]);
    }

    [Fact]
    public async Task AConflictPutsTheEditsOnTheLatestSettingsAndSavesAgainstThem()
    {
        using var h = new Harness();
        await h.OpenAsync();
        h.Controller.SetMinutes("12");
        h.Server.Change("live_enabled", false);
        await h.Controller.SaveAsync();

        Assert.True(h.State.Reloaded);
        Assert.Null(h.State.Error);
        Assert.False(h.State.Shown!.Settings.LiveEnabled);
        Assert.Equal("12", h.State.MinutesText);
        Assert.Equal(1, h.State.Changes);
        await h.Controller.SaveAsync();
        Assert.Equal("""{"timeshift_window_seconds":720}""", h.Server.Patches[^1].Body);
        Assert.Equal("\"s2\"", h.Server.Patches[^1].IfMatch);
        Assert.False(h.State.Reloaded);
    }

    [Fact]
    public async Task AConflictThatLeavesNothingToChangeSaysNothing()
    {
        using var h = new Harness();
        await h.OpenAsync();
        h.Controller.SetAccessMode(AdminLiveTvSettings.Restricted);
        h.Server.Change("access_mode", "restricted");
        await h.Controller.SaveAsync();
        Assert.Equal(0, h.State.Changes);
        Assert.False(h.State.Reloaded);
        Assert.Equal("restricted", h.State.Shown!.Settings.AccessMode);
        Assert.Empty(h.Notices);
    }

    [Fact]
    public async Task SaveStaysOffWhileTheSettingsAfterAConflictCannotBeRead()
    {
        using var h = new Harness();
        await h.OpenAsync();
        h.Controller.SetTieBreak(AdminLiveTvSettings.Oldest);
        h.Server.Change("enabled", false);
        h.Server.SettingsStatus = 503;
        await h.Controller.SaveAsync();
        Assert.NotNull(h.State.ReloadError);
        Assert.False(h.State.CanSave);
        Assert.Equal(1, h.State.Changes);

        h.Server.SettingsStatus = 200;
        await h.Controller.ReconcileAsync();
        Assert.Null(h.State.ReloadError);
        Assert.True(h.State.Reloaded);
        Assert.True(h.State.CanSave);
    }

    [Fact]
    public async Task AStalledPatchBodyReconcilesWithoutResendingOrLosingTheDraft()
    {
        using var h = new Harness();
        using var controller = new AdminLiveTvSettingsController(
            new AdminLiveTvSettingsApi(h.Kit.Client) { WriteDeadline = TimeSpan.FromMilliseconds(250) },
            new AdminServerSettingsApi(h.Kit.Client), h.Cache, h.Authority);
        await controller.OpenAsync();
        var stalled = new StalledBody();
        h.Kit.Http.Respond = (request, ct) => request.Method == HttpMethod.Patch
            ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stalled) })
            : h.Server.RespondAsync(request, ct);
        controller.SetMinutes("12");
        await controller.SaveAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(stalled.Started);
        Assert.False(controller.State.Saving);
        Assert.NotNull(controller.State.Error);
        Assert.True(controller.State.CanSave);
        Assert.Equal("12", controller.State.MinutesText);
        Assert.Equal(2, h.Server.SettingsReads);
        Assert.Single(h.Kit.Http.Requests, request => request == "PATCH " + Settings);
    }

    [Theory]
    [InlineData("dropped")]
    [InlineData("truncated")]
    [InlineData("untagged")]
    [InlineData("gateway")]
    public async Task LostPatchReplyReconcilesTheCommittedWriteWithoutReplayingIt(string failure)
    {
        using var h = new Harness();
        await h.OpenAsync();
        h.Kit.Http.Respond = async (request, ct) =>
        {
            var reply = await h.Server.RespondAsync(request, ct);
            if (request.Method != HttpMethod.Patch) return reply;
            if (failure == "untagged") { reply.Headers.ETag = null; return reply; }
            if (failure == "truncated")
            {
                reply.Content.Dispose();
                reply.Content = new StringContent("{\"enabled\":");
                return reply;
            }
            reply.Dispose();
            if (failure == "gateway") return AdminMonitorKit.Json("{}", HttpStatusCode.BadGateway);
            throw new HttpRequestException("Connection dropped after commit.");
        };
        h.Controller.SetEnabled(false);
        h.Controller.SetShowSourceGroups(false);
        await h.Controller.SaveAsync();

        Assert.Single(h.Server.Patches);
        Assert.Equal(2, h.Server.SettingsReads);
        Assert.Equal("\"s2\"", h.State.Latest!.ETag);
        Assert.Equal(h.State.Latest, h.Cache.Get(h.Authority.Epoch));
        Assert.Null(h.State.Base);
        Assert.Equal(0, h.State.Changes);
        Assert.Null(h.State.Error);
        Assert.Equal(1, h.ViewerChanges);
        Assert.Equal(1, h.LineupChanges);
        h.Controller.Discard();
        Assert.False(h.State.Shown!.Settings.Enabled);
    }

    private sealed class StalledBody : MemoryStream
    {
        public bool Started { get; private set; }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Started = true;
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SourceGroupChangesInvalidateAWarmViewerLineupEvenWithoutAnEvent(bool conflict)
    {
        using var h = new Harness();
        var tv = new TvApi(h.Kit.Client);
        using var capabilities = new LiveTvCapabilityStore(tv, h.Kit.Client);
        using var viewer = new TvReadCoordinator(tv, h.Kit.Client, capabilities, new TvServerClock());
        using var controller = new AdminLiveTvSettingsController(new AdminLiveTvSettingsApi(h.Kit.Client),
            new AdminServerSettingsApi(h.Kit.Client), h.Cache, h.Authority, lineupChanged: viewer.CaptureLineupInvalidation());
        h.Server.Settings["show_source_groups"] = true;
        Assert.Single((await viewer.Groups().GetAsync()).Items);
        await controller.OpenAsync();
        controller.SetShowSourceGroups(false);
        if (conflict) h.Server.Change("show_source_groups", false);
        await controller.SaveAsync();

        Assert.True(viewer.Groups().State.IsInvalidated);
        Assert.Empty((await viewer.Groups().GetAsync()).Items);
    }

    [Theory]
    [InlineData(422, 1)]
    [InlineData(408, 2)]
    [InlineData(500, 2)]
    public async Task ARefusedSaveShowsTheReasonAndKeepsTheEdit(int status, int expectedReads)
    {
        using var h = new Harness();
        await h.OpenAsync();
        h.Controller.SetTieBreak(AdminLiveTvSettings.Oldest);
        h.Server.PatchStatus = status;
        await h.Controller.SaveAsync();
        Assert.Equal(expectedReads, h.Server.SettingsReads);
        Assert.False(string.IsNullOrEmpty(h.State.Error));
        Assert.Equal(1, h.State.Changes);
        Assert.False(h.State.Saving);
        h.Controller.SetEnabled(false);
        Assert.Null(h.State.Error);
    }

    [Theory]
    [InlineData(false, null, "Live disabled.")]
    [InlineData(null, "restricted", "Live is restricted to permitted profiles.")]
    public async Task TheSwitchAndTheModeEachSayWhatTheyDid(bool? enabled, string? mode, string expected)
    {
        using var h = new Harness();
        await h.OpenAsync();
        if (enabled is { } value) h.Controller.SetEnabled(value);
        if (mode != null) h.Controller.SetAccessMode(mode);
        await h.Controller.SaveAsync();
        Assert.Equal([expected], h.Notices);
        Assert.Equal(1, h.ViewerChanges);
    }

    [Fact]
    public async Task RestrictingCountsEveryPageOfAccountsThatCanSignIn()
    {
        using var h = new Harness();
        h.Server.AccountPages = [[true, true, false], [true, true, true, true, true, true, true, true, true]];
        h.Server.Settings["restricted_access"] = new JsonObject { ["accounts"] = 3, ["administrators"] = 1 };
        await h.OpenAsync();
        h.Controller.SetAccessMode(AdminLiveTvSettings.Restricted);
        Assert.True(h.State.NeedsConfirmation);
        await h.Controller.ReadCountsAsync();

        var counts = h.State.Counts!;
        Assert.Equal(AdminLiveTvCountState.Ready, counts.State);
        Assert.Equal((11, 3, 1, 7), (counts.Total, counts.Accounts, counts.Administrators, counts.Lost));
        Assert.Empty(h.Server.Patches);
        Assert.Contains("GET /api/v2/admin/users?limit=200", h.Kit.Http.Requests);
        Assert.Contains("GET /api/v2/admin/users?limit=200&cursor=1", h.Kit.Http.Requests);
    }

    [Fact]
    public async Task CountsThatCannotBeReadAreSaidAndReadAgain()
    {
        using var h = new Harness();
        await h.OpenAsync();
        h.Controller.SetAccessMode(AdminLiveTvSettings.Restricted);
        h.Server.AccountStatus = 503;
        await h.Controller.ReadCountsAsync();
        Assert.Equal(AdminLiveTvCountState.Failed, h.State.Counts!.State);
        h.Server.AccountStatus = 200;
        h.Server.Settings["restricted_access"] = new JsonObject { ["accounts"] = 9, ["administrators"] = 9 };
        await h.Controller.ReadCountsAsync();
        Assert.Equal(AdminLiveTvCountState.Failed, h.State.Counts!.State);
        h.Server.Settings["restricted_access"] = new JsonObject { ["accounts"] = 2, ["administrators"] = 1 };
        await h.Controller.ReadCountsAsync();
        Assert.Equal(AdminLiveTvCountState.Failed, h.State.Counts!.State);
        h.Server.Settings["restricted_access"] = new JsonObject { ["accounts"] = 1, ["administrators"] = 1 };
        await h.Controller.ReadCountsAsync();
        Assert.Equal(AdminLiveTvCountState.Ready, h.State.Counts!.State);
        Assert.Equal(0, h.State.Counts!.Lost);

        // A server that does not give the counts cannot be answered for.
        h.Server.Settings.Remove("restricted_access");
        await h.Controller.ReadCountsAsync();
        Assert.Equal(AdminLiveTvCountState.Failed, h.State.Counts!.State);
    }

    [Fact]
    public async Task AdministratorCountMustAgreeWithTheEnabledRoles()
    {
        using var h = new Harness();
        await h.OpenAsync();
        h.Kit.Http.Respond = (request, ct) => request.RequestUri!.AbsolutePath == "/api/v2/admin/users"
            ? Task.FromResult(AdminMonitorKit.Json("""{"items":[{"enabled":true,"role":"admin"},{"enabled":true,"role":"admin"}],"page":{"has_more":false}}"""))
            : h.Server.RespondAsync(request, ct);
        await h.Controller.ReadCountsAsync();
        Assert.Equal(AdminLiveTvCountState.Failed, h.State.Counts!.State);
    }

    [Fact]
    public async Task OnlyTheNewestCountReadFillsTheQuestion()
    {
        using var h = new Harness();
        await h.OpenAsync();
        h.Controller.SetAccessMode(AdminLiveTvSettings.Restricted);
        var slow = new TaskCompletionSource();
        h.Server.HoldAccounts = slow.Task;
        h.Server.Settings["restricted_access"] = new JsonObject { ["accounts"] = 7, ["administrators"] = 1 };
        var first = h.Controller.ReadCountsAsync();
        h.Server.HoldAccounts = null;
        h.Server.Settings["restricted_access"] = new JsonObject { ["accounts"] = 2, ["administrators"] = 1 };
        h.Server.AccountPages = [Enumerable.Repeat(true, 11).ToArray()];
        await h.Controller.ReadCountsAsync();
        Assert.Equal(8, h.State.Counts!.Lost);
        slow.SetResult();
        await first;
        Assert.Equal(8, h.State.Counts!.Lost);
    }

    [Fact]
    public async Task FailedBufferReadRetriesWithoutReloadingTvSettings()
    {
        using var h = new Harness();
        h.Server.BufferStatus = 503;
        await h.OpenAsync();
        Assert.True(h.State.BufferLoadFailed);
        Assert.False(h.State.LoadFailed);
        Assert.Null(h.State.BufferETag);
        h.Controller.SetMinutes("12");
        h.Server.BufferStatus = 200;
        h.Server.Buffer = "5";
        await h.Controller.RetryBufferAsync();
        Assert.False(h.State.BufferLoadFailed);
        Assert.False(h.State.BufferLoading);
        Assert.Equal(5, h.State.BufferSeconds);
        Assert.Equal(1, h.Server.SettingsReads);
        Assert.Equal("12", h.State.MinutesText);
        await h.Controller.SetBufferAsync(10);
        Assert.Equal("\"g1\"", Assert.Single(h.Server.Puts).IfMatch);
    }

    [Fact]
    public async Task TheDefaultBufferSavesAsSoonAsItChanges()
    {
        using var h = new Harness();
        await h.OpenAsync();
        Assert.Equal(0, h.State.BufferSeconds);
        await h.Controller.SetBufferAsync(10);

        var put = Assert.Single(h.Server.Puts);
        Assert.Equal("""{"values":{"defaults.tv.live_buffer_seconds":"10"}}""", put.Body);
        Assert.Equal("\"g1\"", put.IfMatch);
        Assert.Equal(10, h.State.BufferSeconds);
        Assert.Equal("\"g2\"", h.State.BufferETag);
        Assert.Equal(["Saved the default for profiles"], h.Notices);
        Assert.Equal(1, h.ViewerChanges);
        Assert.Empty(h.Server.Patches);
        Assert.Equal(0, h.State.Changes);
    }

    [Fact]
    public async Task ABufferThatCouldNotBeSavedIsReadAgain()
    {
        using var h = new Harness();
        await h.OpenAsync();
        h.Server.PutStatus = 400;
        h.Server.Buffer = "7";
        await h.Controller.SetBufferAsync(10);
        Assert.Equal(7, h.State.BufferSeconds);
        Assert.Equal(["Failed to update setting"], h.Notices);
        Assert.False(h.State.BufferSaving);
    }

    [Theory]
    [InlineData(404)]
    [InlineData(405)]
    [InlineData(501)]
    public async Task AServerWithoutLiveAdministrationIsNotAskedAgain(int status)
    {
        using var h = new Harness();
        h.Server.SettingsStatus = status;
        await h.OpenAsync();
        Assert.True(h.State.Unsupported);
        var asked = h.Server.SettingsReads;
        h.Clock.Advance(TimeSpan.FromMinutes(5));
        await h.Controller.TickAsync();
        Assert.Equal(asked, h.Server.SettingsReads);
    }

    [Fact]
    public async Task DefinitivePageAnswerReplacesTransientShellProbe()
    {
        using var h = new Harness();
        using var owner = h.Authority.Capture();
        h.Server.SettingsStatus = 500;
        await h.Availability.ProbeAsync(owner);
        Assert.True(h.Availability.Current);
        var changes = 0;
        h.Availability.Changed += () => changes++;
        h.Server.SettingsStatus = 404;
        await h.OpenAsync();
        Assert.True(h.State.Unsupported);
        Assert.False(h.Availability.Current);
        Assert.Equal(1, changes);
    }

    [Fact]
    public async Task AFailedFirstReadCanBeRetried()
    {
        using var h = new Harness();
        h.Server.SettingsStatus = 503;
        await h.OpenAsync();
        Assert.True(h.State.LoadFailed);
        h.Server.SettingsStatus = 200;
        await h.Controller.RetryLoadAsync();
        Assert.False(h.State.LoadFailed);
        Assert.NotNull(h.State.Shown);
    }

    [Fact]
    public async Task WhatPlaysNowIsReadEveryThirtySecondsOnlyWhileLiveChannelsAreOn()
    {
        using var h = new Harness();
        await h.OpenAsync();
        Assert.Equal(1, h.Server.StreamReads);
        await h.Controller.TickAsync();
        Assert.Equal(1, h.Server.StreamReads);
        h.Clock.Advance(TimeSpan.FromSeconds(30));
        await h.Controller.TickAsync();
        Assert.Equal(2, h.Server.StreamReads);
        // Both switches on: the settings are not polled.
        h.Clock.Advance(TimeSpan.FromMinutes(5));
        var reads = h.Server.SettingsReads;
        await h.Controller.TickAsync();
        Assert.Equal(reads, h.Server.SettingsReads);

        h.Server.StreamStatus = 503;
        h.Clock.Advance(TimeSpan.FromSeconds(30));
        await h.Controller.TickAsync();
        var failed = h.Server.StreamReads;
        h.Clock.Advance(TimeSpan.FromSeconds(30));
        await h.Controller.TickAsync();
        Assert.Equal(failed, h.Server.StreamReads);
        h.Clock.Advance(TimeSpan.FromSeconds(30));
        await h.Controller.TickAsync();
        Assert.Equal(failed + 1, h.Server.StreamReads);
    }

    [Fact]
    public async Task APreviewFromBeforeLiveStoppedCannotReplaceOrDelayTheFreshPreview()
    {
        using var h = new Harness();
        await h.OpenAsync();
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Kit.Http.Respond = async (request, ct) =>
        {
            var reply = await h.Server.RespondAsync(request, ct);
            if (request.RequestUri!.AbsolutePath != "/api/v2/admin/tv/streams" || h.Server.StreamReads != 2) return reply;
            reply.Dispose();
            await hold.Task.WaitAsync(ct);
            return AdminMonitorKit.Json("""{"ingests":[{"id":"stopped"}]}""");
        };
        h.Clock.Advance(AdminLiveTvSettingsController.PreviewEvery);
        var old = h.Controller.TickAsync();
        Assert.Equal(2, h.Server.StreamReads);
        h.Controller.SetLiveEnabled(false);
        await h.Controller.SaveAsync();
        Assert.Null(h.State.Streams);
        h.Controller.SetLiveEnabled(true);
        await h.Controller.SaveAsync();
        Assert.Equal(3, h.Server.StreamReads);
        var fresh = h.State.Streams;
        Assert.NotNull(fresh);
        h.Clock.Advance(AdminLiveTvSettingsController.PreviewEvery);
        hold.SetResult();
        await old;
        Assert.Same(fresh, h.State.Streams);
        await h.Controller.TickAsync();
        Assert.Equal(4, h.Server.StreamReads);
    }

    [Fact]
    public async Task WhileLiveIsOffNothingPlayingIsReadAndTheSettingsAreReadEveryMinute()
    {
        using var h = new Harness();
        h.Server.Settings["live_enabled"] = false;
        await h.OpenAsync();
        Assert.Equal(0, h.Server.StreamReads);
        h.Server.Settings["live_enabled"] = true;
        h.Clock.Advance(TimeSpan.FromSeconds(60));
        await h.Controller.TickAsync();
        Assert.True(h.State.LiveOn);
        await h.Controller.TickAsync();
        Assert.Equal(1, h.Server.StreamReads);
    }

    [Fact]
    public async Task ABuildWithoutLiveChannelsIsNotAskedForStreamsAgain()
    {
        using var h = new Harness();
        h.Server.StreamStatus = 501;
        await h.OpenAsync();
        h.Clock.Advance(TimeSpan.FromMinutes(10));
        await h.Controller.TickAsync();
        Assert.Equal(1, h.Server.StreamReads);
    }

    [Fact]
    public async Task APageOpenedAgainDrawsTheLastAnswerAtOnce()
    {
        using var h = new Harness();
        await h.OpenAsync();
        using var again = new Harness(h.Server, h);
        var hold = new TaskCompletionSource();
        h.Server.HoldSettings = hold.Task;
        var open = again.Controller.OpenAsync();
        Assert.NotNull(again.State.Shown);
        Assert.False(again.State.Loading);
        hold.SetResult();
        await open;
    }

    [Theory]
    [InlineData(200)]
    [InlineData(404)]
    [InlineData(500)]
    public async Task AnOlderReadCannotReplaceASaveOrItsCachedValidator(int status)
    {
        using var h = new Harness();
        await h.OpenAsync();
        using var again = new Harness(h.Server, h);
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Server.HoldSettings = hold.Task;
        h.Server.SettingsStatus = status;
        var open = again.OpenAsync();
        Assert.Equal(2, h.Server.SettingsReads);
        again.Controller.SetMinutes("12");
        await again.Controller.SaveAsync();
        hold.SetResult();
        await open;

        Assert.False(again.State.Unsupported);
        Assert.Null(again.Availability.Current);
        Assert.Equal("12", again.State.MinutesText);
        Assert.Equal("\"s2\"", again.State.Latest!.ETag);
        Assert.Equal(again.State.Latest, h.Cache.Get(h.Authority.Epoch));
    }

    [Theory]
    [InlineData("discard")]
    [InlineData("save")]
    [InlineData("read")]
    public async Task MissingRouteDuringCachedEditWaitsForDiscardOrASupersedingAnswer(string action)
    {
        using var h = new Harness();
        await h.OpenAsync();
        using var again = new Harness(h.Server, h);
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Server.HoldSettings = hold.Task;
        h.Server.SettingsStatus = 404;
        var open = again.OpenAsync();
        again.Controller.SetMinutes("12");
        hold.SetResult();
        await open;

        Assert.Null(again.Availability.Current);
        Assert.False(again.State.Unsupported);
        Assert.True(again.State.CanSave);
        Assert.Equal("12", again.State.MinutesText);
        Assert.Equal("\"s1\"", again.State.Base!.ETag);
        Assert.True(again.State.LiveOn);
        if (action == "read")
        {
            h.Server.SettingsStatus = 200;
            again.Controller.SetAccessMode(AdminLiveTvSettings.Restricted);
            await again.Controller.ReadCountsAsync();
            Assert.Equal(AdminLiveTvCountState.Ready, again.State.Counts!.State);
            again.Controller.Discard();
            Assert.False(again.State.Unsupported);
            Assert.Null(again.Availability.Current);
        }
        else if (action == "save")
        {
            await again.Controller.SaveAsync();
            Assert.Equal(0, again.State.Changes);
            Assert.False(again.State.Unsupported);
            Assert.Null(again.Availability.Current);
        }
        else
        {
            again.Controller.Discard();
            Assert.True(again.State.Unsupported);
            Assert.Null(again.State.Shown);
            Assert.False(again.Availability.Current);
        }
    }

    [Fact]
    public async Task MissingRouteDuringBufferWriteIsReportedWhenTheWriteFinishes()
    {
        using var h = new Harness();
        await h.OpenAsync();
        using var again = new Harness(h.Server, h);
        var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var write = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Server.HoldSettings = read.Task;
        h.Server.SettingsStatus = 405;
        h.Kit.Http.Respond = async (request, ct) =>
        {
            if (request.Method == HttpMethod.Put) await write.Task.WaitAsync(ct);
            return await h.Server.RespondAsync(request, ct);
        };
        var open = again.OpenAsync();
        var saving = again.Controller.SetBufferAsync(5);
        read.SetResult();
        await open;
        Assert.True(again.State.LiveOn);
        Assert.True(again.State.BufferSaving);
        Assert.Null(again.Availability.Current);
        write.SetResult();
        await saving;
        Assert.Equal(5, again.State.BufferSeconds);
        Assert.True(again.State.Unsupported);
        Assert.False(again.Availability.Current);
    }

    private sealed class Harness : IDisposable
    {
        public AdminMonitorKit Kit { get; }
        public Server Server { get; }
        public Clock Clock { get; }
        public AdminMonitorAuthority Authority { get; }
        public AdminTvAvailability Availability { get; }
        public AdminLiveTvSettingsCache Cache { get; }
        public AdminLiveTvSettingsController Controller { get; }
        public AdminLiveViewersStore Monitor { get; }
        public List<string> Notices { get; } = [];
        public int ViewerChanges { get; private set; }
        public int LineupChanges { get; private set; }
        public AdminLiveTvSettingsState State => Controller.State;
        private readonly bool _owns;

        public Harness(Server? server = null, Harness? shared = null)
        {
            Server = server ?? new Server();
            _owns = shared == null;
            Kit = shared?.Kit ?? AdminMonitorKit.Create();
            Clock = shared?.Clock ?? new Clock();
            Authority = shared?.Authority ?? new AdminMonitorAuthority(Kit.Client, Kit.Auth);
            Availability = shared?.Availability ?? new AdminTvAvailability(Kit.Client, Authority);
            Cache = shared?.Cache ?? new AdminLiveTvSettingsCache(Clock);
            Kit.Http.Respond = Server.RespondAsync;
            Monitor = new(new AdminLiveViewersApi(Kit.Client, new AdminMonitorApi(Kit.Client)), Authority);
            Controller = new(new AdminLiveTvSettingsApi(Kit.Client), new AdminServerSettingsApi(Kit.Client), Cache, Authority,
                () => ViewerChanges++, Clock, lineupChanged: () => LineupChanges++, availability: Availability, liveViewers: Monitor);
            Controller.Notice += notice => Notices.Add(notice.Text);
        }

        public Task OpenAsync() => Controller.OpenAsync();

        public void Dispose()
        {
            Controller.Dispose();
            Monitor.Dispose();
            if (!_owns) return;
            Authority.Dispose();
            Kit.Dispose();
        }
    }

    private sealed class Clock : TimeProvider
    {
        private long _ticks = TimeSpan.TicksPerHour;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public void Advance(TimeSpan by) => _ticks += by.Ticks;
    }

    private sealed class Server
    {
        public JsonObject Settings { get; } = new()
        {
            ["enabled"] = true, ["live_enabled"] = true, ["timeshift_window_seconds"] = 1800, ["scratch_max_bytes"] = 1,
            ["restricted_access"] = new JsonObject { ["accounts"] = 1, ["administrators"] = 1 },
        };
        public List<(string Body, string IfMatch)> Patches { get; } = [];
        public List<(string Body, string IfMatch)> Puts { get; } = [];
        public bool[][] AccountPages { get; set; } = [[true, true]];
        public string Buffer { get; set; } = "0";
        public int SettingsStatus { get; set; } = 200;
        public int BufferStatus { get; set; } = 200;
        public int PatchStatus { get; set; } = 200;
        public int PutStatus { get; set; } = 200;
        public int AccountStatus { get; set; } = 200;
        public int StreamStatus { get; set; } = 200;
        public int SettingsReads { get; private set; }
        public int StreamReads { get; private set; }
        public Task? HoldAccounts { get; set; }
        public Task? HoldSettings { get; set; }
        private int _version = 1;
        private int _generalVersion = 1;

        public void Change(string member, JsonNode value)
        {
            Settings[member] = value;
            _version++;
        }

        public async Task<HttpResponseMessage> RespondAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct);
            var ifMatch = request.Headers.TryGetValues("If-Match", out var values) ? string.Join(",", values) : "";
            if (path == AdminLiveTvSettingsControllerTests.Settings && request.Method == HttpMethod.Get)
            {
                SettingsReads++;
                var answer = SettingsStatus == 200 ? Tagged(Settings.ToJsonString(), $"\"s{_version}\"") : Problem(SettingsStatus);
                if (HoldSettings is { } held) await held.WaitAsync(ct);
                return answer;
            }
            if (path == AdminLiveTvSettingsControllerTests.Settings && request.Method == HttpMethod.Patch)
            {
                Patches.Add((body, ifMatch));
                if (PatchStatus != 200) return Problem(PatchStatus);
                if (ifMatch != $"\"s{_version}\"") return Problem(412);
                foreach (var (name, value) in JsonNode.Parse(body)!.AsObject()) Settings[name] = value?.DeepClone();
                _version++;
                return Tagged(Settings.ToJsonString(), $"\"s{_version}\"");
            }
            if (path == "/api/v2/admin/users")
            {
                var pages = AccountPages;
                if (HoldAccounts is { } held) await held.WaitAsync(ct);
                if (AccountStatus != 200) return Problem(AccountStatus);
                var query = request.RequestUri.Query;
                var index = query.Contains("cursor=") ? int.Parse(query[(query.IndexOf("cursor=", StringComparison.Ordinal) + 7)..]) : 0;
                var page = new JsonObject { ["has_more"] = index + 1 < pages.Length };
                if (index + 1 < pages.Length) page["next_cursor"] = (index + 1).ToString();
                var items = new JsonArray();
                foreach (var enabled in pages[index]) items.Add((JsonNode)new JsonObject { ["enabled"] = enabled });
                return Tagged(new JsonObject { ["items"] = items, ["page"] = page }.ToJsonString(), null);
            }
            if (path == "/api/v2/admin/settings/effective")
                return BufferStatus == 200 ? Tagged(new JsonObject { [AdminLiveTvSettingsController.BufferKey] = Buffer }.ToJsonString(), $"\"g{_generalVersion}\"") : Problem(BufferStatus);
            if (path == "/api/v2/admin/settings" && request.Method == HttpMethod.Put)
            {
                Puts.Add((body, ifMatch));
                if (PutStatus != 200) return Problem(PutStatus);
                _generalVersion++;
                var sent = JsonNode.Parse(body)!["values"]!.DeepClone();
                return Tagged(new JsonObject { ["values"] = sent, ["restart_required"] = false }.ToJsonString(), $"\"g{_generalVersion}\"");
            }
            if (path == "/api/v2/tv/groups") return Tagged(Settings["show_source_groups"]!.GetValue<bool>()
                ? """{"items":[{"name":"News","channel_count":1}],"page":{"has_more":false},"lineup_revision":"one"}"""
                : """{"items":[],"page":{"has_more":false},"lineup_revision":"two"}""", null);
            if (path == "/api/v2/admin/tv/sources") return Tagged("""{"items":[{"id":"src-1","name":"Antenna"}]}""", null);
            if (path == "/api/v2/admin/tv/streams")
            {
                StreamReads++;
                return StreamStatus == 200 ? Tagged("""{"ingests":[],"viewers":[],"resting":[],"first_to_stop":[]}""", null) : Problem(StreamStatus);
            }
            return Problem(404);
        }

        private static HttpResponseMessage Tagged(string json, string? etag)
        {
            var response = AdminMonitorKit.Json(json);
            if (etag != null) response.Headers.TryAddWithoutValidation("ETag", etag);
            return response;
        }

        private static HttpResponseMessage Problem(int status) => AdminMonitorKit.Json(
            "{\"type\":\"https://silo.test/problems/refused\",\"title\":\"Refused\",\"status\":" + status + "}", (HttpStatusCode)status);
    }
}
