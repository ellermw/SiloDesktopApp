using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.LiveTv;
using SiloPlayer.Core.Services.LiveTv;

namespace SiloPlayer.Tests.LiveTv;

/// <summary>Ported from the WebUI's <c>useTVPlaying.test.tsx</c> and <c>onNow.test.ts</c>.</summary>
public sealed class ChannelNowPlayingTests
{
    /// <summary>A schedule of clips end to end from the epoch: the one on air is the one this instant falls in.</summary>
    private sealed class Kit
    {
        public FakeLiveClock Clock { get; } = new();
        public TvServerClock Server { get; }
        public List<string> Asked { get; } = [];
        public List<Exception> Failures { get; } = [];
        public long ClipMs { get; set; } = 10_000;
        public int Listed { get; set; } = 5;
        public bool Withheld { get; set; }
        public Exception? Error { get; set; }
        public Task? Held { get; set; }
        public double AheadMs { get; set; }
        public ChannelNowPlaying Playing { get; }

        public Kit()
        {
            Server = new(Clock);
            Playing = new(Clock, Server, async (channelId, ct) =>
            {
                Asked.Add(channelId);
                if (Held != null) await Held;
                if (Error != null) throw Error;
                var now = Clock.NowMs + (long)AheadMs;
                var index = now / ClipMs;
                return new()
                {
                    ServerTime = DateTimeOffset.FromUnixTimeMilliseconds(now),
                    Items = [new()
                    {
                        Channel = new() { Id = channelId, Name = "One", Listed = false },
                        Now = Withheld ? null : Clip(index), Reason = Withheld ? "no_program" : null,
                        Upcoming = [.. Enumerable.Range(1, Listed).Select(i => Clip(index + i))],
                    }],
                };
            }, Failures.Add);
        }

        private TvPlaySlot Clip(long n) => new()
        {
            Program = new()
            {
                Id = $"clip-{n}", Title = $"Clip {n}",
                StartAt = DateTimeOffset.FromUnixTimeMilliseconds(n * ClipMs), EndAt = DateTimeOffset.FromUnixTimeMilliseconds((n + 1) * ClipMs),
            },
        };

        public Kit On(string channelId = "ch-1")
        {
            Playing.Watch(channelId);
            Clock.Flush();
            return this;
        }

        public string? Now => Playing.View.Now?.Program.Title;
        public string OnAir => $"Clip {(Clock.NowMs + (long)AheadMs) / ClipMs}";
    }

    [Fact]
    public void WalksTenSecondClipsByTheClockWithNoRequest()
    {
        var kit = new Kit().On();
        Assert.True(kit.Playing.View.Known);
        Assert.Equal(5, kit.Playing.View.Upcoming.Count);
        // Also for a channel the profile unlisted, by the same read.
        Assert.False(kit.Playing.View.Channel?.Listed);
        for (var step = 0; step < 4; step++)
        {
            Assert.Equal(kit.OnAir, kit.Now);
            kit.Clock.Advance(10_000);
        }
        Assert.Equal(["ch-1"], kit.Asked);
        // Clips that ended a moment ago are still named, for a picture a moment behind the clock.
        Assert.Equal(6, kit.Playing.View.Listed.Count);
    }

    [Fact]
    public void ReadsAgainAsItsListIsAboutToRunOut()
    {
        var kit = new Kit().On();
        kit.Clock.Advance(49_000);
        Assert.Single(kit.Asked);
        kit.Clock.Advance(2_500);
        Assert.Equal(2, kit.Asked.Count);
        kit.Clock.Advance(5 * 60_000);
        Assert.InRange(kit.Asked.Count, 8, 10);
        Assert.Equal(kit.OnAir, kit.Now);
    }

    [Fact]
    public void NeverReadsMoreOftenThanTheFloorNorLessThanEveryFiveMinutes()
    {
        var clips = new Kit { ClipMs = 2_000, Listed = 1 }.On();
        clips.Clock.Advance(60_000);
        Assert.InRange(clips.Asked.Count - 1, 10, 12);

        var films = new Kit { ClipMs = 2 * 60 * 60_000 }.On();
        films.Clock.Advance(4 * 60_000);
        Assert.Single(films.Asked);
        films.Clock.Advance(60_500);
        Assert.Equal(2, films.Asked.Count);
    }

    [Fact]
    public void SaysNothingOnceItsListHasRunOutAndAsksAReadThatKeepsFailingLessAndLessOften()
    {
        var kit = new Kit().On();
        kit.Error = Problems.Dropped();
        kit.Clock.Advance(52_000);
        Assert.Equal(2, kit.Asked.Count);
        // Again after 5 s, then 10 s, then 20 s.
        kit.Clock.Advance(36_000);
        Assert.Equal(5, kit.Asked.Count);
        Assert.Null(kit.Now);
        Assert.Empty(kit.Playing.View.Upcoming);
        kit.Clock.Advance(3 * 60_000);
        Assert.InRange(kit.Asked.Count, 6, 9);
        kit.Error = null;
        kit.Clock.Advance(61_000);
        Assert.Equal(kit.OnAir, kit.Now);
    }

    [Fact]
    public void NamesWhatFollowsWhileTheProgramOnAirIsWithheld()
    {
        var kit = new Kit { Withheld = true }.On();
        Assert.Null(kit.Now);
        Assert.True(kit.Playing.View.Known);
        kit.Clock.Advance(10_000);
        Assert.Equal(kit.OnAir, kit.Now);

        // Nothing it may play is listed at all: asked again soon, not at the idle refresh.
        var nothing = new Kit { Withheld = true, Listed = 0 }.On();
        nothing.Clock.Advance(29_000);
        Assert.Single(nothing.Asked);
        nothing.Clock.Advance(2_000);
        Assert.Equal(2, nothing.Asked.Count);
    }

    [Theory]
    [InlineData(404, "not_found")]
    [InlineData(409, "capability_disabled")]
    public void DoesNotAskAgainForAChannelThatIsGoneNorWhenTvIsOff(int status, string type)
    {
        var kit = new Kit().On();
        kit.Error = Problems.Of(status, type);
        kit.Clock.Advance(52_000);
        var asked = kit.Asked.Count;
        kit.Clock.Advance(10 * 60_000);
        Assert.Equal(asked, kit.Asked.Count);
        Assert.Equal(type != "not_found", kit.Playing.View.Known);
        Assert.Single(kit.Failures);
        // A change of the lineup asks anew.
        kit.Error = null;
        kit.Playing.Refresh();
        kit.Clock.Flush();
        Assert.Equal(kit.OnAir, kit.Now);
    }

    [Fact]
    public void ReadsNothingWhileTheWindowIsNotShownAndOnceWhenItIsBack()
    {
        var kit = new Kit().On();
        kit.Playing.SetShown(false);
        kit.Clock.Advance(10 * 60_000);
        Assert.Single(kit.Asked);
        kit.Playing.SetShown(true);
        kit.Clock.Advance(500);
        Assert.Equal(2, kit.Asked.Count);
        Assert.Equal(kit.OnAir, kit.Now);
    }

    [Fact]
    public void AReadOnItsWayIsNotCutShortByARefreshAndForgottenWithItsChannel()
    {
        // One answer each: only one waiter of a task goes on within the call that settles it.
        var (first, second) = (new TaskCompletionSource(), new TaskCompletionSource());
        var kit = new Kit { Held = first.Task }.On();
        kit.Playing.Refresh();
        kit.Playing.Refresh();
        Assert.Single(kit.Asked);
        kit.Held = second.Task;
        kit.Playing.Watch("ch-2");
        Assert.Equal(["ch-1", "ch-2"], kit.Asked);
        first.SetResult();
        kit.Clock.Flush();
        Assert.False(kit.Playing.View.Known);
        second.SetResult();
        kit.Clock.Flush();
        Assert.Equal("ch-2", kit.Playing.View.Channel?.Id);

        var waiting = new TaskCompletionSource();
        kit.Held = waiting.Task;
        kit.Playing.Refresh();
        kit.Playing.Refresh();
        Assert.Equal(3, kit.Asked.Count);
        kit.Held = null;
        waiting.SetResult();
        kit.Clock.Flush();
        Assert.Equal(4, kit.Asked.Count);
    }

    [Fact]
    public void PlacesNowByTheServersClockAndIgnoresHowLongAnAnswerTook()
    {
        var kit = new Kit { AheadMs = 5 * 60_000 }.On();
        Assert.Equal(5 * 60_000, kit.Server.OffsetMs);
        Assert.Equal(kit.OnAir, kit.Now);
        kit.Server.Note(DateTimeOffset.FromUnixTimeMilliseconds(kit.Clock.NowMs + 5 * 60_000 - 200));
        Assert.Equal(5 * 60_000, kit.Server.OffsetMs);
        kit.Server.Note(null);
        Assert.Equal(5 * 60_000, kit.Server.OffsetMs);
    }

    [Fact]
    public void TheStarTurnsAtOnceAndDoesNotPutTheNextReadOff()
    {
        var kit = new Kit().On();
        kit.Clock.Advance(20_000);
        kit.Playing.SetFavorite("ch-1", true);
        Assert.True(kit.Playing.View.Channel?.Favorite);
        kit.Clock.Advance(32_000);
        Assert.Equal(2, kit.Asked.Count);
        kit.Playing.Stop();
        kit.Clock.Advance(10 * 60_000);
        Assert.Equal(2, kit.Asked.Count);
        Assert.False(kit.Playing.View.Known);
    }

    [Theory]
    [InlineData("The Glass Horizon", 2024, "The Glass Horizon (2024)")]
    [InlineData("The Glass Horizon", null, "The Glass Horizon")]
    [InlineData("The Glass Horizon", 0, "The Glass Horizon")]
    [InlineData("Blade of Tin (1982)", 1982, "Blade of Tin (1982)")]
    [InlineData("Blade of Tin ( 1982 ) ", 1982, "Blade of Tin ( 1982 ) ")]
    [InlineData("Blade of Tin (1982)", 2019, "Blade of Tin (1982) (2019)")]
    [InlineData("2001: A Space Odyssey", 1968, "2001: A Space Odyssey (1968)")]
    public void PutsTheYearAfterATitleUnlessItAlreadyEndsWithIt(string title, int? year, string expected)
    {
        using var english = AppStrings.UseForCurrentFlow(LiveMessagesTests.English());
        Assert.Equal(expected, ProgramHeading.WithYear(title, year));
    }

    [Fact]
    public void NamesAnEpisodeByItsSeriesAndTakesTheCatalogsYearOverTheGuides()
    {
        using var english = AppStrings.UseForCurrentFlow(LiveMessagesTests.English());
        var episode = new TvPlaySummary { Type = "episode", Title = "The Lighthouse", SeriesTitle = "Harbor of Salt", Year = 2021 };
        var program = new TvPlayProgram { Title = "Harbor of Salt", Subtitle = "Lighthouse", Year = 1995 };
        Assert.Equal("Harbor of Salt (2021)", ProgramHeading.For(program, episode));
        Assert.Equal("Harbor of Salt (1995)", ProgramHeading.For(program, null));
        Assert.Equal(("The Lighthouse", "Lighthouse"), (ProgramHeading.EpisodeTitle(program, episode), ProgramHeading.EpisodeTitle(program, null)));
    }
}
