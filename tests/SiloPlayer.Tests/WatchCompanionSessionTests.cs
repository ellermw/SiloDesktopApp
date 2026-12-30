using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services.WatchCompanion;
using static SiloPlayer.Tests.FakeCompanionApi;

namespace SiloPlayer.Tests;

public sealed class WatchCompanionSessionTests : IDisposable
{
    private const string NotStarted = "not_started", PreparingState = "preparing", Off = "off";
    private CompanionHarness? _made;
    // Made inside the test method: the runner installs its own context after the constructor.
    private CompanionHarness Player => _made ??= new();
    private FakeCompanionApi Api => Player.Api;
    private WatchCompanionSession Session => Player.Session;
    private WatchCompanionView View => Player.View;

    public void Dispose() => _made?.Dispose();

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
        Player.Start();
        Session.Toggle();
        Player.HoldPause(200);
        Player.Advance(120);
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
        Player.Start();
        Session.Toggle();
        Assert.Equal((CompanionTabs.JustSaid, CompanionTab.JustSaid), (View.Tabs, View.ActiveTab));
        Session.Close();
        Player.HoldPause(1213);
        Assert.Equal(new CompanionPauseCard(null, null, new(1, "The tide turns soon.")), View.Card);
        Assert.Empty(Api.SectionReads);
        Assert.Empty(Api.Recaps);
    }

    [Fact]
    public void RecapsAndAskWaitForAnAnswerOfThisPlay()
    {
        var read = new TaskCompletionSource<WatchCompanionSections>();
        Api.OnSections = _ => read.Task;
        Player.Start();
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
        Player.Start();
        Session.Toggle();
        Player.Advance(60);
        Assert.Equal(CompanionTabs.JustSaid, View.Tabs);
        Assert.Null(View.Chip);
        Assert.Empty(Api.Recaps);
        Assert.Single(Api.SectionReads);
    }

    [Fact]
    public void OpeningRetriesTransientDiscoveryAfterItsRetriesRanOut()
    {
        Api.OnSections = _ => Task.FromException<WatchCompanionSections>(Refused(503));
        Player.Start();
        Player.Advance(3);
        Assert.Equal(3, Api.SectionReads.Count);
        Assert.Equal(CompanionTabs.JustSaid, View.Tabs);
        Api.OnSections = _ => Task.FromResult(Sections());
        Session.Toggle();
        Assert.Equal(4, Api.SectionReads.Count);
        Assert.True(View.Tabs.Has(CompanionTab.Previously));
        Assert.True(View.Tabs.Has(CompanionTab.Ask));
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
        Player.Start();
        Open(CompanionTab.Previously);
        Assert.Equal(RecapNotice.Failed, View.Previously!.Notice);

        // The poll and its two retries fail: recaps stay, and the refused recap is not asked for again.
        Player.Advance(3 + 1 + 2);
        Assert.Equal(4, Api.SectionReads.Count);
        Assert.True(View.Tabs.Has(CompanionTab.Previously));
        Assert.Single(Api.Recaps);

        Player.Advance(3);
        Assert.Equal(CompanionTabs.JustSaid, View.Tabs);
        Assert.Equal(CompanionTab.JustSaid, View.ActiveTab);
    }

    [Fact]
    public void AMovieHasNoPreviouslyOn()
    {
        Api.OnSections = _ => Task.FromResult(Sections(Section("empty", "not_an_episode")));
        Player.Start();
        Session.Toggle();
        Assert.True(View.Movie);
        Assert.Equal([CompanionTab.SoFar, CompanionTab.JustSaid, CompanionTab.Ask], View.Tabs.InOrder());
    }

    [Fact]
    public void TheCapabilityIsKeptForAMinuteAndSharedByEveryoneWhoAsks()
    {
        var reply = new TaskCompletionSource<WatchCompanionCapability>();
        Api.OnCapability = () => reply.Task;
        var both = Task.WhenAll(Player.Capabilities.GetAsync(CompanionHarness.Owner), Player.Capabilities.GetAsync(CompanionHarness.Owner));
        reply.SetResult(Capability());
        // Of two callers waiting for one task, .NET resumes the second on the thread pool.
        Assert.True(SpinWait.SpinUntil(() => both.IsCompletedSuccessfully, TimeSpan.FromSeconds(10)));
        Player.Start();
        Assert.Equal(1, Api.CapabilityReads);

        Player.Advance(61);
        Session.SetPlay(CompanionHarness.Play(file: 2));
        Assert.Equal(2, Api.CapabilityReads);
        Player.Capabilities.Invalidate();
        Session.SetPlay(CompanionHarness.Play(file: 3));
        Assert.Equal(3, Api.CapabilityReads);
        _ = Player.Capabilities.GetAsync(CompanionHarness.Owner with { IdentityGeneration = 9 });
        Assert.Equal(4, Api.CapabilityReads);
    }

    [Fact]
    public void AMinimizedPlayerShowsAndPollsNothingAndReturnsAsItWas()
    {
        Api.OnSections = _ => Task.FromResult(Sections(Section(PreparingState)));
        Player.Start();
        Open(CompanionTab.Previously);
        Session.SetEnabled(false);
        Assert.Same(WatchCompanionView.Hidden, View);
        var reads = Api.SectionReads.Count;
        Player.Advance(60);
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
        Player.Start(1213.8);
        Session.Toggle();
        Assert.Equal((1213, "en"), Assert.Single(Api.LineReads));
        Assert.Equal(JustSaidBody.Lines, View.JustSaid!.Body);

        // Playing on, and replaying a line, leave the list as it was.
        Session.ReplayLine(View.JustSaid.Answer!.Lines[0]);
        Assert.Equal((1199d, 1200d), Assert.Single(Player.Seeks));
        Player.At(1199);
        Assert.Equal(1213, View.JustSaid!.At);
        Assert.Single(Api.LineReads);

        Session.SelectTab(CompanionTab.SoFar);
        Player.At(1300);
        Session.SelectTab(CompanionTab.JustSaid);
        Assert.Equal((1300, "en"), Api.LineReads[^1]);
        Session.SetSubtitleLanguage("not a language!");
        Assert.Equal((1300, null), Api.LineReads[^1]);
    }

    [Fact]
    public void JustSaidPollsWhileTheSubtitlesAreReadAndStopsWhenClosed()
    {
        Api.OnLines = _ => Task.FromResult(new WatchDialogueLines { State = PreparingState });
        Player.Start();
        Session.Toggle();
        Assert.Equal(JustSaidBody.Preparing, View.JustSaid!.Body);
        Player.Advance(6);
        Assert.Equal(3, Api.LineReads.Count);
        Session.Close();
        Player.Advance(60);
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
        Player.Start();
        Session.SetRoom(inRoom: true, canSeek: false);
        Session.Toggle();
        Assert.False(View.CanSeek);
        Session.ReplayLine(View.JustSaid!.Answer!.Lines[0]);
        Session.JumpTo(new() { StartSeconds = 10 });
        Assert.Empty(Player.Seeks);
    }

    // -- Previously on --

    [Fact]
    public void ARecapIsAskedForOnceAfterTheFirstAcceptedReportOfPlay()
    {
        Api.OnSections = _ => Task.FromResult(Sections(Section(NotStarted), LastSeason(NotStarted)));
        Player.Start(accepted: false);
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
        Player.Start();
        Open(CompanionTab.Previously);
        Assert.Equal(RecapNotice.Preparing, View.Previously!.Notice);
        Player.Advance(9);
        Assert.Single(Api.Recaps);
        Player.Advance(1);
        Assert.Equal(2, Api.Recaps.Count);
        Player.Advance(2);
        Assert.Equal(3, Api.Recaps.Count);
        Assert.Equal(RecapNotice.Failed, View.Previously!.Notice);
        Player.Advance(120);
        Assert.Equal(3, Api.Recaps.Count);
    }

    [Fact]
    public void AWaitingRecapRequestEndsWithThePlay()
    {
        Api.OnSections = _ => Task.FromResult(Sections(Section(NotStarted)));
        Api.OnRecap = _ => Task.FromException<WatchRecapSection>(Refused(503));
        Player.Start();
        Session.SetPlay(null);
        Player.Advance(60);
        Assert.Single(Api.Recaps);
    }

    [Fact]
    public void ARecapWhoseWriterIsLostReadsAsFailed()
    {
        // The server accepted the request, and still says nothing is being written.
        Api.OnSections = request => Task.FromResult(Sections(Section(NotStarted), soFar: request.AtSeconds == null ? null : SoFar(NotStarted)));
        Player.Start(1213);
        Player.HoldPause(1213);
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
        Player.Start();
        Open(CompanionTab.Previously);
        Assert.Equal((RecapNotice.Preparing, false), (View.Previously!.Notice, View.Previously.SummaryShown));
        Player.Advance(3);
        var shown = View.Previously!;
        Assert.Equal((RecapNotice.None, true, new RecapSpan(2, 3, 5)), (shown.Notice, shown.SummaryShown, shown.Span!.Value));
        Player.Advance(60);
        Assert.Equal(2, Api.SectionReads.Count);
        Assert.Empty(Api.Recaps);
    }

    [Fact]
    public void ARefusedPollEndsThePreviouslyWait()
    {
        Api.OnSections = _ => Task.FromResult(Sections(Section(PreparingState)));
        Player.Start();
        Open(CompanionTab.Previously);
        Assert.Equal(RecapNotice.Preparing, View.Previously!.Notice);
        Api.OnSections = _ => Task.FromException<WatchCompanionSections>(Refused(403));
        Player.Advance(3);
        Assert.Equal(RecapNotice.Failed, View.Previously!.Notice);
        Player.Advance(30);
        Assert.Equal(2, Api.SectionReads.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnAcceptedRecapRecoversAfterTheFollowUpReadExhaustsItsRetries(bool lastSeason)
    {
        Api.OnSections = _ => Task.FromResult(lastSeason ? Sections(lastSeason: LastSeason(NotStarted)) : Sections(Section(NotStarted)));
        Player.Start(accepted: false);
        Open(CompanionTab.Previously);
        if (lastSeason) Session.SetLastSeasonOpen(true);

        var reads = 0;
        Api.OnSections = request => !request.OpenLastSeason && ++reads <= 3
            ? Task.FromException<WatchCompanionSections>(Refused(503))
            : Task.FromResult(lastSeason ? Sections(lastSeason: LastSeason(opened: request.OpenLastSeason)) : Sections(Previously()));
        Session.NoteProgressAccepted(CompanionHarness.Playing(31));
        Player.Advance(3);
        Assert.Equal(3, reads);
        Assert.Equal(RecapNotice.Preparing, lastSeason ? View.Previously!.LastSeason!.Notice : View.Previously!.Notice);

        Player.Advance(3);
        Assert.Equal(RecapNotice.None, lastSeason ? View.Previously!.LastSeason!.Notice : View.Previously!.Notice);
        Player.Advance(30);
        Assert.Equal(4, reads);
        Assert.Single(Api.Recaps);
    }

    [Fact]
    public void ARefusedClosedReadEndsTheOpenedLastSeasonWait()
    {
        Api.OnSections = _ => Task.FromResult(Sections(lastSeason: LastSeason(NotStarted)));
        Player.Start(accepted: false);
        Open(CompanionTab.Previously);
        Session.SetLastSeasonOpen(true);
        Assert.Equal(RecapNotice.Preparing, View.Previously!.LastSeason!.Notice);

        Api.OnSections = request => request.OpenLastSeason ? Task.FromResult(Sections(lastSeason: LastSeason(NotStarted)))
            : Task.FromException<WatchCompanionSections>(Refused(403));
        Session.NoteProgressAccepted(CompanionHarness.Playing(31));
        Assert.Equal(RecapNotice.Failed, View.Previously!.LastSeason!.Notice);
        Player.Advance(30);
        Assert.Equal(3, Api.SectionReads.Count);
        Assert.Single(Api.Recaps);
    }

    [Fact]
    public void NobodyWaitingMeansNoPoll()
    {
        Api.OnSections = _ => Task.FromResult(Sections(Section(PreparingState)));
        Player.Start(400);
        Player.Advance(60);
        Assert.Single(Api.SectionReads);
        // The answer is an old one by the time the tab opens.
        Open(CompanionTab.Previously);
        Assert.Equal(2, Api.SectionReads.Count);
        Player.Advance(3);
        Assert.Equal(3, Api.SectionReads.Count);
    }

    [Fact]
    public void ATitleThatIsGoneEndsTheWait()
    {
        Api.OnSections = _ => Api.SectionReads.Count == 1 ? Task.FromResult(Sections(Section(PreparingState)))
            : Task.FromException<WatchCompanionSections>(Refused(404));
        Player.Start();
        Player.Advance(30);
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
        Player.Start();
        Open(CompanionTab.Previously);
        Assert.Equal((notice, null), (View.Previously!.Notice, View.Previously.LastSeason));
        Assert.False(View.Previously.SummaryShown);
    }

    [Fact]
    public void LastSeasonIsReadOnlyOnceItsGroupIsOpen()
    {
        Api.OnSections = request => Task.FromResult(Sections(lastSeason: LastSeason(opened: request.OpenLastSeason)));
        Player.Start();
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
        Player.Start(accepted: false);
        Open(CompanionTab.Previously);
        Session.SetLastSeasonOpen(true);
        Assert.Equal(RecapNotice.Preparing, View.Previously!.LastSeason!.Notice);

        Session.NoteProgressAccepted(CompanionHarness.Playing(31));
        state = "ready";
        Player.Advance(6);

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
        Player.Start();
        Open(CompanionTab.Previously);
        Assert.Equal(1, RecapsOf("previously"));
        Assert.Equal(RecapTranslationState.Translating, View.Previously!.Translation.State);

        state = "ready";
        Player.Advance(3);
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
        Player.Start();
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
        Player.Start();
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

    [Fact]
    public void ReconnectKeepsRecapAndAllEarlierPagesUntilTheNewPrefixIsComplete()
    {
        static WatchEarlierEpisodes Page(int number, string? cursor = null) => new()
        {
            Items = [new() { Episode = new() { Id = $"e{number}", Number = number } }],
            Page = new() { HasMore = cursor != null, NextCursor = cursor },
        };
        Api.OnSections = _ => Task.FromResult(Sections(Previously()));
        Api.OnEarlier = cursor => Task.FromResult(cursor == null ? Page(4, "old") : Page(3));
        Player.Start();
        Open(CompanionTab.Previously);
        Session.ShowEarlier();
        Session.ReadMoreEarlier();
        var before = View.Previously!;
        var sections = new TaskCompletionSource<WatchCompanionSections>();
        var second = new TaskCompletionSource<WatchEarlierEpisodes>();
        Api.OnSections = _ => sections.Task;
        Api.OnEarlier = cursor => cursor == null ? Task.FromResult(Page(5, "new")) : second.Task;
        Session.Reload();
        Assert.Same(before.Section, View.Previously!.Section);
        Assert.Same(before.Earlier!.Items, View.Previously.Earlier!.Items);
        Assert.Equal([null, "old", null, "new"], Api.EarlierReads);
        second.SetResult(Page(4, "more"));
        sections.SetResult(Sections(Previously("Updated.")));
        Assert.Equal([5, 4], View.Previously!.Earlier!.Items.Select(item => item.Episode.Number));
        Assert.True(View.Previously.Earlier.HasMore);
        Assert.Equal("Updated.", View.Previously.Section!.Bullets![0].Text);
    }

    [Fact]
    public void FailedReconnectKeepsJustSaidAndReopeningRetries()
    {
        Player.Start(1213);
        Open(CompanionTab.JustSaid);
        var answer = View.JustSaid!.Answer;
        Api.OnLines = _ => Task.FromException<WatchDialogueLines>(Refused(503));
        Session.Reload();
        Player.Advance(3);

        Assert.Equal(4, Api.LineReads.Count);
        Assert.Equal(JustSaidBody.Lines, View.JustSaid!.Body);
        Assert.Same(answer, View.JustSaid.Answer);

        Session.Close();
        Api.OnLines = _ => Task.FromResult(Lines("Updated."));
        Session.Toggle();
        Assert.Equal("Updated.", View.JustSaid!.Answer!.Lines[0].Text);
    }

    [Fact]
    public void FailedReconnectKeepsLastSeasonAndReopeningRetries()
    {
        Api.OnSections = request => Task.FromResult(Sections(lastSeason: LastSeason(opened: request.OpenLastSeason)));
        Player.Start();
        Open(CompanionTab.Previously);
        Session.SetLastSeasonOpen(true);
        var section = View.Previously!.LastSeason!.Section;
        Assert.NotNull(section);
        Api.OnSections = _ => Task.FromException<WatchCompanionSections>(Refused(503));
        Session.Reload();
        Player.Advance(3);

        Assert.Equal(4, Api.SectionReads.Count(request => request.OpenLastSeason));
        Assert.Equal(RecapNotice.None, View.Previously!.LastSeason!.Notice);
        Assert.Same(section, View.Previously.LastSeason.Section);

        Session.SetLastSeasonOpen(false);
        var updated = LastSeason(opened: true);
        Api.OnSections = _ => Task.FromResult(Sections(lastSeason: updated));
        Session.SetLastSeasonOpen(true);
        Assert.Same(updated, View.Previously!.LastSeason!.Section);
    }

    [Fact]
    public void ReconnectKeepsPauseCardAndSharedLinesWhileLanguageChangeDropsThem()
    {
        Api.OnSections = _ => Task.FromResult(Sections(Previously(), soFar: SoFar("ready", 1200, "First.")));
        Player.Start(1213);
        Player.HoldPause(1213);
        var before = View.Card;
        Assert.NotNull(before);
        var sections = new TaskCompletionSource<WatchCompanionSections>();
        var lines = new TaskCompletionSource<WatchDialogueLines>();
        Api.OnSections = _ => sections.Task;
        Api.OnLines = _ => lines.Task;
        Session.Reload();
        Assert.Equal(before, View.Card);
        Session.OpenCard(CompanionTab.JustSaid);
        var answer = View.JustSaid!.Answer;
        Assert.NotNull(answer);
        var refreshed = new TaskCompletionSource<WatchDialogueLines>();
        Api.OnLines = _ => refreshed.Task;
        Session.Reload();
        Assert.Same(answer, View.JustSaid!.Answer);
        Assert.Equal(3, Api.LineReads.Count);
        refreshed.SetResult(Lines("Updated."));
        lines.SetResult(Lines("Stale."));
        Assert.Equal("Updated.", View.JustSaid!.Answer!.Lines[0].Text);
        Api.OnLines = _ => new TaskCompletionSource<WatchDialogueLines>().Task;
        Session.LanguageChanged();
        Assert.Null(View.JustSaid!.Answer);
    }

    // -- The chip --

    [Fact]
    public void TheChipNamesTheEpisodesAndGivesWay()
    {
        Api.OnSections = _ => Task.FromResult(Sections(Previously()));
        Player.Start(accepted: false);
        Assert.Null(View.Chip);
        Session.NoteProgressAccepted(CompanionHarness.Playing(30));
        Assert.Equal(new CompanionChip(false, new RecapSpan(2, 3, 5), null), View.Chip);

        Session.SetOverlayShowing(true);
        Assert.Null(View.Chip);
        Session.SetOverlayShowing(false);
        Player.At(180);
        Assert.Null(View.Chip);
        Player.At(179);
        Assert.NotNull(View.Chip);
        Session.OpenChip();
        Assert.Null(View.Chip);
        Assert.Equal((true, CompanionTab.Previously, false), (View.Open, View.ActiveTab, View.Previously!.LastSeason?.Open == true));
    }

    [Fact]
    public void ThePremiereChipOpensLastSeason()
    {
        Api.OnSections = request => Task.FromResult(Sections(lastSeason: LastSeason(opened: request.OpenLastSeason)));
        Player.Start();
        Assert.Equal(new CompanionChip(true, null, 1), View.Chip);
        Session.OpenChip();
        Assert.True(View.Previously!.LastSeason!.Open);
        Assert.NotNull(View.Previously.LastSeason.Section);
    }

    [Fact]
    public void TheServerCanHideTheChip()
    {
        Api.OnSections = _ => Task.FromResult(Sections(Previously(), chipHidden: true));
        Player.Start();
        Assert.Null(View.Chip);
    }

    // -- So far and the pause card --

    [Fact]
    public void ASustainedPauseReadsItsPointAndAsksForItOnce()
    {
        Api.OnSections = request => Task.FromResult(Sections(soFar: request.AtSeconds == null ? null : SoFar(NotStarted)));
        var reply = new TaskCompletionSource<WatchRecapSection>();
        Api.OnRecap = _ => reply.Task;
        Player.Start(1213);
        Player.Pause(1213.6);
        Player.Advance(1.9);
        Assert.Null(View.Card);
        Assert.DoesNotContain(Api.SectionReads, request => request.AtSeconds != null);

        Player.Advance(0.1);

        Assert.Equal(1213, Assert.Single(Api.SectionReads, request => request.AtSeconds != null).AtSeconds);
        var asked = Assert.Single(Api.Recaps);
        Assert.Equal(("so_far", 1213), (asked.Kind, asked.AtSeconds));
        Assert.Equal(new CompanionSoFarRow(1213, null), View.Card!.SoFar);

        // Pausing again inside the same thirty seconds is the same point, and its answer is for both pauses.
        Player.Resume();
        Assert.Null(View.Card);
        Player.HoldPause(1219);
        Assert.Single(Api.Recaps);
        Api.OnSections = request => Task.FromResult(Sections(soFar: request.AtSeconds == null ? null : SoFar("ready", 1200, "Marlow left the harbor.")));
        reply.SetResult(Section("ready"));
        Assert.Equal(new CompanionSoFarRow(1200, "Marlow left the harbor."), View.Card!.SoFar);
        Assert.Equal(1219, Api.SectionReads[^1].AtSeconds);
    }

    [Fact]
    public void AnAcceptedPointRecoversAfterTheFollowUpReadExhaustsItsRetries()
    {
        var reads = 0;
        Api.OnSections = request => request.AtSeconds == null ? Task.FromResult(Sections()) : ++reads switch
        {
            1 => Task.FromResult(Sections(soFar: SoFar(NotStarted))),
            <= 4 => Task.FromException<WatchCompanionSections>(Refused(503)),
            _ => Task.FromResult(Sections(soFar: SoFar("ready", 180, "Recovered."))),
        };
        Player.Start(180);
        Player.HoldPause(180);
        Open(CompanionTab.SoFar);
        Player.Advance(3);
        Assert.Equal(4, reads);
        Assert.Equal(SoFarBody.Writing, View.SoFar!.Body);
        Player.Advance(3);
        Assert.Equal(SoFarBody.Events, View.SoFar!.Body);
        Assert.Equal("Recovered.", View.SoFar.Section!.Events![0].Text);
        Assert.Single(Api.Recaps);
    }

    [Fact]
    public void ANewReadInAnAcceptedStepRecoversBeforeItKnowsTheLanguage()
    {
        var section = SoFar(NotStarted);
        section.Language = "en";
        Api.OnSections = request => Task.FromResult(Sections(soFar: request.AtSeconds == null ? null : section));
        Player.Start(1213);
        Player.HoldPause(1213);
        Player.Resume();
        Open(CompanionTab.SoFar);
        var reads = 0;
        Api.OnSections = request => request.AtSeconds == 1219 && ++reads <= 3
            ? Task.FromException<WatchCompanionSections>(Refused(503))
            : Task.FromResult(Sections(soFar: SoFar("ready", 1200, "Recovered.")));
        Player.HoldPause(1219);
        Player.Advance(3);
        Assert.Equal(3, reads);
        Assert.Equal(SoFarBody.Failed, View.SoFar!.Body);
        Player.Advance(3);
        Assert.Equal("Recovered.", View.SoFar!.Section!.Events![0].Text);
        Assert.Single(Api.Recaps);
    }

    [Fact]
    public void ThereIsNoCardBeforeTwoMinutes()
    {
        Player.Start(119);
        Player.HoldPause(119);
        Assert.Null(View.Card);
        Assert.DoesNotContain(Api.SectionReads, request => request.AtSeconds != null);
        Open(CompanionTab.SoFar);
        Assert.Equal(SoFarBody.TooEarly, View.SoFar!.Body);
        Session.Close();
        Player.Resume();
        Player.HoldPause(120);
        Assert.NotNull(View.Card);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void AFailedPointEndsTheWaitWithoutLosingEarlierEvents(bool cached, bool failedSection)
    {
        var events = cached ? new[] { "Earlier." } : Array.Empty<string>();
        var reads = 0;
        Api.OnSections = request => request.AtSeconds == null ? Task.FromResult(Sections())
            : ++reads == 1 ? Task.FromResult(Sections(soFar: SoFar(PreparingState, 1050, events)))
            : failedSection ? Task.FromResult(Sections(soFar: SoFar("failed", 1050, events)))
            : Task.FromException<WatchCompanionSections>(Refused(403));
        Player.Start(1213);
        Player.HoldPause(1213);
        Open(CompanionTab.SoFar);
        Assert.Equal(cached ? SoFarBody.Events : SoFarBody.Writing, View.SoFar!.Body);
        Player.Advance(3);
        var point = View.SoFar!;
        Assert.Equal(cached ? SoFarBody.Events : SoFarBody.Failed, point.Body);
        Assert.Null(point.WritingUpTo);
        Assert.Equal(WatchCompanionText.RecapFailed, WatchCompanionText.SoFarNotice(point));
        if (cached) Assert.Equal("Earlier.", Assert.Single(point.Section!.Events!).Text);
        Player.Advance(30);
        Assert.Equal(2, reads);
    }

    [Fact]
    public void AnEarlierStoredPointStandsInWhileTheNewOneIsWritten()
    {
        Api.OnSections = request => Task.FromResult(Sections(soFar: request.AtSeconds == null ? null : SoFar(NotStarted, 1050, "Marlow left the harbor.")));
        Api.OnRecap = _ => new TaskCompletionSource<WatchRecapSection>().Task;
        Player.Start(1213);
        Player.HoldPause(1213);
        Assert.Equal(new CompanionSoFarRow(1050, "Marlow left the harbor."), View.Card!.SoFar);
        Session.OpenCard(CompanionTab.SoFar);
        Assert.Null(View.Card);
        Assert.Equal((SoFarBody.Events, 1050d, 1200, false), (View.SoFar!.Body, View.SoFar.UpToSeconds, View.SoFar.WritingUpTo!.Value, View.SoFar.Refused));

        // Jumping to an event is exact, and neither it nor the later reports of the pause move the point.
        Session.JumpTo(View.SoFar.Section!.Events![0].Line!);
        Assert.Equal((250d, 250d), Player.Seeks[^1]);
        Player.At(250);
        Player.AcceptPause(1, 250);
        Assert.Equal(1213, View.SoFar!.Point);
        Assert.Single(Api.Recaps);
    }

    [Fact]
    public void ARefusedPointShowsNoRowAndIsNotAskedForAgain()
    {
        Api.OnSections = request => Task.FromResult(Sections(soFar: request.AtSeconds == null ? null : SoFar(NotStarted)));
        Api.OnRecap = _ => Task.FromException<WatchRecapSection>(Refused(422));
        Api.OnLines = _ => Task.FromResult(new WatchDialogueLines { State = "no_subtitles" });
        Player.Start(1213);
        Player.HoldPause(1213);
        Player.Advance(30);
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
        Player.Start(1213);
        Player.HoldPause(1213);
        Player.Resume();
        Player.HoldPause(1813);
        late.SetResult(Sections(soFar: SoFar("ready", 1200, "The east side lost.")));
        Assert.Equal(new CompanionSoFarRow(1800, "Oren packed the maps."), View.Card!.SoFar);
    }

    [Fact]
    public void TheCardListsWhatEachTabHoldsAndNeverLastSeasonsText()
    {
        Api.OnSections = request => Task.FromResult(request.AtSeconds == null ? Sections(Previously())
            : Sections(Previously(), soFar: SoFar("ready", 1200, "First.", "Marlow left the harbor.")));
        Api.OnLines = _ => Task.FromResult(Lines("Hold on.", "Cast off!"));
        Player.Start(1213);
        Player.HoldPause(1213);
        Assert.Equal(new CompanionPauseCard(new(1200, "Marlow left the harbor."),
            new(false, new RecapSpan(2, 3, 5), 0, 0, "Mara found the letter."), new(2, "Cast off!")), View.Card);

        Api.OnSections = _ => Task.FromResult(Sections(lastSeason: LastSeason(opened: true), soFar: SoFar("off")));
        Session.Reload();
        Assert.Equal(new CompanionRecapRow(true, null, 1, 3, null), View.Card!.Recap);
        Session.OpenCard(CompanionTab.Previously, lastSeason: true);
        Assert.True(View.Previously!.LastSeason!.Open);
    }

    // A row that came in above another would move it, so the card waits until it is known which rows it has.
    [Fact]
    public void TheCardShowsOnceItsRowsAreKnown()
    {
        var soFar = new TaskCompletionSource<WatchCompanionSections>();
        var lines = new TaskCompletionSource<WatchDialogueLines>();
        Api.OnSections = request => request.AtSeconds == null ? Task.FromResult(Sections()) : soFar.Task;
        Api.OnLines = _ => lines.Task;
        Player.Start(1213);
        Player.HoldPause(1213);
        lines.SetResult(Lines("Cast off!"));
        Assert.Null(View.Card);
        soFar.SetResult(Sections(soFar: SoFar("ready", 1200, "Marlow left the harbor.")));
        Assert.Equal(new CompanionPauseCard(new(1200, "Marlow left the harbor."), null, new(1, "Cast off!")), View.Card);
    }

    [Fact]
    public void ACardRowOpensItsTabAtThePointOfThePause()
    {
        Player.Start(1213);
        Player.HoldPause(1213);
        Player.At(250);
        Session.OpenCard(CompanionTab.JustSaid);
        Assert.Equal(1213, View.JustSaid!.At);
        Assert.NotNull(View.JustSaid.Answer);
        Assert.Single(Api.LineReads);
    }

    [Fact]
    public void AClosedCardStaysClosedForThatPauseOnly()
    {
        Player.Start(1213);
        Player.HoldPause(1213);
        Session.DismissCard();
        Assert.Null(View.Card);
        Player.Resume();
        Player.HoldPause(1300);
        Assert.NotNull(View.Card);
    }

    // -- Going back: nothing shown is from after the playhead (rewind.test.tsx) --

    private void TellsUpToThePause(string text = "Marlow left the harbor.") =>
        Api.OnSections = request => Task.FromResult(Sections(soFar: request.AtSeconds is { } at ? SoFar("ready", at, text) : null));

    [Fact]
    public void ASeekBackBeforeThePointTakesTheCardAndTheListAwayAndALateReplyDoesNotBringThemBack()
    {
        var late = new TaskCompletionSource<WatchCompanionSections>();
        Player.Start(1213);
        Api.OnSections = request => request.AtSeconds == null ? Task.FromResult(Sections()) : late.Task;
        Player.HoldPause(1213);
        Assert.Equal(1213, Api.SectionReads[^1].AtSeconds);
        // Still paused, the viewer drags the playhead to 3:00.
        Player.SeekTo(180);
        late.SetResult(Sections(soFar: SoFar("ready", 1200, "Marlow left the harbor.")));
        Player.Advance(3);
        Assert.Null(View.Card);
        Open(CompanionTab.SoFar);
        Assert.Equal((null, SoFarBody.NotStarted, null), (View.SoFar!.Point, View.SoFar.Body, View.SoFar.Section));
    }

    [Fact]
    public void AReplayKeepsWhatIsShownAndTheViewersOwnSeekToTheSamePlaceDoesNot()
    {
        TellsUpToThePause();
        Player.Start(1213);
        Player.HoldPause(1213);
        Session.OpenCard(CompanionTab.SoFar);
        Session.JumpTo(View.SoFar!.Section!.Events![0].Line!);
        Player.At(250);
        Assert.Equal(SoFarBody.Events, View.SoFar!.Body);
        Player.SeekTo(1213);
        Player.SeekTo(250);
        Assert.Equal(SoFarBody.NotStarted, View.SoFar!.Body);
    }

    [Fact]
    public void ASeekAheadBeforeThePausesReportLeavesThePauseAlone()
    {
        TellsUpToThePause();
        Player.Start(1213);
        var number = Player.Pause(1213, accepted: false);
        Player.SeekTo(1220);
        Player.AcceptPause(number, 1213);
        Player.Advance(2);
        Assert.NotNull(View.Card);
    }

    [Theory]
    [InlineData(1200, null)]
    [InlineData(300, 300)]
    [InlineData(400, 400)]
    public void TheFirstReceiptWhilePausedCannotCrossALaterRewind(int receipt, int? expected)
    {
        TellsUpToThePause();
        Player.Start(300);
        var number = Player.Pause(300, accepted: false);
        Player.SeekTo(1200);
        Player.SeekTo(400);
        Player.Advance(2);
        Player.AcceptPause(number, receipt);
        Player.AcceptPause(number, 400);
        Open(CompanionTab.SoFar);
        Assert.Equal(expected, View.SoFar!.Point);
    }

    [Fact]
    public void SoFarAfterARewindUsesThePlayheadNotTheOldDialogueSnapshot()
    {
        TellsUpToThePause();
        Player.Start(30);
        Open(CompanionTab.SoFar);
        Assert.Equal(SoFarBody.TooEarly, View.SoFar!.Body);
        Player.HoldPause(300);
        Assert.Equal(300, View.SoFar!.Point);
        Player.SeekTo(180);
        Assert.Equal((null, SoFarBody.NotStarted), (View.SoFar!.Point, View.SoFar.Body));
    }

    [Fact]
    public void APointTheViewerComesBackToIsReadAgain()
    {
        var sent = new TaskCompletionSource<WatchRecapSection>();
        Api.OnRecap = _ => sent.Task;
        Api.OnSections = request => Task.FromResult(Sections(soFar: request.AtSeconds == null ? null : SoFar(NotStarted)));
        Player.Start(1213);
        Player.HoldPause(1213);
        Player.Resume();
        Player.SeekTo(1100);
        TellsUpToThePause();
        sent.SetResult(Section(WatchCompanionStates.Preparing));
        Player.At(1213);
        Player.HoldPause(1213);
        Assert.Equal(new CompanionSoFarRow(1213, "Marlow left the harbor."), View.Card!.SoFar);
        Assert.Single(Api.Recaps, recap => recap.Kind == WatchRecapRequest.SoFar);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void JustSaidOpenedDuringARewindNeverReadsTheOldPosition(bool switchTabs)
    {
        Player.Start(1213);
        if (switchTabs) Open(CompanionTab.SoFar);
        Session.NoteViewerSeek(180);
        Player.At(1213);
        if (switchTabs) Session.SelectTab(CompanionTab.JustSaid);
        else Session.Toggle();
        Assert.Equal((180, 180), (Api.LineReads[^1].At, View.JustSaid!.At));
        Player.At(180);
        Assert.Equal(180, View.JustSaid!.At);
    }

    [Fact]
    public void ARefusedSeekReleasesItsTargetAndAReplayKeepsItsList()
    {
        Player.Start(1213);
        var finish = Session.NoteViewerSeek(180);
        finish(null);
        Session.Toggle();
        Assert.Equal(1213, View.JustSaid!.At);
        var replay = Session.NoteViewerSeek(180, replay: true);
        Assert.Equal(1213, View.JustSaid!.At);
        Session.Close();
        Session.Toggle();
        Assert.Equal(180, View.JustSaid!.At);
        replay(179.9);
        Assert.Equal(180, View.JustSaid!.At);
    }

    [Fact]
    public void SoloFastSeekRechecksDialogueAndTheRetainedPauseAtTheLandedKeyframe()
    {
        TellsUpToThePause();
        Player.Start(600);
        Player.HoldPause(600);
        Player.Resume();
        Player.At(1213);
        Open(CompanionTab.JustSaid);
        var landed = Session.NoteViewerSeek(603);
        Player.At(603);
        Assert.Equal(603, View.JustSaid!.At);
        Session.SetPlay(CompanionHarness.Play(session: "replacement"));
        landed(596.75);
        Assert.Equal((596, 596), (Api.LineReads[^1].At, View.JustSaid!.At));
        Session.SelectTab(CompanionTab.SoFar);
        Assert.Equal((null, SoFarBody.NotStarted), (View.SoFar!.Point, View.SoFar.Body));
    }

    [Fact]
    public void APauseStartingDuringARewindCannotUseAnOutgoingPosition()
    {
        Player.Start(1213);
        var landed = Session.NoteViewerSeek(180);
        var number = Player.Pause(1213, accepted: false);
        Player.AcceptPause(number, 1213);
        Player.Advance(2);
        Assert.Null(View.Card);
        landed(180);
        Open(CompanionTab.SoFar);
        Assert.Null(View.SoFar!.Point);
    }

    [Fact]
    public void TheLandedKeyframeAlsoBoundsALateFirstPauseReceipt()
    {
        Player.Start(300);
        var number = Player.Pause(300, accepted: false);
        var landed = Session.NoteViewerSeek(603);
        landed(596.75);
        Player.AcceptPause(number, 603);
        Player.Advance(2);
        Open(CompanionTab.SoFar);
        Assert.Null(View.SoFar!.Point);
        Assert.DoesNotContain(Api.SectionReads, read => read.AtSeconds == 603);
    }

    [Fact]
    public void AReceiptBeforeThePauseNotificationCannotRestoreTheRequestedPosition()
    {
        Player.Start(1213);
        var landed = Session.NoteViewerSeek(603);
        Player.AcceptPause(1, 603);
        landed(596.75);
        Session.SetPaused(true, 1);
        Player.Advance(2);
        Open(CompanionTab.SoFar);
        Assert.Null(View.SoFar!.Point);
    }

    [Fact]
    public void OnlyTheCurrentSeekCanConfirmALandingAtZero()
    {
        Player.Start(1213);
        Open(CompanionTab.JustSaid);
        var previous = Session.NoteViewerSeek(603);
        var current = Session.NoteViewerSeek(6);
        Player.At(0);
        previous(0);
        Assert.Equal(6, View.JustSaid!.At);
        current(0);
        Assert.Equal(0, View.JustSaid!.At);
    }

    [Fact]
    public void JustSaidIsReadAgainAtTheNewPlaceInAnOpenPanel()
    {
        Player.Start(1213);
        Open(CompanionTab.JustSaid);
        Player.SeekTo(1212);
        Assert.Equal((1212, 1212), (Api.LineReads[^1].At, View.JustSaid!.At));
        Session.ReplayLine(View.JustSaid.Answer!.Lines![0]);
        Player.At(1100);
        Assert.Equal(1212, View.JustSaid!.At);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SomeoneElsesSeekBackInAWatchPartyCounts(bool canSeek)
    {
        TellsUpToThePause();
        Player.Start(1213);
        Session.SetRoom(true, canSeek);
        Player.HoldPause(1213);
        Session.OpenCard(CompanionTab.SoFar);
        Player.Resume();
        // The room moves the playhead; this player started no seek.
        Player.At(180);
        Assert.Equal(SoFarBody.NotStarted, View.SoFar!.Body);
        Session.SelectTab(CompanionTab.JustSaid);
        Assert.Equal(180, Api.LineReads[^1].At);
    }

    [Fact]
    public void AStreamThatStartsAgainFromNothingIsNoSeekBack()
    {
        TellsUpToThePause();
        Player.Start(1213);
        Player.HoldPause(1213);
        Player.At(0);
        Player.At(1213);
        Assert.NotNull(View.Card);
    }

    [Fact]
    public void AShortPauseFurtherOnKeepsThePointBeforeIt()
    {
        TellsUpToThePause();
        Player.Start(1213);
        Player.HoldPause(1213);
        Session.OpenCard(CompanionTab.SoFar);
        Player.Resume();
        Player.Pause(1500);
        Player.SeekTo(1400);
        Assert.Equal((1213, SoFarBody.Events), (View.SoFar!.Point, View.SoFar.Body));
        Player.Advance(3);
        Assert.Equal(1213, View.SoFar!.Point);
    }

    [Fact]
    public void ThePauseAWatchPartyMakesUntilEveryoneIsReadyIsNone()
    {
        TellsUpToThePause();
        Player.Start(1213);
        Session.SetRoom(true, true);
        Player.HoldPause(1213);
        Player.Resume();
        Session.OpenCard(CompanionTab.SoFar);
        Session.JumpTo(View.SoFar!.Section!.Events![0].Line!);
        Player.At(250);
        Session.SetRoom(true, true, waiting: true);
        Player.HoldPause(250);
        Session.SetRoom(true, true);
        Player.Advance(3);
        Assert.Equal([1213], Api.SectionReads.Where(read => read.AtSeconds != null).Select(read => read.AtSeconds!.Value).Distinct());
        Assert.Equal(1213, View.SoFar!.Point);
    }

    [Fact]
    public void AMinimizedPlayerAsksForNothingWhenTheViewerPausesIt()
    {
        Api.OnSections = request => Task.FromResult(Sections(soFar: request.AtSeconds == null ? null : SoFar(NotStarted)));
        Player.Start(1213);
        Session.SetEnabled(false);
        Player.HoldPause(1213);
        // The viewer brings the paused player back, and then plays on: that pause is over.
        Session.SetEnabled(true);
        Player.Advance(3);
        Player.Resume();
        Player.Advance(3);
        Assert.DoesNotContain(Api.SectionReads, read => read.AtSeconds != null);
        Assert.DoesNotContain(Api.Recaps, recap => recap.Kind == WatchRecapRequest.SoFar);
    }

    [Fact]
    public void ARecapThatMovesToAnotherLanguageIsAskedForOnceMore()
    {
        static WatchRecapSection In(string language, WatchRecapSection section) { section.Language = language; return section; }
        var language = "de";
        Api.OnSections = request => Task.FromResult(Sections(In(language, Section(NotStarted)), soFar: request.AtSeconds == null ? null : In(language, SoFar(NotStarted))));
        Player.Start(1213);
        Player.HoldPause(1213);
        Open(CompanionTab.SoFar);
        int Asked(string kind) => Api.Recaps.Count(recap => recap.Kind == kind);
        Assert.Equal((1, 1, SoFarBody.Failed), (Asked(WatchRecapRequest.Previously), Asked(WatchRecapRequest.SoFar), View.SoFar!.Body));
        // The server cannot read the German subtitles after all and turns to the English ones.
        language = "en";
        Session.Reload();
        Player.Advance(3);
        Assert.Equal((2, 2), (Asked(WatchRecapRequest.Previously), Asked(WatchRecapRequest.SoFar)));
        Session.Reload();
        Player.Advance(3);
        Assert.Equal((2, 2), (Asked(WatchRecapRequest.Previously), Asked(WatchRecapRequest.SoFar)));
    }

    [Fact]
    public void AFailedPointSaysSoUnderTheEventsOfAnEarlierOne()
    {
        Api.OnSections = request => Task.FromResult(Sections(soFar: request.AtSeconds == null ? null : SoFar("failed", 1050, "Marlow left the harbor.")));
        Player.Start(1213);
        Player.HoldPause(1213);
        Session.OpenCard(CompanionTab.SoFar);
        Assert.Equal((SoFarBody.Events, true), (View.SoFar!.Body, View.SoFar.Refused));
    }

    // -- Another file, access --

    [Fact]
    public void AnotherFileStartsOver()
    {
        Api.OnSections = _ => Task.FromResult(Sections(Previously()));
        Player.Start(1213);
        Player.HoldPause(1213);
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
        Player.Start();
        Open(CompanionTab.Previously);
        Api.OnSections = _ => Task.FromException<WatchCompanionSections>(Refused(404));
        Session.AccessChanged();
        Assert.True(View.Open);
        Assert.Equal((RecapNotice.Failed, null), (View.Previously!.Notice, View.Previously.Section));
    }

    [Fact]
    public void PlayingOnChangesNothingTheViewerSees()
    {
        Player.Start(1000);
        Open(CompanionTab.JustSaid);
        var changes = Player.Changes;
        for (var second = 1; second <= 50; second++) Player.At(1000 + second * 0.25);
        Assert.Equal(changes, Player.Changes);
        Session.Dispose();
        Assert.Same(WatchCompanionView.Hidden, View);
        Session.Toggle();
        Assert.Same(WatchCompanionView.Hidden, View);
    }
}
