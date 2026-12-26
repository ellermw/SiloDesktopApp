using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services.WatchCompanion;
using static SiloPlayer.Tests.FakeCompanionApi;

namespace SiloPlayer.Tests;

public sealed class WatchCompanionSessionTests : IDisposable
{
    private const string NotStarted = "not_started", PreparingState = "preparing", Off = "off";
    private readonly CompanionHarness _player = new();
    private FakeCompanionApi Api => _player.Api;
    private WatchCompanionSession Session => _player.Session;
    private WatchCompanionView View => _player.View;

    public void Dispose() => _player.Dispose();

    private int RecapsOf(string kind) => Api.Recaps.Count(request => request.Kind == kind);
    private void Open(CompanionTab tab)
    {
        if (!View.Open) Session.Toggle();
        Session.SelectTab(tab);
    }

    // -- The gate --

    public static TheoryData<string, bool> Closed => new() { { "disabled", true }, { "not_configured", true }, { "unsupported", true }, { "available", false } };

    [Theory]
    [MemberData(nameof(Closed))]
    public void NothingShowsOrIsReadWithoutTheCapability(string state, bool allowed)
    {
        Api.OnCapability = () => Task.FromResult(Capability(state: state, allowed: allowed));
        _player.Start();
        Session.Toggle();
        _player.HoldPause(200);
        _player.Advance(120);
        Assert.Same(WatchCompanionView.Hidden, View);
        Assert.Equal(1, Api.CapabilityReads);
        Assert.Empty(Api.SectionReads);
        Assert.Empty(Api.LineReads);
        Assert.Empty(Api.Recaps);
    }

    [Fact]
    public void WithoutAProviderTheCompanionIsJustSaidAlone()
    {
        Api.OnCapability = () => Task.FromResult(Capability(recaps: false, ask: null));
        _player.Start();
        Session.Toggle();
        Assert.Equal((CompanionTabs.JustSaid, CompanionTab.JustSaid), (View.Tabs, View.ActiveTab));
        Session.Close();
        _player.HoldPause(1213);
        Assert.Equal(new CompanionPauseCard(null, null, new(1, "The tide turns soon.")), View.Card);
        Assert.Empty(Api.SectionReads);
        Assert.Empty(Api.Recaps);
    }

    [Fact]
    public void RecapsAndAskWaitForAnAnswerOfThisPlay()
    {
        var read = new TaskCompletionSource<WatchCompanionSections>();
        Api.OnSections = _ => read.Task;
        _player.Start();
        Session.Toggle();
        Assert.Equal(CompanionTabs.JustSaid, View.Tabs);
        Assert.Empty(Api.Recaps);
        read.SetResult(Sections());
        Assert.Equal([CompanionTab.Previously, CompanionTab.SoFar, CompanionTab.JustSaid, CompanionTab.Ask], View.Tabs.InOrder());
        Assert.Equal(CompanionTab.JustSaid, View.ActiveTab);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ALibraryThatIsOffOrUnknownOffersJustSaidAlone(bool answered)
    {
        Api.OnSections = _ => answered ? Task.FromResult(Sections(Section(Off), Section(Off)))
            : Task.FromException<WatchCompanionSections>(Refused(404));
        _player.Start();
        Session.Toggle();
        _player.Advance(60);
        Assert.Equal(CompanionTabs.JustSaid, View.Tabs);
        Assert.Null(View.Chip);
        Assert.Empty(Api.Recaps);
        Assert.Single(Api.SectionReads);
    }

    [Fact]
    public void ALaterReadDecidesOnlyWhenItAnswers()
    {
        Api.OnSections = _ => Api.SectionReads.Count switch
        {
            1 => Task.FromResult(Sections(Section(NotStarted), LastSeason(PreparingState))),
            <= 4 => Task.FromException<WatchCompanionSections>(Refused(503)),
            _ => Task.FromResult(Sections(Section(Off), Section(Off))),
        };
        Api.OnRecap = _ => Task.FromException<WatchRecapSection>(Refused(409));
        _player.Start();
        Open(CompanionTab.Previously);
        Assert.Equal(RecapNotice.Failed, View.Previously!.Notice);

        // The poll and its two retries fail: recaps stay, and the refused recap is not asked for again.
        _player.Advance(3 + 1 + 2);
        Assert.Equal(4, Api.SectionReads.Count);
        Assert.True(View.Tabs.Has(CompanionTab.Previously));
        Assert.Single(Api.Recaps);

        _player.Advance(3);
        Assert.Equal(CompanionTabs.JustSaid, View.Tabs);
        Assert.Equal(CompanionTab.JustSaid, View.ActiveTab);
    }

    [Fact]
    public void AMovieHasNoPreviouslyOn()
    {
        Api.OnSections = _ => Task.FromResult(Sections(Section("empty", "not_an_episode")));
        _player.Start();
        Session.Toggle();
        Assert.True(View.Movie);
        Assert.Equal([CompanionTab.SoFar, CompanionTab.JustSaid, CompanionTab.Ask], View.Tabs.InOrder());
    }

    [Fact]
    public void TheCapabilityIsKeptForAMinuteAndSharedByEveryoneWhoAsks()
    {
        var reply = new TaskCompletionSource<WatchCompanionCapability>();
        Api.OnCapability = () => reply.Task;
        var both = Task.WhenAll(_player.Capabilities.GetAsync(CompanionHarness.Owner), _player.Capabilities.GetAsync(CompanionHarness.Owner));
        reply.SetResult(Capability());
        Assert.True(both.IsCompletedSuccessfully);
        _player.Start();
        Assert.Equal(1, Api.CapabilityReads);

        _player.Advance(61);
        Session.SetPlay(CompanionHarness.Play(file: 2));
        Assert.Equal(2, Api.CapabilityReads);
        _player.Capabilities.Invalidate();
        Session.SetPlay(CompanionHarness.Play(file: 3));
        Assert.Equal(3, Api.CapabilityReads);
        _ = _player.Capabilities.GetAsync(CompanionHarness.Owner with { IdentityGeneration = 9 });
        Assert.Equal(4, Api.CapabilityReads);
    }

    [Fact]
    public void AMinimizedPlayerShowsAndPollsNothingAndReturnsAsItWas()
    {
        Api.OnSections = _ => Task.FromResult(Sections(Section(PreparingState)));
        _player.Start();
        Open(CompanionTab.Previously);
        Session.SetEnabled(false);
        Assert.Same(WatchCompanionView.Hidden, View);
        var reads = Api.SectionReads.Count;
        _player.Advance(60);
        Assert.Equal(reads, Api.SectionReads.Count);
        Session.SetEnabled(true);
        Assert.Equal((true, CompanionTab.Previously), (View.Open, View.ActiveTab));
        Assert.True(Api.SectionReads.Count > reads);
    }

    // -- Just said --

    [Fact]
    public void JustSaidReadsTheLinesBeforeTheMomentThePanelOpened()
    {
        Session.SetSubtitleLanguage("eng");
        _player.Start(1213.8);
        Session.Toggle();
        Assert.Equal((1213, "en"), Assert.Single(Api.LineReads));
        Assert.Equal(JustSaidBody.Lines, View.JustSaid!.Body);

        // Playing on, and replaying a line, leave the list as it was.
        Session.ReplayLine(View.JustSaid.Answer!.Lines[0]);
        Assert.Equal((1199d, null), Assert.Single(_player.Seeks));
        _player.At(1199);
        Assert.Equal(1213, View.JustSaid!.At);
        Assert.Single(Api.LineReads);

        Session.SelectTab(CompanionTab.SoFar);
        _player.At(1300);
        Session.SelectTab(CompanionTab.JustSaid);
        Assert.Equal((1300, "en"), Api.LineReads[^1]);
        Session.SetSubtitleLanguage("not a language!");
        Assert.Equal((1300, null), Api.LineReads[^1]);
    }

    [Fact]
    public void JustSaidPollsWhileTheSubtitlesAreReadAndStopsWhenClosed()
    {
        Api.OnLines = _ => Task.FromResult(new WatchDialogueLines { State = PreparingState });
        _player.Start();
        Session.Toggle();
        Assert.Equal(JustSaidBody.Preparing, View.JustSaid!.Body);
        _player.Advance(6);
        Assert.Equal(3, Api.LineReads.Count);
        Session.Close();
        _player.Advance(60);
        Assert.Equal(3, Api.LineReads.Count);
    }

    [Fact]
    public void JustSaidSaysWhatItCannotShow()
    {
        Assert.Equal(JustSaidBody.Preparing, new CompanionJustSaid(1, null, false).Body);
        Assert.Equal(JustSaidBody.Failed, new CompanionJustSaid(1, Lines("x"), true).Body);
        Assert.Equal(JustSaidBody.Failed, new CompanionJustSaid(1, new() { State = "failed" }, false).Body);
        Assert.Equal(JustSaidBody.NoSubtitles, new CompanionJustSaid(1, new() { State = "no_subtitles" }, false).Body);
        Assert.Equal(JustSaidBody.Empty, new CompanionJustSaid(1, Lines(), false).Body);
        Assert.Equal("en", new CompanionJustSaid(1, new() { State = "ready", Fallback = true, Language = "en" }, false).FallbackLanguage);
        Assert.Null(new CompanionJustSaid(1, Lines("x"), false).FallbackLanguage);
    }

    [Fact]
    public void AGuestCannotSeek()
    {
        _player.Start();
        Session.SetRoom(inRoom: true, canSeek: false);
        Session.Toggle();
        Assert.False(View.CanSeek);
        Session.ReplayLine(View.JustSaid!.Answer!.Lines[0]);
        Session.JumpTo(new() { StartSeconds = 10 });
        Assert.Empty(_player.Seeks);
    }

    // -- Previously on --

    [Fact]
    public void ARecapIsAskedForOnceAfterTheFirstAcceptedReportOfPlay()
    {
        Api.OnSections = _ => Task.FromResult(Sections(Section(NotStarted), LastSeason(NotStarted)));
        _player.Start(accepted: false);
        Session.NoteProgressAccepted(new("session-1", 30, true, 1));
        Session.NoteProgressAccepted(CompanionHarness.Playing(30, "session-0"));
        Assert.Empty(Api.Recaps);

        Session.NoteProgressAccepted(CompanionHarness.Playing(31));

        Assert.Equal(["previously", "last_season"], Api.Recaps.Select(request => request.Kind));
        Assert.All(Api.Recaps, request => Assert.Equal((CompanionHarness.Attempt, CompanionHarness.File, null, "en"),
            (request.AttemptId, request.FileId, request.AtSeconds, request.AppLanguage)));
        Session.NoteProgressAccepted(CompanionHarness.Playing(38));
        Session.Reload();
        Assert.Equal(2, Api.Recaps.Count);

        // Another attempt at the same file asks in its own name, once the server has heard of it.
        Session.SetPlay(CompanionHarness.Play(attempt: "attempt-2", session: "session-2"));
        Assert.Equal(2, Api.Recaps.Count);
        Session.NoteProgressAccepted(CompanionHarness.Playing(40, "session-2"));
        Assert.Equal(4, Api.Recaps.Count);
        Assert.Equal("attempt-2", Api.Recaps[^1].AttemptId);
    }

    [Fact]
    public void ABusyServerIsAskedAgainTwiceAfterItsWaitAndARefusalNever()
    {
        Api.OnSections = _ => Task.FromResult(Sections(Section(NotStarted)));
        Api.OnRecap = _ => Task.FromException<WatchRecapSection>(Refused(503, Api.Recaps.Count == 1 ? 10 : null));
        _player.Start();
        Open(CompanionTab.Previously);
        Assert.Equal(RecapNotice.Preparing, View.Previously!.Notice);
        _player.Advance(9);
        Assert.Single(Api.Recaps);
        _player.Advance(1);
        Assert.Equal(2, Api.Recaps.Count);
        _player.Advance(2);
        Assert.Equal(3, Api.Recaps.Count);
        Assert.Equal(RecapNotice.Failed, View.Previously!.Notice);
        _player.Advance(120);
        Assert.Equal(3, Api.Recaps.Count);
    }

    [Fact]
    public void AWaitingRecapRequestEndsWithThePlay()
    {
        Api.OnSections = _ => Task.FromResult(Sections(Section(NotStarted)));
        Api.OnRecap = _ => Task.FromException<WatchRecapSection>(Refused(503));
        _player.Start();
        Session.SetPlay(null);
        _player.Advance(60);
        Assert.Single(Api.Recaps);
    }

    [Fact]
    public void ARecapWhoseWriterIsLostReadsAsFailed()
    {
        // The server accepted the request, and still says nothing is being written.
        Api.OnSections = request => Task.FromResult(Sections(Section(NotStarted), soFar: request.AtSeconds == null ? null : SoFar(NotStarted)));
        _player.Start(1213);
        _player.HoldPause(1213);
        Assert.Equal((1, 1), (RecapsOf("previously"), RecapsOf("so_far")));
        Open(CompanionTab.Previously);
        Assert.Equal(RecapNotice.Failed, View.Previously!.Notice);
        Open(CompanionTab.SoFar);
        Assert.Equal(SoFarBody.Failed, View.SoFar!.Body);
        Assert.Equal(2, Api.Recaps.Count);
    }

    [Fact]
    public void ARecapBeingWrittenIsReadAgainUntilItIsReady()
    {
        Api.OnSections = _ => Task.FromResult(Sections(Api.SectionReads.Count == 1 ? Section(PreparingState) : Previously()));
        _player.Start();
        Open(CompanionTab.Previously);
        Assert.Equal((RecapNotice.Preparing, false), (View.Previously!.Notice, View.Previously.SummaryShown));
        _player.Advance(3);
        var shown = View.Previously!;
        Assert.Equal((RecapNotice.None, true, new RecapSpan(2, 3, 5)), (shown.Notice, shown.SummaryShown, shown.Span!.Value));
        _player.Advance(60);
        Assert.Equal(2, Api.SectionReads.Count);
        Assert.Empty(Api.Recaps);
    }

    [Fact]
    public void NobodyWaitingMeansNoPoll()
    {
        Api.OnSections = _ => Task.FromResult(Sections(Section(PreparingState)));
        _player.Start(400);
        _player.Advance(60);
        Assert.Single(Api.SectionReads);
        // The answer is an old one by the time the tab opens.
        Open(CompanionTab.Previously);
        Assert.Equal(2, Api.SectionReads.Count);
        _player.Advance(3);
        Assert.Equal(3, Api.SectionReads.Count);
    }

    [Fact]
    public void ATitleThatIsGoneEndsTheWait()
    {
        Api.OnSections = _ => Api.SectionReads.Count == 1 ? Task.FromResult(Sections(Section(PreparingState)))
            : Task.FromException<WatchCompanionSections>(Refused(404));
        _player.Start();
        _player.Advance(30);
        Assert.Equal(2, Api.SectionReads.Count);
    }

    [Theory]
    [InlineData("empty", "nothing_earlier", RecapNotice.NothingEarlier)]
    [InlineData("empty", "not_a_premiere", RecapNotice.NotAPremiere)]
    [InlineData("failed", null, RecapNotice.Failed)]
    [InlineData("off", null, RecapNotice.Off)]
    public void ASectionWithoutARecapSaysWhy(string state, string? reason, RecapNotice notice)
    {
        Api.OnSections = _ => Task.FromResult(Sections(Section(state, reason)));
        _player.Start();
        Open(CompanionTab.Previously);
        Assert.Equal((notice, null), (View.Previously!.Notice, View.Previously.LastSeason));
        Assert.False(View.Previously.SummaryShown);
    }

    [Fact]
    public void LastSeasonIsReadOnlyOnceItsGroupIsOpen()
    {
        Api.OnSections = request => Task.FromResult(Sections(lastSeason: LastSeason(opened: request.OpenLastSeason)));
        _player.Start();
        Open(CompanionTab.Previously);
        var closed = View.Previously!.LastSeason!;
        Assert.Equal((false, 3, null), (closed.Open, closed.Range!.EpisodeCount, closed.Section));
        Assert.DoesNotContain(Api.SectionReads, request => request.OpenLastSeason);
        Assert.False(View.Previously.SummaryShown);

        Session.SetLastSeasonOpen(true);

        Assert.Equal("The ship left port.", View.Previously!.LastSeason!.Section!.Bullets![0].Text);
        Assert.True(View.Previously.SummaryShown);
        Assert.Single(Api.SectionReads, request => request.OpenLastSeason);
    }

    [Fact]
    public void AnOpenedLastSeasonFollowsTheRecapThatWasAskedForLater()
    {
        var state = NotStarted;
        Api.OnSections = request => Task.FromResult(Sections(lastSeason: LastSeason(state, state == "ready" && request.OpenLastSeason)));
        Api.OnRecap = _ => { state = PreparingState; return Task.FromResult(Section(PreparingState)); };
        _player.Start(accepted: false);
        Open(CompanionTab.Previously);
        Session.SetLastSeasonOpen(true);
        Assert.Equal(RecapNotice.Preparing, View.Previously!.LastSeason!.Notice);

        Session.NoteProgressAccepted(CompanionHarness.Playing(31));
        state = "ready";
        _player.Advance(6);

        Assert.Equal("The ship left port.", View.Previously!.LastSeason!.Section!.Bullets![0].Text);
        Assert.Equal(1, RecapsOf("last_season"));
    }

    [Fact]
    public void ATranslationIsStartedOnceAndTheOriginalReplacesItOnlyWhenItArrived()
    {
        var state = NotStarted;
        var original = new TaskCompletionSource<WatchCompanionSections>();
        Api.OnSections = request => request.Original ? original.Task
            : Task.FromResult(Sections(Translated(Previously(state == "ready" ? "Translated." : "Original."), state)));
        Api.OnRecap = _ => { state = PreparingState; return Task.FromResult(Section("ready")); };
        _player.Start();
        Open(CompanionTab.Previously);
        Assert.Equal(1, RecapsOf("previously"));
        Assert.Equal(RecapTranslationState.Translating, View.Previously!.Translation.State);

        state = "ready";
        _player.Advance(3);
        Assert.Equal(new RecapTranslation(RecapTranslationState.Translated, "fr"), View.Previously!.Translation);
        Session.ToggleOriginalPreviously();
        Assert.Equal("Translated.", View.Previously!.Section!.Bullets![0].Text);
        Assert.Equal(RecapTranslationState.Translated, View.Previously.Translation.State);
        original.SetResult(Sections(Previously("Original.")));
        Assert.Equal("Original.", View.Previously!.Section!.Bullets![0].Text);
        Assert.Equal(RecapTranslationState.Original, View.Previously.Translation.State);
        Session.ToggleOriginalPreviously();
        Assert.Equal("Translated.", View.Previously!.Section!.Bullets![0].Text);
        Assert.Equal(1, RecapsOf("previously"));
    }

    [Fact]
    public void AnOriginalThatCannotBeLoadedSaysSoAndIsReadAgainOnTheNextTap()
    {
        Api.OnSections = request => request.Original ? Task.FromException<WatchCompanionSections>(Refused(404))
            : Task.FromResult(Sections(Translated(Previously("Translated."), "ready")));
        _player.Start();
        Open(CompanionTab.Previously);
        Session.ToggleOriginalPreviously();
        Assert.Equal(new RecapTranslation(RecapTranslationState.Translated, "fr", OriginalFailed: true), View.Previously!.Translation);
        Assert.Equal("Translated.", View.Previously.Section!.Bullets![0].Text);
        Session.ToggleOriginalPreviously();
        Assert.Equal(2, Api.SectionReads.Count(request => request.Original));
        // Leaving the tab starts it over.
        Session.SelectTab(CompanionTab.JustSaid);
        Session.SelectTab(CompanionTab.Previously);
        Assert.False(View.Previously!.Translation.OriginalFailed);
    }

    [Fact]
    public void EarlierEpisodesPageFromTheServersCursorAndKeepTheirRowsWhenAPageFails()
    {
        WatchEarlierEpisode Episode(int number) => new() { Episode = new() { Id = $"e{number}", Season = 1, Number = number }, Synopsis = $"Episode {number}." };
        Api.OnEarlier = cursor => (cursor, Api.EarlierReads.Count) switch
        {
            (null, _) => Task.FromResult(new WatchEarlierEpisodes { Items = [Episode(4), Episode(3)], Page = new() { HasMore = true, NextCursor = "c1" } }),
            (_, 2) => Task.FromException<WatchEarlierEpisodes>(Refused(404)),
            _ => Task.FromResult(new WatchEarlierEpisodes { Items = [Episode(2)], Page = new() { HasMore = false } }),
        };
        _player.Start();
        Open(CompanionTab.Previously);
        Session.ShowEarlier();
        Assert.Equal([4, 3], View.Previously!.Earlier!.Items.Select(item => item.Episode.Number));
        Session.ReadMoreEarlier();
        Assert.Equal((2, true, true), (View.Previously!.Earlier!.Items.Count, View.Previously.Earlier.Failed, View.Previously.Earlier.HasMore));
        Session.ReadMoreEarlier();
        Assert.Equal([4, 3, 2], View.Previously!.Earlier!.Items.Select(item => item.Episode.Number));
        Assert.Equal((false, false), (View.Previously.Earlier.Failed, View.Previously.Earlier.HasMore));
        Session.ReadMoreEarlier();
        Assert.Equal([null, "c1", "c1"], Api.EarlierReads);
        Session.BackToRecap();
        Assert.Null(View.Previously!.Earlier);
        Session.ShowEarlier();
        Assert.Equal(3, Api.EarlierReads.Count);
        // An access change reads the pages on screen again.
        Session.AccessChanged();
        Assert.Equal(2, View.Previously!.Earlier!.Items.Count);
    }

    // -- The chip --

    [Fact]
    public void TheChipNamesTheEpisodesAndGivesWay()
    {
        Api.OnSections = _ => Task.FromResult(Sections(Previously()));
        _player.Start(accepted: false);
        Assert.Null(View.Chip);
        Session.NoteProgressAccepted(CompanionHarness.Playing(30));
        Assert.Equal(new CompanionChip(false, new RecapSpan(2, 3, 5), null), View.Chip);

        Session.SetOverlayShowing(true);
        Assert.Null(View.Chip);
        Session.SetOverlayShowing(false);
        _player.At(180);
        Assert.Null(View.Chip);
        _player.At(179);
        Assert.NotNull(View.Chip);
        Session.OpenChip();
        Assert.Null(View.Chip);
        Assert.Equal((true, CompanionTab.Previously, false), (View.Open, View.ActiveTab, View.Previously!.LastSeason?.Open == true));
    }

    [Fact]
    public void ThePremiereChipOpensLastSeason()
    {
        Api.OnSections = request => Task.FromResult(Sections(lastSeason: LastSeason(opened: request.OpenLastSeason)));
        _player.Start();
        Assert.Equal(new CompanionChip(true, null, 1), View.Chip);
        Session.OpenChip();
        Assert.True(View.Previously!.LastSeason!.Open);
        Assert.NotNull(View.Previously.LastSeason.Section);
    }

    [Fact]
    public void TheServerCanHideTheChip()
    {
        Api.OnSections = _ => Task.FromResult(Sections(Previously(), chipHidden: true));
        _player.Start();
        Assert.Null(View.Chip);
    }

    // -- So far and the pause card --

    [Fact]
    public void ASustainedPauseReadsItsPointAndAsksForItOnce()
    {
        Api.OnSections = request => Task.FromResult(Sections(soFar: request.AtSeconds == null ? null : SoFar(NotStarted)));
        var reply = new TaskCompletionSource<WatchRecapSection>();
        Api.OnRecap = _ => reply.Task;
        _player.Start(1213);
        _player.Pause(1213.6);
        _player.Advance(1.9);
        Assert.Null(View.Card);
        Assert.DoesNotContain(Api.SectionReads, request => request.AtSeconds != null);

        _player.Advance(0.1);

        Assert.Equal(1213, Assert.Single(Api.SectionReads, request => request.AtSeconds != null).AtSeconds);
        var asked = Assert.Single(Api.Recaps);
        Assert.Equal(("so_far", 1213), (asked.Kind, asked.AtSeconds));
        Assert.Equal(new CompanionSoFarRow(1213, null), View.Card!.SoFar);

        // Pausing again inside the same thirty seconds is the same point, and its answer is for both pauses.
        _player.Resume();
        Assert.Null(View.Card);
        _player.HoldPause(1219);
        Assert.Single(Api.Recaps);
        Api.OnSections = request => Task.FromResult(Sections(soFar: request.AtSeconds == null ? null : SoFar("ready", 1200, "Marlow left the harbor.")));
        reply.SetResult(Section("ready"));
        Assert.Equal(new CompanionSoFarRow(1200, "Marlow left the harbor."), View.Card!.SoFar);
        Assert.Equal(1219, Api.SectionReads[^1].AtSeconds);
    }

    [Fact]
    public void ThereIsNoCardBeforeTwoMinutes()
    {
        _player.Start(119);
        _player.HoldPause(119);
        Assert.Null(View.Card);
        Assert.DoesNotContain(Api.SectionReads, request => request.AtSeconds != null);
        Open(CompanionTab.SoFar);
        Assert.Equal(SoFarBody.TooEarly, View.SoFar!.Body);
        Session.Close();
        _player.Resume();
        _player.HoldPause(120);
        Assert.NotNull(View.Card);
    }

    [Fact]
    public void AnEarlierStoredPointStandsInWhileTheNewOneIsWritten()
    {
        Api.OnSections = request => Task.FromResult(Sections(soFar: request.AtSeconds == null ? null : SoFar(NotStarted, 1050, "Marlow left the harbor.")));
        Api.OnRecap = _ => new TaskCompletionSource<WatchRecapSection>().Task;
        _player.Start(1213);
        _player.HoldPause(1213);
        Assert.Equal(new CompanionSoFarRow(1050, "Marlow left the harbor."), View.Card!.SoFar);
        Session.OpenCard(CompanionTab.SoFar);
        Assert.Null(View.Card);
        Assert.Equal((SoFarBody.Events, 1050d, 1200, false), (View.SoFar!.Body, View.SoFar.UpToSeconds, View.SoFar.WritingUpTo!.Value, View.SoFar.Refused));

        // Jumping to an event is exact, and neither it nor the later reports of the pause move the point.
        Session.JumpTo(View.SoFar.Section!.Events![0].Line!);
        Assert.Equal((250d, null), _player.Seeks[^1]);
        _player.At(250);
        _player.AcceptPause(1, 250);
        Assert.Equal(1213, View.SoFar!.Point);
        Assert.Single(Api.Recaps);
    }

    [Fact]
    public void ARefusedPointShowsNoRowAndIsNotAskedForAgain()
    {
        Api.OnSections = request => Task.FromResult(Sections(soFar: request.AtSeconds == null ? null : SoFar(NotStarted)));
        Api.OnRecap = _ => Task.FromException<WatchRecapSection>(Refused(422));
        Api.OnLines = _ => Task.FromResult(new WatchDialogueLines { State = "no_subtitles" });
        _player.Start(1213);
        _player.HoldPause(1213);
        _player.Advance(30);
        Assert.Null(View.Card);
        Assert.Single(Api.Recaps);
        Open(CompanionTab.SoFar);
        Assert.Equal(SoFarBody.Failed, View.SoFar!.Body);
    }

    [Fact]
    public void AnAnswerForAnEarlierPauseShowsNowhere()
    {
        var late = new TaskCompletionSource<WatchCompanionSections>();
        Api.OnSections = request => request.AtSeconds switch
        {
            null => Task.FromResult(Sections()),
            1213 => late.Task,
            _ => Task.FromResult(Sections(soFar: SoFar("ready", 1800, "Oren packed the maps."))),
        };
        _player.Start(1213);
        _player.HoldPause(1213);
        _player.Resume();
        _player.HoldPause(1813);
        late.SetResult(Sections(soFar: SoFar("ready", 1200, "The east side lost.")));
        Assert.Equal(new CompanionSoFarRow(1800, "Oren packed the maps."), View.Card!.SoFar);
    }

    [Fact]
    public void TheCardListsWhatEachTabHoldsAndNeverLastSeasonsText()
    {
        Api.OnSections = request => Task.FromResult(request.AtSeconds == null ? Sections(Previously())
            : Sections(Previously(), soFar: SoFar("ready", 1200, "First.", "Marlow left the harbor.")));
        Api.OnLines = _ => Task.FromResult(Lines("Hold on.", "Cast off!"));
        _player.Start(1213);
        _player.HoldPause(1213);
        Assert.Equal(new CompanionPauseCard(new(1200, "Marlow left the harbor."),
            new(false, new RecapSpan(2, 3, 5), 0, 0, "Mara found the letter."), new(2, "Cast off!")), View.Card);

        Api.OnSections = _ => Task.FromResult(Sections(lastSeason: LastSeason(opened: true), soFar: SoFar("off")));
        Session.Reload();
        Assert.Equal(new CompanionRecapRow(true, null, 1, 3, null), View.Card!.Recap);
        Session.OpenCard(CompanionTab.Previously, lastSeason: true);
        Assert.True(View.Previously!.LastSeason!.Open);
    }

    [Fact]
    public void ACardRowOpensItsTabAtThePointOfThePause()
    {
        _player.Start(1213);
        _player.HoldPause(1213);
        _player.At(250);
        Session.OpenCard(CompanionTab.JustSaid);
        Assert.Equal(1213, View.JustSaid!.At);
        Assert.NotNull(View.JustSaid.Answer);
        Assert.Single(Api.LineReads);
    }

    [Fact]
    public void AClosedCardStaysClosedForThatPauseOnly()
    {
        _player.Start(1213);
        _player.HoldPause(1213);
        Session.DismissCard();
        Assert.Null(View.Card);
        _player.Resume();
        _player.HoldPause(1300);
        Assert.NotNull(View.Card);
    }

    // -- Another file, access --

    [Fact]
    public void AnotherFileStartsOver()
    {
        Api.OnSections = _ => Task.FromResult(Sections(Previously()));
        _player.Start(1213);
        _player.HoldPause(1213);
        Open(CompanionTab.Previously);
        var next = new TaskCompletionSource<WatchCompanionSections>();
        Api.OnSections = _ => next.Task;
        Session.SetPlay(CompanionHarness.Play(file: 99, attempt: "attempt-2", session: "session-2"));
        Assert.Equal((true, false, CompanionTabs.JustSaid), (View.Available, View.Open, View.Tabs));
        Assert.Null(View.Card);
        Assert.Equal(1, Api.CapabilityReads);
        next.SetResult(Sections(Previously()));
        // The panel opens on the tab used last.
        Session.Toggle();
        Assert.Equal(CompanionTab.Previously, View.ActiveTab);
        Session.SetPlay(null);
        Assert.Same(WatchCompanionView.Hidden, View);
    }

    [Fact]
    public void AnAccessChangeDropsWhatWasReadAndKeepsThePanelOpen()
    {
        Api.OnSections = _ => Task.FromResult(Sections(Previously()));
        _player.Start();
        Open(CompanionTab.Previously);
        Api.OnSections = _ => Task.FromException<WatchCompanionSections>(Refused(404));
        Session.AccessChanged();
        Assert.True(View.Open);
        Assert.Equal((RecapNotice.Failed, null), (View.Previously!.Notice, View.Previously.Section));
    }

    [Fact]
    public void PlayingOnChangesNothingTheViewerSees()
    {
        _player.Start(1000);
        Open(CompanionTab.JustSaid);
        var changes = _player.Changes;
        for (var second = 1; second <= 50; second++) _player.At(1000 + second * 0.25);
        Assert.Equal(changes, _player.Changes);
        Session.Dispose();
        Assert.Same(WatchCompanionView.Hidden, View);
        Session.Toggle();
        Assert.Same(WatchCompanionView.Hidden, View);
    }
}
