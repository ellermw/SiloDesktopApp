using SiloPlayer.Core.Services.LiveTv;
using SiloPlayer.Services.LiveTv;
using static SiloPlayer.Core.Services.LiveTv.LiveSessionRules;

namespace SiloPlayer.Tests.LiveTv;

/// <summary>Pause, rewind and the way back to live: the WebUI's <c>LivePlayer.timeline.test.tsx</c> over the fake mpv.</summary>
public sealed class LiveTimeshiftTests
{
    [Fact]
    public void TheSourceBurstIsBufferAndTheBarGrowsIntoTheWholeAllowance()
    {
        var first = new LiveWindow(10, 18, 1, 8, true) { Direct = true };
        var bar = LiveTimelineView.Of(LivePosition.Of(first, null, 10, 300), true, 300);
        Assert.Equal(300, bar.Span);
        Assert.Equal(0, bar.Available);
        var after = LiveTimelineView.Of(LivePosition.Of(first with { End = 35 }, null, 27, 300), true, 300);
        Assert.Equal(17, after.Available);
        Assert.True(after.CanBack);
    }

    [Fact]
    public void ADirectSeekAndGoLiveKeepTheSessionAndUseNewDecoderFiles()
    {
        var kit = ChannelKit.WithDirect().On("a");
        var direct = Assert.IsType<ChannelKit.DirectRelay>(kit.Last);
        kit.Screen.Position = 32;
        kit.Player.TogglePause();
        kit.Player.SeekBehind(10);
        kit.Screen.Position = 22;
        kit.Show();
        Assert.True(kit.Screen.Paused);
        Assert.Equal(22, Assert.Single(direct.Opened));
        kit.Player.GoLive();
        kit.Show();
        Assert.False(kit.Screen.Paused);
        Assert.True(kit.AtLive);
        Assert.Null(direct.Opened[1]);
        Assert.Same(direct, Assert.Single(kit.Relays));
        Assert.Single(kit.Starts);
        Assert.DoesNotContain(kit.Screen.Told, command => command.StartsWith("seek "));
        kit.Rewind = 0;
        kit.Clock.Advance(15_000);
        Assert.Equal(0, direct.Allowance);
        Assert.False(Is(kit, "seekable"));
    }

    [Fact]
    public void ADirectRewindNeverShowsTheTransientZeroOfTheNewDecoderFile()
    {
        var kit = ChannelKit.WithDirect().On("a");
        kit.Player.SetControlsShown(true);
        kit.Screen.Position = 32;
        kit.Player.TogglePause();
        kit.Player.SeekBehind(6);
        kit.Screen.Position = 0;
        kit.Show();
        Assert.Equal(6, Of(kit, "behind"));
        Assert.True(Of(kit, "behind") <= Of(kit, "available"));
        kit.Screen.Position = 25;
        kit.Clock.Advance(250);
        Assert.Equal(7, Of(kit, "behind"));
    }

    [Fact]
    public void WithoutRewindTheFirstPictureCanBeLateAndTheSecondStallKeepsItsRefill()
    {
        var kit = ChannelKit.WithDirect(rewind: 0);
        kit.Player.Start("a");
        kit.Clock.Advance(3000);
        var direct = Assert.IsType<ChannelKit.DirectRelay>(kit.Last);
        direct.Window = new(32, 40, 1, 8, true) { Direct = true };
        kit.Screen.Position = 29;
        kit.Show();
        kit.Play(1);
        Assert.Empty(direct.Opened);
        kit.Player.OnBuffering(true);
        kit.Clock.Advance(500);
        kit.Player.OnBuffering(false);
        kit.Play(1);
        kit.Player.OnBuffering(true);
        kit.Clock.Flush();
        Assert.Contains("refill 5", kit.Screen.Told);
        direct.Window = new(39, 47, 1, 8, true) { Direct = true };
        kit.Clock.Advance(5000);
        kit.Player.OnBuffering(false);
        kit.Play(1);
        Assert.Empty(direct.Opened);
        Assert.Single(kit.Relays);
    }

    [Fact]
    public void AutomaticLiveRedialsAreBoundedWhenDirectKeepsFallingFarBehind()
    {
        var kit = ChannelKit.WithDirect(rewind: 0).On("a");
        var direct = Assert.IsType<ChannelKit.DirectRelay>(kit.Last);
        for (var i = 0; i < 6; i++)
        {
            direct.Window = new(60, 68, 1, 8, true) { Direct = true };
            kit.Play(0.5);
            kit.Show();
        }
        Assert.Equal(3, direct.Opened.Count);
    }

    [Fact]
    public void WithoutRewindDirectResumesAtLiveAndNeverOpensAnEarlierPiece()
    {
        var kit = ChannelKit.WithDirect(rewind: 0).On("a");
        var direct = Assert.IsType<ChannelKit.DirectRelay>(kit.Last);
        kit.Player.TogglePause();
        kit.Player.SeekBehind(10);
        Assert.Empty(direct.Opened);
        kit.Player.TogglePause();
        kit.Show();
        Assert.Null(Assert.Single(direct.Opened));
        Assert.True(kit.AtLive);
    }

    /// <summary>A channel that plays, with this much rewind, whose playlist holds these seconds.</summary>
    private static ChannelKit On(double rewind = 300, double start = 300, double end = 600, double at = 594)
    {
        var kit = new ChannelKit { Rewind = rewind }.On("a");
        Holds(kit, start, end, at);
        // Until it has played, mpv may still name a second of the file before.
        kit.Screen.Position = at - 0.5;
        kit.Clock.Advance(500);
        kit.Screen.Position = at;
        kit.Clock.Advance(500);
        kit.Screen.Told.Clear();
        return kit;
    }

    /// <summary>The playlist was read, and holds this now.</summary>
    private static void Holds(ChannelKit kit, double start, double end, double? at = null)
    {
        if (at is { } position) kit.Screen.Position = position;
        kit.Last.Window = new(start, end, 2, null, true);
        kit.Last.Say(LiveRelayEvent.Advanced);
        kit.Clock.Flush();
    }

    /// <summary>The channel goes on for this long, and the picture with it unless it stands still.</summary>
    /// <param name="fills">The playlist has not reached the window's length: it loses nothing at its start.</param>
    private static void Passes(ChannelKit kit, int seconds, bool plays, bool fills = false)
    {
        for (var half = 1; half <= seconds * 2; half++)
        {
            if (plays) kit.Screen.Position += 0.5;
            kit.Clock.Advance(500);
            if (half % 4 == 0 && kit.Last.Window is { } window) Holds(kit, window.Start + (fills ? 0 : 2), window.End + 2);
        }
    }

    private static double Of(ChannelKit kit, string name) => kit.Bar.GetProperty(name).GetDouble();
    private static bool Is(ChannelKit kit, string name) => kit.Bar.GetProperty(name).GetBoolean();
    private static string Clock(ChannelKit kit) => kit.Bar.GetProperty("clock").GetString()!;

    [Fact]
    public void TheThumbStaysAtTheEndWhileTheViewerFollowsLive()
    {
        var kit = On();
        var seen = new HashSet<(bool, double)>();
        // A segment every 2 s; the picture drifts between 4 and 11 s from the end.
        for (var round = 0; round < 40; round++)
        {
            Holds(kit, 300 + round * 2, 600 + round * 2, 600 + round * 2 - 4 - round % 15 * 0.5);
            kit.Clock.Advance(500);
            seen.Add((kit.AtLive, Of(kit, "behind")));
            kit.Screen.Position += 1.5;
            kit.Clock.Advance(1_500);
            seen.Add((kit.AtLive, Of(kit, "behind")));
        }
        Assert.Equal((true, 0d), Assert.Single(seen));
        Assert.Equal("", Clock(kit));
        Assert.DoesNotContain(kit.Screen.Told, told => told.StartsWith("seek"));
    }

    [Fact]
    public void ForwardDoesNothingAtLiveAndNobodyAheadOfItIsMovedBack()
    {
        // A first viewer plays within a segment or two of the end.
        var kit = On(start: 500, at: 598.5);
        kit.Player.Skip(back: false);
        kit.Player.GoLive();
        Assert.Empty(kit.Screen.Told);
        Assert.False(Is(kit, "forward"));
        Assert.True(kit.AtLive);
    }

    [Fact]
    public void OneDistanceBehindLiveIsHeldWhileThePicturePlaysAndThePlaylistGrowsInSteps()
    {
        var kit = On();
        // Half of a 294 s window.
        kit.Player.SeekBehind(147);
        Assert.InRange(kit.Screen.Position, 445, 449);
        var seen = new HashSet<string>();
        for (var round = 0; round < 30; round++)
        {
            Passes(kit, 2, plays: true);
            seen.Add(Clock(kit));
        }
        Assert.Matches(@"^−2:2\d$", Assert.Single(seen));
        Assert.False(kit.AtLive);
        Assert.True(Is(kit, "forward") && Is(kit, "back"));
        Assert.Single(kit.Screen.Told);
    }

    [Fact]
    public void OnePressReturnsToLiveAndFollowsIt()
    {
        var kit = On();
        kit.Player.Skip(back: true);
        kit.Player.Skip(back: true);
        Assert.Equal(574, kit.Screen.Position);
        Assert.False(kit.AtLive);
        kit.Player.GoLive();
        // A few seconds before the playlist's end, so that there is something to play.
        Assert.Equal(594, kit.Screen.Position);
        Assert.True(kit.AtLive);
        Assert.Equal(0, Of(kit, "behind"));
        Assert.Equal(["seek 584", "seek 574", "seek 594"], kit.Screen.Told);
        // A picture is moved in its file: nothing is loaded anew and no cover comes up.
        Assert.Single(kit.Relays);
        Assert.False(kit.Covered);
    }

    [Fact]
    public void AMoveStaysInsideThePlaylistAndTheWindow()
    {
        // The playlist holds 100 s to 600 s; the session may go back 120 s.
        var kit = On(rewind: 120, start: 100);
        Assert.Equal(114, Of(kit, "span"));
        kit.Player.SeekBehind(double.PositiveInfinity);
        Assert.Equal(480, kit.Screen.Position);
        Assert.False(Is(kit, "back"));
        kit.Player.Skip(back: true);
        Assert.Equal(480, kit.Screen.Position);
        kit.Player.SeekBehind(0);
        Assert.Equal(594, kit.Screen.Position);
        kit.Player.Skip(back: true);
        Assert.Equal(584, kit.Screen.Position);
        // The playlist's first segment is about to go: as far back as the bar goes is the one after it.
        Holds(kit, 540, 660, 654);
        kit.Player.SeekBehind(500);
        Assert.Equal(542, kit.Screen.Position);
    }

    [Fact]
    public void TheLeftmostPointAndHomeAgreeBetweenPlaylistReadings()
    {
        var kit = On(rewind: 120);
        kit.Clock.Advance(2_000);
        // The projected edge has moved on, but the session still starts at 600 - 120.
        var left = Of(kit, "available");
        Assert.Equal(Of(kit, "span"), left);
        kit.Player.SeekBehind(left);
        Assert.Equal(480, kit.Screen.Position);
        kit.Player.SeekBehind(double.PositiveInfinity);
        Assert.Equal(["seek 480", "seek 480"], kit.Screen.Told);
    }

    [Fact]
    public void OnlyWhatTheChannelHoldsIsReachedWhileItsPlaylistFills()
    {
        var kit = On(rewind: 1800, start: 0, end: 40, at: 34);
        Assert.Equal(1794, Of(kit, "span"));
        Assert.InRange(Of(kit, "available"), 32, 34);
        kit.Player.SeekBehind(1400);
        Assert.Equal(2, kit.Screen.Position);
    }

    [Fact]
    public void TheSkipsAreTheProfilesAndNeverPassLive()
    {
        var kit = On();
        Assert.True(Is(kit, "back"));
        for (var i = 0; i < 6; i++) kit.Player.Skip(back: true);
        Assert.Equal(534, kit.Screen.Position);
        kit.Player.Skip(back: false);
        Assert.Equal(564, kit.Screen.Position);
        Assert.False(kit.AtLive);
        // Thirty seconds on from here would pass live: it lands on it.
        kit.Player.Skip(back: false);
        Assert.Equal(594, kit.Screen.Position);
        Assert.True(kit.AtLive);
        Assert.False(Is(kit, "forward"));
    }

    [Fact]
    public void QuickSkipsCountFromWhereTheLastOneIsGoing()
    {
        var kit = On();
        // mpv names the second of a seek a moment after it was asked for it.
        kit.Screen.Lags = true;
        kit.Player.Skip(back: true);
        kit.Clock.Advance(60);
        kit.Player.Skip(back: true);
        kit.Player.Skip(back: true);
        Assert.Equal(["seek 584", "seek 574", "seek 564"], kit.Screen.Told);
        Assert.InRange(Of(kit, "behind"), 29, 32);
        kit.Screen.Position = 564;
        kit.Clock.Advance(500);
        Assert.InRange(Of(kit, "behind"), 29, 32);
    }

    [Fact]
    public void APauseOfAFewSecondsIsAtLiveAgain()
    {
        var kit = On();
        kit.Player.TogglePause();
        Assert.False(kit.AtLive);
        Passes(kit, 4, plays: false);
        kit.Player.TogglePause();
        Assert.True(kit.AtLive);
        Assert.Equal(["pause", "play"], kit.Screen.Told);
    }

    [Fact]
    public void ALongerPauseStaysBehindByItsLengthAndIsSeenToFallBehind()
    {
        var kit = On();
        kit.Player.TogglePause();
        Passes(kit, 120, plays: false);
        Assert.Matches(@"^−2:0\d$", Clock(kit));
        kit.Player.TogglePause();
        Assert.False(kit.AtLive);
        Assert.Matches(@"^−2:0\d$", Clock(kit));
        Assert.Equal(["pause", "play"], kit.Screen.Told);
        Assert.Empty(kit.Screen.Toasts);
    }

    [Fact]
    public void APausedPictureIsMovedWithoutBeingStarted()
    {
        var kit = On();
        kit.Player.TogglePause();
        kit.Player.Skip(back: true);
        kit.Player.OnPictureShown();
        kit.Clock.Flush();
        kit.Player.SeekBehind(147);
        Assert.InRange(kit.Screen.Position, 445, 449);
        Assert.True(kit.Screen.Paused);
        Assert.DoesNotContain("play", kit.Screen.Told);
        // To live is to play.
        kit.Player.GoLive();
        Assert.Equal(["seek 594", "play"], kit.Screen.Told.TakeLast(2));
        Assert.True(kit.AtLive);
    }

    [Fact]
    public void APauseLongerThanTheWindowGoesOnFromTheEarliestSecondAndSaysSo()
    {
        var kit = On(rewind: 60, start: 540);
        kit.Player.TogglePause();
        Holds(kit, 630, 690);
        kit.Player.TogglePause();
        Assert.Equal(632, kit.Screen.Position);
        Assert.Equal("You were paused for longer than this channel keeps. Playing from the earliest point it still has.", Assert.Single(kit.Screen.Toasts).Text);
        Assert.False(kit.AtLive);
        Assert.False(kit.Screen.Paused);
    }

    [Fact]
    public void AWindowTooShortToDragIsAFixedBarAndAPausePicksUpAtLive()
    {
        var kit = On(rewind: 24, start: 560);
        Assert.False(Is(kit, "seekable") || Is(kit, "back") || Is(kit, "forward"));
        kit.Player.Skip(back: true);
        kit.Player.SeekBehind(15);
        Assert.Empty(kit.Screen.Told);
        kit.Player.TogglePause();
        Assert.False(Is(kit, "forward"));
        // A short one without a word.
        Holds(kit, 564, 604);
        kit.Player.TogglePause();
        Assert.Equal(["pause", "seek 598", "play"], kit.Screen.Told);
        Assert.Empty(kit.Screen.Toasts);
        kit.Player.TogglePause();
        Holds(kit, 600, 640);
        kit.Player.TogglePause();
        Assert.Equal(634, kit.Screen.Position);
        Assert.Equal("This channel has no rewind, so it picks up at live.", Assert.Single(kit.Screen.Toasts).Text);
        Assert.True(kit.AtLive);
    }

    [Fact]
    public void APictureTheWindowMovedPastGoesOnFromTheEarliestSecondThereIs()
    {
        var kit = On();
        kit.Player.SeekBehind(double.PositiveInfinity);
        Assert.Equal(302, kit.Screen.Position);
        kit.Player.OnPictureShown();
        // It plays along the window's start, a segment under it between readings: left alone.
        Holds(kit, 302, 602, 301);
        kit.Clock.Advance(500);
        Assert.Equal(301, kit.Screen.Position);
        Assert.Empty(kit.Screen.Toasts);
        // It stood waiting while the channel moved on.
        Holds(kit, 330, 630, 302);
        kit.Clock.Advance(500);
        Assert.Equal(332, kit.Screen.Position);
        Assert.Equal("This channel no longer keeps that moment. Playing from the earliest point it still has.", Assert.Single(kit.Screen.Toasts).Text);
        Assert.False(kit.AtLive);
    }

    [Fact]
    public void APictureThatComesUpToLiveIsAtLive()
    {
        var kit = On();
        kit.Player.Skip(back: true);
        Assert.False(kit.AtLive);
        // The channel's source stood still for a while, and the picture played on.
        kit.Screen.Position = 593.6;
        kit.Clock.Advance(500);
        Holds(kit, 300, 600, 599);
        kit.Clock.Advance(500);
        Assert.True(kit.AtLive);
    }

    [Fact]
    public void AStreamSetUpAnewUnderAViewerWhoHadGoneBackPicksUpAtLiveAndSaysSo()
    {
        var kit = On();
        kit.Player.Skip(back: true);
        kit.Last.Say(LiveRelayEvent.EpochRetired);
        kit.Show();
        Assert.Equal("The channel's stream restarted, so it picks up at live.", Assert.Single(kit.Screen.Toasts).Text);
        Assert.Equal(2, kit.Relays.Count);
        Assert.True(kit.AtLive);
        // One who followed live is told nothing of it.
        kit.Last.Say(LiveRelayEvent.EpochRetired);
        kit.Show();
        Assert.Single(kit.Screen.Toasts);
    }

    [Fact]
    public void AWindowThatShrinksMovesOnlyAPictureItNoLongerCovers()
    {
        var kit = On();
        for (var i = 0; i < 6; i++) kit.Player.Skip(back: true);
        Assert.Equal(534, kit.Screen.Position);
        // A minute of window from an end at 600 starts at 540.
        Shrinks(60);
        Assert.Equal(594, kit.Screen.Position);
        Assert.True(kit.AtLive);
        Holds(kit, 300, 600, 594);
        for (var i = 0; i < 3; i++) kit.Player.Skip(back: true);
        Shrinks(40);
        Assert.Equal(564.5, kit.Screen.Position);
        Assert.False(kit.AtLive);
        // None left: there is nothing to show the place on.
        Shrinks(0);
        Assert.Equal(594, kit.Screen.Position);
        Assert.True(kit.AtLive);
        Assert.False(Is(kit, "seekable"));

        // The heartbeat says so. The picture plays a little and stands until then, which only the test does.
        void Shrinks(double to)
        {
            kit.Rewind = to;
            var at = kit.Screen.Position += 0.5;
            kit.Clock.Advance(500);
            for (var beats = kit.Beats.Count; kit.Beats.Count == beats;)
            {
                kit.Screen.Position = at;
                kit.Clock.Advance(500);
            }
            kit.Clock.Flush();
        }
    }

    [Fact]
    public void AWaitForAMoveShowsARingAndIsNoStall()
    {
        var kit = On();
        kit.Player.SeekBehind(200);
        kit.Player.OnBuffering(true);
        kit.Clock.Advance(299);
        Assert.False(kit.Stall.GetProperty("ring").GetBoolean());
        kit.Clock.Advance(1);
        Assert.True(kit.Stall.GetProperty("ring").GetBoolean());
        kit.Player.OnBuffering(false);
        kit.Player.OnPictureShown();
        kit.Clock.Flush();
        Assert.False(kit.Stall.GetProperty("ring").GetBoolean());
        Assert.Equal(0, kit.Player.Snapshot().Stalls.Count);
        Assert.False(kit.Covered);
        // One that comes at once shows none.
        kit.Player.Skip(back: true);
        kit.Clock.Advance(100);
        kit.Player.OnPictureShown();
        kit.Clock.Advance(1_000);
        Assert.False(kit.Stall.GetProperty("ring").GetBoolean());
    }

    [Fact]
    public void ASeekWithoutARestartStopsWaitingWhenTheOldPicturePlaysOn()
    {
        var kit = On();
        kit.Screen.Lags = true;
        kit.Player.Skip(back: true);
        kit.Clock.Advance(300);
        Assert.True(kit.Stall.GetProperty("ring").GetBoolean());
        kit.Play(5);
        Assert.False(kit.Stall.GetProperty("ring").GetBoolean());
        Assert.Equal(0, kit.Player.Snapshot().Stalls.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnEarlierRestartCannotFinishTheNextSeek(bool alreadyPosted)
    {
        var kit = On();
        kit.Screen.Lags = true;
        kit.Player.Skip(back: true);
        kit.Screen.Position = 584;
        if (alreadyPosted) kit.Player.OnPictureShown();
        kit.Player.Skip(back: true);
        Assert.Equal(["seek 584", "seek 574"], kit.Screen.Told);
        if (!alreadyPosted) kit.Player.OnPictureShown();
        kit.Clock.Advance(300);
        Assert.True(kit.Stall.GetProperty("ring").GetBoolean());
        kit.Player.OnBuffering(true);
        kit.Clock.Advance(2_000);
        kit.Player.OnBuffering(false);
        kit.Clock.Flush();
        Assert.True(kit.Stall.GetProperty("ring").GetBoolean());
        Assert.Equal(0, kit.Player.Snapshot().Stalls.Count);
        kit.Screen.Position = 574;
        kit.Player.OnPictureShown();
        kit.Clock.Flush();
        Assert.False(kit.Stall.GetProperty("ring").GetBoolean());
    }

    [Fact]
    public void AMoveLeftBehindByAChangeOfChannelShowsNoRingOverTheNext()
    {
        var kit = On();
        kit.Player.SeekBehind(200);
        kit.Clock.Advance(100);
        kit.Player.Step(ChannelStep.Up);
        kit.Show();
        Assert.False(kit.Covered);
        kit.Play(4);
        Assert.False(kit.Stall.GetProperty("ring").GetBoolean());
        Assert.True(kit.AtLive);
    }

    [Fact]
    public void APictureThatStopsWhileThePlaylistKeepsPushingItForwardIsAFailure()
    {
        var kit = On(rewind: 60, start: 540);
        kit.Player.SeekBehind(double.PositiveInfinity);
        for (var step = 0; step <= StartGiveUpMs / 2_000 && !kit.Covered; step++)
        {
            // Each move shows a picture, and it stands there.
            kit.Player.OnPictureShown();
            Holds(kit, 542 + step * 2, 602 + step * 2);
            kit.Clock.Advance(2_000);
        }
        Assert.True(kit.Covered);
    }

    [Fact]
    public void GoingToLiveClosesWhatAStallLeftBehind()
    {
        var kit = On();
        kit.Player.OnBuffering(true);
        kit.Clock.Advance(4_000);
        Holds(kit, 304, 604);
        kit.Player.OnBuffering(false);
        kit.Clock.Flush();
        // It follows live from further back, and is at live there.
        Assert.True(kit.AtLive && Is(kit, "can_go_closer"));
        kit.Player.GoLive();
        Assert.Equal("seek 598", kit.Screen.Told[^1]);
        Assert.False(Is(kit, "can_go_closer"));
    }

    [Fact]
    public void TheTimelineIsReadOnlyWhileItsBarIsSeen()
    {
        var kit = On(rewind: 1800, start: 0, end: 40, at: 34);
        int Told() => kit.Screen.Messages.Count(message => message == "osc-live-bar");
        var before = Told();
        Passes(kit, 10, plays: true, fills: true);
        Assert.InRange(Told() - before, 4, 12);
        kit.Player.SetControlsShown(false);
        before = Told();
        Passes(kit, 60, plays: true, fills: true);
        Assert.Equal(before, Told());
        kit.Player.SetControlsShown(true);
        Assert.InRange(Of(kit, "available"), 100, 108);
        // A move from hidden controls is told at once.
        kit.Player.SetControlsShown(false);
        kit.Player.Skip(back: true);
        Assert.False(kit.AtLive);
    }

    [Fact]
    public void ARetiredPlaylistDisablesThePausedBarImmediately()
    {
        var kit = On();
        kit.Player.TogglePause();
        Assert.True(Is(kit, "seekable"));
        kit.Last.Say(LiveRelayEvent.EpochRetired);
        kit.Clock.Flush();
        Assert.False(Is(kit, "seekable") || Is(kit, "back") || Is(kit, "forward"));
        kit.Player.SeekBehind(100);
        Assert.Equal(["pause"], kit.Screen.Told);
        kit.Player.GoLive();
        kit.Show();
        Assert.Equal(2, kit.Relays.Count);
        Assert.True(kit.AtLive);
    }

    [Fact]
    public void ARestingPictureIsNotMoved()
    {
        var kit = On();
        kit.Player.TogglePause();
        kit.OnRead = _ => Task.FromResult(kit.Session("s1", "a", "ended", "expired"));
        kit.Player.SessionEnded("s1", "expired");
        kit.Last.Say(LiveRelayEvent.SessionGone);
        kit.Clock.Advance(2_000);
        kit.Screen.Told.Clear();
        kit.Player.Skip(back: true);
        kit.Player.SeekBehind(100);
        Assert.Empty(kit.Screen.Told);
        Assert.False(Is(kit, "seekable"));
        Assert.False(Is(kit, "back") || Is(kit, "forward"));
        kit.Player.GoLive();
        kit.Show();
        Assert.Equal(2, kit.Starts.Count);
        Assert.True(kit.AtLive);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ARewoundPictureLosingItsTimelineReloadsAtLive(bool shortPause)
    {
        var kit = On();
        kit.Player.Skip(back: true);
        kit.Player.OnPictureShown();
        kit.Clock.Flush();
        Assert.Equal(584, kit.Screen.Position);
        kit.Last.Window = kit.Last.Window! with { ReliableSeeks = false };
        kit.Clock.Advance(500);
        Assert.False(kit.AtLive);
        Assert.False(Is(kit, "seekable"));
        if (shortPause)
        {
            kit.Player.TogglePause();
            kit.Clock.Advance(500);
            kit.Player.TogglePause();
        }
        else kit.Player.GoLive();
        kit.Show();
        Assert.Equal(2, kit.Relays.Count);
        Assert.Single(kit.Starts);
        Assert.True(kit.AtLive);
    }

    [Fact]
    public void AStreamWithoutATimelineOfItsOwnHasNoRewindAndIsLoadedAnewAfterAPause()
    {
        var kit = On();
        kit.Last.Window = kit.Last.Window! with { ReliableSeeks = false };
        kit.Screen.Position = 3;
        kit.Clock.Advance(2_000);
        Assert.False(Is(kit, "seekable"));
        Assert.Empty(kit.Screen.Told);
        kit.Player.TogglePause();
        kit.Clock.Advance(5_000);
        kit.Player.TogglePause();
        Assert.Single(kit.Relays);
        kit.Player.TogglePause();
        kit.Clock.Advance(30_000);
        kit.Player.TogglePause();
        kit.Show();
        Assert.Equal(2, kit.Relays.Count);
        Assert.Equal("This channel has no rewind, so it picks up at live.", Assert.Single(kit.Screen.Toasts).Text);
    }
}
