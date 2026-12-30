using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.WatchCompanion;

namespace SiloPlayer.Tests;

public sealed class AskConversationTests : IDisposable
{
    private const string Question = "Why did Oren lie?";
    private CompanionHarness? _made;
    // Made inside the test method: the runner installs its own context after the constructor.
    private CompanionHarness Player => _made ??= new();
    private FakeCompanionApi Api => Player.Api;
    private AskConversation Ask => Player.Session.Ask;
    private AskExchange? Exchange => Player.View.Ask?.Exchange;

    public void Dispose() => _made?.Dispose();

    private static WatchAnswer Answered() => new()
    {
        State = "ready", Answer = "Oren lied to protect Sana [1]. The council already suspected [2].",
        Coverage = new() { EpisodesTotal = 5, EpisodesRead = 5, PlayingSubtitles = "ready" },
        Sources =
        [
            new() { N = 1, FileId = CompanionHarness.File.ToString(), ContentId = CompanionHarness.Content, Season = 2, Episode = 6, StartSeconds = 20, Text = "Say it was me." },
            new() { N = 2, FileId = "48200", ContentId = "episode:s02e03", Season = 2, Episode = 3, StartSeconds = 90, Text = "We always knew." },
        ],
    };
    private static WatchAnswer Preparing() => new() { State = "preparing", RetryAfterSeconds = 5 };

    private void Open(double position = 30, double? reported = null)
    {
        Api.OnAsk = (_, _) => Task.FromResult(Answered());
        if (reported is { } value) Player.OnReport = () => Task.FromResult(CompanionHarness.Playing(value));
        Player.Start(position);
        Player.Session.Toggle();
        Player.Session.SelectTab(CompanionTab.Ask);
        Assert.Equal(CompanionTab.Ask, Player.View.ActiveTab);
    }

    private void Send(string question = Question)
    {
        Ask.SetDraft(question);
        Ask.Send();
    }

    [Theory]
    [InlineData("  ab ", false)]
    [InlineData(" abc ", true)]
    [InlineData("\U0001F600\U0001F600", false)]
    [InlineData("\U0001F600\U0001F600\U0001F600", true)]
    public void AQuestionIsThreeToThreeHundredCodePoints(string draft, bool allowed)
    {
        Open();
        Ask.SetDraft(draft);
        Assert.Equal(allowed, Player.View.Ask!.CanSend);
        Ask.SetDraft(string.Concat(Enumerable.Repeat("\U0001F600", 300)));
        Assert.True(Player.View.Ask!.CanSend);
        Ask.SetDraft(new string('a', 301));
        Assert.False(Player.View.Ask!.CanSend);
        Ask.Send();
        Assert.Empty(Api.Questions);
    }

    [Fact]
    public void AQuestionIsAboutThePositionTheServerAccepted()
    {
        Open();
        var report = new TaskCompletionSource<AcceptedProgressReport>();
        Player.OnReport = () => report.Task;

        Send();
        Assert.Empty(Api.Questions);
        Assert.Equal(AskPhase.Sending, Exchange!.Phase);
        Assert.False(Player.View.Ask!.CanSend);
        report.SetResult(CompanionHarness.Playing(30.4));

        var asked = Assert.Single(Api.Questions).Question;
        Assert.Equal((CompanionHarness.Content, CompanionHarness.File, CompanionHarness.Attempt, 30.4, Question),
            (asked.ContentId, asked.FileId, asked.AttemptId, asked.AtSeconds, asked.Question));
        Assert.Equal(AskPhase.Answered, Exchange!.Phase);
        Assert.Equal("", Player.View.Ask!.Draft);
    }

    [Fact]
    public void ASeekBackWhileTheReportIsOutSendsNothing()
    {
        Open();
        var report = new TaskCompletionSource<AcceptedProgressReport>();
        Player.OnReport = () => report.Task;
        Send();
        Player.At(20);
        report.SetResult(CompanionHarness.Playing(30.4));
        Assert.Empty(Api.Questions);
        Assert.Null(Exchange);
        Assert.Equal(Question, Player.View.Ask!.Draft);
    }

    [Theory]
    [InlineData(31.5, 30.0)]
    [InlineData(30.4, 30.4)]
    [InlineData(29.2, 29.2)]
    public void TheMomentIsNeverALaterSecondThanTheOneShown(double reported, double asked)
    {
        Open(reported: reported);
        Send();
        Assert.Equal(asked, Assert.Single(Api.Questions).Question.AtSeconds);
        Assert.Equal(asked, Exchange!.At);
    }

    [Theory]
    [InlineData(3000.0)]
    [InlineData(5.0)]
    public void AVideoThatHasNotCaughtUpIsAMismatch(double reported)
    {
        Open(reported: reported);
        Send();
        Assert.Equal((AskPhase.Failed, AskFailure.PositionMismatch), (Exchange!.Phase, Exchange.Failure));
        Assert.Empty(Api.Questions);
        Assert.Equal(Question, Player.View.Ask!.Draft);
        Assert.True(Player.View.Ask.CanSend);
    }

    [Fact]
    public void AVideoWithNoPositionIsAMismatch()
    {
        Open();
        Player.OnReport = () => Task.FromException<AcceptedProgressReport>(new PlaybackPositionException("none"));
        Send();
        Assert.Equal(AskFailure.PositionMismatch, Exchange!.Failure);
    }

    [Theory]
    [InlineData(429, 12.0, AskFailure.RateLimited)]
    [InlineData(429, null, AskFailure.Failed)]
    [InlineData(422, null, AskFailure.PositionMismatch)]
    [InlineData(409, null, AskFailure.Off)]
    [InlineData(503, 5.0, AskFailure.Failed)]
    public void ARefusalKeepsTheQuestionInTheFieldAndIsNeverSentAgain(int status, double? retryAfter, AskFailure failure)
    {
        Open();
        Api.OnAsk = (_, _) => Task.FromException<WatchAnswer>(FakeCompanionApi.Refused(status, retryAfter));
        Send();
        Player.Advance(120);
        Assert.Equal((AskPhase.Failed, failure), (Exchange!.Phase, Exchange.Failure));
        Assert.Single(Api.Questions);
        Assert.Equal(Question, Player.View.Ask!.Draft);
        if (failure == AskFailure.RateLimited) Assert.Equal(12, Exchange.RetryAfterSeconds);
    }

    [Fact]
    public void ALostReplyIsNotAskedAgain()
    {
        Open();
        Api.OnAsk = (_, _) => Task.FromException<WatchAnswer>(new HttpRequestException("gone"));
        Send();
        Player.Advance(120);
        Assert.Equal(AskFailure.Failed, Exchange!.Failure);
        Assert.Single(Api.Questions);
    }

    [Fact]
    public void AViewersSeekToBeforeTheMomentForgetsItHoweverSmall()
    {
        Open(reported: 30.4);
        Send();
        // The video settling back by itself is no seek.
        Player.At(29.6);
        Assert.NotNull(Exchange);
        Player.Session.NoteViewerSeek(29.5);
        Assert.Null(Exchange);
    }

    [Fact]
    public void SmallMovesBackAddUp()
    {
        Open(reported: 30.4);
        Send();
        Player.At(29.4);
        Assert.NotNull(Exchange);
        Player.At(28.8);
        Assert.Null(Exchange);
    }

    [Fact]
    public void AForgottenQuestionEndsItsRequestAndTakesNoLateReply()
    {
        Open();
        var reply = new TaskCompletionSource<WatchAnswer>();
        Api.OnAsk = (_, _) => reply.Task;
        Send();
        Player.At(26);
        Assert.True(Api.Questions[0].Token.IsCancellationRequested);
        reply.SetResult(Answered());
        Assert.Null(Exchange);
        Assert.Equal(Question, Player.View.Ask!.Draft);
    }

    [Fact]
    public void AMoveForwardKeepsTheAnswer()
    {
        Open(reported: 30.4);
        Send();
        // An automatic intro skip, which is nobody's seek, and the viewer's own seek ahead.
        Player.At(120);
        Player.Session.NoteViewerSeek(600);
        Player.At(600);
        Assert.Equal(AskPhase.Answered, Exchange!.Phase);
    }

    [Fact]
    public void ItsOwnReplayKeepsTheAnswerAndLeadsBack()
    {
        Open(reported: 30.4);
        Send();
        Ask.Replay(Exchange!.Response!.Sources[0]);
        Assert.Equal((18d, 20d), Player.Seeks[^1]);
        Player.At(18);
        Player.At(19.5);
        Assert.Equal(1, Exchange!.Replay?.N);

        Ask.BackToAsked();
        Assert.Equal((30.4, null), Player.Seeks[^1]);
        Player.At(30.4);
        Assert.Null(Exchange!.Replay);
        Assert.NotNull(Exchange.Response);
    }

    [Theory]
    [InlineData(20)]
    [InlineData(21)]
    [InlineData(18)]
    public void ReplayingAtOrNearTheCurrentPositionKeepsTheAnswer(double start)
    {
        Open(100);
        Send();
        Ask.Replay(Exchange!.Response!.Sources[0]);
        Player.At(18);
        Ask.Replay(new() { N = 3, StartSeconds = start });
        Player.At(18);
        Player.At(start - AskConversation.ReplayLeadSeconds);
        Assert.Equal(3, Exchange!.Replay?.N);
        Assert.NotNull(Exchange.Response);
        Ask.BackToAsked();
        Player.At(100);
        Assert.Null(Exchange!.Replay);
    }

    [Theory]
    [InlineData(19.3, 19.55, 18)]
    [InlineData(19.5, 19.6, 18)]
    [InlineData(19.5, 19.7, 18)]
    [InlineData(19.5, 19.6, 12)]
    public void OldPlaybackAdvancingBeforeAReplayLandsKeepsTheAnswer(double from, double stale, double landing)
    {
        Open(100);
        Send();
        var answer = Exchange!.Response!;
        Ask.Replay(answer.Sources[0]);
        Player.At(18);
        Player.At(from);
        Ask.Replay(answer.Sources[0]);
        Player.At(stale);
        Assert.Equal(18d, Exchange!.Replay?.To);
        Assert.Equal(18d, Exchange.Seen);

        Player.At(landing);
        Assert.Same(answer, Exchange!.Response);
        Assert.Equal(1, Exchange.Replay?.N);
        Player.At(18);
        Assert.Null(Exchange!.Replay?.To);
        Assert.Same(answer, Exchange.Response);
    }

    [Theory]
    [InlineData(18.02, 18.27, true)]
    [InlineData(18.1, 18.35, false)]
    public void AShortReplayCanFinishWithoutALowerPositionSample(double from, double next, bool paused)
    {
        Open(100);
        Send();
        var answer = Exchange!.Response!;
        Ask.Replay(answer.Sources[0]);
        Player.At(from);
        if (paused) Player.Session.SetPaused(true, 1);
        Ask.Replay(answer.Sources[0]);
        if (paused)
        {
            Player.At(from); // The same frame is displayed again.
            Player.Session.SetPaused(false, 1);
        }
        // A landing less than 0.25 s behind the last sample isn't reported during playback.
        Player.At(next);
        Player.At(21);
        Assert.Equal(1, Exchange!.Replay?.N);
        Assert.Equal(21d, Exchange.Seen);
        Player.At(100);
        Assert.Null(Exchange!.Replay);
        Assert.Same(answer, Exchange.Response);
        Player.At(40);
        Assert.Null(Exchange);
    }

    [Fact]
    public void BackSupersedesACitationThatHasNotLanded()
    {
        Open(100);
        Send();
        Ask.Replay(Exchange!.Response!.Sources[0]);
        Player.At(18);
        Ask.Replay(new() { N = 3, StartSeconds = 62 });
        Ask.BackToAsked();
        Assert.Equal((100d, null), Player.Seeks[^1]);
        Player.At(100);
        Assert.Null(Exchange!.Replay);
        Assert.NotNull(Exchange.Response);
    }

    // The playhead moves only once the video has sought: until then it stands at the asked moment (paused) or past it (played on).
    [Theory]
    [InlineData(30)]
    [InlineData(41)]
    public void AReplayFromTheAskedMomentOrLaterKeepsTheAnswer(double playhead)
    {
        Open();
        Send();
        Player.At(playhead);
        Ask.Replay(Exchange!.Response!.Sources[0]);
        Assert.Equal(1, Exchange!.Replay?.N);
        Player.At(playhead);
        Player.At(18);
        Assert.Equal(1, Exchange!.Replay?.N);
        Player.At(25);
        Assert.NotNull(Exchange!.Replay);
        Player.At(30.5);
        Assert.Null(Exchange!.Replay);
        Assert.NotNull(Exchange.Response);
    }

    [Fact]
    public void AnotherSeekAheadEndsAReplayThatIsStillOnItsWay()
    {
        Open();
        Send();
        Ask.Replay(Exchange!.Response!.Sources[0]);
        Player.Session.NoteViewerSeek(60);
        Assert.Null(Exchange!.Replay);
        Player.At(60);
        Assert.NotNull(Exchange!.Response);
    }

    [Fact]
    public void AReplayThatLandsOnTheKeyframeBeforeItsTargetKeepsTheAnswer()
    {
        Open(reported: 30.4);
        Send();
        Ask.Replay(Exchange!.Response!.Sources[0]);
        Player.At(12);
        Player.At(14.5);
        Player.At(17);
        Assert.Equal(1, Exchange!.Replay?.N);
        // The viewer's own seek further back is still the viewer's.
        Player.Session.NoteViewerSeek(10);
        Assert.Null(Exchange);
    }

    [Fact]
    public void AReplayThePlayerRefusedIsNotMarked()
    {
        Open(reported: 30.4);
        Send();
        Player.SeekAccepted = false;
        Ask.Replay(Exchange!.Response!.Sources[0]);
        Assert.Null(Exchange!.Replay);
        Assert.NotNull(Exchange.Response);
    }

    [Fact]
    public void SubtitlesBeingPreparedAreAskedForFortyTimesAboutTheSameMoment()
    {
        Open(reported: 30.4);
        Api.OnAsk = (_, _) => Task.FromResult(Preparing());
        Send();
        Assert.Equal(AskPhase.Preparing, Exchange!.Phase);
        var playhead = 30d;
        for (var poll = 0; poll < 42; poll++)
        {
            Player.Advance(2.5);
            // Playing on while a poll waits does not start its wait again.
            Player.At(playhead += 0.25);
            Player.Advance(2.5);
        }
        Assert.Equal(41, Api.Questions.Count);
        Assert.All(Api.Questions, asked => Assert.Equal(30.4, asked.Question.AtSeconds));
        Assert.Equal(AskPhase.Stopped, Exchange!.Phase);
        Assert.Equal(1, Player.Reports);
        Assert.True(Player.View.Ask!.CanSend);
    }

    [Fact]
    public void TheFieldTakesNoMoreThanAQuestionHoldsCountedAsTheServerCounts()
    {
        var emoji = string.Concat(Enumerable.Repeat("🚢", AskConversation.MaxQuestionLength));
        Assert.Equal(emoji, AskConversation.Cut(emoji));
        Assert.Equal(emoji, AskConversation.Cut(emoji + "x"));
        Assert.Equal("Who left?", AskConversation.Cut("Who left?"));
        Assert.Equal(new string('a', 300), AskConversation.Cut(new string('a', 301)));
    }

    [Fact]
    public void PollingStopsPastTheMomentAndWhenTheTabIsLeft()
    {
        Open(reported: 30.4);
        Api.OnAsk = (_, _) => Task.FromResult(Preparing());
        Send();
        Player.At(51);
        Assert.Equal(AskPhase.Stopped, Exchange!.Phase);
        Player.Advance(30);
        Assert.Single(Api.Questions);

        Player.OnReport = () => Task.FromResult(CompanionHarness.Playing(51));
        Ask.Send();
        Assert.Equal(2, Api.Questions.Count);
        Player.Session.SelectTab(CompanionTab.JustSaid);
        Player.Advance(30);
        Assert.Equal(2, Api.Questions.Count);
        Player.Session.SelectTab(CompanionTab.Ask);
        Assert.Equal(AskPhase.Stopped, Exchange!.Phase);
    }

    [Fact]
    public void ThePollAlreadyOutIsReadAndNoOtherFollows()
    {
        Open(reported: 30.4);
        var paid = new TaskCompletionSource<WatchAnswer>();
        Api.OnAsk = (_, _) => Api.Questions.Count == 1 ? Task.FromResult(Preparing()) : paid.Task;
        Send();
        Player.Advance(5);
        Assert.Equal(2, Api.Questions.Count);
        Player.Session.Close();
        Player.Session.Toggle();
        Assert.Equal(AskPhase.Preparing, Exchange!.Phase);
        paid.SetResult(Answered());
        Assert.Equal(AskPhase.Answered, Exchange!.Phase);

        var unready = new TaskCompletionSource<WatchAnswer>();
        Api.OnAsk = (_, _) => Api.Questions.Count == 3 ? Task.FromResult(Preparing()) : unready.Task;
        Send();
        Player.Advance(5);
        Player.At(51);
        Assert.Equal(AskPhase.Preparing, Exchange!.Phase);
        unready.SetResult(Preparing());
        Assert.Equal(AskPhase.Stopped, Exchange!.Phase);
        Player.Advance(30);
        Assert.Equal(4, Api.Questions.Count);
    }

    [Fact]
    public void AnAccessChangeForgetsTheAnswerAndTheQuestionAskedButNotOtherText()
    {
        Open();
        Send();
        Ask.SetDraft("Who is Sana?");
        Player.Session.Reload();
        Assert.NotNull(Exchange);
        Player.Session.AccessChanged();
        Assert.Null(Exchange);
        Assert.Equal("Who is Sana?", Player.View.Ask!.Draft);

        var reply = new TaskCompletionSource<WatchAnswer>();
        Api.OnAsk = (_, _) => reply.Task;
        Ask.Send();
        Player.Session.AccessChanged();
        Assert.True(Api.Questions[^1].Token.IsCancellationRequested);
        reply.SetResult(Answered());
        Assert.Null(Exchange);
        Assert.Equal("", Player.View.Ask!.Draft);
        Assert.True(Player.View.Open);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnotherProfileOrAttemptNeverSeesIt(bool otherProfile)
    {
        Open();
        Send();
        var play = CompanionHarness.Play(attempt: otherProfile ? CompanionHarness.Attempt : "attempt-2", session: "session-2");
        if (otherProfile) play = play with { Owner = CompanionHarness.Owner with { IdentityGeneration = 2, ProfileId = "profile-2" } };
        Player.Session.SetPlay(play);
        if (otherProfile)
        {
            Assert.False(Player.View.Open);
            Player.Session.Toggle();
            Player.Session.SelectTab(CompanionTab.Ask);
        }
        Assert.True(Player.View.Open);
        Assert.Null(Exchange);
        Assert.Equal("", Player.View.Ask!.Draft);
    }

    [Fact]
    public void AClosedPanelAndAnotherTabKeepTheAnswer()
    {
        Open();
        Send();
        Player.Session.SelectTab(CompanionTab.JustSaid);
        Player.Session.Close();
        Player.At(45);
        Player.Session.Toggle();
        Player.Session.SelectTab(CompanionTab.Ask);
        Assert.Equal(Question, Exchange!.Question);
        Assert.Equal(45, Player.View.Ask!.Position);
    }

    [Fact]
    public void ACitedLineOfAnotherFilePlaysThereWithAWayBack()
    {
        Open(reported: 30.4);
        Send();
        var sources = Exchange!.Response!.Sources;
        Assert.True(Player.Session.IsPlaying(sources[0]));
        Assert.Null(Player.Session.TakeCitedLine(sources[0]));

        Player.Session.SetRoom(inRoom: true, canSeek: true);
        Assert.Null(Player.Session.TakeCitedLine(sources[1]));
        Assert.True(Player.View.Open);
        Player.Session.SetRoom(inRoom: false, canSeek: true);

        var start = Player.Session.TakeCitedLine(sources[1]);

        Assert.Equal(new CitedLinePlay("episode:s02e03", 48200, 88, 90, new(CompanionHarness.Content, CompanionHarness.File, 30.4)), start);
        Assert.False(Player.View.Open);
        Assert.Equal(0, CitedLinePlay.StartFor(1.5));
    }

    [Fact]
    public void NothingPrintsTheQuestionOrTheAnswer()
    {
        Open();
        Send();
        Ask.SetDraft(Question);
        var printed = string.Join('|', Player.View, Player.View.Ask, Exchange, Exchange!.Response, Exchange.Response!.Sources[0],
            Api.Questions[0].Question, $"{Player.View.Previously}");
        foreach (var secret in new[] { "Oren", "Sana", "Say it was me" }) Assert.DoesNotContain(secret, printed);
    }
}
