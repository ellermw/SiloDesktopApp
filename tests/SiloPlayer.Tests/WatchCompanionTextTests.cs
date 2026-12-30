using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services.WatchCompanion;

namespace SiloPlayer.Tests;

/// <summary>The words for each state, against the official English (web/src/player/companion, en catalog).</summary>
public sealed class WatchCompanionTextTests
{
    private static WatchRecapBullet Bullet(bool line = true) => new()
    { Text = "Mara found the letter.", Episode = new() { Id = "e", Season = 1, Number = 3 }, Line = line ? new() { Text = "I hid it.", StartSeconds = 330 } : null };

    [Fact]
    public void TimesAreMinutesOrHours()
    {
        Assert.Equal(["0:00", "5:30", "59:59", "1:00:00", "2:03:04"], new double[] { -4, 330.9, 3599.9, 3600, 7384 }.Select(WatchCompanionText.Time));
        Assert.Equal("0:00", WatchCompanionText.Time(double.NaN));
    }

    [Fact]
    public void JustSaidNamesItsMomentAndItsState()
    {
        Assert.Equal("Before 20:13", WatchCompanionText.JustSaidScope(1213, null));
        Assert.Equal("Before 20:13 · From French subtitles", WatchCompanionText.JustSaidScope(1213, "French"));
        Assert.Equal(["Reading subtitles…", "Couldn’t read subtitles for this video. Try again later.", "No text subtitles for this video.", "Nothing said in the last 30 seconds."],
            new[] { JustSaidBody.Preparing, JustSaidBody.Failed, JustSaidBody.NoSubtitles, JustSaidBody.Empty }.Select(WatchCompanionText.JustSaidNotice));
        Assert.Equal("Only the host can seek in a Watch Party.", WatchCompanionText.JustSaidFooter(canSeek: false));
        Assert.Equal("Replay from 5:30: “I hid it.”", WatchCompanionText.Replay(330, "I hid it."));
    }

    [Fact]
    public void RecapsNameTheirEpisodes()
    {
        Assert.Equal("", WatchCompanionText.PreviouslyScope(null));
        Assert.Equal("Season 2 · Episodes 3–5", WatchCompanionText.PreviouslyScope(new RecapSpan(2, 3, 5)));
        Assert.Equal("Season 2 · Episode 3", WatchCompanionText.PreviouslyScope(new RecapSpan(2, 3, 3)));
        Assert.Equal(("E3 · 5:30", "S1 · E3 · 5:30"), (WatchCompanionText.BulletLabel(Bullet(), false), WatchCompanionText.BulletLabel(Bullet(), true)));
        Assert.Equal(("E3", "S1 · E3"), (WatchCompanionText.BulletLabel(Bullet(line: false), false), WatchCompanionText.BulletLabel(Bullet(line: false), true)));
        Assert.Equal(("Subtitle line · E3 · 5:30", "Subtitle line · S1 · E3 · 5:30"), (WatchCompanionText.CitedLine(Bullet(), false), WatchCompanionText.CitedLine(Bullet(), true)));
        var range = new WatchRecapRange { Season = 1, FirstEpisode = 8, LastEpisode = 10 };
        Assert.Equal(("Season 1", "Last 3 episodes · Show", "Last 3 episodes · Hide"),
            (WatchCompanionText.LastSeasonTitle(range), WatchCompanionText.LastSeasonMeta(range, false), WatchCompanionText.LastSeasonMeta(range, true)));
        range.FirstEpisode = 10;
        Assert.Equal("Last episode · Show", WatchCompanionText.LastSeasonMeta(range, false));
        Assert.Equal("Earlier episodes · E2–E4", WatchCompanionText.EarlierScope([.. new[] { 4, 2 }.Select(number => new WatchEarlierEpisode { Episode = new() { Number = number } })]));
        Assert.Null(WatchCompanionText.Notice(RecapNotice.None, false));
        Assert.Equal(("Getting earlier episodes ready…", "Writing last season’s recap…"), (WatchCompanionText.Notice(RecapNotice.Preparing, false), WatchCompanionText.Notice(RecapNotice.Preparing, true)));
        Assert.Equal("Recaps aren’t available for this library.", WatchCompanionText.Notice(RecapNotice.Off, false));
    }

    [Fact]
    public void SoFarSaysWhatItCoversAndWhatIsBeingWritten()
    {
        static CompanionSoFar State(SoFarBody body, int? writing = null, bool refused = false) => new(1213, body, null, 1050, writing, refused, default);
        Assert.Equal(["This episode · Up to 17:30", "This movie · Up to 17:30", "This part · Up to 17:30"], new[] { (false, false), (true, false), (true, true) }
            .Select(item => WatchCompanionText.SoFarScope(State(SoFarBody.Events), item.Item1, item.Item2)));
        Assert.Equal("This episode · Writing…", WatchCompanionText.SoFarScope(State(SoFarBody.Writing), false, false));
        Assert.Equal("Writing up to 20:00…", WatchCompanionText.SoFarNotice(State(SoFarBody.Events, writing: 1200)));
        Assert.Equal("Couldn’t write a recap. Try again later.", WatchCompanionText.SoFarNotice(State(SoFarBody.Events, refused: true)));
        Assert.Null(WatchCompanionText.SoFarNotice(State(SoFarBody.Events)));
        Assert.Equal("No text subtitles for this video.", WatchCompanionText.SoFarNotice(State(SoFarBody.Empty) with { Section = new() { State = "empty", Reason = "no_subtitles" } }));
        Assert.Equal(["Available after 2:00.", "Pause for a moment to summarize what’s happened so far.", "Nothing to recap yet."],
            new[] { SoFarBody.TooEarly, SoFarBody.NotStarted, SoFarBody.Empty }.Select(body => WatchCompanionText.SoFarNotice(State(body))));
    }

    [Fact]
    public void AskSaysWhatItUsesWhatIsSentAndWhyThereIsNoAnswer()
    {
        Assert.Equal("Sends your question and subtitles up to 20:13 to your server’s AI provider. Silo does not save your questions.", WatchCompanionText.AskDisclosure(1213));
        Assert.Equal(["Uses earlier episodes and this episode through 20:13.", "Uses this movie through 20:13.", "Uses earlier parts and this part through 20:13."],
            new[] { (false, false), (true, false), (true, true) }.Select(item => WatchCompanionText.AskEmpty(1213, item.Item1, item.Item2)));
        static AskExchange Exchange(AskPhase phase, AskFailure failure = AskFailure.None, double wait = 0) =>
            new() { Question = "Who hid it?", At = 1213, Phase = phase, Failure = failure, RetryAfterSeconds = wait };
        Assert.Equal(("Reading subtitles…", "Nothing has been sent to the AI provider yet."), WatchCompanionText.AskState(Exchange(AskPhase.Preparing)));
        Assert.Equal(("Subtitles are still being prepared", "Send again to ask from where you are now."), WatchCompanionText.AskState(Exchange(AskPhase.Stopped)));
        Assert.Equal(("Too many questions", "Try again in 30 seconds."), WatchCompanionText.AskState(Exchange(AskPhase.Failed, AskFailure.RateLimited, 29.2)));
        Assert.Equal(("Too many questions", "Try again in 1 second."), WatchCompanionText.AskState(Exchange(AskPhase.Failed, AskFailure.RateLimited, 1)));
        Assert.StartsWith("Silo couldn’t match", WatchCompanionText.AskState(Exchange(AskPhase.Failed, AskFailure.PositionMismatch)).Text);
        Assert.StartsWith("Ask isn’t available", WatchCompanionText.AskState(Exchange(AskPhase.Failed, AskFailure.Off)).Text);
        Assert.Equal("The movie so far doesn’t say. Ask about something that has already happened through 20:13.", WatchCompanionText.AskNoAnswer(1213, true, false));
    }

    [Fact]
    public void AnAnswerSaysHowMuchItRestsOn()
    {
        static WatchAnswerCoverage Coverage(int total, int read, bool partial, string playing) => new() { EpisodesTotal = total, EpisodesRead = read, Partial = partial, PlayingSubtitles = playing };
        Assert.Equal("", WatchCompanionText.AskCoverage(Coverage(4, 4, false, "ready"), false));
        Assert.Equal("Based on 3 of 4 earlier episodes.", WatchCompanionText.AskCoverage(Coverage(4, 3, true, "ready"), false));
        Assert.Equal("No text subtitles for this video. Based on 1 of 1 earlier part.", WatchCompanionText.AskCoverage(Coverage(1, 1, false, "none"), true));
        Assert.Equal("Couldn’t read subtitles for this video.", WatchCompanionText.AskUnreadable(Coverage(0, 0, false, "failed")));
        Assert.Null(WatchCompanionText.AskUnreadable(Coverage(2, 0, false, "failed")));
        Assert.Null(WatchCompanionText.AskUnreadable(Coverage(0, 0, false, "ready")));
    }

    [Fact]
    public void SourcesAndTheWayBackNameTheirPlace()
    {
        var here = new WatchAnswerSource { N = 1, Season = 1, Episode = 3, StartSeconds = 330, Text = "I hid it." };
        var part = new WatchAnswerSource { N = 2, Part = 2, StartSeconds = 1, Text = "Run." };
        Assert.Equal(("This episode · 5:30", "This episode · 5:30 · Replaying"), (WatchCompanionText.AskPlace(here, true, false, false), WatchCompanionText.AskPlace(here, true, false, true)));
        Assert.Equal(("This movie · 5:30", "S1 · E3 · 5:30"), (WatchCompanionText.AskPlace(here, true, true, false), WatchCompanionText.AskPlace(here, false, false, false)));
        Assert.Equal("Part 2 · 0:01", WatchCompanionText.AskPlace(part, false, true, false));
        // A play for a line starts two seconds before it, and never before the file does.
        Assert.Equal(("Play S1 · E3 from 5:28: “I hid it.”", "Play Part 2 from 0:00: “Run.”"), (WatchCompanionText.AskPlay(here), WatchCompanionText.AskPlay(part)));
        Assert.Equal("Back to S2 · E6 · 20:13", WatchCompanionText.BackTo(new CompanionPlace(2, 6, 1), 1213.5));
        Assert.Equal("Back to Part 3 · 20:13", WatchCompanionText.BackTo(new CompanionPlace(null, null, 3), 1213.5));
        Assert.Equal("Answered at 20:13 · replaying 5:30", WatchCompanionText.AskReplaying(1213, 330));
    }

    [Fact]
    public void TheChipAndTheCardDimTheirSecondPart()
    {
        Assert.Equal(new CompanionLabel("Previously on ", "· S2 · E3–E5"), WatchCompanionText.Chip(new(false, new RecapSpan(2, 3, 5), null), compact: false));
        Assert.Equal(new CompanionLabel("Previously on ", "· E3"), WatchCompanionText.Chip(new(false, new RecapSpan(2, 3, 3), null), compact: true));
        Assert.Equal("Previously on", WatchCompanionText.Chip(new(false, null, null), false).Text);
        Assert.Equal("Season 1 recap", WatchCompanionText.Chip(new(true, null, 1), false).Text);
        Assert.Equal(new CompanionLabel("So far ", "· Up to 20:00"), WatchCompanionText.CardSoFar(new(1200, "Marlow left.")));
        Assert.Equal(new CompanionLabel("So far ", "· Writing…"), WatchCompanionText.CardSoFar(new(1213, null)));
        Assert.Equal(new CompanionLabel("Just said ", "· 2 lines"), WatchCompanionText.CardLines(new(2, "Cast off!")));
        Assert.Equal(new CompanionLabel("Just said ", "· 1 line"), WatchCompanionText.CardLines(new(1, "Cast off!")));
        var lastSeason = new CompanionRecapRow(true, null, 1, 3, null);
        Assert.Equal(("Season 1 recap", "Last 3 episodes · Open to view"), (WatchCompanionText.CardRecap(lastSeason).Text, WatchCompanionText.CardRecapPreview(lastSeason)));
    }
}
