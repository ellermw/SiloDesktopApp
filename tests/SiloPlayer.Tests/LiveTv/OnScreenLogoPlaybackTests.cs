using System.Text.Json;
using SiloPlayer.Core.Models.LiveTv;
using SiloPlayer.Core.Services.LiveTv;
using SiloPlayer.Services.LiveTv;

namespace SiloPlayer.Tests.LiveTv;

/// <summary>
/// A scheduled channel's logo in the player of channels: what the controls are told of it; the WebUI's
/// <c>TVWatch.logo.test.tsx</c> and <c>ChannelScreenLogo.test.tsx</c>.
/// </summary>
public sealed class OnScreenLogoPlaybackTests
{
    private const long Minute = 60_000;

    private sealed class Library : IScheduledChannelPlayer
    {
        public List<ProgramStart> Starts { get; } = [];
        public ProgramPicture? Picture { get; set; }
        public IReadOnlyList<LogoQuietSpan> Marked { get; set; } = [];
        public void Start(LiveChannelPlayback channel, ProgramStart start, Task vacated) => Starts.Add(start);
        public Action Stop()
        {
            Picture = null;
            return static () => { };
        }
        public void PlayFrom(double seconds) { }
    }

    private sealed class Kit
    {
        public Library Library { get; } = new();
        public ChannelKit Channels { get; }
        public bool LogosOn { get; set; } = true;
        public bool Unreadable { get; set; }
        public int Reads { get; private set; }
        /// <summary>Seconds into the file where the next tune finds the channel.</summary>
        public double At { get; set; } = 5;
        public string Program { get; set; } = "one";

        public Kit(Func<TvPlayOnScreenLogo, TvPlayOnScreenLogo>? change = null)
        {
            Channels = new()
            {
                Scheduled = Library,
                ScreenLogos = () =>
                {
                    Reads++;
                    return Unreadable ? Task.FromException<bool>(new HttpRequestException("no")) : Task.FromResult(LogosOn);
                },
            };
            var logo = new TvPlayOnScreenLogo
            {
                Enabled = true, Corner = "top_right", Anchor = "picture", Style = "color", WidthPercent = 9, MarginXPercent = 4, MarginYPercent = 3,
                OpacityPercent = 60, EverySeconds = 600, ShowSeconds = 20, AvoidCredits = true,
            };
            Channels.Lineup.Insert(1, new()
            {
                Id = "m", Name = "Movie Night", Number = "5.5", Mode = "scheduled",
                OnScreenLogo = change == null ? logo : change(logo), OnScreenLogoUrl = "/art/logo.webp?sig=1",
            });
            Channels.OnTune = id => Task.FromResult(id != "m" ? new() { Status = "session_required", Mode = "live" } : new TvPlayTune
            {
                Status = "on_air", Mode = "scheduled", ServerTime = DateTimeOffset.FromUnixTimeMilliseconds(Now), FileId = "4217", MediaItemId = "movie", StartPositionSeconds = At,
                SlotEndAt = DateTimeOffset.FromUnixTimeMilliseconds(Now + 30 * Minute),
                Program = new() { Id = Program, Title = "Program", StartAt = DateTimeOffset.FromUnixTimeMilliseconds(Now - Minute), EndAt = DateTimeOffset.FromUnixTimeMilliseconds(Now + 30 * Minute) },
            });
        }

        public long Now => Channels.Clock.NowMs;
        public LiveChannelPlayback Player => Channels.Player;
        public JsonElement Said => Channels.Screen.Said["osc-live-logo"];
        public bool Told => Channels.Screen.Said.ContainsKey("osc-live-logo");
        public bool Up => Told && Said.GetProperty("up").GetBoolean();

        /// <summary>Opens the channel and shows its program's first picture, with the controls still up.</summary>
        public Kit Open(string channel = "m")
        {
            Player.Start(channel);
            Channels.Clock.Flush();
            return channel == "m" ? Show() : this;
        }

        public Kit Show()
        {
            Library.Picture = new(At, 7200, true);
            Player.OnProgramShown(Library.Starts[^1].Attempt);
            Channels.Clock.Flush();
            return this;
        }

        /// <summary>The picture runs.</summary>
        public Kit Play(double seconds)
        {
            for (var passed = 0d; passed < seconds; passed += 0.5)
            {
                if (Library.Picture is { } picture) Library.Picture = picture with { Position = picture.Position + 0.5 };
                Channels.Clock.Advance(500);
            }
            return this;
        }

        public Kit Seek(double position)
        {
            Library.Picture = Library.Picture!.Value with { Position = position };
            return Play(0.5);
        }

        public Kit Controls(bool shown)
        {
            Player.SetControlsShown(shown);
            return this;
        }
    }

    [Fact]
    public void ItIsUpByWhereThePictureIsAndSaysWhereItStands()
    {
        var kit = new Kit().Open();
        Assert.True(kit.Up);
        Assert.Equal(("top_right", "picture", 9, 4, 3), (kit.Said.GetProperty("corner").GetString(), kit.Said.GetProperty("anchor").GetString(),
            kit.Said.GetProperty("width").GetDouble(), kit.Said.GetProperty("margin_x").GetDouble(), kit.Said.GetProperty("margin_y").GetDouble()));
        var image = Assert.Single(kit.Channels.Screen.Logos);
        Assert.Equal((kit.Said.GetProperty("serial").GetInt32(), "/art/logo.webp?sig=1", false, 9d, 60d),
            (image.Serial, image.Address, image.White, image.WidthPercent, image.OpacityPercent));
        kit.Play(16);
        Assert.False(kit.Up);
        kit.Seek(601);
        Assert.True(kit.Up);
        // One image for the visit.
        Assert.Single(kit.Channels.Screen.Logos);
        Assert.Equal(1, kit.Reads);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void AViewerWhoTurnedThemOffOrWhoseChoiceCannotBeReadSeesNone(bool on, bool unreadable)
    {
        var kit = new Kit { LogosOn = on, Unreadable = unreadable }.Open().Play(3);
        Assert.False(kit.Up);
        Assert.False(kit.Told);
        Assert.Empty(kit.Channels.Screen.Logos);
        // A failed read is not asked again with every look at the picture.
        Assert.Equal(1, kit.Reads);
    }

    [Fact]
    public void AChannelWithoutALogoAsksAndSaysNothing()
    {
        var kit = new Kit().Open("a");
        kit.Channels.Show().Play(3);
        Assert.False(kit.Told);
        Assert.Equal(0, kit.Reads);
    }

    [Fact]
    public void AChoiceMadeElsewhereAppliesAtOnce()
    {
        var kit = new Kit().Open();
        Assert.True(kit.Up);
        kit.LogosOn = false;
        kit.Player.LogoSettingChanged();
        kit.Channels.Clock.Flush();
        Assert.False(kit.Up);
        kit.LogosOn = true;
        kit.Player.LogoSettingChanged();
        kit.Channels.Clock.Flush();
        Assert.True(kit.Up);
    }

    [Fact]
    public void TuningInGivesOneWholeShowingOnceTheControlsAreAway()
    {
        // Between two of its regular showings, so only tuning in can bring it up.
        var kit = new Kit(logo => logo with { ShowOnTune = true }) { At = 100 }.Open().Play(30);
        Assert.False(kit.Up);
        kit.Controls(false).Play(0.5);
        Assert.True(kit.Said.GetProperty("tune").GetBoolean());
        kit.Player.ScreenLogoShown(kit.Said.GetProperty("serial").GetInt32());
        kit.Play(19.5);
        Assert.True(kit.Up);
        // And it is over after its seconds.
        kit.Play(1.5);
        Assert.False(kit.Up);
        // The next program on the same channel is not a new tune.
        kit.Program = "two";
        kit.At = 100;
        kit.Channels.Clock.Advance(30 * Minute);
        kit.Show().Play(3);
        Assert.Equal(2, kit.Library.Starts.Count);
        Assert.False(kit.Up);
        // Another channel and back is.
        kit.Player.Pick("a");
        kit.Channels.Clock.Flush();
        Assert.False(kit.Up);
        kit.Channels.Show();
        kit.Player.Pick("m");
        kit.Channels.Clock.Flush();
        kit.Show().Play(1);
        Assert.True(kit.Up);
    }

    [Fact]
    public void DelayedBitmapAndAnObstructionDoNotUseUpTheTuneShowing()
    {
        var published = new TaskCompletionSource<bool>();
        var kit = new Kit(logo => logo with { ShowOnTune = true }) { At = 100 };
        kit.Channels.Screen.PublishLogo = _ => published.Task;
        kit.Open().Controls(false).Play(25);
        Assert.False(kit.Up);
        published.SetResult(true);
        kit.Play(25); // A subtitle still prevents the renderer from acknowledging the image.
        Assert.True(kit.Up);
        var serial = kit.Said.GetProperty("serial").GetInt32();
        kit.Player.ScreenLogoShown(serial);
        kit.Play(19);
        Assert.True(kit.Up);
        kit.Player.ScreenLogoShown(serial);
        kit.Play(2);
        Assert.False(kit.Up);
    }

    [Fact]
    public void ANewPlayerDoesNotReuseTheRetiredImagesSerial()
    {
        var first = new Kit().Open();
        var serial = first.Said.GetProperty("serial").GetInt32();
        _ = first.Player.StopAsync();
        var next = new Kit(logo => logo with { ShowOnTune = true }) { At = 100 }.Open().Controls(false).Play(1);
        Assert.NotEqual(serial, next.Said.GetProperty("serial").GetInt32());
        next.Player.ScreenLogoShown(serial);
        next.Play(25);
        Assert.True(next.Up);
    }

    [Fact]
    public void TheChannelsPeriodicReadRemovesArtworkStillInTheLineup()
    {
        var kit = new Kit(logo => logo with { EverySeconds = 0 }).Open();
        Assert.True(kit.Up);
        var cached = kit.Channels.Lineup.Single(channel => channel.Id == "m");
        var removed = cached with { OnScreenLogo = null, OnScreenLogoUrl = null };
        kit.Channels.OnNow = _ => Task.FromResult(new TvPlayOnNow { Items = [new() { Channel = removed }] });
        kit.Play(31);
        Assert.False(kit.Up);
        Assert.NotNull(cached.OnScreenLogoUrl);
        Assert.Single(kit.Channels.Screen.Logos);
    }

    [Fact]
    public void AnExtremelySmallReplacementCannotReuseTheOldBox()
    {
        var kit = new Kit().Open();
        Assert.True(kit.Up);
        var cached = kit.Channels.Lineup.Single(channel => channel.Id == "m");
        var tiny = cached with { OnScreenLogo = cached.OnScreenLogo! with { WidthPercent = 0.01 } };
        kit.Channels.OnNow = _ => Task.FromResult(new TvPlayOnNow { Items = [new() { Channel = tiny }] });
        kit.Player.GuideChanged(null);
        kit.Play(1);
        Assert.False(kit.Up);
        Assert.Single(kit.Channels.Screen.Logos);
    }

    [Fact]
    public void ADelayedPixelDecodeFailureRetriesAnAlreadyRenewedAddress()
    {
        var first = new TaskCompletionSource<bool>();
        var kit = new Kit();
        kit.Channels.Screen.PublishLogo = image => image.Address.EndsWith("sig=1", StringComparison.Ordinal)
            ? first.Task : Task.FromResult(true);
        kit.Open();
        var cached = kit.Channels.Lineup.Single(channel => channel.Id == "m");
        var fresh = cached with { OnScreenLogoUrl = "/art/logo.webp?sig=2" };
        kit.Channels.OnNow = _ => Task.FromResult(new TvPlayOnNow { Items = [new() { Channel = fresh }] });
        kit.Player.GuideChanged(null);
        kit.Play(1);
        Assert.False(kit.Up);
        Assert.Single(kit.Channels.Screen.Logos);
        first.SetException(new InvalidDataException("Pixel decode failed"));
        kit.Play(1);
        Assert.True(kit.Up);
        Assert.Equal(fresh.OnScreenLogoUrl, kit.Channels.Screen.Logos[^1].Address);
    }

    [Fact]
    public void AFailedResizeCanRecoverFromANewSignatureOnTheSamePath()
    {
        var kit = new Kit().Open();
        var failed = Assert.Single(kit.Channels.Screen.Logos);
        kit.Player.ScreenLogoFailed(failed);
        kit.Play(1);
        Assert.False(kit.Up);
        var cached = kit.Channels.Lineup.Single(channel => channel.Id == "m");
        var fresh = cached with { OnScreenLogoUrl = "/art/logo.webp?sig=2" };
        kit.Channels.OnNow = _ => Task.FromResult(new TvPlayOnNow { Items = [new() { Channel = fresh }] });
        kit.Player.GuideChanged(null);
        kit.Play(1);
        Assert.True(kit.Up);
        Assert.Equal(fresh.OnScreenLogoUrl, kit.Channels.Screen.Logos[^1].Address);
        kit.Player.ScreenLogoFailed(failed);
        kit.Play(1);
        Assert.True(kit.Up);
    }

    [Fact]
    public void WithoutShowOnTuneOnlyTheRegularTimingCounts()
    {
        var kit = new Kit { At = 100 }.Open().Controls(false).Play(5);
        Assert.False(kit.Up);
    }

    [Fact]
    public void ItWaitsForAMarkedRangeToEndAndForAPictureThatPlays()
    {
        var kit = new Kit(logo => logo with { ShowOnTune = true }) { At = 100 };
        kit.Library.Marked = [new(90, 120)];
        kit.Player.Start("m");
        kit.Channels.Clock.Flush();
        kit.Show();
        kit.Library.Picture = new(100, 7200, false);
        kit.Controls(false).Channels.Clock.Advance(30_000);
        Assert.False(kit.Up);
        kit.Library.Picture = new(119, 7200, true);
        kit.Play(0.5);
        Assert.False(kit.Up);
        kit.Play(0.5);
        Assert.True(kit.Up);
    }

    [Fact]
    public void WhileThePlayerSeeksTheLogoStaysAsItWas()
    {
        var kit = new Kit().Open();
        kit.Library.Picture = null;
        kit.Channels.Clock.Advance(2_000);
        Assert.True(kit.Up);
    }

    [Fact]
    public void ItGoesWithItsProgramsPicture()
    {
        var kit = new Kit().Open();
        kit.Program = "two";
        kit.Channels.Clock.Advance(30 * Minute + 500);
        Assert.False(kit.Up);
    }

    [Fact]
    public void AnImageThatCannotBeHadLeavesThePictureAloneAndANewAddressIsTried()
    {
        var kit = new Kit();
        kit.Channels.Screen.HasLogo = image => image.Address.EndsWith("sig=2", StringComparison.Ordinal);
        kit.Open().Play(3);
        Assert.False(kit.Up);
        Assert.Single(kit.Channels.Screen.Logos);
        // The channel's own read names it, signed anew.
        var channel = kit.Channels.Lineup.Single(channel => channel.Id == "m");
        kit.Channels.OnNow = _ => Task.FromResult(new TvPlayOnNow { Items = [new() { Channel = channel with { OnScreenLogoUrl = "/art/logo.webp?sig=2" } }] });
        kit.Player.GuideChanged(null);
        kit.Channels.Clock.Advance(1_000);
        Assert.Equal(2, kit.Channels.Screen.Logos.Count);
        Assert.True(kit.Up);
    }

    [Theory]
    [InlineData("middle")]
    [InlineData("")]
    public void AnUnknownCornerDrawsNothing(string corner)
    {
        var kit = new Kit(logo => logo with { Corner = corner }).Open().Play(2);
        Assert.False(kit.Told);
        Assert.Equal(0, kit.Reads);
    }
}
