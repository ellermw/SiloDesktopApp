using System.Globalization;
using System.Text.Json;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services.Admin;
using L = SiloPlayer.Core.Services.Admin.AdminLiveActivityPresentation;

namespace SiloPlayer.Tests;

/// <summary>Upstream liveActivityText.ts, liveTvText.ts and LiveTvActivity.test.tsx: what a live session's card and details say.</summary>
public sealed class AdminLiveActivityPresentationTests
{
    private static readonly JsonSerializerOptions Wire = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    private static AdminLivePlayback Playback(string json) => JsonSerializer.Deserialize<AdminLivePlayback>(json, Wire)!;

    private static readonly AdminLivePlayback Converted = Playback("""
        {"method":"transcode","measured_at":"2026-12-26T11:00:00.000Z",
         "source":{"video_codec":"mpeg2video","video_profile":"main","width":1920,"height":1080,"frame_rate":29.97,"interlaced":true,"audio_codec":"ac3","audio_channels":6,"audio_sample_rate":48000,"bitrate_kbps":14200,"input":"ts"},
         "video":{"action":"transcode","codec":"h264","width":1280,"height":720,"deinterlaced":true,"scaled":true},
         "audio":{"action":"transcode","codec":"aac","channels":2},
         "reasons":[{"code":"video_codec_not_h264","value":"mpeg2video"},{"code":"interlaced"}],
         "health":{"output_bitrate_kbps":5830,"epochs":2,"redials":1,"replans":0,"segments":40,"speed":1.004},
         "replanned":{"from":"copy","reason":"copy_unsafe","at":"2026-12-26T11:05:00.000Z"}}
        """);

    private static AdminLiveEntry Entry(string method, AdminLivePlayback? playback, bool paused = false, string state = "ready", double watched = 60) => new(
        new AdminLiveViewer { SessionId = "s", State = state, Paused = paused, WatchedSeconds = watched, StartedAt = DateTimeOffset.Parse("2026-12-26T10:00:00Z") },
        playback, "4.1 News", "robin", method, DateTimeOffset.Parse("2026-12-26T11:00:00Z"));

    [Theory]
    [InlineData("copy", "direct", "Direct play", "Direct Play")]
    [InlineData("direct_stream", "direct_stream", "Direct stream (audio transcoded)", "Direct Streaming")]
    [InlineData("transcode", "transcode", "Transcode", "Transcode")]
    [InlineData("later", "unknown", "", "later")]
    [InlineData(null, "unknown", "", "")]
    public void AMethodHasTheLibrarysBucketAndItsOwnWords(string? method, string bucket, string description, string name)
    {
        Assert.Equal(bucket, L.Method(method));
        Assert.Equal(description, L.MethodDescription(method));
        Assert.Equal(name, L.MethodName(method));
    }

    [Theory]
    [InlineData("hevc_not_given", "not_declared", "Client didn’t report HEVC, or channel exceeds its limits", "", "The channel is HEVC, and this player didn’t say it can play HEVC")]
    [InlineData("hevc_not_given", "not_hdr", "HDR channel, client didn’t report HDR", "", "The channel is in HDR, and this player didn’t say it can show HDR on this screen")]
    [InlineData("hevc_not_given", "too_large", "Client didn’t report HEVC, or channel exceeds its limits", "", "The channel is HEVC, and its picture is larger than this player supports")]
    [InlineData("hevc_not_given", "too_fast", "Client didn’t report HEVC, or channel exceeds its limits", "", "The channel is HEVC, and its bitrate is above the limit set for this player")]
    [InlineData("hevc_not_given", "later", "Client didn’t report HEVC, or channel exceeds its limits", "", "Another reason (hevc_not_given)")]
    [InlineData("hdr", "hdr10", "HDR tone-mapped to SDR", "HDR10", "The video is HDR (HDR10), so its colors are converted to SDR")]
    [InlineData("hdr", "hlg", "HDR tone-mapped to SDR", "HLG", "The video is HDR (HLG), so its colors are converted to SDR")]
    [InlineData("reduced", null, "4K downscaled to 720p", "", "Converting 4K puts a heavy load on the server, so the picture is 720p at up to 30 frames a second")]
    [InlineData("too_slow", null, "Server couldn’t transcode fast enough", "", "Another reason (too_slow)")]
    [InlineData("video_codec_not_h264", "mpeg2video", "Non-H.264 video", "MPEG-2", "The video is MPEG-2, not H.264")]
    [InlineData("interlaced", null, "Interlaced", "", "The video is interlaced, so it is deinterlaced")]
    [InlineData("bit_depth", "10", "Not 8-bit", "10-bit", "The video is 10-bit, not 8-bit")]
    [InlineData("bit_depth", "unknown", "Unknown bit depth", "", "The stream doesn’t say the video’s bit depth")]
    [InlineData("chroma", "4:2:2", "Not 4:2:0", "4:2:2", "The video’s color format is 4:2:2, not 4:2:0")]
    [InlineData("chroma", "unknown", "Unknown color format", "", "The stream doesn’t say the video’s color format")]
    [InlineData("too_large", "3840x2160", "Above 1080p", "3840x2160", "The picture (3840x2160) is larger than 1080p")]
    [InlineData("copy_unsafe", "open_gop", "Stream copy failed", "Open GOP", "Passing this stream through failed in the last hour: its video has no clean start points, which some players can’t begin on")]
    [InlineData("copy_unsafe", "field_coding", "Stream copy failed", "Field-coded video", "Passing this stream through failed in the last hour: its video may be coded in fields")]
    [InlineData("copy_unsafe", "not_8bit_420", "Stream copy failed", "Not 8-bit 4:2:0", "Passing this stream through failed in the last hour: its video isn’t 8-bit 4:2:0")]
    [InlineData("copy_unsafe", "keyframes_too_far", "Stream copy failed", "Keyframes too far apart", "Passing this stream through failed in the last hour: its keyframes are too far apart for live segments")]
    [InlineData("copy_unsafe", "parameter_sets", "Stream copy failed", "Changing stream parameters", "Passing this stream through failed in the last hour: its video settings keep changing")]
    [InlineData("copy_unsafe", "later", "Stream copy failed", "", "Passing this stream through failed in the last hour")]
    [InlineData("audio_codec", "eac3", "Non-AAC or incompatible AAC audio", "E-AC-3", "The audio is E-AC-3, which not every player plays")]
    [InlineData("audio_profile", "he_v2", "Non-LC AAC profile", "AAC HE v2", "The audio is AAC HE v2, not AAC-LC")]
    [InlineData("audio_profile", "may_be_he", "Possible HE-AAC audio", "", "The audio may be HE-AAC (its sample rate is low), which not every player plays")]
    [InlineData("audio_profile", "unknown", "Unknown AAC profile", "", "The stream doesn’t say which kind of AAC its audio is")]
    [InlineData("audio_channels", "6", "More than 2 audio channels", "5.1", "The audio has 6 channels; players get stereo")]
    [InlineData("audio_channels", "unknown", "Unknown audio channel count", "", "The stream doesn’t say how many audio channels it has")]
    [InlineData("audio_gaps", null, "Audio converted for steady live playback", "", "The audio is converted so playback keeps going if live audio briefly drops out")]
    [InlineData("a_later_code", "x", "a_later_code", "x", "Another reason (a_later_code)")]
    public void EveryReasonHasALabelAValueAndASentence(string code, string? value, string label, string shown, string sentence)
    {
        var parts = L.Parts(new AdminLiveReason { Code = code, Value = value });
        Assert.Equal((label, shown, sentence), (parts.Label, parts.Value, parts.Sentence));
        Assert.Equal(shown.Length > 0 ? $"{label}: {shown}" : label, parts.Short);
    }

    [Fact]
    public void MalformedReasonsDoNotHideValidReasons()
    {
        var playback = Playback("""{"reasons":[null,{"code":null},{},{"code":"interlaced"},{"code":" "}]}""");
        Assert.Equal("interlaced", Assert.Single(playback.Reasons!).Code);
        Assert.Equal("Interlaced", Assert.Single(L.Reasons(playback)).Short);
        Assert.Empty(L.Parts(null).Short);
        Assert.Empty(L.Parts(new AdminLiveReason { Code = null! }).Short);
    }

    [Fact]
    public void AConvertedStreamIsSaidShortOnTheCardAndWholeInTheDetails()
    {
        Assert.Equal("1080i MPEG-2", L.SourceVideo(Converted));
        Assert.Equal("720p H.264", L.DeliveredVideo(Converted));
        Assert.Equal("AC-3 5.1", L.SourceAudio(Converted));
        Assert.Equal("AAC stereo", L.DeliveredAudio(Converted));
        Assert.Equal(AppStrings.JoinList("1920×1080i MPEG-2 Main", (29.97).ToString("0.##", AppStrings.FormatCulture) + " fps"), L.SourceVideo(Converted, whole: true));
        Assert.Equal("1280×720 H.264", L.DeliveredVideo(Converted, whole: true));
        Assert.Equal(AppStrings.JoinList("AC-3 5.1", 48000.ToString("N0", AppStrings.FormatCulture) + " Hz"), L.SourceAudio(Converted, whole: true));
        Assert.Equal(["deinterlaced", "scaled down"], L.VideoTags(Converted));
        Assert.Equal("Transport stream", L.Input(Converted));
        Assert.Equal("Was Direct Play", L.ReplannedFrom(Converted.Replanned!.From));
        Assert.Equal((1.0).ToString("0.00", AppStrings.FormatCulture) + "×", L.Speed(Converted.Health!.Speed));
        Assert.Equal(("1080i MPEG-2 → 720p H.264", true), L.Conversion(L.SourceVideo(Converted), L.DeliveredVideo(Converted)));
        Assert.Equal((Rate(5.8), Rate(14.2)), L.CardBitrate(Entry("transcode", Converted)));

        static string Rate(double mbps) => mbps.ToString("0.0", AppStrings.FormatCulture) + " Mbps";
    }

    // Official #7174.
    [Fact]
    public void AStreamPassedOnIsCountedAtTheRateItArrivesAndKeepsItsTags()
    {
        var direct = Playback("""
            {"method":"copy","source":{"video_codec":"hevc","width":3840,"height":2160,"interlaced":false,"audio_codec":"eac3","audio_channels":6,"bitrate_kbps":15400,"input":"ts","dynamic_range":"hlg","bit_depth":10},
             "video":{"action":"copy","codec":"hevc"},"audio":{"action":"copy"},"reasons":[],"health":{"epochs":0,"redials":0}}
            """);
        Assert.Equal(15400, L.DeliveredKbps(direct));
        Assert.Equal((15.4).ToString("0.0", AppStrings.FormatCulture) + " Mbps", L.CardBitrate(Entry("direct", direct)).Delivered);
        Assert.Equal(["HLG", "10-bit"], L.SourceTags(direct));
        Assert.Equal(("3840×2160 HEVC", "HLG|10-bit"), (L.DetailedVideo(direct).Source, string.Join("|", L.DetailedVideo(direct).Tags)));
        // Converted, the same tags tell of the source alone; and a rate that is not known is not the source's.
        var converted = direct with { Method = "transcode", Video = new() { Action = "transcode", Codec = "h264", Scaled = true } };
        Assert.Equal(AppStrings.JoinList("3840×2160 HEVC", "HLG", "10-bit"), L.DetailedVideo(converted).Source);
        Assert.Equal(["scaled down"], L.DetailedVideo(converted).Tags);
        Assert.Null(L.DeliveredKbps(converted));
        Assert.Null(L.DeliveredKbps(null));
        // An ordinary picture has none.
        Assert.Empty(L.SourceTags(direct with { Source = direct.Source! with { DynamicRange = null, BitDepth = 8 } }));
    }

    [Fact]
    public void AViewersOwnFactsAreSaidOnlyWhereTheServerTellsThem()
    {
        AdminLiveViewer viewer = new() { Delivery = "direct", StartupMs = 1400, StartBufferMs = 8000, StallCount = 2, StalledMs = 3500 };
        string N(double value) => value.ToString("0.0", AppStrings.FormatCulture);
        Assert.Equal(("Transport stream", $"{N(1.4)} s", $"2 times ({N(3.5)} s)"), (L.Container(viewer), L.Seconds(viewer.StartupMs.Value), L.Stalls(viewer)));
        Assert.Equal($"1 time ({N(0)} s)", L.Stalls(viewer with { StallCount = 1, StalledMs = null }));
        Assert.Equal(("HLS", ""), (L.Container(new()), L.Stalls(new())));
        Assert.Equal(("Time to start", "Buffer at start", "Playback stalls"), (L.StartupLabel, L.StartBufferLabel, L.StallsLabel));
    }

    [Fact]
    public void AnUntouchedStreamSaysItsSourceOnceAndOneBitrate()
    {
        var copy = Playback("""
            {"method":"copy","source":{"video_codec":"h264","height":1080,"interlaced":true,"audio_codec":"aac","audio_channels":3,"bitrate_kbps":8000,"input":"hls"},
             "video":{"action":"copy","codec":"h264"},"audio":{"action":"copy"},"reasons":[],"health":{"output_bitrate_kbps":8100,"epochs":1,"redials":0}}
            """);
        Assert.Equal("1080i H.264", L.DeliveredVideo(copy));
        Assert.Equal("AAC 3 ch", L.DeliveredAudio(copy));
        Assert.Equal(("1080i H.264", false), L.Conversion(L.SourceVideo(copy), L.DeliveredVideo(copy)));
        Assert.Equal((8.1).ToString("0.0", AppStrings.FormatCulture) + " Mbps", L.CardBitrate(Entry("direct", copy)).Delivered);
        Assert.Equal("", L.CardBitrate(Entry("direct", copy)).Source);
        Assert.Equal("HLS segments", L.Input(copy));
        // A stream without audio, and one the server says nothing of.
        Assert.Equal("", L.DeliveredAudio(Playback("""{"method":"transcode","audio":{"action":"none"}}""")));
        var bare = Playback("""{"method":"copy"}""");
        Assert.Equal(("", "", "", "", ""), (L.SourceVideo(bare, true), L.DeliveredVideo(bare, true), L.SourceAudio(bare, true), L.DeliveredAudio(bare, true), L.Input(bare)));
        Assert.Empty(L.VideoTags(bare));
        Assert.Empty(L.Reasons(null));
        Assert.Equal(("", ""), L.CardBitrate(Entry("unknown", null)));
    }

    [Fact]
    public void TheWatchedTimeRunsOnBetweenReadsUnlessTheyPaused()
    {
        var now = DateTimeOffset.Parse("2026-12-26T11:00:20Z");
        Assert.Equal(80, L.Watched(Entry("direct", null), now));
        Assert.Equal(60, L.Watched(Entry("direct", null, paused: true), now));
        Assert.Equal(60, L.Watched(Entry("direct", null, state: "reconnecting"), now));
        Assert.Equal(60, L.Watched(Entry("direct", null), now.AddMinutes(-5)));
        Assert.Equal("1:00:20", L.Elapsed(Entry("direct", null).Viewer, now));
        Assert.Equal("0:00", L.Elapsed(new AdminLiveViewer(), now));
    }

    [Fact]
    public void AViewerIsNamedByChannelAndPlayer()
    {
        Assert.Equal("Deleted channel", L.Channel(new AdminLiveViewer { ChannelNumber = "4" }));
        Assert.Equal("News", L.Channel(new AdminLiveViewer { ChannelName = "News" }));
        var viewer = new AdminLiveViewer { ClientName = "Silo for Android TV", ClientVersion = "1.3.0", DevicePlatform = "Android TV" };
        Assert.Equal("Silo for Android TV 1.3.0", L.Client(viewer));
        Assert.Equal("Silo for Android TV 1.3.0 Android TV", L.ClientAndPlatform(viewer));
        Assert.Equal("", L.ClientAndPlatform(new AdminLiveViewer()));
    }

    // Official liveTvViewers.ts filterLiveEntries: live streams have no library nodes and no Silo Direct.
    [Fact]
    public void TheListsFiltersAndSearchCoverLiveViewers()
    {
        AdminLiveEntry[] live =
        [
            Entry("direct", null) with { Viewer = new AdminLiveViewer { SessionId = "a", ProfileName = "Kids", ProgramTitle = "Evening Report", ClientName = "Silo", ClientVersion = "2.0", DevicePlatform = "tvOS" } },
            Entry("transcode", Converted) with { Channel = "9 Sport", UserName = "amy" },
        ];
        var state = new AdminActivityListState();
        string[] Shown() => state.ApplyLive(live).Select(entry => entry.Channel).ToArray();
        Assert.Equal(2, Shown().Length);
        foreach (var text in new[] { "ROBIN", "kids", "4.1 news", "evening", "silo 2.0 tvos" })
        {
            state.Search = text;
            Assert.Equal(["4.1 News"], Shown());
        }
        state.Search = "";
        state.ToggleMethod("transcode");
        Assert.Equal(["9 Sport"], Shown());
        state.ClearFilters();
        state.ToggleType(AdminActivityListState.LiveType);
        Assert.Equal(2, Shown().Length);
        Assert.Empty(state.Apply([AdminActivityPresentationTests.Session(x => x.SessionId = "library")]));
        state.ToggleType("movie");
        Assert.Empty(Shown());
        state.ClearFilters();
        state.ToggleNode("proxy:edge");
        Assert.Empty(Shown());
        state.ClearFilters();
        state.ToggleSiloDirect();
        Assert.Empty(Shown());

        var counts = AdminActivityListState.MethodCounts([AdminActivityPresentationTests.Session(x => { x.PlayMethod = "direct"; x.VideoDecision = "direct"; x.AudioDecision = "direct"; })], live);
        Assert.Equal([("direct", 2), ("transcode", 1)], counts.Select(count => (count.Meta.Key, count.Count)));
    }
}
