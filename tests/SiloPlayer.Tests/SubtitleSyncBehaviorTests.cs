using System.Net;
using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

public class SubtitleSyncBehaviorTests
{
    [Theory]
    [InlineData("https://subtitle-sync-fixture.invalid/api/v2/stream/session/subtitles/0?st=signed", true)]
    [InlineData("https://subtitle-sync-fixture.invalid/api/v2/stream/session/subtitles/0/fonts", true)]
    [InlineData("https://worker.invalid/api/v2/stream/session/subtitles/0?st=signed", false)]
    [InlineData("https://cdn.invalid/captions.srt?signature=a%2Fb", false)]
    [InlineData("https://subtitle-sync-fixture.invalid/captions.srt?signature=a%2Fb", false)]
    [InlineData("http://subtitle-sync-fixture.invalid/api/v2/stream/session/subtitles/0", false)]
    [InlineData("https://subtitle-sync-fixture.invalid:8443/api/v2/stream/session/subtitles/0", false)]
    [InlineData("https://user@subtitle-sync-fixture.invalid/api/v2/stream/session/subtitles/0", false)]
    public void SubtitleAccountAuthenticationIsLimitedToIntegratedOriginRoutes(string url, bool authenticated)
    {
        var client = Client(new SyncWire());
        var authority = client.CaptureContext();
        Assert.Equal(authenticated, PlaybackManager.RequiresSubtitleAccountAuthentication(authority.BaseUrl, url));
        using var request = PlaybackManager.RequiresSubtitleAccountAuthentication(authority.BaseUrl, url)
            ? client.CreateAuthenticatedRequest(authority, HttpMethod.Get, url)
            : new HttpRequestMessage(HttpMethod.Get, url);
        Assert.Equal(new Uri(url), request.RequestUri);
        Assert.Equal(authenticated, request.Headers.Authorization != null);
        Assert.Equal(authenticated, request.Headers.Contains("X-Profile-Id"));
    }

    [Fact]
    public void CorrectedCueReloadUsesDeliveryAuthorityAndCapsDeclaredAndStreamedBodies()
    {
        var source = File.ReadAllText(Path.Combine(TestRepository.Root, "src", "SiloPlayer", "Services", "PlayerService.SubtitleSync.cs"));
        var start = source.IndexOf("private async Task ReloadCorrectedSubtitleAsync(", StringComparison.Ordinal);
        var end = source.IndexOf("private void SendSubtitleSyncState()", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        var reload = source[start..end];
        Assert.Contains("PlaybackManager.RequiresSubtitleAccountAuthentication(authority.BaseUrl, pair.Value.FullUrl)", reload);
        Assert.Contains("? scope.ApiClient.CreateAuthenticatedRequest(authority, HttpMethod.Get, pair.Value.FullUrl)", reload);
        Assert.Contains("? await downloadClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, bounded.Token)", reload);
        Assert.Contains(": await PlaybackDeliveryHttp.SendSidecarAsync(downloadClient, new Uri(pair.Value.FullUrl), new Uri(authority.BaseUrl), bounded.Token, refresh: true)", reload);
        Assert.Contains("response.Content.Headers.ContentLength > SubtitleSidecarFile.MaxBytes", reload);
        Assert.Contains("buffer.Length + read > SubtitleSidecarFile.MaxBytes", reload);
        Assert.Contains("body.ReadAsync(chunk, bounded.Token)", reload);
        Assert.DoesNotContain("ReadAsByteArrayAsync", reload);
    }

    [Fact]
    public void PollingHasDeadlineAndRealtimeFreshnessBoundary()
    {
        var start = DateTimeOffset.Parse("2026-10-09T12:00:00Z");
        var job = new SubtitleSyncJob { Status = "running" };
        Assert.True(SubtitleSyncPolicy.ShouldPoll(job, start, null, start.AddMinutes(5).AddMilliseconds(-1)));
        Assert.False(SubtitleSyncPolicy.ShouldPoll(job, start, null, start.AddMinutes(5)));
        Assert.False(SubtitleSyncPolicy.ShouldPoll(job, start, start.AddSeconds(6), start.AddSeconds(9.999)));
        Assert.True(SubtitleSyncPolicy.ShouldPoll(job, start, start.AddSeconds(6), start.AddSeconds(10)));
        Assert.False(SubtitleSyncPolicy.ShouldPoll(new() { Status = "synced" }, start, null, start.AddSeconds(3)));
        Assert.True(SubtitleSyncPolicy.ShouldPoll(job, start.AddMinutes(5), null, start.AddMinutes(5).AddSeconds(3)));
    }

    [Fact]
    public void LateReadsCannotRegressNewerJobStageOrTerminalResult()
    {
        var now = DateTimeOffset.UtcNow;
        var current = new SubtitleSyncJob { Id = "4", Status = "running", Phase = "matching", Progress = .8, CreatedAt = now };
        Assert.False(SubtitleSyncPolicy.AcceptJob(current, new() { Id = "3", Status = "synced", CreatedAt = now.AddSeconds(-1) }));
        Assert.False(SubtitleSyncPolicy.AcceptJob(current, new() { Id = "4", Status = "pending", CreatedAt = now }));
        var terminal = new SubtitleSyncJob { Id = "4", Status = "synced", CreatedAt = now };
        Assert.True(SubtitleSyncPolicy.AcceptJob(current, terminal));
        Assert.False(SubtitleSyncPolicy.AcceptJob(terminal, current));
        Assert.True(SubtitleSyncPolicy.AcceptJob(terminal, new() { Id = "5", Status = "pending", CreatedAt = now.AddSeconds(1) }));
    }

    [Fact]
    public void ARunningJobThatListensToAnotherAudioTrackShowsItsNewPhaseAndProgress()
    {
        var now = DateTimeOffset.UtcNow;
        SubtitleSyncJob Running(string? phase, double? progress) => new() { Id = "4", Status = "running", Phase = phase, Progress = progress, CreatedAt = now };
        SubtitleSyncJob[] answers =
        [
            new() { Id = "4", Status = "pending", CreatedAt = now }, Running("analyzing", .4), Running("matching", .9),
            // The first track had no match or was damaged: the next one starts from 0.
            Running("analyzing", 0), Running("analyzing", .5), Running("matching", .9), Running("matching", .1), Running(null, null),
            new() { Id = "4", Status = "synced", CreatedAt = now }
        ];
        SubtitleSyncJob? shown = null;
        foreach (var answer in answers)
        {
            Assert.True(SubtitleSyncPolicy.AcceptJob(shown, answer), $"{answer.Status} {answer.Phase} {answer.Progress}");
            shown = answer;
        }
        Assert.False(SubtitleSyncPolicy.AcceptJob(shown, Running("analyzing", 0)));
        Assert.False(SubtitleSyncPolicy.AcceptJob(Running("matching", .9), new() { Id = "4", Status = "pending", CreatedAt = now }));
    }

    [Fact]
    public void DelayedProgressPushCannotRewindANewerPollOrSuppressPolling()
    {
        var entry = new SubtitleSyncObservation();
        var poll = RunningState("matching", .9);
        Assert.Equal(SubtitleSyncUpdate.Applied, entry.Observe(poll, readRevision: entry.Revision));
        var revision = entry.Revision;
        Assert.Equal(SubtitleSyncUpdate.Confirm, entry.Observe(RunningState("analyzing", .4), realtime: true));
        Assert.True(entry.TryBeginRead());
        Assert.Equal(SubtitleSyncUpdate.Confirm, entry.Observe(RunningState("matching", .3), realtime: true));
        Assert.False(entry.TryBeginRead());
        Assert.True(entry.ReadAgain);
        Assert.Same(poll, entry.State);
        Assert.Null(entry.LastPush);
        Assert.Equal(revision, entry.Revision);
        Assert.Equal(SubtitleSyncUpdate.Applied, entry.Observe(RunningState("matching", .95), readRevision: revision));
        Assert.Equal(.95, entry.State.Sync!.Progress);
    }

    [Fact]
    public void TwoFailedRestartConfirmationsKeepWatchedProgressAndFallbackPolling()
    {
        var entry = new SubtitleSyncObservation { WatchedJobId = "4" };
        var poll = RunningState("matching", .9);
        entry.Observe(poll);
        var sent = entry.Revision;
        Assert.Equal(SubtitleSyncUpdate.Confirm, entry.Observe(RunningState("analyzing", 0), realtime: true));
        Assert.True(entry.TryBeginRead(confirming: true));
        Assert.Equal(SubtitleSyncUpdate.Confirm, entry.Observe(RunningState("analyzing", .05), realtime: true));
        Assert.False(entry.TryBeginRead(confirming: true));

        Assert.False(entry.ShouldReportReadFailure(sent));
        Assert.True(entry.FinishRead());
        Assert.False(entry.ShouldReportReadFailure(sent));
        Assert.False(entry.FinishRead());
        Assert.Same(poll, entry.State);
        Assert.Equal(90, new SubtitleSyncFeedback().Progress(entry)!.Value.Percent);
        var now = DateTimeOffset.UtcNow;
        Assert.True(SubtitleSyncPolicy.ShouldPoll(entry.State.Sync, now, entry.LastPush, now.Add(SubtitleSyncPolicy.PollInterval)));
    }

    [Fact]
    public void ConfirmationQueuedBehindSuccessfulPollStillFailsQuietly()
    {
        var entry = new SubtitleSyncObservation { WatchedJobId = "4" };
        entry.Observe(RunningState("matching", .9));
        Assert.True(entry.TryBeginRead());
        Assert.False(entry.TryBeginRead(confirming: true));
        Assert.Equal(SubtitleSyncUpdate.Applied, entry.Observe(RunningState("matching", .95), readRevision: entry.Revision));
        Assert.True(entry.FinishRead());
        Assert.False(entry.ShouldReportReadFailure(entry.Revision));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SharedRetryReportsOrdinaryFailureOnlyUntilANewerPushArrives(bool watch)
    {
        var entry = new SubtitleSyncObservation { WatchedJobId = "4" };
        entry.Observe(RunningState("matching", .9));
        Assert.True(entry.TryBeginRead(confirming: true));
        Assert.False(entry.TryBeginRead(watch: watch));
        Assert.False(entry.TryBeginRead(confirming: true));
        Assert.True(entry.FinishRead());
        var sent = entry.Revision;
        Assert.True(entry.ShouldReportReadFailure(sent));
        entry.Observe(RunningState("matching", .98), realtime: true);
        Assert.False(entry.ShouldReportReadFailure(sent));
        var result = new SubtitleSyncState { Key = "stored-4", Sync = new() { Id = "4", Status = "synced" } };
        Assert.Equal(SubtitleSyncUpdate.Applied, entry.Observe(result, realtime: true));
        Assert.False(entry.ShouldReportReadFailure(sent));
        Assert.False(entry.FinishRead());
        Assert.Same(result.Sync, entry.WatchedJob);
    }

    [Fact]
    public void TimingChangeReadFailureIsReportedEvenWhenTheLastJobIsSynced()
    {
        var timing = new SubtitleTiming { OffsetMs = 1200 };
        var job = new SubtitleSyncJob { Id = "4", Status = "synced", Result = timing };
        var entry = new SubtitleSyncObservation { WatchedJobId = job.Id };
        entry.Observe(new() { Key = "stored-4", Timing = timing, Sync = job });
        var beforeChange = entry.Revision;
        entry.MarkTimingChanged();
        Assert.True(entry.TryBeginRead());
        Assert.False(entry.ShouldReportReadFailure(beforeChange));
        Assert.True(entry.ShouldReportReadFailure(entry.Revision));
        Assert.False(entry.FinishRead());

        Assert.True(entry.TryBeginRead());
        var reset = new SubtitleSyncState { Key = "stored-4", Timing = new(), Sync = job };
        Assert.Equal(SubtitleSyncUpdate.Applied, entry.Observe(reset, readRevision: entry.Revision));
        Assert.False(entry.FinishRead());
        Assert.True(entry.TryBeginRead());
        Assert.False(entry.ShouldReportReadFailure(entry.Revision));
    }

    [Fact]
    public void StaleWatchReadSharesAQueuedConfirmationWithoutLosingItsWatch()
    {
        var entry = new SubtitleSyncObservation();
        entry.Observe(RunningState("matching", .9));
        Assert.True(entry.TryBeginRead(watch: true));
        var sent = entry.Revision;
        Assert.False(entry.TryBeginRead(confirming: true));
        entry.Observe(RunningState("matching", .98), realtime: true);
        Assert.Equal(SubtitleSyncUpdate.Ignored, entry.Observe(RunningState("matching", .95), readRevision: sent));
        Assert.True(entry.FinishRead());
        Assert.True(entry.ShouldReportReadFailure(entry.Revision));
        var restart = RunningState("analyzing", .1);
        Assert.Equal(SubtitleSyncUpdate.Applied, entry.Observe(restart, readRevision: entry.Revision));
        Assert.Same(restart.Sync, entry.WatchedJob);
        Assert.False(entry.FinishRead());
    }

    [Fact]
    public void NewerPushInvalidatesAnInFlightRetryConfirmation()
    {
        var entry = new SubtitleSyncObservation();
        entry.Observe(RunningState("matching", .9));
        var retry = RunningState("analyzing", 0);
        Assert.Equal(SubtitleSyncUpdate.Confirm, entry.Observe(retry, realtime: true));
        Assert.True(entry.TryBeginRead());
        var sent = entry.Revision;
        var newer = RunningState("matching", .98);
        Assert.Equal(SubtitleSyncUpdate.Applied, entry.Observe(newer, realtime: true));
        Assert.NotNull(entry.LastPush);
        Assert.Equal(SubtitleSyncUpdate.Ignored, entry.Observe(retry, readRevision: sent));
        Assert.Same(newer, entry.State);
        Assert.True(entry.ReadAgain);
    }

    [Fact]
    public void UnknownRunningProgressIsNotAZeroPercentRestart()
    {
        var entry = new SubtitleSyncObservation { WatchedJobId = "4" };
        var feedback = new SubtitleSyncFeedback();
        entry.Observe(RunningState("matching", .9));
        var unknown = RunningState(null, null);
        Assert.Equal(SubtitleSyncUpdate.Confirm, entry.Observe(unknown, realtime: true));
        Assert.Equal(SubtitleSyncUpdate.Applied, entry.Observe(unknown, readRevision: entry.Revision));
        var notice = feedback.Progress(entry)!.Value;
        Assert.Equal("Syncing subtitles…", notice.Detail);
        Assert.Equal(notice.Detail, SubtitleSyncPolicy.Status(entry.State));
        Assert.Null(notice.Percent);
        entry.Observe(RunningState("analyzing", 0), readRevision: entry.Revision);
        notice = feedback.Progress(entry)!.Value;
        Assert.Equal("Listening to the audio…", notice.Detail);
        Assert.Equal(0, notice.Percent);
        Assert.Equal("Waiting to start…", SubtitleSyncPolicy.Phase(new() { Status = "pending" }));
    }

    [Fact]
    public void ConfirmedRetryOnAnotherWatchedTrackPreservesCueReloadFeedback()
    {
        var feedback = new SubtitleSyncFeedback();
        var b = new SubtitleSyncObservation();
        Assert.True(b.TryBeginRead(watch: true));
        b.Observe(RunningState("matching", .9), readRevision: b.Revision);
        b.Reading = false;
        Assert.Equal(90, feedback.Progress(b)!.Value.Percent);

        var timing = new SubtitleTiming { OffsetMs = 1200 };
        var a = new SubtitleSyncObservation { WatchedJobId = "5", AnnouncedJobId = "5" };
        a.Observe(new() { Key = "stored-5", Timing = timing, Sync = new() { Id = "5", Status = "synced", Result = timing } });
        feedback.Applying = (a.State.Key, a.WatchedJob!.Id);

        var retry = RunningState("analyzing", 0);
        Assert.Equal(SubtitleSyncUpdate.Confirm, b.Observe(retry, realtime: true));
        Assert.True(b.TryBeginRead());
        Assert.Equal(SubtitleSyncUpdate.Applied, b.Observe(retry, readRevision: b.Revision));
        Assert.Same(retry, b.State);
        Assert.Null(feedback.Progress(b));
        Assert.False(feedback.Finish(b.State));
        Assert.True(feedback.IsApplyingOwnedTiming(a, timing));
        Assert.True(feedback.Finish(a.State));
        Assert.False(feedback.IsApplyingOwnedTiming(a, timing));
        Assert.Equal(0, feedback.Progress(b)!.Value.Percent);
    }

    private static SubtitleSyncState RunningState(string? phase, double? progress) => new()
    {
        Key = "stored-4", Sync = new() { Id = "4", Status = "running", Phase = phase, Progress = progress }
    };

    [Fact]
    public void InventoryKeysAreOpaqueAndLiveEmbeddedOrExternalPathsCannotInventKeys()
    {
        var external = "external-" + new string('a', 64);
        Assert.Equal(external, SubtitleSyncPolicy.Key(new() { Source = "external", SyncKey = external }));
        Assert.Null(SubtitleSyncPolicy.Key(new() { Source = "external", Url = "/subtitles/name.srt?downloaded_subtitle_id=9" }));
        Assert.Null(SubtitleSyncPolicy.Key(new() { Source = "embedded", SyncKey = "stored-9" }));
        Assert.Null(SubtitleSyncPolicy.Key(new() { Source = "live", SyncKey = "stored-9" }));
        Assert.Equal("stored-9", SubtitleSyncPolicy.Key(new() { Source = "downloaded", Url = "/subtitles?downloaded_subtitle_id=9&position=10" }));
        Assert.False(SubtitleSyncPolicy.IsKey("external-../../source"));
        Assert.False(SubtitleSyncPolicy.IsKey("stored-0"));
    }

    [Fact]
    public void TimingDescriptionIncludesSharedOffsetAndFrameScale()
    {
        Assert.Equal("Original timing", SubtitleSyncPolicy.Describe(new()));
        Assert.Equal("+2.3 s · 25→23.976 fps", SubtitleSyncPolicy.Describe(new() { OffsetMs = 2300, Scale = 25d / 23.976 }));
        Assert.Equal("−0.1 s", SubtitleSyncPolicy.Describe(new() { OffsetMs = -100 }));
        Assert.Equal("This video has no audio Silo can read.", SubtitleSyncPolicy.Failure("no_audio"));
        Assert.Equal("Doesn't match this video", SubtitleSyncPolicy.Status(new() { Sync = new() { Status = "no_match" } }));
    }

    [Fact]
    public void Old404OrResetAnswerCannotOverwriteNewerPushObservation()
    {
        const long sentBeforePush = 3;
        const long afterPush = 4;
        Assert.False(SubtitleSyncPolicy.CanApplyObservation(sentBeforePush, afterPush));
        Assert.True(SubtitleSyncPolicy.CanApplyObservation(afterPush, afterPush));
    }

    [Fact]
    public void TerminalPushBefore202RetainsViewerFeedbackForAlreadyLoadedCorrection()
    {
        var timing = new SubtitleTiming { OffsetMs = 1800 };
        var pushed = new SubtitleSyncState { Timing = timing, Sync = new() { Id = "9", Status = "synced", Result = timing } };
        var late202 = new SubtitleSyncJob { Id = "9", Status = "pending" };
        Assert.False(SubtitleSyncPolicy.AcceptJob(pushed.Sync, late202));
        Assert.False(SubtitleSyncPolicy.CanApplyObservation(1, 2));
        Assert.True(SubtitleSyncPolicy.ShouldAnnounceAppliedTiming(pushed, "9", "9", timing));
        Assert.False(SubtitleSyncPolicy.ShouldAnnounceAppliedTiming(pushed, "another-job", "9", timing));
        Assert.False(SubtitleSyncPolicy.ShouldAnnounceAppliedTiming(pushed, "9", "9", new() { OffsetMs = 1700 }));
        pushed.Timing = new(); // Reset retains the old job but changes timing.
        Assert.False(SubtitleSyncPolicy.ShouldAnnounceAppliedTiming(pushed, "9", "9", pushed.Timing));
        Assert.Equal(TimeSpan.FromSeconds(8), SubtitleSyncPolicy.ApplyingLifetime);
    }

    [Fact]
    public async Task ResetUsesFreshStrongValidatorAndSharedIdentityTiming()
    {
        var wire = new SyncWire(); var client = Client(wire); var api = new SubtitleSyncApi(client); var authority = client.CaptureContext();
        var read = await api.GetAsync(authority, 7, "stored-9");
        var reset = await api.ResetAsync(authority, 7, "stored-9", read.ETag!);
        Assert.Equal("\"revision-2\"", wire.Validator);
        Assert.Equal(0, wire.Body!.Value.GetProperty("offset_ms").GetInt32());
        Assert.Equal(1, wire.Body.Value.GetProperty("scale").GetDouble());
        Assert.True(reset.Body.Subtitle.Timing.IsIdentity);
        Assert.Equal("/api/v2/subtitles/7/sync/stored-9/timing", wire.Paths.Last());
    }

    [Theory]
    [InlineData(401)] [InlineData(403)] [InlineData(412)] [InlineData(422)]
    public async Task MutationsDoNotRefreshOrReplayRejectedWrites(int status)
    {
        var wire = new SyncWire { Reject = status }; var client = Client(wire); var refreshes = 0;
        client.SetTokenRefresher(_ => { refreshes++; return Task.FromResult(true); });
        var api = new SubtitleSyncApi(client); var context = client.CaptureContext();
        var ex = await Assert.ThrowsAsync<ApiException>(() => api.StartAsync(context, 7, "stored-9"));
        Assert.Equal(status, ex.StatusCode);
        await Assert.ThrowsAsync<ApiException>(() => api.ResetAsync(context, 7, "stored-9", "\"revision-2\""));
        Assert.Equal(2, wire.Writes); Assert.Equal(0, refreshes);
    }

    [Fact]
    public async Task OldProfileAuthorityAndWeakValidatorCannotSendMutation()
    {
        var wire = new SyncWire(); var client = Client(wire); var api = new SubtitleSyncApi(client); var old = client.CaptureContext();
        client.SetProfile("other");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => api.StartAsync(old, 7, "stored-9"));
        await Assert.ThrowsAsync<ArgumentException>(() => api.ResetAsync(client.CaptureContext(), 7, "stored-9", "W/\"old\""));
        Assert.Equal(0, wire.Writes);
    }

    [Fact]
    public async Task ReadFinishingInReplacementProfileCannotExposeOldState()
    {
        var wire = new SyncWire { Gate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var client = Client(wire); var api = new SubtitleSyncApi(client);
        var read = api.GetAsync(client.CaptureContext(), 7, "stored-9");
        await wire.Started.Task; client.SetProfile("replacement"); wire.Gate.TrySetResult(true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
        Assert.Equal(0, wire.Writes);
    }

    [Fact]
    public async Task CancelledReadDoesNotBecomeMutationOrOutliveOwner()
    {
        var wire = new SyncWire { Gate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var client = Client(wire); var api = new SubtitleSyncApi(client); using var owner = new CancellationTokenSource();
        var read = api.GetAsync(client.CaptureContext(), 7, "stored-9", owner.Token);
        await wire.Started.Task; owner.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
        Assert.Equal(0, wire.Writes);
    }

    private static SiloApiClient Client(SyncWire wire)
    { var client = new SiloApiClient(new HttpClient(wire)); client.SetBaseUrl("https://subtitle-sync-fixture.invalid"); client.SetAccessToken("fixture-only"); client.SetProfile("own"); return client; }
    private sealed class SyncWire : HttpMessageHandler
    {
        public TaskCompletionSource<bool>? Gate;
        public TaskCompletionSource<bool> Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<string> Paths = []; public int Writes, Reject;
        public string? Validator; public JsonElement? Body;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Paths.Add(request.RequestUri!.AbsolutePath);
            Started.TrySetResult(true);
            if (Gate != null) await Gate.Task.WaitAsync(ct);
            if (request.Method != HttpMethod.Get)
            {
                Writes++;
                Validator = request.Headers.IfMatch.FirstOrDefault()?.ToString();
                if (request.Content != null) Body = JsonDocument.Parse(await request.Content.ReadAsStringAsync(ct)).RootElement.Clone();
                if (Reject > 0) return new((HttpStatusCode)Reject) { Content = new StringContent("""{"error":"rejected","message":"Fixture rejection"}""", System.Text.Encoding.UTF8, "application/json") };
            }
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(
                """{"subtitle":{"key":"stored-9","media_file_id":"7","source":"downloaded","timing":{"offset_ms":0,"scale":1},"sync":{"id":"5","status":"synced","trigger":"manual","created_at":"2026-10-09T12:00:00Z"}}}""",
                System.Text.Encoding.UTF8, "application/json") };
            response.Headers.ETag = new("\"revision-2\""); return response;
        }
    }
}
