using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.WatchCompanion;

namespace SiloPlayer.Tests;

public sealed class AskConversationTests : IDisposable
{
    private const string Question = "Why did Oren lie?";
    private readonly CompanionHarness _player = new();
    private FakeCompanionApi Api => _player.Api;
    private AskConversation Ask => _player.Session.Ask;
    private AskExchange? Exchange => _player.View.Ask?.Exchange;

    public void Dispose() => _player.Dispose();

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
        if (reported is { } value) _player.OnReport = () => Task.FromResult(CompanionHarness.Playing(value));
        _player.Start(position);
        _player.Session.Toggle();
        _player.Session.SelectTab(CompanionTab.Ask);
        Assert.Equal(CompanionTab.Ask, _player.View.ActiveTab);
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
        Assert.Equal(allowed, _player.View.Ask!.CanSend);
        Ask.SetDraft(string.Concat(Enumerable.Repeat("\U0001F600", 300)));
        Assert.True(_player.View.Ask!.CanSend);
        Ask.SetDraft(new string('a', 301));
        Assert.False(_player.View.Ask!.CanSend);
        Ask.Send();
        Assert.Empty(Api.Questions);
    }

    [Fact]
    public void AQuestionIsAboutThePositionTheServerAccepted()
    {
        Open();
        var report = new TaskCompletionSource<AcceptedProgressReport>();
        _player.OnReport = () => report.Task;

        Send();
        Assert.Empty(Api.Questions);
        Assert.Equal(AskPhase.Sending, Exchange!.Phase);
        Assert.False(_player.View.Ask!.CanSend);
        report.SetResult(CompanionHarness.Playing(30.4));

        var asked = Assert.Single(Api.Questions).Question;
        Assert.Equal((CompanionHarness.Content, CompanionHarness.File, CompanionHarness.Attempt, 30.4, Question),
            (asked.ContentId, asked.FileId, asked.AttemptId, asked.AtSeconds, asked.Question));
        Assert.Equal(AskPhase.Answered, Exchange!.Phase);
        Assert.Equal("", _player.View.Ask!.Draft);
    }

    [Fact]
    public void ASeekBackWhileTheReportIsOutSendsNothing()
    {
        Open();
        var report = new TaskCompletionSource<AcceptedProgressReport>();
        _player.OnReport = () => report.Task;
        Send();
        _player.At(20);
        report.SetResult(CompanionHarness.Playing(30.4));
        Assert.Empty(Api.Questions);
        Assert.Null(Exchange);
        Assert.Equal(Question, _player.View.Ask!.Draft);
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
        Assert.Equal(Question, _player.View.Ask!.Draft);
        Assert.True(_player.View.Ask.CanSend);
    }

    [Fact]
    public void AVideoWithNoPositionIsAMismatch()
    {
        Open();
        _player.OnReport = () => Task.FromException<AcceptedProgressReport>(new PlaybackPositionException("none"));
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
        _player.Advance(120);
        Assert.Equal((AskPhase.Failed, failure), (Exchange!.Phase, Exchange.Failure));
        Assert.Single(Api.Questions);
        Assert.Equal(Question, _player.View.Ask!.Draft);
        if (failure == AskFailure.RateLimited) Assert.Equal(12, Exchange.RetryAfterSeconds);
    }

    [Fact]
    public void ALostReplyIsNotAskedAgain()
    {
        Open();
        Api.OnAsk = (_, _) => Task.FromException<WatchAnswer>(new HttpRequestException("gone"));
        Send();
        _player.Advance(120);
        Assert.Equal(AskFailure.Failed, Exchange!.Failure);
        Assert.Single(Api.Questions);
    }

    [Fact]
    public void AViewersSeekToBeforeTheMomentForgetsItHoweverSmall()
    {
        Open(reported: 30.4);
        Send();
        // The video settling back by itself is no seek.
        _player.At(29.6);
        Assert.NotNull(Exchange);
        _player.Session.NoteViewerSeek(29.5);
        Assert.Null(Exchange);
    }

    [Fact]
    public void SmallMovesBackAddUp()
    {
        Open(reported: 30.4);
        Send();
        _player.At(29.4);
        Assert.NotNull(Exchange);
        _player.At(28.8);
        Assert.Null(Exchange);
    }

    [Fact]
    public void AForgottenQuestionEndsItsRequestAndTakesNoLateReply()
    {
        Open();
        var reply = new TaskCompletionSource<WatchAnswer>();
        Api.OnAsk = (_, _) => reply.Task;
        Send();
        _player.At(26);
        Assert.True(Api.Questions[0].Token.IsCancellationRequested);
        reply.SetResult(Answered());
        Assert.Null(Exchange);
        Assert.Equal(Question, _player.View.Ask!.Draft);
    }

    [Fact]
    public void AMoveForwardKeepsTheAnswer()
    {
        Open(reported: 30.4);
        Send();
        // An automatic intro skip, which is nobody's seek, and the viewer's own seek ahead.
        _player.At(120);
        _player.Session.NoteViewerSeek(600);
        _player.At(600);
        Assert.Equal(AskPhase.Answered, Exchange!.Phase);
    }

    [Fact]
    public void ItsOwnReplayKeepsTheAnswerAndLeadsBack()
    {
        Open(reported: 30.4);
        Send();
        Ask.Replay(Exchange!.Response!.Sources[0]);
        Assert.Equal((18d, 20d), _player.Seeks[^1]);
        _player.At(18);
        _player.At(19.5);
        Assert.Equal(1, Exchange!.Replay?.N);

        Ask.BackToAsked();
        Assert.Equal((30.4, null), _player.Seeks[^1]);
        _player.At(30.4);
        Assert.Null(Exchange!.Replay);
        Assert.NotNull(Exchange.Response);
    }

    [Fact]
    public void AReplayThatLandsOnTheKeyframeBeforeItsTargetKeepsTheAnswer()
    {
        Open(reported: 30.4);
        Send();
        Ask.Replay(Exchange!.Response!.Sources[0]);
        _player.At(12);
        _player.At(14.5);
        _player.At(17);
        Assert.Equal(1, Exchange!.Replay?.N);
        // The viewer's own seek further back is still the viewer's.
        _player.Session.NoteViewerSeek(10);
        Assert.Null(Exchange);
    }

    [Fact]
    public void AReplayThePlayerRefusedIsNotMarked()
    {
        Open(reported: 30.4);
        Send();
        _player.SeekAccepted = false;
        Ask.Replay(Exchange!.Response!.Sources[0]);
        Assert.Null(Exchange!.Replay);
        Assert.NotNull(Exchange.Response);
    }

    [Fact]
    public void SubtitlesBeingPreparedAreAskedForTenTimesAboutTheSameMoment()
    {
        Open(reported: 30.4);
        Api.OnAsk = (_, _) => Task.FromResult(Preparing());
        Send();
        Assert.Equal(AskPhase.Preparing, Exchange!.Phase);
        var playhead = 30d;
        for (var poll = 0; poll < 12; poll++)
        {
            _player.Advance(2.5);
            // Playing on while a poll waits does not start its wait again.
            _player.At(playhead += 0.5);
            _player.Advance(2.5);
        }
        Assert.Equal(11, Api.Questions.Count);
        Assert.All(Api.Questions, asked => Assert.Equal(30.4, asked.Question.AtSeconds));
        Assert.Equal(AskPhase.Stopped, Exchange!.Phase);
        Assert.Equal(1, _player.Reports);
        Assert.True(_player.View.Ask!.CanSend);
    }

    [Fact]
    public void PollingStopsPastTheMomentAndWhenTheTabIsLeft()
    {
        Open(reported: 30.4);
        Api.OnAsk = (_, _) => Task.FromResult(Preparing());
        Send();
        _player.At(51);
        Assert.Equal(AskPhase.Stopped, Exchange!.Phase);
        _player.Advance(30);
        Assert.Single(Api.Questions);

        _player.OnReport = () => Task.FromResult(CompanionHarness.Playing(51));
        Ask.Send();
        Assert.Equal(2, Api.Questions.Count);
        _player.Session.SelectTab(CompanionTab.JustSaid);
        _player.Advance(30);
        Assert.Equal(2, Api.Questions.Count);
        _player.Session.SelectTab(CompanionTab.Ask);
        Assert.Equal(AskPhase.Stopped, Exchange!.Phase);
    }

    [Fact]
    public void ThePollAlreadyOutIsReadAndNoOtherFollows()
    {
        Open(reported: 30.4);
        var paid = new TaskCompletionSource<WatchAnswer>();
        Api.OnAsk = (_, _) => Api.Questions.Count == 1 ? Task.FromResult(Preparing()) : paid.Task;
        Send();
        _player.Advance(5);
        Assert.Equal(2, Api.Questions.Count);
        _player.Session.Close();
        _player.Session.Toggle();
        Assert.Equal(AskPhase.Preparing, Exchange!.Phase);
        paid.SetResult(Answered());
        Assert.Equal(AskPhase.Answered, Exchange!.Phase);

        var unready = new TaskCompletionSource<WatchAnswer>();
        Api.OnAsk = (_, _) => Api.Questions.Count == 3 ? Task.FromResult(Preparing()) : unready.Task;
        Send();
        _player.Advance(5);
        _player.At(51);
        Assert.Equal(AskPhase.Preparing, Exchange!.Phase);
        unready.SetResult(Preparing());
        Assert.Equal(AskPhase.Stopped, Exchange!.Phase);
        _player.Advance(30);
        Assert.Equal(4, Api.Questions.Count);
    }

    [Fact]
    public void AnAccessChangeForgetsTheAnswerAndTheQuestionAskedButNotOtherText()
    {
        Open();
        Send();
        Ask.SetDraft("Who is Sana?");
        _player.Session.Reload();
        Assert.NotNull(Exchange);
        _player.Session.AccessChanged();
        Assert.Null(Exchange);
        Assert.Equal("Who is Sana?", _player.View.Ask!.Draft);

        var reply = new TaskCompletionSource<WatchAnswer>();
        Api.OnAsk = (_, _) => reply.Task;
        Ask.Send();
        _player.Session.AccessChanged();
        Assert.True(Api.Questions[^1].Token.IsCancellationRequested);
        reply.SetResult(Answered());
        Assert.Null(Exchange);
        Assert.Equal("", _player.View.Ask!.Draft);
        Assert.True(_player.View.Open);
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
        _player.Session.SetPlay(play);
        if (otherProfile)
        {
            Assert.False(_player.View.Open);
            _player.Session.Toggle();
            _player.Session.SelectTab(CompanionTab.Ask);
        }
        Assert.True(_player.View.Open);
        Assert.Null(Exchange);
        Assert.Equal("", _player.View.Ask!.Draft);
    }

    [Fact]
    public void AClosedPanelAndAnotherTabKeepTheAnswer()
    {
        Open();
        Send();
        _player.Session.SelectTab(CompanionTab.JustSaid);
        _player.Session.Close();
        _player.At(45);
        _player.Session.Toggle();
        _player.Session.SelectTab(CompanionTab.Ask);
        Assert.Equal(Question, Exchange!.Question);
        Assert.Equal(45, _player.View.Ask!.Position);
    }

    [Fact]
    public void ACitedLineOfAnotherFilePlaysThereWithAWayBack()
    {
        Open(reported: 30.4);
        Send();
        var sources = Exchange!.Response!.Sources;
        Assert.True(_player.Session.IsPlaying(sources[0]));
        Assert.Null(_player.Session.TakeCitedLine(sources[0]));

        _player.Session.SetRoom(inRoom: true, canSeek: true);
        Assert.Null(_player.Session.TakeCitedLine(sources[1]));
        Assert.True(_player.View.Open);
        _player.Session.SetRoom(inRoom: false, canSeek: true);

        var start = _player.Session.TakeCitedLine(sources[1]);

        Assert.Equal(new CitedLinePlay("episode:s02e03", 48200, 88, 90, new(CompanionHarness.Content, CompanionHarness.File, 30.4)), start);
        Assert.False(_player.View.Open);
        Assert.Equal(0, CitedLinePlay.StartFor(1.5));
    }

    [Fact]
    public void NothingPrintsTheQuestionOrTheAnswer()
    {
        Open();
        Send();
        Ask.SetDraft(Question);
        var printed = string.Join('|', _player.View, _player.View.Ask, Exchange, Exchange!.Response, Exchange.Response!.Sources[0],
            Api.Questions[0].Question, $"{_player.View.Previously}");
        foreach (var secret in new[] { "Oren", "Sana", "Say it was me" }) Assert.DoesNotContain(secret, printed);
    }
}
