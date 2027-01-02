using System.Text.Json;
using SiloPlayer.Core.Models.LiveTv;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services.LiveTv;
using SiloPlayer.Services.LiveTv;

namespace SiloPlayer.Tests.LiveTv;

/// <summary>Scheduled channels in the player of channels: the cover, the controls and the changes between both kinds of channel.</summary>
public sealed class ScheduledPlaybackTests
{
    private const long Minute = 60_000;

    private sealed class Library : IScheduledChannelPlayer
    {
        public List<ProgramStart> Starts { get; } = [];
        public List<string> Reads { get; } = [];
        public Task<WatchDetailResponse?> ReadAheadAsync(string contentId, CancellationToken token)
        {
            Reads.Add(contentId);
            return Task.FromResult<WatchDetailResponse?>(null);
        }
        public List<string> Told { get; } = [];
        public ProgramPicture? Picture { get; set; }
        public Task Stopping { get; set; } = Task.CompletedTask;
        private LiveChannelPlayback? _channel;

        public void Start(LiveChannelPlayback channel, ProgramStart start, Task vacated)
        {
            _channel = channel;
            Starts.Add(start);
            Told.Add("start");
            Vacated = vacated;
        }

        public Task Vacated { get; private set; } = Task.CompletedTask;

        public Action Stop()
        {
            Told.Add("stop");
            Picture = null;
            _channel?.ProgramStopping(Stopping);
            return () => Told.Add("let go");
        }

        public void PlayFrom(double seconds) => Told.Add(FormattableString.Invariant($"play from {seconds:0}"));
        public ProgramStart Last => Starts[^1];
    }

    private sealed class Kit
    {
        public Library Library { get; } = new();
        public ChannelKit Channels { get; }
        /// <summary>What the channel named "m" has on.</summary>
        public Func<TvPlayTune> On { get; set; }

        public Kit()
        {
            Channels = new() { Scheduled = Library };
            Channels.Lineup.Insert(1, new() { Id = "m", Name = "Movie Night", Number = "5.5", Mode = "scheduled" });
            On = () => Program("one", 2045, Now + 30 * Minute);
            Channels.OnTune = id => Task.FromResult(id == "m" ? On() : new() { Status = "session_required", Mode = "live" });
        }

        public long Now => Channels.Clock.NowMs;
        public LiveChannelPlayback Player => Channels.Player;
        public JsonElement Bar => Channels.Screen.Said["osc-live-program"];

        public TvPlayOnNow Listing(long startMs) => new()
        {
            ServerTime = DateTimeOffset.FromUnixTimeMilliseconds(Now),
            Items = [new()
            {
                Channel = Channels.Lineup[1],
                Upcoming = [new() { Program = new()
                {
                    Id = "two", Title = "Night Train", MediaItemId = "train",
                    StartAt = DateTimeOffset.FromUnixTimeMilliseconds(startMs),
                    EndAt = DateTimeOffset.FromUnixTimeMilliseconds(startMs + Minute),
                } }],
            }],
        };

        public TvPlayTune Program(string id, double position, long endMs) => new()
        {
            Status = "on_air", Mode = "scheduled", ServerTime = DateTimeOffset.FromUnixTimeMilliseconds(Now), FileId = "4217", MediaItemId = "movie", StartPositionSeconds = position,
            SlotEndAt = DateTimeOffset.FromUnixTimeMilliseconds(endMs),
            Program = new() { Id = id, Title = "Program " + id, StartAt = DateTimeOffset.FromUnixTimeMilliseconds(Now - 60_000), EndAt = DateTimeOffset.FromUnixTimeMilliseconds(endMs), Year = 1999 },
        };

        /// <summary>The library's player has the program's first picture.</summary>
        public Kit Show()
        {
            Library.Picture = new(Player.ProgramLivePosition ?? 0, 7200, true);
            Player.OnProgramShown(Library.Last.Attempt);
            Channels.Clock.Flush();
            return this;
        }

        public Kit Open(string channel = "m")
        {
            Player.Start(channel);
            Channels.Clock.Flush();
            return this;
        }

        /// <summary>The picture runs with the channel.</summary>
        public void Play(double seconds)
        {
            for (var passed = 0d; passed < seconds; passed += 0.5)
            {
                var picture = Library.Picture!.Value;
                Library.Picture = picture with { Position = picture.Position + 0.5 };
                Channels.Clock.Advance(500);
            }
        }
    }

    [Fact]
    public void AProgramPlaysUnderTheCoverUntilItsFirstPicture()
    {
        var kit = new Kit().Open();
        Assert.Equal(("one", 1), (kit.Library.Last.OnAir.Tune.Program.Id, kit.Library.Starts.Count));
        Assert.True(kit.Channels.Covered);
        Assert.Equal("Loading the picture", kit.Channels.Status);
        Assert.Equal("Program one (1999)", kit.Channels.Hud.GetProperty("program").GetString());
        // No session, no stream of the channel's own.
        Assert.Empty(kit.Channels.Starts);
        Assert.Empty(kit.Channels.Relays);
        kit.Show();
        Assert.False(kit.Channels.Covered);
        Assert.True(kit.Bar.GetProperty("on").GetBoolean());
        Assert.True(kit.Bar.GetProperty("at_live").GetBoolean());
        Assert.Equal(2045, kit.Bar.GetProperty("edge").GetDouble());
        Assert.Equal(0, kit.Bar.GetProperty("zone_seconds").GetDouble());
        Assert.Equal("UTC", kit.Bar.GetProperty("zone").GetString());
        // The controls are the library's before the cover goes.
        Assert.True(kit.Channels.Screen.Messages.LastIndexOf("osc-live-program") < kit.Channels.Screen.Messages.LastIndexOf("osc-live-cover"));
        kit.Play(3);
        Assert.Equal(2048, kit.Bar.GetProperty("edge").GetDouble());
        Assert.Equal("Movie Night", kit.Channels.Screen.Title);
        kit.Play(3);
        Assert.Equal(["m"], kit.Channels.Remembered);
    }

    [Fact]
    public void AtTheEndOfTheSlotTheNextProgramStartsOverTheLastPicture()
    {
        var kit = new Kit().Open().Show();
        kit.On = () => kit.Program("two", 0, kit.Now + 60 * Minute);
        kit.Library.Told.Clear();
        kit.Channels.Screen.Told.Clear();
        kit.Channels.Clock.Advance(30 * Minute + 500);
        Assert.Equal(["stop", "let go", "start"], kit.Library.Told);
        Assert.Equal(["hold"], kit.Channels.Screen.Told);
        Assert.Equal("two", kit.Library.Last.OnAir.Tune.Program.Id);
        Assert.True(kit.Channels.Covered);
        Assert.False(kit.Bar.GetProperty("on").GetBoolean());
        Assert.True(kit.Channels.Screen.Messages.LastIndexOf("osc-live-cover") < kit.Channels.Screen.Messages.LastIndexOf("osc-live-program"));
        kit.Show();
        Assert.False(kit.Channels.Covered);
    }

    [Fact]
    public void TheStreamGoesAndTheNextStartsOnceTheLastPictureIsCopied()
    {
        var kit = new Kit().Open().Show();
        var copy = new TaskCompletionSource();
        kit.Channels.Screen.Hold = () => copy.Task;
        kit.On = () => kit.Program("two", 0, kit.Now + 60 * Minute);
        var stopping = new TaskCompletionSource();
        kit.Library.Stopping = stopping.Task;
        kit.Library.Told.Clear();
        kit.Channels.Clock.Advance(30 * Minute + 400);
        Assert.Equal(["stop"], kit.Library.Told);
        copy.SetResult();
        kit.Channels.Clock.Flush();
        Assert.Equal(["stop", "let go", "start"], kit.Library.Told);
        // The server has not taken the old one back yet: the player waits for that.
        Assert.False(kit.Library.Vacated.IsCompleted);
        stopping.SetResult();
        Assert.True(SpinWait.SpinUntil(() => kit.Library.Vacated.IsCompleted, TimeSpan.FromSeconds(2)));
    }

    [Theory]
    [InlineData(7200, false)]
    [InlineData(7000, true)]
    public void AFileShorterThanItsSlotSaysThatTheNextProgramStartsSoon(double position, bool mediaEndConfirmed)
    {
        var kit = new Kit().Open().Show();
        kit.Player.OnProgramEnded(kit.Library.Last.Attempt, new(position, 7200, false), mediaEndConfirmed);
        kit.Channels.Clock.Flush();
        Assert.Equal("Nothing playing right now", kit.Channels.CoverTitle);
        Assert.Equal("The next program starts soon.", kit.Channels.Cover.GetProperty("detail").GetString());
        Assert.Contains("stop", kit.Library.Told);
        Assert.Single(kit.Library.Starts);
        kit.On = () => kit.Program("two", 0, kit.Now + 60 * Minute);
        kit.Channels.Clock.Advance(30 * Minute + 500);
        Assert.Equal(2, kit.Library.Starts.Count);
    }

    [Fact]
    public void AProgramThatEndsEarlyWithoutConfirmationIsRetried()
    {
        var kit = new Kit().Open().Show();
        kit.Player.OnProgramEnded(kit.Library.Last.Attempt, new(7000, 7200, false));
        kit.Channels.Clock.Flush();
        Assert.Equal("Trying again shortly.", kit.Channels.Cover.GetProperty("detail").GetString());
        Assert.Single(kit.Library.Starts);
        kit.Channels.Clock.Advance(Minute);
        Assert.Equal(2, kit.Library.Starts.Count);
    }

    [Fact]
    public void ARefusalDoesNotDescribeTheNextProgramDuringBackoff()
    {
        var kit = new Kit();
        var end = kit.Now + 1_000;
        kit.On = () => kit.Now < end ? kit.Program("one", 100, end) : kit.Program("two", 0, end + Minute);
        kit.Open();
        kit.Player.OnProgramFailed(kit.Library.Last.Attempt, ProgramFailure.Refused, message: "Only in 4K");
        kit.Channels.Clock.Flush();
        Assert.Equal("Only in 4K", kit.Channels.Cover.GetProperty("reason").GetString());
        kit.Channels.Clock.Advance(2_000);
        Assert.Single(kit.Library.Starts);
        Assert.Equal("Loading the picture", kit.Channels.Status);
        Assert.Equal("", kit.Channels.Cover.GetProperty("reason").GetString());
        Assert.Equal("", kit.Channels.Cover.GetProperty("detail").GetString());
        kit.Channels.Clock.Advance(3_000);
        Assert.Equal("two", kit.Library.Last.OnAir.Tune.Program.Id);
    }

    [Theory]
    [InlineData(false, "This channel has nothing scheduled. It starts by itself when something comes on.")]
    [InlineData(true, "The next program starts soon.")]
    public void AListingReplacesTheGenericGapMessage(bool between, string generic)
    {
        var kit = new Kit();
        var listing = new TaskCompletionSource<TvPlayOnNow>();
        kit.Channels.OnNow = _ => listing.Task;
        if (!between) kit.On = () => new() { Status = "unavailable" };
        kit.Open();
        if (between) kit.Player.OnProgramEnded(kit.Library.Last.Attempt, new(7200, 7200, false));
        kit.Channels.Clock.Flush();
        Assert.Equal(generic, kit.Channels.Cover.GetProperty("detail").GetString());
        Assert.Equal("", kit.Channels.Cover.GetProperty("next_title").GetString());
        listing.SetResult(kit.Listing(kit.Now + 30 * Minute));
        kit.Channels.Clock.Flush();
        Assert.Equal("", kit.Channels.Cover.GetProperty("detail").GetString());
        Assert.Equal("Night Train", kit.Channels.Cover.GetProperty("next_title").GetString());
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void AReadAheadSurvivesAnEarlyEndOnlyWhileItsListingIsValid(bool removed, bool rescheduled)
    {
        var kit = new Kit();
        var end = kit.Now + Minute;
        kit.On = () => kit.Program("one", 0, end);
        kit.Channels.OnNow = _ => Task.FromResult(kit.Listing(end));
        kit.Open().Show();
        if (removed)
        {
            kit.Channels.OnTune = _ => Task.FromException<TvPlayTune>(Problems.Of(404, "not_found"));
            kit.Player.GuideChanged(null);
        }
        else
        {
            kit.Player.OnProgramEnded(kit.Library.Last.Attempt, new(7200, 7200, false));
            kit.Channels.Clock.Flush();
            if (rescheduled)
            {
                kit.Channels.OnNow = _ => Task.FromResult(kit.Listing(end + Minute));
                kit.Player.GuideChanged(null);
            }
        }
        kit.Channels.Clock.Advance(Minute - 8_001);
        Assert.True(kit.Channels.Covered);
        Assert.Empty(kit.Library.Reads);
        kit.Channels.Clock.Advance(1);
        if (removed || rescheduled) Assert.Empty(kit.Library.Reads);
        else Assert.Equal(["train"], kit.Library.Reads);
    }

    [Fact]
    public void AProgramThatDoesNotStartSaysWhatBecomesOfIt()
    {
        var kit = new Kit().Open();
        kit.Player.OnProgramFailed(kit.Library.Last.Attempt, ProgramFailure.Passing);
        kit.Channels.Clock.Flush();
        Assert.Equal("This program can’t be played right now", kit.Channels.CoverTitle);
        Assert.Equal("Trying again shortly.", kit.Channels.Cover.GetProperty("detail").GetString());
        Assert.True(kit.Channels.Cover.GetProperty("busy").GetBoolean());
        kit.Channels.Clock.Advance(5_000);
        Assert.Equal(2, kit.Library.Starts.Count);
        Assert.Equal("Loading the picture", kit.Channels.Status);

        var tunes = kit.Channels.Tunes.Count;
        kit.Player.OnProgramFailed(kit.Library.Last.Attempt, ProgramFailure.Refused);
        kit.Channels.Clock.Flush();
        Assert.Equal("The channel continues with the next program.", kit.Channels.Cover.GetProperty("detail").GetString());
        Assert.False(kit.Channels.Cover.GetProperty("busy").GetBoolean());
        Assert.Equal(tunes + 1, kit.Channels.Tunes.Count);
        kit.Channels.Clock.Advance(10 * Minute);
        Assert.Equal(2, kit.Library.Starts.Count);

        kit = new Kit().Open();
        kit.Player.OnProgramFailed(kit.Library.Last.Attempt, ProgramFailure.Missing);
        kit.Channels.Clock.Flush();
        Assert.Equal("Nothing playing right now", kit.Channels.CoverTitle);
    }

    [Fact]
    public void ChannelUpAndDownGoThroughBothKindsAndEachEndsTheOther()
    {
        var kit = new Kit();
        kit.Channels.On("a");
        kit.Player.Step(ChannelStep.Up);
        kit.Channels.Clock.Flush();
        // The live session is ended: nothing else would end it.
        Assert.Equal(["s1"], kit.Channels.Stops);
        Assert.True(kit.Channels.Relays[0].Stopped);
        Assert.Single(kit.Library.Starts);
        kit.Show();
        Assert.False(kit.Channels.Covered);

        kit.Player.Step(ChannelStep.Up);
        kit.Channels.Clock.Flush();
        Assert.Equal("let go", kit.Library.Told[^1]);
        Assert.Equal(["a", "b"], kit.Channels.Started);
        Assert.False(kit.Bar.GetProperty("on").GetBoolean());
        kit.Channels.Show();
        Assert.False(kit.Channels.Covered);
        // Nothing the program says after its end counts.
        kit.Player.OnProgramShown(kit.Library.Last.Attempt);
        kit.Player.OnProgramFailed(kit.Library.Last.Attempt, ProgramFailure.Passing);
        kit.Channels.Clock.Advance(Minute);
        Assert.Single(kit.Library.Starts);
        Assert.False(kit.Bar.GetProperty("on").GetBoolean());
    }

    [Fact]
    public void OnlyTheLastLiveChannelStartsAfterTheProgramReleasesItsStream()
    {
        var kit = new Kit().Open().Show();
        var stopping = new TaskCompletionSource();
        kit.Library.Stopping = stopping.Task;
        kit.Player.Pick("b");
        kit.Channels.Clock.Flush();
        kit.Player.Pick("c");
        kit.Channels.Clock.Flush();
        Assert.Empty(kit.Channels.Starts);
        stopping.SetResult();
        Assert.True(SpinWait.SpinUntil(() =>
        {
            kit.Channels.Clock.Flush();
            return kit.Channels.Starts.Count != 0;
        }, TimeSpan.FromSeconds(2)));
        Assert.Equal(["c"], kit.Channels.Started);
    }

    [Fact]
    public void AnAccountLimitDuringSlowRetirementIsRetriedOnceAfterRelease()
    {
        var kit = new Kit().Open().Show();
        var stopping = new TaskCompletionSource();
        kit.Library.Stopping = stopping.Task;
        kit.Channels.OnStart = (_, _) => Task.FromException<TvPlaySession>(Problems.Limit("account"));
        kit.Player.Pick("b");
        kit.Channels.Clock.Advance(2_999);
        Assert.Empty(kit.Channels.Starts);
        kit.Channels.Clock.Advance(1);
        Assert.Equal(["b"], kit.Channels.Started);
        Assert.Empty(kit.Channels.Screen.Toasts);
        stopping.SetResult();
        Assert.True(SpinWait.SpinUntil(() =>
        {
            kit.Channels.Clock.Flush();
            return kit.Channels.Starts.Count == 2;
        }, TimeSpan.FromSeconds(2)));
        Assert.Equal(["b", "b"], kit.Channels.Started);
        Assert.Equal("m", kit.Player.ChannelId);
        Assert.Single(kit.Channels.Screen.Toasts);
    }

    [Fact]
    public void ARefusedLiveChannelGoesBackToTheProgram()
    {
        var kit = new Kit().Open().Show();
        kit.Channels.OnStart = (_, _) => Task.FromException<TvPlaySession>(Problems.Of(409, "tv_stream_limit_reached", "source"));
        kit.Player.Step(ChannelStep.Up);
        kit.Channels.Clock.Flush();
        Assert.Equal("m", kit.Player.ChannelId);
        Assert.Equal(2, kit.Library.Starts.Count);
        Assert.Single(kit.Channels.Screen.Toasts);
    }

    [Fact]
    public void ARefusedSwitchReturnsToTheScheduledChannelsGuideList()
    {
        var kit = new Kit();
        kit.Player.Start("a", browse: new() { CollectionId = "first" });
        kit.Channels.Show();
        kit.Player.Pick("m", new() { CollectionId = "second" });
        kit.Channels.Clock.Flush();
        kit.Show();

        kit.Channels.OnStart = (_, _) => Task.FromException<TvPlaySession>(Problems.Limit("account"));
        kit.Player.Pick("b", new() { CollectionId = "third" });
        kit.Channels.Clock.Flush();
        Assert.Equal(["a", "b"], kit.Channels.Started);
        Assert.Equal("m", kit.Player.ChannelId);
        Assert.Equal("second", kit.Player.GuideAddress.CollectionId);
    }

    [Fact]
    public void ARefusedSwitchRestoresTheGuideListPickedBetweenPrograms()
    {
        var kit = new Kit();
        kit.Player.Start("m", browse: new() { CollectionId = "first" });
        kit.Channels.Clock.Flush();
        kit.Show();
        kit.Player.OnProgramEnded(kit.Library.Last.Attempt, new(7200, 7200, false));
        kit.Channels.Clock.Flush();
        kit.Player.Pick("m", new() { CollectionId = "second" });
        kit.Channels.Clock.Flush();

        kit.Channels.OnStart = (_, _) => Task.FromException<TvPlaySession>(Problems.Limit("account"));
        kit.Player.Pick("b", new() { CollectionId = "third" });
        kit.Channels.Clock.Flush();
        Assert.Equal(["b"], kit.Channels.Started);
        Assert.Equal("m", kit.Player.ChannelId);
        Assert.Equal("second", kit.Player.GuideAddress.CollectionId);
    }

    [Fact]
    public void GoingLiveSeeksToTheChannelAndOnlyFromBehindIt()
    {
        var kit = new Kit().Open().Show();
        kit.Play(3);
        kit.Library.Told.Clear();
        kit.Player.Transport.GoLive();
        Assert.Empty(kit.Library.Told);
        // Paused for a while.
        kit.Library.Picture = kit.Library.Picture!.Value with { Playing = false };
        kit.Channels.Clock.Advance(20_000);
        Assert.False(kit.Bar.GetProperty("at_live").GetBoolean());
        kit.Player.Transport.GoLive();
        Assert.Equal(["play from 2068"], kit.Library.Told);
        Assert.False(kit.Bar.GetProperty("at_live").GetBoolean());
        kit.Library.Picture = new(2068, 7200, true);
        kit.Channels.Clock.Advance(500);
        Assert.True(kit.Bar.GetProperty("at_live").GetBoolean());
        // The live channel's own ways through time do nothing here.
        kit.Player.Transport.Skip(back: true);
        kit.Player.Transport.SeekBehind(30);
        Assert.Single(kit.Library.Told);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GoingLiveSeeksDuringARewindOrPausedCacheWait(bool paused)
    {
        var kit = new Kit().Open().Show();
        kit.Play(1);
        if (paused)
        {
            kit.Library.Picture = kit.Library.Picture!.Value with { Playing = false, ConfirmedPaused = true };
            kit.Channels.Clock.Advance(1_000);
        }
        else kit.Play(1);

        // A rewind loading a new transport and a cache wait both hide the current picture.
        kit.Library.Picture = null;
        kit.Channels.Clock.Advance(1_000);
        Assert.True(kit.Bar.GetProperty("at_live").GetBoolean());
        kit.Library.Told.Clear();
        kit.Player.Transport.GoLive();
        Assert.Equal(["play from 2048"], kit.Library.Told);
    }

    [Fact]
    public void LeavingEndsTheProgramAndWaitsForTheServerToHearIt()
    {
        var kit = new Kit().Open().Show();
        var stopping = new TaskCompletionSource();
        kit.Library.Stopping = stopping.Task;
        kit.Library.Told.Clear();
        kit.Channels.Screen.Told.Clear();
        var left = kit.Player.StopAsync();
        Assert.Equal(["stop", "let go"], kit.Library.Told);
        Assert.DoesNotContain("hold", kit.Channels.Screen.Told);
        Assert.False(left.IsCompleted);
        stopping.SetResult();
        Assert.True(SpinWait.SpinUntil(() => left.IsCompleted, TimeSpan.FromSeconds(2)));
        Assert.Null(kit.Player.ProgramLivePosition);
        kit.Player.OnProgramFailed(kit.Library.Last.Attempt, ProgramFailure.Passing);
        kit.Channels.Clock.Advance(Minute);
        Assert.Single(kit.Library.Starts);
    }

    [Fact]
    public void WithoutAPlayerForThemScheduledChannelsArePassedOver()
    {
        var kit = new ChannelKit();
        kit.On("a");
        Assert.All(kit.Lists, list => Assert.Equal("live", list.Mode));
        var both = new Kit().Open();
        Assert.All(both.Channels.Lists, list => Assert.Null(list.Mode));
    }
}
