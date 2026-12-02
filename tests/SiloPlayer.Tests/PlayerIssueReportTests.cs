using System.Net;
using System.Text.Json;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Services;
using SiloPlayer.ViewModels;

namespace SiloPlayer.Tests;

/// <summary>
/// "Report an issue" from the player (official #5579 at bc17dc056: playback/WatchIssueReport.tsx, VideoPlayer.tsx
/// handleReportProblem, watchRouteHelpers.ts reportKind): when the More menu offers it, what the report sends about the
/// playback, and the pause it makes.
/// </summary>
public sealed class PlayerIssueReportTests
{
    [Theory]
    [InlineData("movie", "sess", false, true, true)]
    [InlineData("episode", "sess", false, true, true)]
    [InlineData("trailer", "sess", false, true, false)]
    [InlineData("extra", "sess", false, true, false)]
    [InlineData("audiobook", "sess", false, true, false)]
    [InlineData("", "sess", false, true, false)]
    [InlineData(null, "sess", false, true, false)]
    [InlineData("movie", "", false, true, false)]
    [InlineData("movie", null, false, true, false)]
    [InlineData("movie", "sess", true, true, false)]
    [InlineData("episode", "sess", false, false, false)]
    public void TheMoreMenuOffersItForAMovieOrEpisodeInAServerSessionOfThisAccountWhileTheViewerCanReport(
        string? type, string? session, bool siloCastReceiver, bool canReport, bool offered)
        => Assert.Equal(offered, PlayerIssueReport.Offered(type, session, siloCastReceiver, canReport));

    [Fact]
    public async Task TheReportingStatusDecidesWhetherItIsOffered()
    {
        foreach (var (status, offered) in new[]
        {
            (IssueFixtures.StatusAvailable, true),
            ("""{"allowed":false,"categories":[],"comments_supported":false,"revision":"r","shared_with_tracker":false,"state":"disabled"}""", false),
        })
        {
            using var h = new IssueHarness();
            h.Wire.Respond = _ => IssueWire.Json(status);
            using var store = new IssueStatusStore(h.Api, h.Client);
            Assert.False(PlayerIssueReport.Offered("movie", "sess", false, store.CanReport));
            await store.GetAsync();
            Assert.Equal(offered, PlayerIssueReport.Offered("movie", "sess", false, store.CanReport));
        }

        // A server without the feature answers 404: it is never offered.
        using var old = new IssueHarness();
        old.Wire.Respond = _ => new HttpResponseMessage(HttpStatusCode.NotFound);
        using var none = new IssueStatusStore(old.Api, old.Client);
        try { await none.GetAsync(); } catch (Exception) { }
        Assert.False(PlayerIssueReport.Offered("movie", "sess", false, none.CanReport));
    }

    [Fact]
    public void TheSubjectNamesTheMovieOrTheSeriesWithTheEpisode()
    {
        using var _ = AppStrings.UseForCurrentFlow(IssueLocales.English);
        var movie = PlayerIssueReport.Subject("movie", "c-m", "1917", null, null, null);
        Assert.Equal(("movie", "c-m", "1917"), (movie.Kind, movie.ContentId, movie.Title));
        Assert.Equal("1917", IssueText.TargetName(movie));

        var episode = PlayerIssueReport.Subject("episode", "c-e", "Behind Us, a Cliff", "1883", 1, 2);
        Assert.Equal(("episode", "c-e", "1883", "Behind Us, a Cliff"), (episode.Kind, episode.ContentId, episode.Title, episode.EpisodeTitle));
        Assert.Equal("1883 · S01E02 · Behind Us, a Cliff", IssueText.TargetName(episode));

        var orphan = PlayerIssueReport.Subject("episode", "c-o", "Pilot", null, 1, 1);
        Assert.Equal(("Pilot", null), (orphan.Title, orphan.EpisodeTitle));
    }

    [Theory]
    [InlineData("d3d11va", "mpv:d3d11va")]
    [InlineData("nvdec", "mpv:nvdec")]
    [InlineData(" d3d11va-copy ", "mpv:d3d11va-copy")]
    [InlineData("no", "mpv")]
    [InlineData("", "mpv")]
    [InlineData(null, "mpv")]
    public void TheDecodeEngineIsMpvWithTheActiveHardwareDecoder(string? hwdecCurrent, string engine)
        => Assert.Equal(engine, PlayerIssueReport.DecodeEngine(hwdecCurrent));

    [Fact]
    public void TheDecodeEngineKeepsTheContractsLimit()
        => Assert.Equal(PlayerIssueReport.DecodeEngineMax, PlayerIssueReport.DecodeEngine(new string('x', 100)).Length);

    [Theory]
    [InlineData(-0.25, -250L)]
    [InlineData(1.0004, 1000L)]
    [InlineData(0.0, null)]
    [InlineData(0.0004, null)]
    [InlineData(900.0, 600000L)]
    [InlineData(-900.0, -600000L)]
    [InlineData(double.NaN, null)]
    [InlineData(null, null)]
    public void TheSubtitleDelayIsSentInMillisecondsOnlyWhenNotZero(double? subDelaySeconds, long? sent)
        => Assert.Equal(sent, PlayerIssueReport.Observations(subDelaySeconds, null, null).SubtitleDelayMs);

    [Theory]
    [InlineData(7L, 7L)]
    [InlineData(0L, 0L)]
    [InlineData(-1L, null)]
    [InlineData(null, null)]
    public void DroppedFramesAreMpvsFrameDropCount(long? frameDropCount, long? sent)
        => Assert.Equal(sent, PlayerIssueReport.Observations(null, frameDropCount, null).DroppedFrames);

    [Fact]
    public async Task ThePlayersReportSendsTheSessionPositionFileAndObservations()
    {
        using var _ = AppStrings.UseForCurrentFlow(IssueLocales.English);
        using var h = new IssueHarness();
        h.Wire.Respond = request => request.RequestUri!.AbsolutePath == "/api/v2/issues/status"
            ? IssueWire.Json(IssueFixtures.StatusAvailable)
            : IssueWire.Json(IssueFixtures.EpisodeReport, HttpStatusCode.Created);
        using var store = new IssueStatusStore(h.Api, h.Client);
        var playback = new ReportIssuePlayback("sess-9", 754.3216 * 1000, "42", PlayerIssueReport.Observations(-0.25, 7, "d3d11va"));
        var model = new ReportIssueViewModel(h.Api, store, "episode", "c-e",
            PlayerIssueReport.Subject("episode", "c-e", "Behind Us, a Cliff", "1883", 1, 2),
            [new() { FileId = 41, Resolution = "1080p" }, new() { FileId = 42, Resolution = "2160p" }], playback: playback);
        Assert.False(model.ShowVersionPicker);
        Assert.Equal("1883 · S01E02 · Behind Us, a Cliff · at 12:34", model.SubjectText);

        await model.OpenAsync();
        model.Category = "video";
        await model.SubmitAsync();
        var body = JsonDocument.Parse(h.Wire.Calls.Single(call => call.Method == HttpMethod.Post).Body!).RootElement;
        Assert.Equal("episode", body.GetProperty("target").GetProperty("kind").GetString());
        Assert.Equal("c-e", body.GetProperty("target").GetProperty("content_id").GetString());
        Assert.Equal("sess-9", body.GetProperty("playback_session_id").GetString());
        Assert.Equal(754322, body.GetProperty("position_ms").GetInt64());
        Assert.Equal("42", body.GetProperty("media_file_id").GetString());
        var observations = body.GetProperty("client_observations");
        Assert.Equal(-250, observations.GetProperty("subtitle_delay_ms").GetInt64());
        Assert.Equal(7, observations.GetProperty("dropped_frames").GetInt64());
        Assert.Equal("mpv:d3d11va", observations.GetProperty("decode_engine").GetString());

        // Software decoding, no subtitle delay, nothing dropped: the engine and the zero count are still sent.
        var plain = PlayerIssueReport.Observations(0, 0, "no");
        Assert.Null(plain.SubtitleDelayMs);
        Assert.Equal(0L, plain.DroppedFrames);
        Assert.Equal("mpv", plain.DecodeEngine);
    }

    [Theory]
    // paused, watch party, view issue, same playback, still paused -> paused by the report, resumed
    [InlineData(false, false, false, true, true, true, true)]
    [InlineData(false, true, false, true, true, false, false)]
    [InlineData(true, false, false, true, true, false, false)]
    [InlineData(true, true, false, true, true, false, false)]
    [InlineData(false, false, true, true, true, true, false)]
    [InlineData(false, false, false, false, true, true, false)]
    [InlineData(false, false, false, true, false, true, false)]
    public void TheReportPausesOutsideAWatchPartyAndResumesOnlyItsOwnPause(bool paused, bool watchParty, bool viewIssue,
        bool samePlayback, bool stillPaused, bool expectPause, bool expectResume)
    {
        var pauses = 0; var resumes = 0;
        var pausedByReport = PlayerIssueReport.PauseForReport(paused, watchParty, () => pauses++);
        Assert.Equal(expectPause, pausedByReport);
        Assert.Equal(expectPause ? 1 : 0, pauses);
        var resumed = PlayerIssueReport.ResumeAfterReport(pausedByReport, viewIssue, samePlayback, stillPaused, () => resumes++);
        Assert.Equal(expectResume, resumed);
        Assert.Equal(expectResume ? 1 : 0, resumes);
    }
}
