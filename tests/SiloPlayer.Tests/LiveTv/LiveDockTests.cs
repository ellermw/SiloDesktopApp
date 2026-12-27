using SiloPlayer.Core.Models.LiveTv;
using SiloPlayer.Core.Services.LiveTv;
using SiloPlayer.Services.LiveTv;

namespace SiloPlayer.Tests.LiveTv;

/// <summary>What the bar beside a docked picture is told of its channel, and how the player's ways lead to it and back.</summary>
public sealed class LiveDockTests
{
    private static TvPlayTune OnAir(ChannelKit kit, string title) => new()
    {
        Status = "session_required", Mode = "live",
        Program = new()
        {
            Id = title, Title = title, Year = 1999,
            StartAt = DateTimeOffset.FromUnixTimeMilliseconds(kit.Clock.NowMs - 60_000),
            EndAt = DateTimeOffset.FromUnixTimeMilliseconds(kit.Clock.NowMs + 3_600_000),
        },
    };

    [Fact]
    public void TheBarNamesTheChannelAndTheProgramWithoutItsYear()
    {
        var kit = new ChannelKit();
        kit.OnTune = _ => Task.FromResult(OnAir(kit, "The Lighthouse"));
        kit.Player.Start("a");
        // In the turn of the press there is only the wait to say.
        Assert.Equal(("a", "Tuning…", false), (kit.Player.Dock.ChannelId, kit.Player.Dock.Line, kit.Player.Dock.HasPicture));
        kit.Show();
        Assert.Equal(new LiveDockFacts("a", "5.1 Harbour One", "The Lighthouse", true, false), kit.Player.Dock);
    }

    [Fact]
    public void ItIsToldOnlyWhenItSaysSomethingElse()
    {
        var kit = new ChannelKit().On("a");
        var told = 0;
        kit.Player.DockChanged += () => told++;
        kit.Player.Refresh();
        kit.Play(2);
        Assert.Equal(0, told);
        kit.Player.SetPaused(true);
        Assert.Equal((1, (bool?)true), (told, kit.Player.Dock.Paused));
        kit.Player.SetPaused(false);
        Assert.Equal((2, (bool?)false), (told, kit.Player.Dock.Paused));
    }

    [Fact]
    public void AnEndStandsInPlaceOfTheProgram()
    {
        var kit = new ChannelKit();
        kit.OnTune = _ => Task.FromResult(OnAir(kit, "The Lighthouse"));
        kit.On("a");
        kit.Player.SessionEnded("s1", "stopped_by_admin");
        kit.Clock.Flush();
        Assert.Equal(("5.1 Harbour One", "The channel stopped", false), (kit.Player.Dock.Channel, kit.Player.Dock.Line, kit.Player.Dock.HasPicture));
    }

    [Fact]
    public void ARefusedChannelSaysSoWhereTheProgramWouldBe()
    {
        var kit = new ChannelKit();
        kit.OnStart = (_, _) => Task.FromException<TvPlaySession>(Problems.Of(409, "tv_stream_limit_reached", "source"));
        kit.Player.Start("a");
        kit.Clock.Flush();
        Assert.Equal(kit.CoverTitle, kit.Player.Dock.Line);
        Assert.NotEmpty(kit.Player.Dock.Line);
        Assert.False(kit.Player.Dock.HasPicture);
    }

    private sealed class Library : IScheduledChannelPlayer
    {
        public ProgramStart? Started { get; private set; }
        public ProgramPicture? Picture { get; set; }
        public void Start(LiveChannelPlayback channel, ProgramStart start, Task vacated) => Started = start;
        public Action Stop() => () => { };
        public void PlayFrom(double seconds) { }
    }

    [Fact]
    public void AProgramsPauseIsTheLibrarysToTell()
    {
        var library = new Library();
        var kit = new ChannelKit { Scheduled = library };
        kit.Lineup.Add(new() { Id = "m", Name = "Movie Night", Number = "8", Mode = "scheduled" });
        kit.OnTune = _ => Task.FromResult(new TvPlayTune
        {
            Status = "on_air", Mode = "scheduled", ServerTime = DateTimeOffset.FromUnixTimeMilliseconds(kit.Clock.NowMs), FileId = "4217", MediaItemId = "movie",
            StartPositionSeconds = 5, SlotEndAt = DateTimeOffset.FromUnixTimeMilliseconds(kit.Clock.NowMs + 3_600_000),
            Program = OnAir(kit, "Night Train").Program,
        });
        kit.Player.Start("m");
        kit.Clock.Flush();
        library.Picture = new(5, 7200, true);
        kit.Player.OnProgramShown(library.Started!.Attempt);
        kit.Clock.Flush();
        Assert.Equal(new LiveDockFacts("m", "8 Movie Night", "Night Train", true, null), kit.Player.Dock);
    }

    private static string Read(params string[] path) => File.ReadAllText(Path.Combine([TestRepository.Root, "src", "SiloPlayer", .. path])).Replace("\r\n", "\n");

    [Fact]
    public void MinimizingDocksAChannelAndEscapeGoesBackBeforeItLeaves()
    {
        var service = Read("Services", "PlayerService.cs");
        var minimize = service[service.IndexOf("public void Minimize()", StringComparison.Ordinal)..][..300];
        Assert.Contains("if (IsLiveTv) { DockLiveChannel(); return; }", minimize);

        var escape = service[service.IndexOf("private void HandleUnhandledPlaybackEscape()", StringComparison.Ordinal)..];
        Assert.InRange(escape.IndexOf("if (IsLiveDocked) { Expand(); return; }", StringComparison.Ordinal), 0, escape.IndexOf("_ = CloseAsync();", StringComparison.Ordinal));

        var mini = service[service.IndexOf("private void PositionVideoForMiniBar()", StringComparison.Ordinal)..];
        Assert.InRange(mini.IndexOf("if (IsLiveTv) { PositionLiveDockPicture(); return; }", StringComparison.Ordinal), 0, mini.IndexOf("_videoWindow.PositionAt(", StringComparison.Ordinal));
    }

    [Fact]
    public void AScheduledChannelsProgramDocksToo()
        => Assert.DoesNotContain("\"silo-minimize\"", Read("Services", "PlayerService.TvSchedule.cs"));

    [Fact]
    public void TheGuideIsStoodBesideThePictureNotOpenedOverIt()
    {
        var live = Read("Services", "PlayerService.LiveTv.cs");
        Assert.Contains("OpenGuide = page == null ? null : () => DockLiveChannel(new LiveBrowse { View = page.CanShowInGuide ? LiveView.Guide : LiveView.OnNow }.ToString()),", live);
        Assert.Equal("view=on-now", new SiloPlayer.Core.Services.Tv.LiveBrowse { View = SiloPlayer.Core.Services.Tv.LiveView.OnNow }.ToString());
        Assert.DoesNotContain("page.Open(", live);
        Assert.Equal("view=grid", new SiloPlayer.Core.Services.Tv.LiveBrowse { View = SiloPlayer.Core.Services.Tv.LiveView.Guide }.ToString());
    }
}
