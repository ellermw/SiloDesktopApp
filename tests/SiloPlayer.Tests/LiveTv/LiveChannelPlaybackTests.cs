using System.Text.Json;
using SiloPlayer.Core.Models.LiveTv;
using SiloPlayer.Core.Services.LiveTv;
using SiloPlayer.Services.LiveTv;
using LiveBrowse = SiloPlayer.Core.Services.Tv.LiveBrowse;
using static SiloPlayer.Core.Services.LiveTv.LiveSessionRules;

namespace SiloPlayer.Tests.LiveTv;

/// <summary>The player of channels over a fake server, a fake relay and a fake mpv, with time that moves only when told.</summary>
internal sealed class ChannelKit
{
    internal class Relay(Uri master, long number) : ILiveRelay
    {
        public Uri Master { get; } = master;
        public long Number { get; } = number;
        public string Url => $"http://127.0.0.1:1/live/{Number}/index.m3u8";
        public LiveWindow? Window { get; set; } = new(10, 34, 4, null, true);
        public bool Stopped { get; private set; }
        public long PicturesSent { get; set; }
        public double? SegmentDuration { get; set; }
        private double Duration => SegmentDuration ?? Window?.Segment ?? 2;
        public double PictureSecondsSent => PicturesSent * Duration;
        public LivePictureDelivery PictureDelivery => new(0, PictureSecondsSent, Duration, false);
        public event Action<ILiveRelay, LiveRelayEvent>? Raised;
        public string Start() => Url;
        public void Stop() => Stopped = true;
        public void Say(LiveRelayEvent what) => Raised?.Invoke(this, what);
    }

    internal sealed class DirectRelay(Uri address, long number) : Relay(address, number), ILiveDirectRelay
    {
        public bool HasCaptions { get; set; }
        public long RetryAtMs { get; set; }
        public double? Allowance { get; private set; }
        public List<double?> Opened { get; } = [];
        public void SetWindow(double seconds) => Allowance = seconds;
        public string PlayAt(double? seconds)
        {
            Opened.Add(seconds);
            return Url + "?play=" + Opened.Count;
        }
        Task ILiveDirectRelay.Stopped => Task.CompletedTask;
    }

    internal static ChannelKit WithDirect(double rewind = 300)
    {
        var kit = new ChannelKit { Capabilities = new DirectCapabilities(), Rewind = rewind };
        TvPlaySession Direct(string id, string channel) => kit.Session(id, channel) with
        {
            MasterUrl = "", StreamUrl = "/live/stream.ts", Delivery = "direct",
        };
        kit.OnStart = (channel, body) => Task.FromResult(body.ClientCapabilities.ContainsKey("direct")
            ? Direct($"s{kit.Starts.Count}", channel) : kit.Session($"s{kit.Starts.Count}", channel));
        kit.OnBeat = id => Task.FromResult(Direct(id, "a"));
        kit.CreateRelay = (address, number) =>
        {
            Relay relay = address.AbsolutePath.EndsWith("stream.ts", StringComparison.Ordinal)
                ? new DirectRelay(address, number) { Window = new(10, 40, 1, 8, true) { Direct = true } }
                : new Relay(address, number);
            kit.Relays.Add(relay);
            return relay;
        };
        return kit;
    }

    internal sealed class Surface : ILivePlayerSurface
    {
        /// <summary>What mpv was told, in order.</summary>
        public List<string> Told { get; } = [];
        public List<(string Text, bool IsError, int Ms)> Toasts { get; } = [];
        public Dictionary<string, JsonElement> Said { get; } = [];
        public List<string> Messages { get; } = [];
        /// <summary>What the last message of each name carried.</summary>
        public Dictionary<string, string> Carried { get; } = [];
        public string? Current { get; private set; }
        public double Position { get; set; } = 22;
        public double LoadedAhead { get; set; }
        public bool HasVideo { get; set; } = true;
        /// <summary>mpv takes a seek and has not named its second yet.</summary>
        public bool Lags { get; set; }
        public Func<Task> Hold { get; set; } = () => Task.CompletedTask;
        public bool Paused { get; private set; } = true;
        public bool Running { get; private set; }
        public bool Closed { get; private set; }
        public string Title { get; private set; } = "";
        public TvPlayChannel? Shown { get; private set; }

        public bool Direct { get; private set; }
        public void Load(string url, long load, bool direct) { Told.Add("load " + load); Current = url; Direct = direct; }
        public void SelectLiveCaptions(string url) => Told.Add("select captions");
        public void SetPaused(bool paused) { Told.Add(paused ? "pause" : "play"); Paused = paused; }
        public void Seek(double seconds)
        {
            Told.Add(FormattableString.Invariant($"seek {seconds:0.#}"));
            if (!Lags) Position = seconds;
        }
        public void SetRefill(double seconds) => Told.Add($"refill {seconds:0.#}");
        public bool IsCurrentInput(string url) => url == Current;
        public Task HoldPictureAsync() { Told.Add("hold"); Paused = true; return Hold(); }
        public void ShowChannel(TvPlayChannel? channel) => Shown = channel;
        public void Send(string message, params string[] arguments)
        {
            Messages.Add(message);
            Carried[message] = string.Join(' ', arguments);
            if (arguments is [['{', ..] json]) Said[message] = JsonDocument.Parse(json).RootElement;
        }
        public void Toast(string message, bool isError, int milliseconds) => Toasts.Add((message, isError, milliseconds));
        public void SetTitle(string title) => Title = title;
        public void SetRunning(bool running) => Running = running;
        /// <summary>What the player measures of itself, and how often it was asked.</summary>
        public LivePlayerReading Reading { get; set; } = new();
        public int Measured { get; private set; }
        public Task<LivePlayerReading>? PendingReading { get; set; }
        public Task<LivePlayerReading> ReadPlayerAsync() { Measured++; return PendingReading ?? Task.FromResult(Reading); }
        public void Close() => Closed = true;
        /// <summary>The on-screen logos asked for, and whether each could be had.</summary>
        public List<ScreenLogoImage> Logos { get; } = [];
        public Func<ScreenLogoImage, bool> HasLogo { get; set; } = _ => true;
        public Func<ScreenLogoImage, Task<bool>>? PublishLogo { get; set; }
        public Task<bool> PrepareScreenLogoAsync(ScreenLogoImage image)
        {
            Logos.Add(image);
            return PublishLogo?.Invoke(image) ?? Task.FromResult(HasLogo(image));
        }
    }

    public FakeLiveClock Clock { get; } = new();
    public Surface Screen { get; } = new();
    public List<Relay> Relays { get; } = [];
    public Func<Uri, long, ILiveRelay>? CreateRelay { get; set; }
    public List<(string ChannelId, TvPlaySessionStart Body)> Starts { get; } = [];
    public List<string> Reads { get; } = [];
    public List<string> Stops { get; } = [];
    public List<(string Id, bool Paused, TvPlayStalls Stalls)> Beats { get; } = [];
    public List<string> Tunes { get; } = [];
    public List<TvPlayChannelQuery> Lists { get; } = [];
    public List<string> Remembered { get; } = [];
    public List<(string Id, bool Plays)> Found { get; } = [];
    public List<(string Id, bool On)> Stars { get; } = [];
    public List<TvPlayChannel> Lineup { get; } =
    [
        new() { Id = "a", Name = "Harbour One", Number = "5.1", Mode = "live", Color = "blue" },
        new() { Id = "b", Name = "Garden", Number = "6", Mode = "live" },
        new() { Id = "c", Name = "News", Number = "7", Mode = "live" },
    ];
    public Func<string, Task<TvPlayTune>> OnTune { get; set; }
    public Func<string, TvPlaySessionStart, Task<TvPlaySession>> OnStart { get; set; }
    public Func<string, Task<TvPlaySession>> OnRead { get; set; }
    public Func<string, Task<TvPlaySession>> OnBeat { get; set; }
    public Func<string, Task<TvPlayOnNow>> OnNow { get; set; } = _ => Task.FromResult(new TvPlayOnNow { Items = [] });
    public Func<string, bool, Task> OnStar { get; set; } = (_, _) => Task.CompletedTask;
    public Action? OnDisabled { get; set; }
    public Action? Guide { get; init; }
    /// <summary>What plays scheduled channels; none unless the test has some.</summary>
    public IScheduledChannelPlayer? Scheduled { get; init; }
    public Func<Task<bool>>? ScreenLogos { get; init; }
    public Action<string, DateTimeOffset>? ShowInGuide { get; init; }
    public ITvChannelTray? Tray { get; init; }
    public ILiveCapabilityProvider Capabilities { get; init; } = H264LiveCapabilities.Instance;
    /// <summary>How far back a session may go; none unless the test says so.</summary>
    public double Rewind { get; set; }
    private readonly Dictionary<string, string> _channelOf = [];
    private LiveChannelPlayback? _player;

    public ChannelKit()
    {
        OnTune = _ => Task.FromResult(new TvPlayTune { Status = "session_required", Mode = "live" });
        OnStart = (channel, _) => Task.FromResult(Session($"s{Starts.Count}", channel));
        OnRead = id => Task.FromResult(Session(id, _channelOf[id]));
        OnBeat = id => Task.FromResult(Session(id, _channelOf[id]));
    }

    public TvPlaySession Session(string id, string channel, string state = "ready", string? endReason = null)
    {
        _channelOf[id] = channel;
        return LiveKit.Session(id, state, endReason, channel) with { TimeshiftWindowSeconds = Rewind };
    }

    public LiveChannelPlayback Player => _player ??= new(Clock, Screen, new()
    {
        Tune = (id, _) => { Tunes.Add(id); return OnTune(id); },
        Channels = (query, _) =>
        {
            Lists.Add(query);
            if (query.Around is { } around && !Lineup.Exists(channel => channel.Id == around)) return Task.FromException<TvPlayChannelList>(Problems.Of(404, "not_found"));
            var items = query.Limit == 1 ? Lineup.Skip(query.Offset ?? 0).Take(1).ToList() : [.. Lineup];
            return Task.FromResult(new TvPlayChannelList { Items = items, Position = new() { Offset = query.Limit == 1 ? query.Offset ?? 0 : 0, Total = Lineup.Count }, LineupRevision = "r1" });
        },
        OnNow = (id, _) => OnNow(id),
        SetFavorite = (id, on) => { Stars.Add((id, on)); return OnStar(id, on); },
        Session = hooks => new()
        {
            Start = (channel, body, _) => { Starts.Add((channel, body)); return OnStart(channel, body); },
            Read = (id, _, _) => { Reads.Add(id); return OnRead(id); },
            Heartbeat = (id, paused, stalls, _) => { Beats.Add((id, paused, stalls)); return OnBeat(id); },
            Stop = (id, _) =>
            {
                Stops.Add(id);
                hooks.OnStopping(Task.CompletedTask);
                return Task.CompletedTask;
            },
            InstallationId = () => Task.FromResult("install-1"),
            Random = () => 0.5,
            Capabilities = Capabilities,
            MaxTimeshiftSeconds = hooks.MaxTimeshiftSeconds,
            Hidden = hooks.Hidden, Offline = hooks.Offline, OnUnsupported = hooks.OnUnsupported, OnLineupChanged = hooks.OnLineupChanged,
        },
        Resolve = address => new Uri(new Uri("https://silo.example/"), address),
        Relay = (master, number, _) =>
        {
            if (CreateRelay != null) return CreateRelay(master, number);
            var relay = new Relay(master, number);
            Relays.Add(relay);
            return relay;
        },
        Remember = Remembered.Add,
        Found = (id, plays) => Found.Add((id, plays)),
        OnDisabled = () => OnDisabled?.Invoke(),
        Times = () => new(TimeZoneInfo.Utc, "24h"),
        ZoneLabel = _ => "UTC",
        OpenGuide = Guide,
        Scheduled = Scheduled,
        ScreenLogos = ScreenLogos,
        ShowInGuide = ShowInGuide,
        Tray = Tray,
    });

    public JsonElement Cover => Screen.Said["osc-live-cover"];
    public JsonElement Hud => Screen.Said["osc-live-set"];
    public JsonElement Stall => Screen.Said["osc-live-stall"];
    public JsonElement Bar => Screen.Said["osc-live-bar"];
    public bool AtLive => Bar.GetProperty("at_live").GetBoolean();
    public string Status => Cover.GetProperty("status").GetString()!;
    public string CoverTitle => Cover.GetProperty("title").GetString()!;
    public bool Covered => Cover.GetProperty("on").GetBoolean();
    public Relay Last => Relays[^1];
    public string[] Started => [.. Starts.Select(start => start.ChannelId)];

    /// <summary>mpv opened the file it was given last, and shows it.</summary>
    public ChannelKit Show()
    {
        Clock.Flush();
        if (Screen.HasVideo && Relays.LastOrDefault() is { PicturesSent: 0 } relay && relay.Url == Screen.Current)
            relay.PicturesSent = 1;
        Player.OnFileLoaded();
        Player.OnPictureShown();
        Clock.Flush();
        return this;
    }

    /// <summary>On this channel, with a picture.</summary>
    public ChannelKit On(string channelId)
    {
        Player.Start(channelId);
        Show();
        Assert.False(Covered);
        return this;
    }

    /// <summary>The picture plays on for a while, and its channel with it.</summary>
    public void Play(double seconds)
    {
        for (var passed = 0d; passed < seconds; passed += 0.5)
        {
            Screen.Position += 0.5;
            if (Last.Window is { } window) Last.Window = window with { Start = window.Start + 0.5, End = window.End + 0.5 };
            Clock.Advance(500);
        }
    }
}

public sealed class LiveChannelPlaybackTests
{
    [Theory]
    [InlineData(LiveRelayEvent.DirectUnavailable)]
    [InlineData(LiveRelayEvent.NoPicture)]
    public void AFailedDirectLoadIsReplacedOnceByTheSameChannelOnHls(LiveRelayEvent failure)
    {
        var kit = ChannelKit.WithDirect().On("a");
        var first = Assert.IsType<ChannelKit.DirectRelay>(kit.Last);
        Assert.Equal("/live/stream.ts", first.Master.AbsolutePath);
        Assert.True(kit.Screen.Direct);
        first.Say(failure);
        kit.Show();
        Assert.True(first.Stopped);
        Assert.Equal(["a", "a"], kit.Started);
        Assert.Equal("s1", kit.Starts[1].Body.ReplaceSessionId);
        Assert.DoesNotContain("direct", kit.Starts[1].Body.ClientCapabilities.Keys);
        Assert.False(kit.Screen.Direct);
        Assert.EndsWith("/master.m3u8", kit.Last.Master.AbsolutePath);
        first.Say(LiveRelayEvent.SessionGone);
        kit.Clock.Flush();
        Assert.Empty(kit.Reads);
    }

    [Fact]
    public void AWatchdogRecoveryCannotReopenTheDirectStreamBeforeRetryAfter()
    {
        var kit = ChannelKit.WithDirect();
        kit.OnRead = kit.OnBeat;
        kit.Player.Start("a");
        kit.Clock.Flush();
        var first = Assert.IsType<ChannelKit.DirectRelay>(kit.Last);
        first.RetryAtMs = kit.Clock.NowMs + 120_000;
        kit.Clock.Advance(StartGiveUpMs);
        Assert.True(first.Stopped);
        kit.Clock.Advance(120_000 - StartGiveUpMs - 1);
        Assert.Single(kit.Relays);
        Assert.Empty(kit.Reads);
        kit.Clock.Advance(1);
        Assert.Equal(["s1"], kit.Reads);
        Assert.Equal(2, kit.Relays.Count);
        Assert.Equal(first.Master, kit.Last.Master);
        Assert.Single(kit.Starts);
    }

    [Fact]
    public void DirectSoundWithoutAPictureFallsBackEvenForANonHevcChannel()
    {
        var kit = ChannelKit.WithDirect().On("a");
        kit.Screen.HasVideo = false;
        kit.Clock.Advance(1000);
        Assert.Equal("s1", kit.Starts[1].Body.ReplaceSessionId);
        Assert.False(kit.Screen.Direct);
    }

    [Fact]
    public void ADecoderThatNeverShowsDirectPicturesWhileTheyKeepArrivingFallsBack()
    {
        var kit = ChannelKit.WithDirect();
        kit.Player.Start("a");
        kit.Clock.Flush();
        var direct = kit.Last;
        kit.Player.OnFileLoaded();
        for (var i = 0; i < 11; i++)
        {
            direct.PicturesSent++;
            kit.Clock.Advance(1000);
        }
        Assert.True(direct.Stopped);
        Assert.Equal("s1", kit.Starts[1].Body.ReplaceSessionId);
        Assert.False(kit.Screen.Direct);
    }

    private static JsonElement[] Buttons(ChannelKit kit) => [.. kit.Hud.GetProperty("buttons").EnumerateArray()];

    [Fact]
    public void AChannelIsCoveredFromThePressToItsFirstPicture()
    {
        var kit = new ChannelKit();
        var answer = new TaskCompletionSource<TvPlaySession>();
        kit.OnStart = (_, _) => answer.Task;
        kit.Player.Start("a");
        // In the same turn as the press.
        Assert.True(kit.Covered);
        Assert.Equal("Tuning…", kit.Status);
        Assert.True(kit.Cover.GetProperty("busy").GetBoolean());
        kit.Clock.Flush();
        Assert.Equal("Connecting to the channel", kit.Status);
        Assert.Equal("Harbour One", kit.Hud.GetProperty("name").GetString());
        kit.Clock.Advance(10_000);
        Assert.Equal("Still opening. This can take up to half a minute.", kit.Status);
        answer.SetResult(kit.Session("s1", "a"));
        kit.Clock.Flush();
        Assert.Equal("Loading the picture", kit.Status);
        Assert.Equal(["load 1"], kit.Screen.Told);
        Assert.Equal("https://silo.example/api/v2/tv/live/s/grant-s1/master.m3u8", kit.Last.Master.ToString());
        Assert.False(kit.Screen.Running);

        kit.Show();
        Assert.False(kit.Covered);
        Assert.True(kit.Screen.Running);
        Assert.False(kit.Screen.Paused);
        Assert.Equal([("a", true)], kit.Found);
        Assert.Equal("Harbour One", kit.Screen.Title);
        // All of the rewind the server gives is asked for, by not naming any.
        Assert.Null(kit.Starts[0].Body.MaxTimeshiftWindowSeconds);
        Assert.Null(kit.Starts[0].Body.ReplaceSessionId);
    }

    [Fact]
    public void ASwitchFreezesThePictureNamesTheOldSessionAndLoadsOnceTheCopyIsMade()
    {
        var kit = new ChannelKit().On("a");
        var copy = new TaskCompletionSource();
        kit.Screen.Hold = () => copy.Task;
        kit.Screen.Told.Clear();
        kit.Player.Step(ChannelStep.Up);
        // The next channel is named, and the old picture stands still, before anything was asked.
        Assert.Equal("Garden", kit.Hud.GetProperty("name").GetString());
        Assert.True(kit.Covered);
        Assert.Equal(["hold"], kit.Screen.Told);
        kit.Clock.Flush();
        Assert.Equal("s1", kit.Starts[1].Body.ReplaceSessionId);
        Assert.Equal(2, kit.Relays.Count);
        // mpv still has the old file: its stream may not go, nor the next come, until the copy is made.
        Assert.False(kit.Relays[0].Stopped);
        Assert.DoesNotContain("load 2", kit.Screen.Told);
        copy.SetResult();
        kit.Clock.Flush();
        Assert.True(kit.Relays[0].Stopped);
        Assert.Equal("load 2", kit.Screen.Told[^1]);
        kit.Show();
        Assert.False(kit.Covered);
        // The server ends the one it replaced: it is not stopped from here.
        Assert.Empty(kit.Stops);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ADefinitiveRetuneWithdrawsThePictureAndRelay(bool missing)
    {
        var kit = new ChannelKit().On("a");
        kit.OnTune = _ => Task.FromException<TvPlayTune>(Problems.Dropped());
        kit.Player.GuideChanged(null);
        kit.Clock.Advance(1_500);
        Assert.False(kit.Covered);
        Assert.False(kit.Last.Stopped);

        kit.OnTune = _ => missing ? Task.FromException<TvPlayTune>(Problems.Of(404, "not_found"))
            : Task.FromResult(new TvPlayTune { Status = "unavailable" });
        kit.Clock.Advance(2_000);
        Assert.True(kit.Covered);
        Assert.NotEmpty(kit.CoverTitle);
        Assert.True(kit.Last.Stopped);
        Assert.False(kit.Screen.Running);
        Assert.True(kit.Screen.Paused);
        Assert.Equal(["s1"], kit.Stops);
    }

    [Fact]
    public void ReturningBeforeTheNextTuneResumesTheRetainedSessionUnpaused()
    {
        var kit = new ChannelKit().On("a");
        kit.Player.SetPaused(true);
        var pending = new TaskCompletionSource<TvPlayTune>();
        var tune = kit.OnTune;
        kit.OnTune = id => id == "b" ? pending.Task : tune(id);
        kit.Player.Step(ChannelStep.Up);
        kit.Clock.Flush();
        Assert.Equal("b", kit.Player.ChannelId);
        kit.Player.Step(ChannelStep.Down);
        kit.Show();
        Assert.Equal("a", kit.Player.ChannelId);
        Assert.Single(kit.Starts);
        Assert.True(kit.Screen.Running);
        Assert.False(kit.Screen.Paused);
        kit.Play(16);
        Assert.False(kit.Beats.First().Paused);
    }

    [Fact]
    public void PendingStarsBelongToTheirOwnChannel()
    {
        var kit = new ChannelKit().On("a");
        var a = new TaskCompletionSource();
        var b = new TaskCompletionSource();
        kit.OnStar = (id, _) => id == "a" ? a.Task : b.Task;
        kit.Player.ToggleFavorite();
        kit.Player.Pick("b");
        kit.Clock.Flush();
        kit.Player.ToggleFavorite();
        kit.Player.Pick("a");
        kit.Clock.Flush();
        kit.Player.ToggleFavorite();
        b.SetResult();
        kit.Clock.Flush();
        Assert.Equal("on", kit.Hud.GetProperty("favorite").GetString());
        kit.Player.ToggleFavorite();
        Assert.Equal([("a", true), ("b", true)], kit.Stars);
        a.SetException(Problems.Dropped());
        kit.Clock.Flush();
        Assert.Equal("off", kit.Hud.GetProperty("favorite").GetString());
        kit.Player.ToggleFavorite();
        Assert.Equal(3, kit.Stars.Count);
    }

    [Fact]
    public void ACopyThatIsLateIsNotWaitedFor()
    {
        var kit = new ChannelKit().On("a");
        kit.Screen.Hold = () => new TaskCompletionSource().Task;
        kit.Player.Step(ChannelStep.Up);
        kit.Clock.Advance(79);
        Assert.DoesNotContain("load 2", kit.Screen.Told);
        kit.Clock.Advance(1);
        Assert.Contains("load 2", kit.Screen.Told);
        Assert.True(kit.Relays[0].Stopped);
    }

    [Fact]
    public void PressesInARowSettleOnTheLastChannel()
    {
        var kit = new ChannelKit().On("a");
        kit.OnStart = (channel, _) => new TaskCompletionSource<TvPlaySession>().Task;
        kit.Player.Step(ChannelStep.Up);
        kit.Clock.Advance(20);
        kit.Player.Step(ChannelStep.Up);
        kit.Clock.Advance(20);
        kit.Player.Step(ChannelStep.Up);
        kit.Clock.Flush();
        // Round the end of the lineup.
        Assert.Equal("a", kit.Player.ChannelId);
        Assert.Equal(["a", "b"], kit.Started);
        kit.Clock.Advance(QuickPickMs);
        Assert.DoesNotContain("c", kit.Started);
    }

    [Fact]
    public void ARefusedDockPickKeepsThePlayingChannelsCollection()
    {
        var kit = new ChannelKit();
        var movies = LiveBrowse.Parse("collection=movies");
        var news = LiveBrowse.Parse("collection=news");
        kit.Player.Start("a", browse: movies);
        kit.Show();
        var start = kit.OnStart;
        kit.OnStart = (id, body) => id == "b" ? Task.FromException<TvPlaySession>(Problems.Limit("server")) : start(id, body);
        kit.Player.Pick("b", news);
        Assert.Equal(movies, kit.Player.Browse);
        kit.Show();
        Assert.Equal(["a", "b"], kit.Started);
        Assert.Equal("a", kit.Player.ChannelId);
        Assert.Equal(movies, kit.Player.Browse);

        kit.OnStart = start;
        kit.Player.Pick("b", news);
        kit.Clock.Advance(QuickPickMs);
        kit.Show();
        Assert.Equal("b", kit.Player.ChannelId);
        Assert.Equal(news, kit.Player.Browse);
    }

    [Fact]
    public void ARefusedSwitchGoesBackAndSaysWhy()
    {
        var kit = new ChannelKit().On("a");
        kit.OnStart = (channel, _) => channel == "b" ? Task.FromException<TvPlaySession>(Problems.Limit("server")) : Task.FromResult(kit.Session("s9", channel));
        kit.Player.Step(ChannelStep.Up);
        kit.Clock.Flush();
        Assert.Equal("a", kit.Player.ChannelId);
        var toast = Assert.Single(kit.Screen.Toasts);
        Assert.StartsWith("Couldn’t switch to 6 Garden\nThe server is already playing", toast.Text);
        Assert.True(toast.IsError);
        // Never a refusal over the channel gone back to.
        Assert.Equal("", kit.CoverTitle);
        Assert.Equal(["s1"], kit.Reads);
        kit.Show();
        Assert.False(kit.Covered);
        Assert.Equal(["a", "b"], kit.Started);
        // The keys count from the refused channel, or it would be the end of the lineup.
        kit.Player.Step(ChannelStep.Up);
        Assert.Equal("c", kit.Player.ChannelId);
    }

    [Fact]
    public void AChannelThatDoesNotStartSaysWhyAndCanBeTriedAgain()
    {
        var kit = new ChannelKit { OnStart = (_, _) => Task.FromException<TvPlaySession>(Problems.Limit("account")) };
        kit.Player.Start("a");
        kit.Clock.Flush();
        Assert.Equal("No stream is free", kit.CoverTitle);
        Assert.Equal("Try again", kit.Cover.GetProperty("retry").GetString());
        Assert.False(kit.Cover.GetProperty("busy").GetBoolean());
        kit.OnStart = (channel, _) => Task.FromResult(kit.Session("s2", channel));
        kit.Player.Retry();
        kit.Show();
        Assert.False(kit.Covered);
        Assert.Equal(2, kit.Starts.Count);
    }

    [Fact]
    public void AnUnsupportedStreamIsRememberedAsOneThatDoesNotPlay()
    {
        var kit = new ChannelKit { OnStart = (_, _) => Task.FromException<TvPlaySession>(Problems.Of(422, "tv_unsupported_source")) };
        kit.Player.Start("a");
        kit.Clock.Flush();
        Assert.Equal([("a", false)], kit.Found);
        Assert.Equal("This channel cannot be played", kit.CoverTitle);
        Assert.Equal("", kit.Cover.GetProperty("retry").GetString());
    }

    [Fact]
    public void AWaitThatTheServerAskedForIsTold()
    {
        var kit = new ChannelKit { OnStart = (_, _) => Task.FromException<TvPlaySession>(Problems.Of(503, "dependency_unavailable", retryAfter: 120)) };
        kit.Player.Start("a");
        kit.Clock.Flush();
        Assert.Equal("The channel is not answering", kit.CoverTitle);
        Assert.Equal("Its source asked for a pause. Trying again by itself in about 2 minutes.", kit.Status);
        kit.Clock.Advance(100_000);
        Assert.Equal("Trying again by itself in a moment.", kit.Status);
        Assert.Single(kit.Starts);
        kit.Clock.Advance(20_000);
        Assert.Equal(2, kit.Starts.Count);
    }

    [Fact]
    public void ARetiredEpochLoadsTheSameSessionAgainAFewTimesAndThenAsks()
    {
        var kit = new ChannelKit().On("a");
        for (var time = 0; time < 3; time++)
        {
            kit.Last.Say(LiveRelayEvent.EpochRetired);
            kit.Show();
        }
        Assert.Equal(4, kit.Relays.Count);
        Assert.Single(kit.Starts);
        Assert.Empty(kit.Reads);
        kit.Last.Say(LiveRelayEvent.EpochRetired);
        kit.Clock.Flush();
        Assert.Equal("Reconnecting to the channel", kit.Status);
        kit.Clock.Advance(1_000);
        Assert.Equal(["s1"], kit.Reads);
        kit.Show();
        Assert.False(kit.Covered);
    }

    [Fact]
    public void AnEpochRetiredUnderAPausedPictureIsLoadedOnPlay()
    {
        var kit = new ChannelKit().On("a");
        kit.Player.TogglePause();
        kit.Last.Say(LiveRelayEvent.EpochRetired);
        kit.Clock.Advance(20_000);
        Assert.False(kit.Covered);
        Assert.Single(kit.Relays);
        kit.Player.TogglePause();
        kit.Show();
        Assert.Equal(2, kit.Relays.Count);
        Assert.Equal("The channel's stream restarted, so it picks up at live.", Assert.Single(kit.Screen.Toasts).Text);
        Assert.False(kit.Screen.Paused);
    }

    [Fact]
    public void AnEndedSessionIsAskedAboutAndStartedAnew()
    {
        var kit = new ChannelKit().On("a");
        kit.OnRead = _ => Task.FromResult(kit.Session("s1", "a", "ended", "upstream_lost"));
        kit.Last.Say(LiveRelayEvent.SessionGone);
        kit.Clock.Advance(1_000);
        Assert.Equal(["a", "a"], kit.Started);
        kit.Show();
        Assert.False(kit.Covered);
    }

    [Fact]
    public void AStreamLimitClosesThePlayerAndIsToldWhereTheViewerCameFrom()
    {
        var kit = new ChannelKit().On("a");
        kit.Player.SessionEnded("s1", "outranked");
        Assert.True(kit.Screen.Closed);
        Assert.Equal(("The channel stopped\nThe live stream limit was reached. Try again later.", true, 10_000), Assert.Single(kit.Screen.Toasts));
        Assert.Single(kit.Starts);
    }

    [Fact]
    public void AnAdministratorsStopIsShownAndNotUndone()
    {
        var kit = new ChannelKit().On("a");
        kit.Player.SessionEnded("s1", "stopped_by_admin");
        kit.Clock.Advance(60_000);
        Assert.Equal("The channel stopped", kit.CoverTitle);
        Assert.Single(kit.Starts);
        Assert.False(kit.Screen.Running);
    }

    [Fact]
    public void WhatAnEarlierLoadSaysIsDropped()
    {
        var kit = new ChannelKit().On("a");
        var old = kit.Relays[0];
        kit.Player.Step(ChannelStep.Up);
        old.Say(LiveRelayEvent.SessionGone);
        kit.Clock.Flush();
        kit.Player.OnInputFailed(1);
        // The old file's end arrives with the new one submitted and not opened yet.
        kit.Player.OnEnded();
        kit.Clock.Flush();
        Assert.Empty(kit.Reads);
        Assert.Equal("Loading the picture", kit.Status);
        kit.Show();
        kit.Player.OnInputFailed(2);
        kit.Clock.Flush();
        Assert.Equal("Reconnecting to the channel", kit.Status);
    }

    [Fact]
    public void AnEventOfAFileMpvHasLeftSaysNothingOfTheNext()
    {
        var kit = new ChannelKit().On("a");
        kit.Screen.Hold = () => new TaskCompletionSource().Task;
        kit.Player.Step(ChannelStep.Up);
        kit.Clock.Advance(10);
        // mpv has not been given the new address: a restart now is the old picture's.
        kit.Player.OnPictureShown();
        kit.Clock.Flush();
        Assert.True(kit.Covered);
    }

    [Fact]
    public void AShortPausePlaysOnAndALongOnePicksUpAtLive()
    {
        var kit = new ChannelKit().On("a");
        kit.Player.TogglePause();
        Assert.True(kit.Screen.Paused);
        Assert.False(kit.AtLive);
        Assert.Equal(("LIVE", "GO TO LIVE"), (kit.Hud.GetProperty("live_text").GetString(), kit.Hud.GetProperty("golive_text").GetString()));
        kit.Clock.Advance(15_000);
        Assert.True(kit.Beats[^1].Paused);
        kit.Last.Window = new(16, 40, 4, null, true);
        kit.Player.TogglePause();
        Assert.Single(kit.Relays);
        Assert.False(kit.Screen.Paused);
        Assert.True(kit.AtLive);
        Assert.Empty(kit.Screen.Toasts);

        kit.Player.TogglePause();
        kit.Last.Window = new(200, 224, 4, null, true);
        kit.Player.TogglePause();
        Assert.Equal("seek 212", kit.Screen.Told[^2]);
        Assert.Single(kit.Relays);
        Assert.Single(kit.Starts);
        Assert.True(kit.AtLive);
        Assert.Equal("This channel has no rewind, so it picks up at live.", Assert.Single(kit.Screen.Toasts).Text);
        Assert.False(kit.Screen.Paused);
    }

    [Fact]
    public void ToLiveSeeksAndPlaysOn()
    {
        var kit = new ChannelKit().On("a");
        kit.Player.TogglePause();
        kit.Last.Window = new(40, 64, 4, null, true);
        kit.Player.GoLive();
        Assert.Contains("seek 52", kit.Screen.Told);
        Assert.Equal("play", kit.Screen.Told[^1]);
        Assert.Single(kit.Relays);
        Assert.True(kit.AtLive);
        // At live there is nowhere closer to go.
        kit.Screen.Told.Clear();
        kit.Player.GoLive();
        Assert.Empty(kit.Screen.Told);
    }

    [Fact]
    public void ThereIsNothingToPauseBeforeTheFirstPicture()
    {
        var kit = new ChannelKit();
        kit.Player.Start("a");
        kit.Clock.Flush();
        kit.Player.TogglePause();
        Assert.False(kit.Player.IsPaused);
        kit.Show();
        Assert.False(kit.Screen.Paused);
    }

    [Fact]
    public void ASessionThatEndsUnderAPausedPictureRestsUntilPlay()
    {
        var kit = new ChannelKit().On("a");
        kit.Player.TogglePause();
        kit.Player.SetInfoShown(true);
        kit.Clock.Flush();
        Assert.Equal(1, kit.Screen.Measured);
        kit.OnRead = _ => Task.FromResult(kit.Session("s1", "a", "ended", "expired"));
        kit.Player.SessionEnded("s1", "expired");
        kit.Last.Say(LiveRelayEvent.SessionGone);
        kit.Clock.Flush();
        Assert.Equal("", kit.Hud.GetProperty("info").GetString());
        kit.Player.SetInfoShown(true);
        kit.Clock.Advance(120_000);
        Assert.Equal(1, kit.Screen.Measured);
        Assert.False(kit.Covered);
        Assert.Single(kit.Starts);
        Assert.False(kit.Relays[0].Stopped);
        kit.Player.TogglePause();
        kit.Show();
        Assert.Equal(2, kit.Starts.Count);
        Assert.StartsWith("s2", kit.Hud.GetProperty("info").GetString());
        Assert.Equal("The channel's stream restarted, so it picks up at live.", Assert.Single(kit.Screen.Toasts).Text);
        Assert.False(kit.Covered);
    }

    [Fact]
    public void APausedInputFailureRetiresEvenAnOutstandingReading()
    {
        var kit = new ChannelKit().On("a");
        kit.Player.TogglePause();
        var pending = new TaskCompletionSource<LivePlayerReading>();
        kit.Screen.PendingReading = pending.Task;
        kit.Player.SetInfoShown(true);
        kit.Player.OnInputFailed(kit.Last.Number);
        kit.Clock.Flush();
        Assert.Equal("", kit.Hud.GetProperty("info").GetString());
        pending.SetResult(new());
        kit.Clock.Advance(3000);
        Assert.Equal(1, kit.Screen.Measured);
        Assert.DoesNotContain("osc-live-info", kit.Screen.Messages);
        Assert.True(kit.Screen.Paused);
        Assert.False(kit.Covered);
    }

    [Fact]
    public void AStallShowsARingThenSaysSoAndIsCounted()
    {
        var kit = new ChannelKit().On("a");
        kit.Player.OnBuffering(true);
        kit.Clock.Advance(299);
        Assert.False(kit.Stall.GetProperty("ring").GetBoolean());
        kit.Clock.Advance(1);
        Assert.True(kit.Stall.GetProperty("ring").GetBoolean());
        Assert.Equal("", kit.Stall.GetProperty("text").GetString());
        kit.Clock.Advance(2_700);
        Assert.Equal("Reconnecting to the channel", kit.Stall.GetProperty("text").GetString());
        kit.Player.OnBuffering(false);
        kit.Clock.Flush();
        Assert.False(kit.Stall.GetProperty("ring").GetBoolean());
        Assert.Equal(1, kit.Player.Snapshot().Stalls.Count);
        Assert.InRange(kit.Player.Snapshot().Stalls.Ms, 2_900, 3_100);
        Assert.DoesNotContain("refill 5", kit.Screen.Told);

        // The second within a few minutes waits for more, and the picture follows from further back.
        kit.Player.OnBuffering(true);
        kit.Clock.Advance(300);
        Assert.Equal("refill 5", kit.Screen.Told[^1]);
        kit.Last.Window = new(20, 44, 4, null, true);
        kit.Screen.LoadedAhead = 5;
        kit.Clock.Advance(100);
        Assert.Equal("refill 0.5", kit.Screen.Told[^1]);
        kit.Player.OnBuffering(false);
        kit.Clock.Flush();
        Assert.True(kit.Bar.GetProperty("can_go_closer").GetBoolean());
        Assert.True(kit.AtLive);
        kit.Clock.Advance(15_000);
        Assert.Equal(2, kit.Beats[^1].Stalls.Count);
    }

    [Fact]
    public void ASourceBeingRedialedIsSaidOverThePicture()
    {
        var kit = new ChannelKit().On("a");
        kit.OnBeat = id => Task.FromResult(kit.Session(id, "a", "reconnecting"));
        kit.Clock.Advance(15_000);
        Assert.False(kit.Covered);
        Assert.Equal("Reconnecting to the channel", kit.Stall.GetProperty("text").GetString());
        Assert.False(kit.Stall.GetProperty("ring").GetBoolean());
        Assert.Single(kit.Relays);
    }

    [Fact]
    public void APictureThatNeverComesOrStandsStillIsAFailure()
    {
        var kit = new ChannelKit();
        kit.Player.Start("a");
        kit.Clock.Advance(StartGiveUpMs);
        Assert.Equal("Reconnecting to the channel", kit.Status);
        kit.Clock.Advance(1_000);
        Assert.Equal(["s1"], kit.Reads);
        kit.Show();
        kit.Play(10);
        Assert.False(kit.Covered);
        kit.Clock.Advance(StartGiveUpMs + 1_000);
        Assert.True(kit.Covered);
        Assert.Single(kit.Starts);
    }

    [Fact]
    public void APictureFarBehindTheEndIsMovedToLiveAndNotOverAndOver()
    {
        var kit = new ChannelKit().On("a");
        kit.Play(5);
        kit.Screen.Told.Clear();
        kit.Screen.Lags = true;
        kit.Last.Window = kit.Last.Window! with { Start = 60, End = 84 };
        kit.Clock.Advance(2_000);
        // The way there takes mpv a while: it is asked once.
        Assert.Equal(["seek 72"], kit.Screen.Told);
        kit.Screen.Position = 72;
        kit.Play(20);
        Assert.Equal(["seek 72"], kit.Screen.Told);
        Assert.Single(kit.Relays);
        Assert.False(kit.Covered);
        Assert.True(kit.AtLive);
    }

    [Fact]
    public void AfterASleepTheChannelIsAskedAndNothingCountsAsAStall()
    {
        var kit = new ChannelKit().On("a");
        kit.Play(2);
        var tunes = kit.Tunes.Count;
        kit.Clock.Sleep(3_600_000);
        kit.Clock.Advance(500);
        Assert.False(kit.Covered);
        Assert.True(kit.Tunes.Count > tunes);
        Assert.Equal(0, kit.Player.Snapshot().Stalls.Count);
    }

    [Fact]
    public async Task LeavingStopsTheRelayAndTheSessionOnce()
    {
        var kit = new ChannelKit().On("a");
        var stopping = kit.Player.StopAsync();
        Assert.True(kit.Last.Stopped);
        Assert.Equal(["s1"], kit.Stops);
        Assert.Equal("osc-live-clear", kit.Screen.Messages[^1]);
        Assert.Same(stopping, kit.Player.StopAsync());
        await stopping.WaitAsync(TimeSpan.FromSeconds(5));
        // Whatever still comes in is nobody's.
        kit.Player.OnBuffering(true);
        kit.Player.OnPictureShown();
        kit.Player.Step(ChannelStep.Up);
        kit.Player.SetPaused(true);
        kit.Clock.Advance(120_000);
        Assert.Equal("osc-live-clear", kit.Screen.Messages[^1]);
        Assert.Single(kit.Starts);
        Assert.Equal(["s1"], kit.Stops);
    }

    [Fact]
    public void AStartThatAnswersAfterTheViewerLeftIsStopped()
    {
        var kit = new ChannelKit();
        var answer = new TaskCompletionSource<TvPlaySession>();
        kit.OnStart = (_, _) => answer.Task;
        kit.Player.Start("a");
        kit.Clock.Flush();
        _ = kit.Player.StopAsync();
        Assert.Empty(kit.Stops);
        answer.SetResult(kit.Session("s1", "a"));
        kit.Clock.Flush();
        Assert.Equal(["s1"], kit.Stops);
        Assert.Empty(kit.Relays);
    }

    [Fact]
    public void AChannelIsRememberedOnceTheViewerHasStayed()
    {
        var kit = new ChannelKit().On("a");
        kit.Player.Step(ChannelStep.Up);
        kit.Clock.Advance(4_999);
        Assert.Empty(kit.Remembered);
        kit.Clock.Advance(1);
        Assert.Equal(["b"], kit.Remembered);
        kit.Clock.Advance(600_000);
        Assert.Equal(["b"], kit.Remembered);
    }

    [Fact]
    public void TheChannelLastWatchedGivesWayToTheFirstWhenItIsGone()
    {
        var kit = new ChannelKit();
        kit.OnTune = id => id == "gone" ? Task.FromException<TvPlayTune>(Problems.Of(404, "not_found")) : Task.FromResult(new TvPlayTune { Status = "session_required" });
        kit.Player.Start("gone", restored: true);
        kit.Clock.Flush();
        Assert.Equal("a", kit.Player.ChannelId);
        Assert.Equal(["a"], kit.Started);

        // One that was picked says that it is not there.
        kit.Player.Pick("gone");
        kit.Clock.Flush();
        Assert.Equal("gone", kit.Player.ChannelId);
        Assert.Equal("This channel isn’t available", kit.CoverTitle);
        Assert.Contains("s1", kit.Stops);
    }

    [Fact]
    public void AScheduledChannelSaysThatItCannotBePlayedAndTheKeysPassItOver()
    {
        var kit = new ChannelKit().On("a");
        kit.OnTune = _ => Task.FromResult(new TvPlayTune
        {
            Status = "on_air", FileId = "12", SlotEndAt = DateTimeOffset.FromUnixTimeMilliseconds(kit.Clock.NowMs).AddHours(1),
            ServerTime = DateTimeOffset.FromUnixTimeMilliseconds(kit.Clock.NowMs), Program = new() { Id = "p", Title = "A film" },
        });
        kit.Player.Pick("b");
        kit.Clock.Flush();
        Assert.Equal("This program can’t be played right now", kit.CoverTitle);
        Assert.Single(kit.Starts);
        Assert.Equal(["s1"], kit.Stops);
        Assert.All(kit.Lists, query => Assert.Equal("live", query.Mode));
    }

    [Fact]
    public void LiveChannelsTurnedOffAreSaidSo()
    {
        var told = 0;
        var kit = new ChannelKit { OnTune = _ => Task.FromException<TvPlayTune>(Problems.Of(409, "capability_disabled")), OnDisabled = () => told++ };
        kit.Player.Start("a");
        kit.Clock.Advance(10_000);
        Assert.Equal("Live channels are not available", kit.CoverTitle);
        Assert.Equal(1, told);
        Assert.Empty(kit.Starts);
    }

    [Fact]
    public void TheStarTurnsAtOnceAndBackWhenItWasNotTaken()
    {
        var kit = new ChannelKit().On("a");
        Assert.Equal("off", kit.Hud.GetProperty("favorite").GetString());
        var answer = new TaskCompletionSource();
        kit.OnStar = (_, _) => answer.Task;
        kit.Player.ToggleFavorite();
        Assert.Equal("on", kit.Hud.GetProperty("favorite").GetString());
        kit.Player.ToggleFavorite();
        Assert.Equal([("a", true)], kit.Stars);
        answer.SetException(Problems.Of(500, "internal_error"));
        kit.Clock.Flush();
        Assert.Equal("off", kit.Hud.GetProperty("favorite").GetString());
        Assert.Equal("Couldn’t update favorites.", Assert.Single(kit.Screen.Toasts).Text);
    }

    [Fact]
    public void BackOnAPlayingChannelBeforeTheNextOneWasFoundItPlaysAgain()
    {
        var kit = new ChannelKit().On("a");
        kit.OnTune = id => id == "b" ? new TaskCompletionSource<TvPlayTune>().Task : Task.FromResult(new TvPlayTune { Status = "session_required" });
        kit.Player.Step(ChannelStep.Up);
        kit.Clock.Advance(500);
        kit.Player.Step(ChannelStep.Down);
        kit.Show();
        Assert.Equal("a", kit.Player.ChannelId);
        Assert.Single(kit.Starts);
        Assert.Equal(2, kit.Relays.Count);
        Assert.False(kit.Covered);
    }

    [Fact]
    public void TheHeadSaysWhatIsOnAndWhatFollows()
    {
        var start = DateTimeOffset.FromUnixTimeMilliseconds(FakeLiveClock.T0);
        TvPlayProgram Program(string id, string title, int from, int to) => new() { Id = id, Title = title, StartAt = start.AddMinutes(from), EndAt = start.AddMinutes(to) };
        var now = Program("p1", "The Lighthouse", -10, 20) with { Year = 2024, SeasonNumber = 2, EpisodeNumber = 6, Subtitle = "Storm", IsLive = true };
        var kit = new ChannelKit { Guide = () => { } };
        kit.OnTune = _ => Task.FromResult(new TvPlayTune { Status = "session_required", Program = now, ServerTime = start });
        kit.OnNow = _ => Task.FromResult(new TvPlayOnNow
        {
            ServerTime = start, Items = [new() { Channel = kit.Lineup[0], Now = new() { Program = now }, Upcoming = [new() { Program = Program("p2", "Evening News", 20, 50) }] }],
        });
        kit.On("a");
        string Text(string name) => kit.Hud.GetProperty(name).GetString()!;
        Assert.Equal(("5.1", "Harbour One", "HO", "2563EB"), (Text("number"), Text("name"), Text("monogram"), Text("tile")));
        Assert.Equal(("The Lighthouse (2024)", "LIVE", "S2:E6 · Storm", "20m left"), (Text("program"), Text("badge"), Text("episode"), Text("left")));
        Assert.Equal("08:50 – 09:20 UTC", Text("times"));
        Assert.Equal(("Up next", "09:20", "Evening News"), (Text("next_label"), Text("next_time"), Text("next_title")));
        Assert.True(kit.Hud.GetProperty("guide").GetBoolean());
        Assert.False(kit.Hud.GetProperty("channels").GetBoolean());
        Assert.True(kit.Hud.GetProperty("up").GetBoolean());
        kit.Play(60);
        Assert.Equal("19m left", Text("left"));

        // Nobody sees the clock of hidden controls; it is right as they come up.
        kit.Player.SetControlsShown(false);
        var said = kit.Screen.Messages.Count(message => message == "osc-live-set");
        kit.Play(120);
        Assert.Equal(said, kit.Screen.Messages.Count(message => message == "osc-live-set"));
        kit.Player.SetControlsShown(true);
        Assert.Equal("17m left", Text("left"));
    }

    [Fact]
    public void AChannelWithoutAGuideSaysSoOnceItIsTuned()
    {
        var kit = new ChannelKit();
        kit.Player.Start("b");
        Assert.Equal("", kit.Hud.GetProperty("unlisted").GetString());
        kit.Show();
        Assert.Equal("No listings", kit.Hud.GetProperty("unlisted").GetString());
        Assert.Equal("", kit.Hud.GetProperty("program").GetString());
        Assert.Equal("plain", kit.Hud.GetProperty("edge").GetString());
    }

    [Fact]
    public void WhatLaterPartsAddShowsBesideTheVolume()
    {
        var kit = new ChannelKit().On("a");
        Assert.Empty(Buttons(kit));
        string? pressed = null;
        kit.Player.ExtraPressed += id => pressed = id;
        kit.Player.SetExtraButtons([new("info", "info")]);
        Assert.Equal("info", Assert.Single(Buttons(kit)).GetProperty("id").GetString());
        kit.Player.PressExtra("info");
        Assert.Equal("info", pressed);
    }

    [Fact]
    public void WithoutANetworkItSaysSoAndGoesOnWhenThereIsOne()
    {
        var kit = new ChannelKit().On("a");
        kit.Player.SetOnline(false);
        Assert.Equal("You’re offline. The channel continues when you’re back.", kit.Stall.GetProperty("text").GetString());
        kit.Clock.Advance(30_000);
        Assert.Empty(kit.Beats);
        kit.Player.SetOnline(true);
        Assert.Equal("", kit.Stall.GetProperty("text").GetString());
        kit.Clock.Advance(15_000);
        Assert.NotEmpty(kit.Beats);
    }

    [Fact]
    public void ANewLineupIsReadOnceAndAGuideChangeAsksTheChannel()
    {
        var kit = new ChannelKit().On("a");
        var (tunes, lists) = (kit.Tunes.Count, kit.Lists.Count);
        // The one a connection begins with says what is known.
        kit.Player.GuideChanged("r1", onlyLineup: true);
        kit.Clock.Advance(5_000);
        Assert.Equal((tunes, lists), (kit.Tunes.Count, kit.Lists.Count));
        kit.Player.GuideChanged("r1");
        kit.Clock.Advance(5_000);
        Assert.Equal((tunes + 1, lists), (kit.Tunes.Count, kit.Lists.Count));
        kit.Player.GuideChanged("r2", onlyLineup: true);
        kit.Clock.Advance(5_000);
        Assert.Equal(tunes + 2, kit.Tunes.Count);
        Assert.True(kit.Lists.Count > lists);
        Assert.False(kit.Covered);
        Assert.Single(kit.Starts);
    }
}
