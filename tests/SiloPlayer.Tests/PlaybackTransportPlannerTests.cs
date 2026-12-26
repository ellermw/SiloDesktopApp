using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.DirectConnections;

namespace SiloPlayer.Tests;

public sealed class PlaybackTransportPlannerTests
{
    private static PlaybackStartResponse Copy(double origin, double? start, double? end, double? offset = null,
        string delivery = "server_remux_hls", string method = "remux", int protocol = 3) => new()
    {
        ProtocolVersion = protocol, PlayMethod = method, StreamUrl = "/stream/master.m3u8",
        TimelineOffsetSeconds = offset ?? origin, StreamOriginSeconds = origin, DurationSeconds = 4000,
        CanSeekAnywhere = false,
        ProtocolPlan = new()
        {
            Delivery = delivery,
            Timeline = new()
            {
                StreamOriginSeconds = origin, TimelineOffsetSeconds = offset ?? origin, CanSeekAnywhere = false,
                SeekWindowStartSeconds = start, SeekWindowEndSeconds = end,
            },
        },
    };

    [Theory]
    [InlineData(599.999, false)]
    [InlineData(600, true)]
    [InlineData(700, true)]
    [InlineData(3392, true)]
    [InlineData(3392.001, false)]
    [InlineData(double.NaN, false)]
    public void PlannedCopyChecksSourceBoundsBeforeConvertingToPlayerTime(double source, bool expected)
    {
        var plan = PlaybackTransportPlanner.Plan(Copy(600, 600, 3392));
        Assert.Equal(expected, plan.ContainsPlannedCopyPosition(source));
        Assert.False(plan.RequiresTranscodeStartPreparation);
        if (expected) Assert.Equal(source - 600, PlaybackTimeline.ToPlayerTime(source, 600));
    }

    [Fact]
    public void AShortPlaylistDoesNotExposeTheRemainingAudioTailOrChangeWhenTheNextPlanArrives()
    {
        var session = Copy(0, 0, 1790);
        var loaded = PlaybackTransportPlanner.Plan(session);
        session.ProtocolPlan!.Timeline.SeekWindowEndSeconds = 2400;
        Assert.True(loaded.ContainsPlannedCopyPosition(1789));
        Assert.False(loaded.ContainsPlannedCopyPosition(1800));
        Assert.True(PlaybackTransportPlanner.Plan(session).ContainsPlannedCopyPosition(1800));
    }

    [Theory]
    [InlineData(0d, 0d, null)]
    [InlineData(600d, 600d, null)]
    [InlineData(600d, null, 3392d)]
    [InlineData(600d, 600d, 600d)]
    [InlineData(600d, 600d, 599d)]
    [InlineData(600d, 600d, double.PositiveInfinity)]
    [InlineData(600d, 599d, 3392d)]
    [InlineData(0d, -1d, 3392d)]
    public void IncompleteOrInconsistentCopyPlansRequireReanchor(double origin, double? start, double? end)
    {
        var plan = PlaybackTransportPlanner.Plan(Copy(origin, start, end));
        Assert.False(plan.ContainsPlannedCopyPosition(700));
    }

    [Fact]
    public void OnlyProtocolThreeCopyHlsCanGrantAClosedSeekWindow()
    {
        foreach (var invalid in new[]
        {
            Copy(600, 600, 3392, offset: 0), Copy(600, 600, 3392, protocol: 2),
            Copy(600, 600, 3392, delivery: "server_remux_progressive"),
            Copy(600, 600, 3392, delivery: "server_transcode_hls", method: "transcode"),
        })
            Assert.False(PlaybackTransportPlanner.Plan(invalid).ContainsPlannedCopyPosition(700));
    }

    [Fact]
    public void SubtitleReplanKeepsOriginalStreamAcrossQueryTokenAndPlanRotation()
    {
        var playing = OriginalStream();
        var answered = OriginalStream();
        answered.PlanId = "new-plan";
        answered.PlanAttemptKey = "new-attempt";
        answered.Stream.Url = "/stream/session?st=new";
        answered.Stream.HeaderRefreshUrl = "/stream/session/headers?st=new";
        answered.Stream.ParallelRangeUrl = "/stream/session/range?st=new";
        answered.Subtitle.Mode = "sidecar";
        answered.SelectedTracks.Subtitle = new() { Id = "subtitle", Index = 2 };
        answered.Timeline.SourceStartSeconds = 23;
        answered.Timeline.PlayerStartSeconds = 23;

        Assert.True(PlaybackTransportPlanner.KeepsOriginalStream(playing, answered));
    }

    [Theory]
    [InlineData("session")]
    [InlineData("file")]
    [InlineData("delivery")]
    [InlineData("burn-in")]
    [InlineData("previous-burn-in")]
    [InlineData("authority")]
    [InlineData("path")]
    [InlineData("protocol")]
    [InlineData("container")]
    [InlineData("mime")]
    [InlineData("header")]
    [InlineData("header-refresh")]
    [InlineData("header-refresh-path")]
    [InlineData("range-path")]
    [InlineData("audio-id")]
    [InlineData("audio-index")]
    [InlineData("recipe")]
    [InlineData("origin")]
    [InlineData("offset")]
    [InlineData("seekability")]
    public void SubtitleReplanReloadsWhenOriginalStreamChanges(string change)
    {
        var playing = OriginalStream();
        var answered = OriginalStream();
        switch (change)
        {
            case "session": answered.SessionId = "other-session"; break;
            case "file": answered.EffectiveMediaFileId++; break;
            case "delivery": answered.Delivery = "server_remux_progressive"; break;
            case "burn-in": answered.Subtitle.Mode = "burn_in"; break;
            case "previous-burn-in": playing.Subtitle.Mode = "burn_in"; break;
            case "authority": answered.Stream.Url = "https://proxy.example/stream/session?st=old"; break;
            case "path": answered.Stream.Url = "/stream/direct/other?st=old"; break;
            case "protocol": answered.Stream.Protocol = "hls"; break;
            case "container": answered.Stream.Container = "mpegts"; break;
            case "mime": answered.Stream.MimeType = "video/mp2t"; break;
            case "header": answered.Stream.Headers["X-Media"] = "changed"; break;
            case "header-refresh": answered.Stream.HeaderRefresh = null; break;
            case "header-refresh-path": answered.Stream.HeaderRefreshUrl = "/other/headers"; break;
            case "range-path": answered.Stream.ParallelRangeUrl = "/other/range"; break;
            case "audio-id": answered.SelectedTracks.Audio!.Id = "other-audio"; break;
            case "audio-index": answered.SelectedTracks.Audio!.Index++; break;
            case "recipe": answered.EffectiveRecipe.AudioLayout = "5.1"; break;
            case "origin": answered.Timeline.StreamOriginSeconds = 1; break;
            case "offset": answered.Timeline.TimelineOffsetSeconds = 1; break;
            case "seekability": answered.Timeline.CanSeekAnywhere = false; break;
            default: throw new ArgumentOutOfRangeException(nameof(change));
        }

        Assert.False(PlaybackTransportPlanner.KeepsOriginalStream(playing, answered));
    }

    [Fact]
    public void DirectConnectionSubtitleReplanReloadsWhenTheMediaPathChanges()
    {
        DirectMediaSessionTransport Path(long generation) => new(null, null, new Uri("https://silo.example"), generation);
        PlaybackStartResponse On(DirectMediaSessionTransport? path) => new() { ProtocolPlan = OriginalStream(), DirectTransport = path };
        var path = Path(1);
        Assert.True(PlaybackTransportPlanner.KeepsOriginalStream(On(null), On(null)));
        Assert.True(PlaybackTransportPlanner.KeepsOriginalStream(On(path), On(path)));
        // The same stream over the regular path, over the direct path, or over a restarted helper's path.
        Assert.False(PlaybackTransportPlanner.KeepsOriginalStream(On(path), On(null)));
        Assert.False(PlaybackTransportPlanner.KeepsOriginalStream(On(null), On(path)));
        Assert.False(PlaybackTransportPlanner.KeepsOriginalStream(On(path), On(Path(2))));
        Assert.False(PlaybackTransportPlanner.KeepsMediaPath(On(path), On(null)));
    }

    private static PlaybackPlanV3 OriginalStream() => new()
    {
        SessionId = "session",
        EffectiveMediaFileId = 42,
        Delivery = "original_http",
        Stream = new()
        {
            Url = "/stream/session?st=old", Protocol = "http", Container = "mp4", MimeType = "video/mp4",
            HeaderRefresh = "session", HeaderRefreshUrl = "/stream/session/headers?st=old",
            ParallelRangeUrl = "/stream/session/range?st=old", Headers = { ["X-Media"] = "fixture" },
        },
        SelectedTracks = new() { Audio = new() { Id = "audio", Index = 0 } },
        EffectiveRecipe = new() { AudioCodec = "aac", AudioLayout = "stereo", VideoCodec = "h264" },
        Timeline = new() { CanSeekAnywhere = true },
    };

    [Theory]
    [InlineData("/stream/session-1?st=recipe", "progressive")]
    [InlineData("https://proxy.example/stream/direct/signed-token", "progressive")]
    public void Plan_ClassifiesIntegratedAndDistributedDirectAsProgressive(
        string streamUrl,
        string streamType)
    {
        var plan = PlaybackTransportPlanner.Plan("direct", streamUrl, streamType);

        Assert.Equal(PlaybackSemanticMethod.Direct, plan.SemanticMethod);
        Assert.Equal(PlaybackTransportKind.DirectProgressive, plan.TransportKind);
        Assert.False(plan.IsHls);
        Assert.False(plan.RequiresTranscodeStartPreparation);
    }

    [Fact]
    public void Plan_ClassifiesIntegratedRemuxAsProgressive()
    {
        var plan = PlaybackTransportPlanner.Plan(
            "remux",
            "/stream/session-1?st=recipe",
            "progressive");

        Assert.Equal(PlaybackSemanticMethod.Remux, plan.SemanticMethod);
        Assert.Equal(PlaybackTransportKind.RemuxProgressive, plan.TransportKind);
        Assert.False(plan.IsHls);
        Assert.False(plan.RequiresTranscodeStartPreparation);
    }

    [Fact]
    public void Plan_DistributedRemuxUrlOverridesStaleProgressiveMetadata()
    {
        var plan = PlaybackTransportPlanner.Plan(
            "remux",
            "https://proxy.example/stream/transcode/signed-token/master.m3u8",
            "progressive");

        Assert.Equal(PlaybackSemanticMethod.Remux, plan.SemanticMethod);
        Assert.Equal(PlaybackTransportKind.RemuxHls, plan.TransportKind);
        Assert.True(plan.IsHls);
        Assert.True(plan.RequiresTranscodeStartPreparation);
    }

    [Theory]
    [InlineData("/playback/transcode/session-1/master.m3u8?st=recipe")]
    [InlineData("https://proxy.example/stream/transcode/signed-token/master.m3u8")]
    public void Plan_ClassifiesIntegratedAndDistributedTranscodeAsHls(string streamUrl)
    {
        var plan = PlaybackTransportPlanner.Plan("transcode", streamUrl, "hls");

        Assert.Equal(PlaybackSemanticMethod.Transcode, plan.SemanticMethod);
        Assert.Equal(PlaybackTransportKind.TranscodeHls, plan.TransportKind);
        Assert.True(plan.IsHls);
        Assert.True(plan.RequiresTranscodeStartPreparation);
    }

    [Theory]
    [InlineData("https://example.test/video.M3U8?token=access-token")]
    [InlineData("https://proxy.example/stream/transcode/signed-token/not-a-playlist")]
    public void Plan_RejectsDirectSessionWithHlsTransport(string streamUrl)
    {
        var exception = Assert.Throws<PlaybackTransportContractException>(
            () => PlaybackTransportPlanner.Plan("direct", streamUrl, "progressive"));

        Assert.Contains("direct-play", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Plan_UsesReportedHlsWhenUrlDoesNotIdentifyTransport()
    {
        var plan = PlaybackTransportPlanner.Plan("remux", "/opaque/session-1", "HLS");

        Assert.Equal(PlaybackTransportKind.RemuxHls, plan.TransportKind);
        Assert.True(plan.RequiresTranscodeStartPreparation);
    }

    [Fact]
    public void Plan_AcceptsPlaybackStartResponse()
    {
        var response = new PlaybackStartResponse
        {
            PlayMethod = "remux",
            StreamUrl = "https://proxy.example/stream/transcode/token/master.m3u8",
            PlaybackInfo = new PlaybackInfo { StreamType = "progressive" },
        };

        var plan = PlaybackTransportPlanner.Plan(response);

        Assert.Equal(PlaybackTransportKind.RemuxHls, plan.TransportKind);
    }
}
