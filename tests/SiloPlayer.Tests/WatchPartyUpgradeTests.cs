using System.Net;
using System.Text;
using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Home;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

public sealed class WatchPartyUpgradeTests
{
    [Fact]
    public void CountdownWaitsForReleaseAndReportsActualAdvanceOnTheSameSession()
    {
        var player = new Player { Position = 12 };
        var messages = new List<WatchPartyMessage>();
        var controller = new WatchPartySyncController(player, messages.Add);
        var room = Room(transition: true);
        controller.SetSnapshot(room);
        controller.SetConnected(true, 0);
        controller.SetSession("prepared", prepared: true);
        Assert.Equal("attach_session", Assert.Single(messages).Type);

        controller.QueueCommand(Command("seek", "wait", "waiting"), 0);
        controller.Tick(0);
        controller.Tick(500);
        Assert.Contains(messages, message => message.Type == "ready" && message.CommandId == "wait" && message.IsPaused);
        Assert.False(controller.RequestTransport("skip_intro", 35, true));

        // Reconnect provisionally presents a lobby with the same revision.
        var closed = new List<string>();
        controller.ClosePlaybackRequested += closed.Add;
        controller.SetSnapshot(new() { RoomId = room.RoomId, Phase = "lobby", SelectionRevision = 4, PreparationPending = true });
        controller.QueueCommand(Command("play", "release", "playing"), 1500);
        controller.Tick(1500);
        Assert.True(player.Paused);
        Assert.Empty(closed);
        controller.SetSnapshot(Room(transition: false));
        controller.Tick(1500);
        Assert.False(player.Paused);
        Assert.DoesNotContain(messages, message => message.Type == "party_started");
        player.Position = 12.3;
        controller.Tick(1750);
        controller.Tick(2000);
        Assert.Equal("prepared", Assert.Single(messages.Where(message => message.Type == "party_started")).SessionId);
        Assert.Single(messages.Where(message => message.Type == "attach_session"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReconnectWhileANewerEpisodeIsPreparingKeepsCurrentPlayback(bool alreadyPreparing)
    {
        var controller = new WatchPartySyncController(new Player(), _ => { });
        var closed = new List<string>();
        controller.ClosePlaybackRequested += closed.Add;
        controller.SetSnapshot(Room(alreadyPreparing), partyUpgrades: true);
        controller.SetConnected(true, 0);
        controller.SetSession("prepared", alreadyPreparing);
        controller.SetConnected(false, 50);
        controller.SetSnapshot(new() { RoomId = "room", Phase = "lobby", SelectionRevision = 5, PreparationPending = true }, partyUpgrades: true);
        Assert.Empty(closed);
        controller.SetSnapshot(new() { RoomId = "room", Phase = "lobby", SelectionRevision = 5 }, partyUpgrades: true);
        Assert.Equal("prepared", Assert.Single(closed));
    }

    [Theory]
    [InlineData(120, 14.9, false)]
    [InlineData(120, 15, true)]
    [InlineData(14, 14, true)]
    [InlineData(0, 14.9, false)]
    public void PreparationNeedsContiguousBufferUntilTheLastTwoSeconds(double duration, double cachedUntil, bool readyEarly)
    {
        var player = new Player { Position = 12, Duration = duration, CachedUntil = cachedUntil };
        var messages = new List<WatchPartyMessage>();
        var controller = new WatchPartySyncController(player, messages.Add);
        var room = Room(true);
        var now = DateTimeOffset.UnixEpoch;
        room.UpNext = room.UpNext! with { StartsAt = now.AddSeconds(8) };
        controller.SetSnapshot(room);
        controller.SetConnected(true, 0);
        controller.SetSession("prepared", true);
        controller.QueueCommand(Command("seek", "wait", "waiting"), 0);
        controller.Tick(0, now);
        controller.Tick(500, now.AddMilliseconds(500));
        Assert.Equal(readyEarly, messages.Any(message => message.Type == "ready"));
        Assert.DoesNotContain(messages, message => message.Type == "state_report");
        controller.Tick(6000, now.AddSeconds(6));
        Assert.Contains(messages, message => message.Type == "ready" && message.IsPaused);
    }

    [Fact]
    public void RealCancellationClosesThePreparedSessionAndRejectsItsLateCommand()
    {
        var player = new Player();
        var messages = new List<WatchPartyMessage>();
        var controller = new WatchPartySyncController(player, messages.Add);
        controller.SetSnapshot(Room(transition: true));
        controller.SetConnected(true, 0);
        controller.SetSession("prepared", prepared: true);
        controller.QueueCommand(Command("play", "old", "playing"), 1000);
        var closed = new List<string>();
        controller.ClosePlaybackRequested += closed.Add;
        controller.SetSnapshot(new() { RoomId = "room", Phase = "lobby", SelectionRevision = 5 });
        controller.Tick(1200);
        Assert.Equal("prepared", Assert.Single(closed));
        Assert.True(player.Paused);
        Assert.DoesNotContain(messages, message => message.Type == "party_started");
    }

    [Theory]
    [InlineData(null, false, false)]
    [InlineData(null, true, true)]
    [InlineData(false, true, false)]
    [InlineData(true, false, true)]
    public void SeekPermissionIsIndependentAndAllowedManualSkipsCarryIntent(bool? seek, bool host, bool allowed)
    {
        var messages = new List<WatchPartyMessage>();
        var controller = new WatchPartySyncController(new Player(), messages.Add);
        var room = Room(transition: false);
        room.SelfCanManageRoom = host;
        room.SelfCanSeek = seek;
        room.SelfCanControlTransport = false;
        controller.SetSnapshot(room);
        controller.SetConnected(true, 0);
        controller.SetSession("prepared");
        Assert.False(controller.RequestTransport("play", 0, false));
        Assert.Equal(allowed, controller.RequestTransport("skip_recap", 30, true));
        Assert.Equal(allowed, messages.Any(message => message is { Type: "transport_request", Action: "seek", Intent: "skip_recap", PositionSeconds: 30 }));
    }

    [Fact]
    public void ExplicitEmptySharedHistoryAndPrivateResumePositionsAreRespected()
    {
        var matching = new MediaItem { ContentId = "same", Type = "episode", PositionSeconds = 100 };
        var different = new MediaItem { ContentId = "ahead", Type = "episode", PositionSeconds = 110 };
        var hidden = new MediaItem { ContentId = "hidden", Type = "movie" };
        var nonVideo = new MediaItem { ContentId = "book", Type = "audiobook" };
        var picker = new WatchTogetherPickerResponse { ContinueTogether = [new() { Item = matching }], SharedHistory = [] };
        Assert.Empty(picker.SharedPicks);
        picker.SharedHistory = [new() { Item = matching, ResumePositionSeconds = 100 }, new() { Item = different, ResumePositionSeconds = 100 }];
        picker.HiddenPersonal = [hidden.ContentId];
        Assert.Same(different, Assert.Single(WatchPartyPickerPolicy.PersonalPicks([matching, hidden, nonVideo, different, different], picker)));
        picker.SharedHistory = null;
        Assert.Same(matching, Assert.Single(picker.SharedPicks).Item);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreparationIsOptionalAndPinsTheExactRoomTransition(bool prepare)
    {
        using var wire = new StartWire();
        using var http = new HttpClient(wire);
        var client = new SiloApiClient(http);
        client.SetBaseUrl("https://fixture.invalid");
        client.SetProfile("profile");
        var api = new PlaybackApi(client);
        await api.StartPlaybackV3Async(new PlaybackStartRequestV3
        {
            FileId = 42, ProfileId = "profile", PlaybackAttemptId = "attempt", ProtocolVersion = 3,
            AllowAlternateVersions = true,
            WatchPartyPreparation = prepare ? new("room", "transition") : null,
        });
        Assert.Equal("42", wire.Body.GetProperty("file_id").GetString());
        Assert.Equal(prepare, wire.Body.TryGetProperty("watch_party_preparation", out var preparation));
        if (prepare)
        {
            Assert.Equal("room", preparation.GetProperty("room_id").GetString());
            Assert.Equal("transition", preparation.GetProperty("transition_id").GetString());
            Assert.False(wire.Body.GetProperty("allow_alternate_versions").GetBoolean());
        }
        else Assert.False(wire.Body.TryGetProperty("allow_alternate_versions", out _));
    }

    private static WatchTogetherRoomSnapshot Room(bool transition) => new()
    {
        RoomId = "room", Phase = "playing", SelectionRevision = 4,
        PlaybackState = transition ? "waiting" : "playing", AnchorPositionSeconds = 12,
        UpNext = transition ? new("next", DateTimeOffset.UnixEpoch.AddSeconds(2), 0, 2) : null,
    };

    private static WatchTogetherTransportCommand Command(string action, string id, string state) => new()
    {
        CommandId = id, Action = action, SelectionRevision = 4, SessionId = "prepared", PositionSeconds = 12, PlaybackState = state,
    };

    private sealed class Player : IWatchPartyPlayback
    {
        public double Position { get; set; }
        public double Duration { get; set; } = 120;
        public double CachedUntil { get; set; } = 120;
        public bool Paused { get; set; } = true;
        public bool Buffering => false;
        public bool Busy => false;
        public bool Loaded => true;
        public double Rate { get; set; } = 1;
        public string Quality => "original";
        public bool CanSeekLocally(double target) => true;
        public bool IsTargetBuffered(double target) => target <= CachedUntil;
        public void Seek(double target) => Position = target;
        public void SetPaused(bool paused) => Paused = paused;
    }

    private sealed class StartWire : HttpMessageHandler
    {
        public JsonElement Body { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/capabilities"))
                return Reply("""{"allowed":true,"state":"available","installation_id":"fixture","protocol_versions":[3],"features":[]}""");
            Assert.Equal("/api/v2/playback/start", request.RequestUri.AbsolutePath);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            Body = body.RootElement.Clone();
            return Reply("""{"outcome":"adaptation_unavailable"}""");
        }

        private static HttpResponseMessage Reply(string json) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
    }
}
