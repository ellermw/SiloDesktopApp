using System.Text.Json;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.LiveTv;
using SiloPlayer.Core.Services.LiveTv;
using SiloPlayer.Services.LiveTv;
using SiloPlayer.Services.PlaybackMenus;

namespace SiloPlayer.Tests.LiveTv;

/// <summary>A live channel's playback information: the WebUI's sections, rows and words (<c>liveInfoSections.ts</c>).</summary>
public sealed class LiveInfoSectionsTests
{
    private const string Transcoded = """
        {"method":"transcode",
         "source":{"input":"ts","video_codec":"mpeg2video","video_profile":"main","video_level":40,"width":1920,"height":1080,
                   "frame_rate":29.97,"interlaced":true,"bit_depth":8,"chroma":"4:2:0","audio_codec":"ac3","audio_channels":6,
                   "audio_sample_rate":48000,"bitrate_kbps":12500},
         "video":{"action":"transcode","codec":"h264","width":1280,"height":720,"deinterlaced":true,"scaled":true},
         "audio":{"action":"transcode","codec":"aac","channels":2},
         "reasons":[{"code":"video_codec_not_h264","value":"mpeg2video"},{"code":"interlaced"},{"code":"audio_codec","value":"ac3"}],
         "health":{"restarts":1,"reconnects":2,"speed":1.004,"encoder_fps":59.94,"output_bitrate_kbps":4210},
         "replanned":{"from":"copy","reason":"copy_unsafe","at":"2026-01-02T09:00:00.000Z"},
         "measured_at":"2026-01-02T09:00:00.000Z"}
        """;

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    private static string[] Lines(LiveInfoSection section) => [.. section.Rows.Select(row => row.Label + "|" + row.Value)];

    [Fact]
    public void WhatTheServerSaysFillsTheFiveSectionsInTheWebsOrder()
    {
        var sections = LiveInfoSections.Build("s-1", Json(Transcoded), new(1440, 900, 1280, 720, 3, 5.25, 7.5), new(2, 2400));

        Assert.Equal(["PLAYBACK STREAM INFO", "CHANNEL STREAM", "CHANNEL HEALTH", "PLAYER", "FOR SUPPORT"], sections.Select(section => section.Header));
        Assert.Equal(
        [
            "Play method|Transcode", "Video codec|H.264 (transcoded)", "Video resolution|1280×720, deinterlaced, scaled down",
            "Audio codec|AAC (transcoded)", "Audio channels|stereo", "Bitrate|4,210 kbps",
            "Why|The video is MPEG-2, not H.264", "|The video is interlaced, so it is deinterlaced", "|The audio is AC-3, which not every player plays",
            "Changed while playing|Was Direct Play",
        ], Lines(sections[0]));
        Assert.Equal(
        [
            "Arrives as|Transport stream", "Video codec|MPEG-2 Main 4.0", "Video resolution|1920×1080", "Frame rate|29.97 fps", "Scan|Interlaced",
            "Pixel format|8-bit 4:2:0", "Audio codec|AC-3", "Audio channels|5.1", "Audio sample rate|48,000 Hz", "Bitrate|12,500 kbps",
        ], Lines(sections[1]));
        Assert.Equal(["Stream restarts|1", "Source reconnects|2", "Packager speed|1.00×", "Encoder speed|59.9 fps"], Lines(sections[2]));
        Assert.Equal(
        [
            "Player dimensions|1440×900", "Video resolution|1280×720", "Buffer ahead|5.3 s", "Behind live|7.5 s",
            "Playback stalls|2 times (2 s)", "Dropped frames|3",
        ], Lines(sections[3]));
        Assert.Equal(["Session|s-1"], Lines(sections[4]));
        var ids = sections.SelectMany(section => section.Rows).Select(row => row.Id).ToList();
        Assert.Equal(ids.Count, ids.Distinct().Count());
    }

    [Fact]
    public void ACopyHasNoEncoderAndSaysThatNothingIsChanged()
    {
        var sections = LiveInfoSections.Build("s-1", Json("""
            {"method":"copy","source":{"input":"hls","video_codec":"h264","interlaced":false},
             "video":{"action":"copy","codec":"h264","deinterlaced":false,"scaled":false},"audio":{"action":"none"},
             "reasons":[],"health":{"restarts":0,"reconnects":0}}
            """), new(), default);

        Assert.Equal(
        [
            "Play method|Direct Play", "Video codec|H.264 (copy)", "Video resolution|—", "Audio codec|—", "Audio channels|—", "Bitrate|—",
            "Why|Nothing to change: the stream plays as it comes",
        ], Lines(sections[0]));
        Assert.Equal(
        [
            "Arrives as|HLS segments", "Video codec|H.264", "Video resolution|—", "Frame rate|—", "Scan|Progressive", "Pixel format|—",
            "Audio codec|—", "Audio channels|—", "Audio sample rate|—", "Bitrate|—",
        ], Lines(sections[1]));
        Assert.Equal(["Stream restarts|0", "Source reconnects|0", "Packager speed|—"], Lines(sections[2]));
        Assert.All(sections[3].Rows.Where(row => row.Id != "live.player.stalls"), row => Assert.Equal("—", row.Value));
        Assert.Equal("0", sections[3].Rows.Single(row => row.Id == "live.player.stalls").Value);
    }

    [Fact]
    public void WithoutThePlaybackMemberTheStreamIsNotKnownYet()
    {
        foreach (var playback in new JsonElement?[] { null, Json("null") })
        {
            var sections = LiveInfoSections.Build("s-9", playback, new(), new(1, 400));
            Assert.Equal(["PLAYBACK STREAM INFO", "PLAYER", "FOR SUPPORT"], sections.Select(section => section.Header));
            Assert.Equal(["Play method|Not known yet"], Lines(sections[0]));
            Assert.Equal("1 time (0 s)", sections[1].Rows.Single(row => row.Id == "live.player.stalls").Value);
            Assert.Equal("s-9", sections[2].Rows[0].Value);
        }
    }

    [Fact]
    public void AnAnswerWithPartsMissingOrOfAnotherKindStillReads()
    {
        var sections = LiveInfoSections.Build("s", Json("""{"method":"something_new","reasons":[{"code":"brand_new"},{}],"video":7}"""), new(), default);
        Assert.Equal("something_new", sections[0].Rows[0].Value);
        Assert.Equal("Another reason (brand_new)", sections[0].Rows.Single(row => row.Id == "live.stream.why.0").Value);
        Assert.DoesNotContain(sections[0].Rows, row => row.Id == "live.stream.why.1");
        Assert.Contains("Video codec|—", Lines(sections[0]));
        Assert.Contains("Audio codec|—", Lines(sections[0]));
        Assert.Contains("Scan|—", Lines(sections[1]));
    }

    [Theory]
    [InlineData("""{"method":"transcode"}""")]
    [InlineData("""{"method":"direct_stream","video":{"action":"copy"},"audio":{"action":"transcode","codec":" "},"reasons":[]}""")]
    [InlineData("""{"video":{"action":"other","codec":"h264"},"audio":{"codec":"aac"},"source":{"interlaced":"false"},"reasons":[{}]}""")]
    public void MissingFactsDoNotImplyConversionProgressiveScanOrUnchangedDelivery(string json)
    {
        var sections = LiveInfoSections.Build("s", Json(json), new(), default);
        Assert.Contains("Video codec|—", Lines(sections[0]));
        Assert.Contains("Audio codec|—", Lines(sections[0]));
        Assert.Contains("Why|—", Lines(sections[0]));
        Assert.Contains("Scan|—", Lines(sections[1]));
    }

    [Fact]
    public void LargeMetadataStaysInsideTheSpokenSnapshotAndOnlyTheFirstReasonsAreInspected()
    {
        var longText = new string('界', 4096);
        var facts = JsonSerializer.SerializeToElement(new
        {
            method = longText,
            source = new { video_codec = longText, video_profile = longText },
            reasons = Enumerable.Repeat(new { code = longText }, 65).Concat(Enumerable.Repeat(new { code = "interlaced" }, 5000)),
        });
        var sections = LiveInfoSections.Build(longText, facts, new(), default);
        var rows = PlaybackStatsSnapshot.Parse(JsonSerializer.Serialize(sections));
        Assert.NotNull(rows);
        Assert.All(rows, row => Assert.True(row.Value.Length <= 256));
        var reasons = rows.Where(row => row.Id.StartsWith("live.stream.why.", StringComparison.Ordinal)).ToList();
        Assert.InRange(reasons.Count, 1, 64);
        Assert.All(reasons, row => Assert.StartsWith("Another reason (界", row.Value));

        var invalid = JsonSerializer.SerializeToElement(new { reasons = Enumerable.Repeat(new { code = "" }, 64).Append(new { code = "interlaced" }) });
        Assert.Contains("Why|—", Lines(LiveInfoSections.Build("s", invalid, new(), default)[0]));
    }

    [Fact]
    public void RefreshesSkipOversizedTokensBeforeDecodingThem()
    {
        var large = new string('z', 2_000_000);
        var facts = JsonSerializer.SerializeToElement(new
        {
            method = large, source = new { video_codec = large, audio_codec = "aac" },
            reasons = new[] { new { code = large }, new { code = "interlaced" } },
        });
        var sections = LiveInfoSections.Build("s", facts, new(), default);
        Assert.Contains("Play method|—", Lines(sections[0]));
        Assert.Contains("Video codec|—", Lines(sections[1]));
        Assert.Contains("Audio codec|AAC", Lines(sections[1]));
        Assert.Contains("Why|The video is interlaced, so it is deinterlaced", Lines(sections[0]));
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 3; i++) LiveInfoSections.Build("s", facts, new(DroppedFrames: i), default);
        Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < large.Length);
    }

    [Fact]
    public void TheCountersThatMoveEverySecondAreSpokenNowAndThenOnly()
    {
        var rows = LiveInfoSections.Build("s", Json(Transcoded), new(1440, 900, 1280, 720, 3, 5, 7), default).SelectMany(section => section.Rows);
        Assert.Equal(
            ["live.stream.bitrate", "live.health.speed", "live.health.encoder", "live.player.bufferAhead", "live.player.behindLive", "live.player.stalls", "live.player.dropped"],
            rows.Where(row => PlaybackStatsSnapshot.IsLiveCounter(row.Id)).Select(row => row.Id));
    }

    [Fact]
    public void ALongStallIsSpokenAtIntervalsAndCatchesUpAfterRecovery()
    {
        const string id = "live.player.stalls";
        var spoken = new Dictionary<string, string> { [id] = "0" };
        var announcements = new List<string>();
        for (var second = 1; second <= 60; second++)
        {
            var sections = LiveInfoSections.Build("s", null, new(), new(1, Math.Min(34, second) * 1000));
            var row = sections[1].Rows.Single(r => r.Id == id);
            var changes = PlaybackStatsSnapshot.ChangedRows([new(id, sections[1].Header, row.Label, row.Value)], spoken, second % 15 == 0);
            announcements.AddRange(changes.Select(change => change.Value));
        }
        Assert.Equal(["1 time (15 s)", "1 time (30 s)", "1 time (34 s)"], announcements);
    }

    [Fact]
    public void TheLastStallUpdateIsSpokenWithoutAnotherSnapshotUnlessThePanelCloses()
    {
        var clock = new FakeLiveClock();
        var spoken = new List<string>();
        static IReadOnlyList<PlaybackStatsRow> Rows(int seconds) => PlaybackStatsSnapshot.Parse(JsonSerializer.Serialize(
            LiveInfoSections.Build("s", null, new(), seconds == 0 ? default : new TvPlayStalls(1, seconds * 1000))))!;
        using var panel = new PlaybackStatsAnnouncements(clock, Rows(0), changes => spoken.Add(Assert.Single(changes).Value));
        for (var second = 1; second <= 3; second++)
        {
            clock.Advance(1000);
            panel.Update(Rows(second));
        }
        // Playback recovered: the OSC sends no further snapshot.
        clock.Advance(11_999);
        Assert.Empty(spoken);
        clock.Advance(1);
        Assert.Equal(["1 time (3 s)"], spoken);
        panel.Update(Rows(4));
        panel.Dispose();
        clock.Advance(30_000);
        Assert.Single(spoken);
    }

    [Fact]
    public void EquivalentLocaleRefreshKeepsScheduledPlaybackInfoAnnouncementsWorking()
    {
        var locales = new LocaleService();
        var original = locales.Create(AppLocaleResolution.Resolve(null, ["de"], "de-DE"));
        Assert.True(locales.Apply(original));
        // The scheduled program's OSC keeps the stamp it received before the refresh.
        var published = original.PresentationGeneration;
        string Snapshot(string dropped) => JsonSerializer.Serialize(new[] { new
        {
            locale_generation = published, header = "VIDEO",
            rows = new[] { new { id = "video.droppedFrames", label = original.Get("web.player.info.droppedFrames"), value = dropped } },
        } });

        var refreshed = locales.Create(AppLocaleResolution.Resolve("de", ["de"], "de-DE"));
        Assert.False(locales.Apply(refreshed));
        Assert.Same(refreshed, locales.Current);
        Assert.True(refreshed.Generation > original.Generation);
        Assert.Equal(published, refreshed.PresentationGeneration);
        using var applied = AppStrings.UseForCurrentFlow(locales.Current);
        var opening = PlaybackStatsSnapshot.Parse(Snapshot("0"));
        Assert.NotNull(opening);
        var clock = new FakeLiveClock();
        var spoken = new List<string>();
        using var panel = new PlaybackStatsAnnouncements(clock, opening, changes => spoken.Add(Assert.Single(changes).Value));
        var update = PlaybackStatsSnapshot.Parse(Snapshot("1"));
        Assert.NotNull(update);
        panel.Update(update);
        clock.Advance(15_000);
        Assert.Equal("1", Assert.Single(spoken));

        Assert.True(locales.Apply(locales.Create(AppLocaleResolution.Resolve("en", ["de"], "de-DE"))));
        using var translated = AppStrings.UseForCurrentFlow(locales.Current);
        Assert.Null(PlaybackStatsSnapshot.Parse(Snapshot("2")));
    }

    [Fact]
    public void BrowsingCancelsTheDeadlineUntilThePanelDisplaysItsCurrentCounters()
    {
        var kit = new ChannelKit().On("a");
        kit.Player.SetInfoShown(true);
        static PlaybackStatsRow[] Rows(string dropped, string buffer) =>
        [
            new("live.player.dropped", "PLAYER", "Dropped frames", dropped),
            new("live.player.bufferAhead", "PLAYER", "Buffer ahead", buffer),
        ];
        var spoken = new List<string>();
        using var panel = new PlaybackStatsAnnouncements(kit.Clock, Rows("0", "4 s"),
            changes => spoken.AddRange(changes.Select(row => row.Value)));
        kit.Player.BrowsingStarted += panel.Suspend;
        kit.Play(1);
        panel.Update(Rows("1", "3 s"));
        kit.Player.SetBrowsing(true);
        kit.Play(15);
        Assert.Empty(spoken);

        kit.Player.SetBrowsing(false);
        Assert.Empty(spoken);
        // The dropped count is still due, but the buffer returned to its last spoken value.
        panel.Update(Rows("1", "4 s"));
        Assert.Equal(["1"], spoken);
    }

    [Fact]
    public void TheRowsAreSaidInTheFormTheHostReadsThemBack()
    {
        var json = JsonSerializer.Serialize(LiveInfoSections.Build("s", Json(Transcoded), new(), default));
        var rows = PlaybackStatsSnapshot.Parse(json)!;
        Assert.Contains(rows, row => row is { Id: "live.stream.why.1", Label: "", Section: "PLAYBACK STREAM INFO" });
    }
}

/// <summary>The words for what the server does with a channel (<c>livePlaybackText.ts</c>).</summary>
public sealed class LivePlaybackTextTests
{
    [Theory]
    [InlineData("hevc_not_given", "not_declared", "The channel is HEVC, and this player didn’t say it can play HEVC")]
    [InlineData("hevc_not_given", "not_hdr", "The channel is in HDR, and this player didn’t say it can show HDR on this screen")]
    [InlineData("hevc_not_given", "too_large", "The channel is HEVC, and its picture is larger than this player supports")]
    [InlineData("hevc_not_given", "too_fast", "The channel is HEVC, and its bitrate is above the limit set for this player")]
    [InlineData("hevc_not_given", "new_one", "Another reason (hevc_not_given)")]
    [InlineData("hdr", "hdr10", "The video is HDR (HDR10), so its colors are converted to SDR")]
    [InlineData("hdr", "hlg", "The video is HDR (HLG), so its colors are converted to SDR")]
    [InlineData("reduced", null, "Converting 4K puts a heavy load on the server, so the picture is 720p at up to 30 frames a second")]
    [InlineData("video_codec_not_h264", "hevc", "The video is HEVC, not H.264")]
    [InlineData("interlaced", null, "The video is interlaced, so it is deinterlaced")]
    [InlineData("bit_depth", "10", "The video is 10-bit, not 8-bit")]
    [InlineData("bit_depth", "unknown", "The stream doesn’t say the video’s bit depth")]
    [InlineData("chroma", "4:2:2", "The video’s color format is 4:2:2, not 4:2:0")]
    [InlineData("chroma", "unknown", "The stream doesn’t say the video’s color format")]
    [InlineData("too_large", "3840x2160", "The picture (3840x2160) is larger than 1080p")]
    [InlineData("copy_unsafe", "open_gop", "Passing this stream through failed in the last hour: its video has no clean start points, which some players can’t begin on")]
    [InlineData("copy_unsafe", "field_coding", "Passing this stream through failed in the last hour: its video may be coded in fields")]
    [InlineData("copy_unsafe", "not_8bit_420", "Passing this stream through failed in the last hour: its video isn’t 8-bit 4:2:0")]
    [InlineData("copy_unsafe", "keyframes_too_far", "Passing this stream through failed in the last hour: its keyframes are too far apart for live segments")]
    [InlineData("copy_unsafe", "parameter_sets", "Passing this stream through failed in the last hour: its video settings keep changing")]
    [InlineData("copy_unsafe", null, "Passing this stream through failed in the last hour")]
    [InlineData("audio_codec", "eac3", "The audio is E-AC-3, which not every player plays")]
    [InlineData("audio_profile", "he_v2", "The audio is AAC HE v2, not AAC-LC")]
    [InlineData("audio_profile", "may_be_he", "The audio may be HE-AAC (its sample rate is low), which not every player plays")]
    [InlineData("audio_profile", "unknown", "The stream doesn’t say which kind of AAC its audio is")]
    [InlineData("audio_gaps", null, "The audio is converted so playback keeps going if live audio briefly drops out")]
    [InlineData("audio_channels", "6", "The audio has 6 channels; players get stereo")]
    [InlineData("audio_channels", "unknown", "The stream doesn’t say how many audio channels it has")]
    [InlineData("too_slow", null, "Another reason (too_slow)")]
    public void EachReasonIsASentenceAsTheWebSaysIt(string code, string? value, string text)
        => Assert.Equal(text, LivePlaybackText.Reason(code, value));

    [Fact]
    public void MethodsAndCodecsAreWrittenAsPeopleWriteThem()
    {
        Assert.Equal(["Direct Play", "Direct Streaming", "Transcode", "other", ""],
            new[] { "copy", "direct_stream", "transcode", "other", null }.Select(LivePlaybackText.Method));
        Assert.Equal(["H.264", "MPEG-2", "AAC (LATM)", "AC-3", "E-AC-3", "VC1", ""],
            new[] { "h264", "mpeg2video", "aac_latm", "ac3", "eac3", "vc1", "" }.Select(LivePlaybackText.Codec));
    }
}

/// <summary>The player of channels while the playback information is open.</summary>
public sealed class LiveInfoPlaybackTests
{
    private static JsonElement[] Sections(ChannelKit kit) => [.. kit.Screen.Said["osc-live-info"].GetProperty("sections").EnumerateArray()];

    private static string Value(ChannelKit kit, string id) => Sections(kit).SelectMany(section => section.GetProperty("rows").EnumerateArray())
        .Single(row => row.GetProperty("id").GetString() == id).GetProperty("value").GetString()!;

    private static int Said(ChannelKit kit) => kit.Screen.Messages.Count(message => message == "osc-live-info");

    [Fact]
    public void TheControlsAreToldOfASessionThatPlaysAndOfNothingElse()
    {
        var kit = new ChannelKit();
        var answer = new TaskCompletionSource<TvPlaySession>();
        kit.OnStart = (_, _) => answer.Task;
        kit.Player.Start("a");
        kit.Clock.Flush();
        Assert.Equal("", kit.Hud.GetProperty("info").GetString());
        answer.SetResult(kit.Session("s1", "a"));
        kit.Clock.Flush();
        var first = kit.Hud.GetProperty("info").GetString();
        Assert.StartsWith("s1", first);
        kit.Show();
        Assert.Equal(first, kit.Hud.GetProperty("info").GetString());

        kit.OnStart = (_, _) => new TaskCompletionSource<TvPlaySession>().Task;
        kit.Player.Step(ChannelStep.Up);
        kit.Clock.Flush();
        Assert.Equal("", kit.Hud.GetProperty("info").GetString());
    }

    [Fact]
    public void DismissingTheListBeforeTheNextReadingCannotConsumeALanguageReset()
    {
        var locales = new LocaleService();
        using var english = AppStrings.UseForCurrentFlow(locales.Current);
        var kit = new ChannelKit().On("a");
        kit.Player.SetInfoShown(true);
        kit.Clock.Flush();
        // The OSC returns the original generation on the first displayed section.
        string Snapshot() => JsonSerializer.Serialize(new[] { new
        {
            locale_generation = kit.Screen.Said["osc-live-info"].GetProperty("locale_generation"),
            header = Sections(kit)[0].GetProperty("header"), rows = Sections(kit)[0].GetProperty("rows"),
        } });
        var queued = Snapshot();
        Assert.NotNull(PlaybackStatsSnapshot.Parse(queued));
        kit.Player.SetBrowsing(true);
        using var translated = AppStrings.UseForCurrentFlow(locales.Create(AppLocaleResolution.Resolve("de", ["de"], "de-DE")));
        kit.Player.Refresh();
        kit.Player.SetBrowsing(false);
        Assert.Null(PlaybackStatsSnapshot.Parse(queued));
        Assert.Null(PlaybackStatsSnapshot.Parse(Snapshot()));
        kit.Clock.Advance(1000);
        Assert.NotNull(PlaybackStatsSnapshot.Parse(Snapshot()));
    }

    [Fact]
    public void TheRowsAreBuiltWhileThePanelIsOpenAndSaidWhenTheyChange()
    {
        var kit = new ChannelKit().On("a");
        kit.Screen.Reading = new(1440, 900, 1280, 720, 0, 4);
        kit.Play(2);
        Assert.Equal(0, kit.Screen.Measured);
        Assert.Equal(0, Said(kit));

        kit.Player.SetInfoShown(true);
        kit.Clock.Flush();
        Assert.Equal("Playback info", kit.Screen.Said["osc-live-info"].GetProperty("title").GetString());
        Assert.Equal("Not known yet", Value(kit, "live.stream.method"));
        Assert.Equal("1440×900", Value(kit, "live.player.size"));
        Assert.Equal("1280×720", Value(kit, "live.player.video"));
        Assert.Equal("4.0 s", Value(kit, "live.player.bufferAhead"));
        Assert.EndsWith(" s", Value(kit, "live.player.behindLive"));
        Assert.Equal("s1", Value(kit, "live.support.session"));

        // Read once a second; nothing is said twice.
        var (said, measured) = (Said(kit), kit.Screen.Measured);
        kit.Clock.Advance(1_000);
        Assert.Equal(measured + 1, kit.Screen.Measured);
        Assert.Equal(said, Said(kit));
        kit.Screen.Reading = kit.Screen.Reading with { DroppedFrames = 12 };
        kit.Clock.Advance(1_000);
        Assert.Equal("12", Value(kit, "live.player.dropped"));

        // A heartbeat brings what the server does now.
        var playback = JsonDocument.Parse("""{"method":"copy","reasons":[],"health":{"restarts":0,"reconnects":0}}""").RootElement.Clone();
        kit.OnBeat = id => Task.FromResult(kit.Session(id, "a") with { Playback = playback });
        kit.Play(16);
        Assert.Equal("Direct Play", Value(kit, "live.stream.method"));
        Assert.Equal("—", Value(kit, "live.stream.video"));
        Assert.Equal("—", Value(kit, "live.stream.audio"));
        Assert.Equal("—", Value(kit, "live.source.scan"));
        Assert.Equal("Nothing to change: the stream plays as it comes", Value(kit, "live.stream.why.0"));

        kit.Player.SetInfoShown(false);
        (said, measured) = (Said(kit), kit.Screen.Measured);
        kit.Play(3);
        Assert.Equal((said, measured), (Said(kit), kit.Screen.Measured));

        // Opened again, the panel has nothing: it is told everything anew.
        kit.Player.SetInfoShown(true);
        kit.Clock.Flush();
        Assert.Equal(said + 1, Said(kit));
    }

    [Fact]
    public void AnExpiredSessionLosesItsPanelBeforeAnOfflineRestartCanRun()
    {
        var kit = new ChannelKit().On("a");
        kit.Player.SetInfoShown(true);
        kit.Clock.Flush();
        Assert.Equal("s1", Value(kit, "live.support.session"));
        kit.Player.SetOnline(false);
        kit.Player.SessionEnded("s1", "expired");
        Assert.Equal("", kit.Hud.GetProperty("info").GetString());
        kit.Player.SetInfoShown(true);
        kit.Clock.Advance(10_000);
        Assert.True(kit.Covered);
        Assert.Equal("You’re offline. The channel continues when you’re back.", kit.Status);
        Assert.Single(kit.Starts);
        Assert.Equal(1, kit.Screen.Measured);
        Assert.Equal(1, Said(kit));

        var restart = new TaskCompletionSource<TvPlaySession>();
        kit.OnStart = (_, _) => restart.Task;
        kit.Player.SetOnline(true);
        kit.Clock.Flush();
        Assert.Equal(2, kit.Starts.Count);
        Assert.Equal("Connecting to the channel", kit.Status);
        restart.SetResult(kit.Session("s2", "a"));
        kit.Show();
        Assert.StartsWith("s2", kit.Hud.GetProperty("info").GetString());
        kit.Player.SetInfoShown(true);
        kit.Clock.Flush();
        Assert.Equal("s2", Value(kit, "live.support.session"));
    }

    [Theory]
    [InlineData("""{"\uD800abcde":1}""")]
    [InlineData("""{"reasons":[{"\uD800abc":1}]}""")]
    public void InvalidEscapedPropertyNamesDoNotInterruptPublication(string json)
    {
        var kit = new ChannelKit();
        using var document = JsonDocument.Parse(json);
        kit.OnStart = (_, _) => Task.FromResult(kit.Session("s1", "a") with { Playback = document.RootElement });
        kit.On("a");
        kit.Player.SetInfoShown(true);
        kit.Clock.Flush();
        Assert.Equal("—", Value(kit, "live.source.video"));
        Assert.Equal("—", Value(kit, "live.stream.why.0"));
        kit.Clock.Advance(1000);
        Assert.Equal(2, kit.Screen.Measured);
    }

    [Fact]
    public void InvalidEscapedUnicodeIsMissingWithoutInterruptingPublication()
    {
        var kit = new ChannelKit();
        using var document = JsonDocument.Parse("""{"method":"\uD800","audio":{"action":"copy","codec":"aac"},"reasons":[{"code":"\uDC00"}]}""");
        kit.OnStart = (_, _) => Task.FromResult(kit.Session("s1", "a") with { Playback = document.RootElement });
        kit.On("a");
        kit.Player.SetInfoShown(true);
        kit.Clock.Flush();
        Assert.Equal("—", Value(kit, "live.stream.method"));
        Assert.Equal("—", Value(kit, "live.stream.why.0"));
        Assert.Equal("AAC (copy)", Value(kit, "live.stream.audio"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReadingsMustStartAndFinishOnTheSameRunningPicture(bool reload)
    {
        var kit = new ChannelKit();
        kit.Player.Start("a");
        kit.Clock.Flush();
        if (reload) kit.Show();
        var pending = new TaskCompletionSource<LivePlayerReading>();
        kit.Screen.PendingReading = pending.Task;
        kit.Player.SetInfoShown(true);
        kit.Clock.Flush();
        Assert.Equal(1, kit.Screen.Measured);
        if (reload) kit.Last.Say(LiveRelayEvent.EpochRetired);
        kit.Show();
        Assert.Equal(reload ? 2 : 1, kit.Relays.Count);
        pending.SetResult(new(1440, 900, 640, 360, 99, 12));
        kit.Clock.Flush();
        foreach (var id in new[] { "video", "dropped", "bufferAhead", "behindLive" })
            Assert.Equal("—", Value(kit, "live.player." + id));
        kit.Screen.PendingReading = null;
        kit.Screen.Reading = new(1440, 900, 1280, 720, 1, 4);
        kit.Clock.Advance(1000);
        Assert.Equal("1280×720", Value(kit, "live.player.video"));
        Assert.Equal("1", Value(kit, "live.player.dropped"));
    }

    [Fact]
    public async Task LeavingTheChannelStopsTheReadings()
    {
        var kit = new ChannelKit().On("a");
        kit.Player.SetInfoShown(true);
        kit.Clock.Flush();
        var stopping = kit.Player.StopAsync();
        var measured = kit.Screen.Measured;
        kit.Clock.Advance(5_000);
        Assert.Equal(measured, kit.Screen.Measured);
        await stopping;
    }
}
