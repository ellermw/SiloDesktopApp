using SiloPlayer.Core.Api;
using SiloPlayer.Core.Helpers;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services.LiveTv;

namespace SiloPlayer.Core.Services;

public partial class PlaybackManager : IDisposable
{
    private static readonly string s_appVersion = ResolveAppVersion();

    private readonly PlaybackApi _playbackApi;
    private readonly AuthService _authService;
    private readonly SiloApiClient _apiClient;
    private readonly AudioPassthroughCapabilities? _audioPassthrough;
    private ITimer? _progressTimer;
    internal TimeProvider ProgressTimerClock { get; init; } = TimeProvider.System;
    private CancellationTokenSource? _progressStopCts;
    private string? _sessionId;
    private double _lastReportedPosition;
    private bool _isPaused;
    // Numbers every pause of the process, so a pause of a replacement manager is always newer than the ones before it.
    private static long s_pauseNumbers;
    private readonly object _sampleGate = new();
    private long _pauseNumber;
    private readonly SemaphoreSlim _progressGuard = new(1, 1);
    private int _immediateProgressPending;
    private readonly SemaphoreSlim _replanGuard = new(1, 1);
    private volatile PlaybackStartResponse? _uncertainCopySession;
    private int _consecutiveProgressFailures;
    private PlaybackPlanV3? _currentPlanV3;
    private PlaybackClientCapabilitiesV3? _clientCapabilitiesV3;
    private PlaybackClientContextV3? _clientContextV3;
    private string? _progressPersistenceV3;

    /// <summary>
    /// This manager plays a program of a TV channel. Every start of it is told so, stays on the file the
    /// channel named and leaves progress to the client: it writes no resume point and no history.
    /// </summary>
    public bool ForChannel { get; init; }
    private LiveSessionStop? _channelStartRetirement;
    private string? _playbackAttemptIdV3;
    private string? _planAttemptIdV3;
    private string _qualityPreferenceV3 = "auto";
    private int? _bandwidthCapKbpsV3;
    private readonly PlaybackRecoveryAttemptHistory _recoveryAttemptHistory = new();
    private PlaybackStartResponse? _directRecoverySession;
    private double _directRecoveryPosition;
    private int _directRecoveryAttempts;

    /// <summary>
    /// Fires when progress reporting has failed 3 consecutive times (network
    /// stall, server-side session reaping, etc.), or a replay replacement's
    /// stop leaves progress reporting unable to resume. The server reaps sessions
    /// after ~45s of no progress — once that happens the stream URL 404s and
    /// mpv hangs with an audio buffer loop. Subscribers should replace the
    /// expired session while preserving the viewer's position and pause state.
    /// </summary>
    public event Action<string>? ProgressReportingFailed;

    /// <summary>
    /// Fires after the server accepted a progress report of play or pause, never while the report is still in flight and never for
    /// a refused one. Raised off the UI thread. The report of a stop is not one of them.
    /// </summary>
    public event Action<AcceptedProgressReport>? ProgressAccepted;

    /// <summary>
    /// The number of the pause that began last, 0 before the first. A pause is numbered when <see cref="UpdatePosition"/> learns
    /// of it, before its own report is sent, so a late receipt never passes for the receipt of a later pause.
    /// </summary>
    public long PauseNumber { get { lock (_sampleGate) return _pauseNumber; } }

    /// <summary>
    /// Fires once when a session request (progress, a replan, the recovery check) learns the server ended the current
    /// session for good: 410 playback_session_paused_timeout or playback_session_ended (official protocol v3 §6.3,
    /// silo-server #5180). Reporting has already stopped; the subscriber leaves the player instead of recovering. A late
    /// answer for a session that has since been replaced never fires it (official #5225).
    /// </summary>
    public event Action<string, PlaybackSessionEndReason>? SessionEnded;
    private string? _endedSessionId;
    private PlaybackSessionEndReason _endedReason;
    // An attempt we cannot reopen: either a session request answered 404 or a replay replacement began stopping it.
    private string? _missingSessionId;

    /// <summary>
    /// Whether the player behind this manager leaves on the paused timeout's answer, so its starts may advertise
    /// paused_timeout_v1 (see <see cref="PlaybackSessionEndRules.AdvertisesPausedTimeout"/>). Off by default.
    /// </summary>
    public bool LeavesOnPausedTimeout { get; set; }

    public PlaybackManager(PlaybackApi playbackApi, CatalogApi catalogApi, AuthService authService, SiloApiClient apiClient, AudioPassthroughCapabilities? audioPassthrough = null)
    {
        _playbackApi = playbackApi;
        _authService = authService;
        _apiClient = apiClient;
        _audioPassthrough = audioPassthrough;
    }

    public string? SessionId => _sessionId;
    public bool SessionRetirementPending { get; private set; }
    public WatchDetailResponse? WatchDetail { get; private set; }
    private PlaybackStartResponse? _currentSession;
    private long _mediaFileLifetimeGeneration;
    /// <summary>Changes when the accepted media file departs, including a later return to the same ID.</summary>
    public long MediaFileLifetimeGeneration
    {
        get { lock (_trackIntentGate) return _mediaFileLifetimeGeneration; }
    }
    public PlaybackStartResponse? CurrentSession
    {
        get { lock (_trackIntentGate) return _currentSession; }
        private set
        {
            lock (_trackIntentGate)
            {
                if (_currentSession?.MediaFileId != value?.MediaFileId) _mediaFileLifetimeGeneration++;
                _currentSession = value;
            }
        }
    }
    public bool CanUseCopyTransport(PlaybackStartResponse? loaded) =>
        loaded != null && ReferenceEquals(loaded, CurrentSession) && !ReferenceEquals(loaded, _uncertainCopySession) &&
        !CurrentSessionMissing && !CurrentSessionEnded;

    public string? StreamUrl { get; private set; }
    public string QualityPreference => _qualityPreferenceV3;
    // Auto names the viewer's mode; every fixed checkmark names delivery.
    // Empty means the plan delivers no advertised menu entry.
    public string SelectedQualityMenuId => NormalizeQualityPreference(QualityPreference) == "auto"
        ? "auto"
        : CurrentSession?.AvailableQualities.FirstOrDefault(quality => !quality.PreservesSource &&
            quality.Label == CurrentSession.ActiveQuality)?.Label ?? "";

    public PlaybackQualityV3? GetLowerQualityOption(int? sourceBitrateKbps = null)
    {
        var options = CurrentSession?.AvailableQualities ?? [];
        var active = options.FirstOrDefault(quality => quality.Label == SelectedQualityMenuId);
        var delivered = CurrentSession?.PlaybackInfo?.TargetVideoBitrateKbps ?? sourceBitrateKbps;
        var ceiling = Math.Min(active?.BitrateKbps is > 0 ? active.BitrateKbps.Value : int.MaxValue,
            delivered is > 0 ? delivered.Value : int.MaxValue);
        return options.Where(quality => !quality.PreservesSource && quality.BitrateKbps > 0)
            .OrderByDescending(quality => quality.BitrateKbps)
            .FirstOrDefault(quality => quality.Label != SelectedQualityMenuId &&
                quality.BitrateKbps < ceiling);
    }

    public Func<bool> IsMeteredConnection { get; set; } = static () => false;

    public Task<PlaybackQualityPreferences> ResolveQualityPreferencesAsync(CancellationToken ct = default, ApiRequestContext? expectedContext = null)
        => ResolveQualityPreferencesAsync(ct, expectedContext, new PlaybackStartRetryPolicy());

    internal async Task<PlaybackQualityPreferences> ResolveQualityPreferencesAsync(CancellationToken ct, ApiRequestContext? expectedContext,
        PlaybackStartRetryPolicy retry)
    {
        if (expectedContext is { } expected && !_apiClient.IsCurrentContext(expected)) throw new OperationCanceledException("Playback owner changed.", ct);
        var owner = _apiClient.CaptureIdentityContext();
        if (expectedContext is { } initial && !_apiClient.IsCurrentContext(initial)) throw new OperationCanceledException("Playback owner changed.", ct);
        // A start reads the capabilities and the quality settings first. An outage reaches these reads before the
        // start itself, so they wait it out within the same budget.
        var capability = await _playbackApi.RetryStartAsync(
            token => _playbackApi.GetConnectionCapabilityAsync(owner, token), owner, retry, ct, ct).ConfigureAwait(false);
        if (expectedContext is { } captured && !_apiClient.IsCurrentContext(captured)) throw new OperationCanceledException("Playback owner changed.", ct);
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var metered = IsMeteredConnection();
            var preferences = await _playbackApi.RetryStartAsync(
                token => PlaybackQualityPreferences.ReadAsync(_apiClient, _authService.SelectedProfile?.QualityPreference,
                    token, capability.Features.Contains("buffering_quality_v1"), expectedContext, metered, forPlaybackStart: true),
                owner, retry, ct, ct).ConfigureAwait(false);
            if (!_apiClient.IsCurrentIdentityContext(owner)) throw new OperationCanceledException("Playback owner changed.", ct);
            if (metered == IsMeteredConnection()) return preferences with { CapabilitySnapshot = (owner, capability), StartRetry = retry };
        }
        throw new OperationCanceledException("Connection changed while resolving playback quality.", ct);
    }

    public async Task<WatchDetailResponse> GetWatchDetailAsync(string contentId, CancellationToken ct = default)
    {
        WatchDetail = await _playbackApi.GetWatchDetailAsync(contentId, ct);
        return WatchDetail;
    }

    /// <summary>
    /// Reuses watch data fetched before the user pressed Play. Keeping the
    /// assignment inside PlaybackManager preserves the same session state as a
    /// normal <see cref="GetWatchDetailAsync"/> call while avoiding a duplicate
    /// round trip on the startup path.
    /// </summary>
    public WatchDetailResponse UseWatchDetail(WatchDetailResponse watchDetail)
    {
        ArgumentNullException.ThrowIfNull(watchDetail);
        WatchDetail = watchDetail;
        return watchDetail;
    }

    public FileVersion? SelectBestVersion(
        List<FileVersion> versions,
        string? qualityPreference = null,
        WatchUserData? userData = null)
    {
        // Delegate to the shared ranker (see VersionRanking.SelectDefaultVersion).
        // Respects last-watched file, quality-preference cap, and best-audio-codec.
        return VersionRanking.SelectDefaultVersion(versions, userData, qualityPreference);
    }

    public FileVersion? SelectBestVariantVersion(
        List<FileVersion> versions,
        List<PlaybackVariant>? playbackVariants,
        string? qualityPreference = null,
        WatchUserData? userData = null,
        string? preferredEditionKey = null)
    {
        return VersionRanking.SelectDefaultPlaybackVariantVersion(
            versions,
            playbackVariants,
            userData,
            qualityPreference,
            preferredEditionKey);
    }

    private volatile WatchPartyPreparation? _roomPreparation;
    private volatile WatchPartyPreparation? _releasedPreparation;
    public bool RoomPreparationPending => _roomPreparation != null;

    // Release changes how a replacement is opened. The original session
    // still has no publishable progress until the player actually advances.
    public void MarkRoomPreparationReleased(WatchPartyPreparation preparation)
    {
        if (_roomPreparation == preparation) _releasedPreparation = preparation;
    }

    public void MarkRoomPlaybackStarted(string sessionId)
    {
        if (_sessionId == sessionId) _roomPreparation = null;
    }

    public async Task<PlaybackStartResponse> StartSessionAsync(
        int fileId,
        double startPosition = 0,
        bool forceStartPosition = false,
        int? audioTrackIndex = null,
        bool forceDirectAudioSelection = false,
        bool disableProgressPersistence = false,
        string? qualityPreference = null,
        CancellationToken ct = default,
        PlaybackQualityPreferences? preferences = null,
        int? subtitleTrackIndex = null,
        bool preserveTrackIntent = false,
        ApiIdentityContext? expectedIdentityContext = null,
        WatchPartyPreparation? watchPartyPreparation = null,
        VideoStartIntent? videoStartIntent = null)
    {
        var owner = expectedIdentityContext ?? _apiClient.CaptureIdentityContext();
        if (!_apiClient.IsCurrentIdentityContext(owner)) throw new OperationCanceledException("Playback owner changed.", ct);
        if (preferences == null)
        {
            var retry = new PlaybackStartRetryPolicy();
            for (var attempt = 0; ; attempt++)
            {
                var readContext = _apiClient.CaptureContext();
                if (!_apiClient.IsCurrentIdentityContext(owner)) throw new OperationCanceledException("Playback owner changed.", ct);
                try
                {
                    preferences = await ResolveQualityPreferencesAsync(ct, readContext, retry).ConfigureAwait(false);
                    break;
                }
                catch (OperationCanceledException) when (attempt == 0 && !ct.IsCancellationRequested &&
                    _apiClient.IsCurrentIdentityContext(owner) && !_apiClient.IsCurrentContext(readContext))
                {
                    // Like Play's PrepareReadAsync, recapture a retired read once, never the START itself.
                }
            }
        }
        // Completed reads carry an identity-bound capability snapshot. Access
        // revisions retire reads in flight, not these accepted preferences.
        if (!_apiClient.IsCurrentIdentityContext(owner) || (preferences.CapabilitySnapshot is { } snapshot
            ? snapshot.Owner != owner : !_apiClient.IsCurrentContext(preferences.Context)))
            throw new OperationCanceledException("Playback quality owner changed.", ct);
        if (!preserveTrackIntent) ResetLocalTrackIntent();
        disableProgressPersistence |= ForChannel;
        var subtitleRevision = CaptureSubtitleRevision();
        var audioRevision = CaptureAudioRevision();
        var appVersion = s_appVersion;
        var (capabilities, context) = MpvNativePlaybackCapabilities.CreateProtocolV3Profile(
            appVersion,
            _audioPassthrough);
        var request = new PlaybackStartRequestV3
        {
            ProtocolVersion = 3,
            ClientFeatures = ["playback_plan_v3", "plan_invalidated_v1", "subrip_sidecar_v1"],
            FileId = fileId,
            WatchPartyPreparation = watchPartyPreparation,
            ProfileId = _authService.SelectedProfileId ?? "",
            PlaybackAttemptId = Guid.NewGuid().ToString(),
            QualityPreference = NormalizeQualityPreference(
                qualityPreference ?? preferences.Quality),
            BandwidthCapKbps = preferences.BandwidthCapKbps,
            SubtitleFidelityPreference = "preserve",
            StartPosition = forceStartPosition || disableProgressPersistence
                ? Math.Max(0, startPosition)
                : (startPosition > 0 ? startPosition : null),
            AudioTrackIndex = audioTrackIndex,
            SubtitleTrackIndex = subtitleTrackIndex,
            ProgressPersistence = disableProgressPersistence ? "client" : null,
            Origin = ForChannel ? "tv" : null,
            Metered = false,
            ClientCapabilities = capabilities,
            ClientPlaybackContext = context,
        };

        if (videoStartIntent is { } intent && !disableProgressPersistence && watchPartyPreparation == null)
        {
            request.ClientFeatures.Add(PlaybackStartRequestV3.MultipartTimelineFeature);
            if (PlaybackPartSequence.IsMultipart(WatchDetail, fileId))
            {
                var selected = WatchDetail?.Versions.FirstOrDefault(version => version.FileId == fileId)
                    ?? WatchDetail?.PlaybackVariants.SelectMany(variant => variant.Parts)
                        .SelectMany(part => part.Versions).FirstOrDefault(version => version.FileId == fileId);
                var firstFileId = DetailVersionRanking.StartVersion(selected,
                    WatchDetail?.PlaybackVariants, request.QualityPreference)?.FileId ?? fileId;
                request.MultipartStart = intent switch
                {
                    VideoStartIntent.Resume => (WatchDetail?.UserData?.PositionSeconds > 0 ? fileId : firstFileId, null),
                    VideoStartIntent.FromStart => (firstFileId, 0),
                    _ => (fileId, forceStartPosition || preserveTrackIntent ? Math.Max(0, startPosition) : 0),
                };
            }
        }

        LogToStateTrace($"StartSession v3: fileId={fileId}, pos={startPosition}, force={forceStartPosition}, attempt={request.PlaybackAttemptId}, codecs_video=[{string.Join(",", capabilities.CodecsVideo)}], codecs_audio=[{string.Join(",", capabilities.CodecsAudio)}], max_res={capabilities.MaxResolution}, hdr={capabilities.Hdr}");

        await ConfigureConnectionStartAsync(request, preferences, ct, owner).ConfigureAwait(false);
        request.MediaTransport = await StartMediaTransportAsync(ct).ConfigureAwait(false);
        try
        {
            var decision = await StartWithReplayReplacementAsync(request, ct, owner).ConfigureAwait(false);
            return await AcceptStartedDecisionAsync(request, decision, subtitleRevision, audioRevision, ct).ConfigureAwait(false);
        }
        catch when (ForChannel && request.UnansweredStart)
        {
            // No id to DELETE. Retrying a start after departure could create another stream.
            _channelStartRetirement = new(static () => Task.FromException(
                new InvalidOperationException("The scheduled playback start was not confirmed.")));
            throw;
        }
    }

    private static bool RequiresReplayReplacement(PlaybackDecisionResponseV3 decision) =>
        decision is { Outcome: "adaptation_unavailable", Terminal: { Reason: "replacement_required", Retryable: true } };

    private async Task<PlaybackDecisionResponseV3> StartWithReplayReplacementAsync(PlaybackStartRequestV3 request,
        CancellationToken ct, ApiIdentityContext owner, Func<bool>? canReplace = null, CancellationToken? summaryWaitToken = null)
    {
        ct.ThrowIfCancellationRequested();
        if (SupportsConnectionRecovery && SupportsPlanSummary && CurrentSession is { } current)
            FlushPlanSummaryBeforeStart?.Invoke(current);
        var decision = await _playbackApi.StartPlaybackV3Async(request, ct, owner, summaryWaitToken ?? ct).ConfigureAwait(false);
        if (!RequiresReplayReplacement(decision) || request.WatchPartyPreparation != null || canReplace?.Invoke() == false) return decision;

        ct.ThrowIfCancellationRequested();
        request.MediaTransport = await StartMediaTransportAsync(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (canReplace?.Invoke() == false || !_apiClient.IsCurrentIdentityContext(owner))
            throw new OperationCanceledException("Playback start owner changed.", ct);
        request.PlaybackAttemptId = Guid.NewGuid().ToString();
        return await _playbackApi.StartPlaybackV3Async(request, ct, owner, summaryWaitToken ?? ct).ConfigureAwait(false);
    }

    private async Task<PlaybackStartResponse> AcceptStartedDecisionAsync(
        PlaybackStartRequestV3 request,
        PlaybackDecisionResponseV3 decision,
        long subtitleRevision,
        long audioRevision,
        CancellationToken ct)
    {
        PlaybackStartResponse response;
        string streamUrl;
        DirectConnections.DirectMediaSessionTransport? bound = null;
        try
        {
            ct.ThrowIfCancellationRequested();
            response = AdoptProtocolV3Decision(decision, request.PlaybackAttemptId, request.QualityPreference, request.BandwidthCapKbps);
            streamUrl = PlaybackDeliveryUrl.Resolve(_apiClient.BaseUrl, response.StreamUrl);
            BindMediaTransport(response, null);
            bound = response.DirectTransport;
            ct.ThrowIfCancellationRequested();
        }
        catch
        {
            bound?.Retire();
            // A successful start already allocated a server slot. Rejecting its
            // decision must retire that allocation before the caller continues,
            // without using its canceled token or touching the adopted session.
            await RetireUnadoptedStartAsync(decision).ConfigureAwait(false);
            throw;
        }
        RetireMediaTransport(CurrentSession, response);
        AcceptConnectionFeatures(request);
        _recoveryAttemptHistory.Reset();
        _currentPlanV3 = decision.PlaybackPlan;
        _clientCapabilitiesV3 = request.ClientCapabilities;
        _clientContextV3 = request.ClientPlaybackContext;
        _progressPersistenceV3 = request.ProgressPersistence;
        _playbackAttemptIdV3 = request.PlaybackAttemptId;
        _planAttemptIdV3 = Guid.NewGuid().ToString();
        _qualityPreferenceV3 = request.QualityPreference;
        _bandwidthCapKbpsV3 = request.BandwidthCapKbps;
        _sessionId = response.SessionId;
        _roomPreparation = request.WatchPartyPreparation;
        CurrentSession = response;
        SessionRetirementPending = false;
        AcknowledgeGrantedSubtitleIntent(subtitleRevision);
        AcknowledgeAudioIntent(audioRevision);
        _lastReportedPosition = Math.Max(0, response.Position);
        _isPaused = response.IsPaused;

        LogToStateTrace($"StartSession response: play_method={response.PlayMethod}, session={response.SessionId}, position={response.Position:F1}");

        StreamUrl = streamUrl;
        StartProgressReporting();
        _ = RecordRouteEventAsync(response, "plan_selected");
        return response;
    }

    private async Task RetireUnadoptedStartAsync(PlaybackDecisionResponseV3 decision)
    {
        // Match the API's registered identity. Never relabel a stop to the
        // current account, or stop a session already owned by the manager.
        var sessionId = !string.IsNullOrWhiteSpace(decision?.SessionId) ? decision.SessionId : decision?.PlaybackPlan?.SessionId;
        if (!string.Equals(decision?.Outcome, "playable", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(sessionId) || string.Equals(sessionId, _sessionId, StringComparison.Ordinal)) return;
        try
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var retry = ForChannel ? _playbackApi.CaptureStopRetry(sessionId) : null;
            var stopping = _playbackApi.StopPlaybackAsync(sessionId, cleanup.Token);
            if (retry != null) _channelStartRetirement = new(stopping, retry);
            await stopping.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LocalLog.AppendLine("progress_error.txt", $"Unadopted playback session cleanup failed: {ex.Message}");
        }
    }

    private static string ResolveAppVersion()
    {
        try
        {
            var path = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(path))
                return "unknown";
            return System.Diagnostics.FileVersionInfo
                .GetVersionInfo(path)
                .ProductVersion?.Split('+')[0] ?? "unknown";
        }
        catch
        {
            return "unknown";
        }
    }

    private static string NormalizeQualityPreference(string? qualityPreference)
        => PlaybackQualityPreferences.Normalize(qualityPreference);

    private static string ResolveActiveQuality(PlaybackPlanV3 plan, string qualityPreference, int? bandwidthCapKbps,
        IReadOnlyCollection<string> serverFeatures)
    {
        // A present field is useful even if an older proxy drops feature names.
        // With the feature advertised, absence explicitly means no listed rung.
        if (plan.ActiveQuality != null || serverFeatures.Contains("plan_active_quality_v1"))
            return plan.AvailableQualities.FirstOrDefault(quality => !quality.PreservesSource &&
                quality.Label == plan.ActiveQuality)?.Label ?? "";

        if (plan.Delivery != "server_transcode_hls")
            return "auto";

        var requested = plan.AvailableQualities.FirstOrDefault(quality =>
            !quality.PreservesSource && quality.Label == qualityPreference);
        var source = plan.AvailableQualities.FirstOrDefault(quality =>
            quality.PreservesSource && quality.Label == "original");
        var sourceHeight = plan.Source?.Height ?? source?.Height;
        var sourceBitrate = plan.Source?.BitrateKbps ?? source?.BitrateKbps;

        // The server advertises nominal tiers, but bounds the actual recipe by
        // source height (including cinema crops) and bitrate. Prefer the user's
        // tier when those bounds explain the recipe; never trust the request alone.
        if (requested?.Height is > 0 && requested.BitrateKbps is > 0 &&
            sourceHeight is > 0 && sourceBitrate is > 0 &&
            plan.EffectiveRecipe.Height == Math.Min(requested.Height.Value, sourceHeight.Value) &&
            plan.EffectiveRecipe.BitrateKbps == Math.Min(Math.Min(requested.BitrateKbps.Value, sourceBitrate.Value), bandwidthCapKbps ?? int.MaxValue))
            return requested.Label;

        return plan.AvailableQualities.FirstOrDefault(quality =>
            !quality.PreservesSource && quality.Height is > 0 &&
            quality.Height == plan.EffectiveRecipe.Height &&
            quality.BitrateKbps is > 0 && quality.BitrateKbps == plan.EffectiveRecipe.BitrateKbps)?.Label ?? "auto";
    }

    private static PlaybackStartResponse AdoptProtocolV3Decision(
        PlaybackDecisionResponseV3 decision,
        string playbackAttemptId,
        string qualityPreference,
        int? bandwidthCapKbps)
    {
        ArgumentNullException.ThrowIfNull(decision);
        if (!string.Equals(decision.Outcome, "playable", StringComparison.OrdinalIgnoreCase) ||
            decision.PlaybackPlan == null)
        {
            var terminal = decision.Terminal;
            var detail = terminal?.Reason == "replacement_required" ? null : terminal?.Message;
            if (string.IsNullOrWhiteSpace(detail) &&
                !PlaybackFailureDescription.IsAccountLimitReason(terminal?.Reason))
                detail = "The server could not find a compatible playback route.";
            throw new PlaybackPlanTerminalException(
                terminal?.Reason ?? decision.Outcome,
                detail,
                terminal?.Retryable ?? false)
            { PlaybackAttemptId = playbackAttemptId };
        }

        var plan = decision.PlaybackPlan;
        var playMethod = plan.Delivery switch
        {
            "original_http" => "direct",
            "server_remux_progressive" or "server_remux_hls" => "remux",
            "server_transcode_hls" => "transcode",
            _ => throw new InvalidOperationException($"Unsupported Silo playback delivery '{plan.Delivery}'."),
        };
        var hls = string.Equals(plan.Stream.Protocol, "hls", StringComparison.OrdinalIgnoreCase) ||
            plan.Stream.Url.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase);

        return new PlaybackStartResponse
        {
            ProtocolPlan = plan,
            ProtocolVersion = 3,
            PlaybackAttemptId = playbackAttemptId,
            PlanId = plan.PlanId,
            PlanAttemptKey = plan.PlanAttemptKey,
            Delivery = plan.Delivery,
            SessionId = string.IsNullOrWhiteSpace(plan.SessionId) ? decision.SessionId ?? "" : plan.SessionId,
            MediaFileId = plan.EffectiveMediaFileId,
            PlayMethod = playMethod,
            Position = Math.Max(0, plan.Timeline.SourceStartSeconds),
            IsPaused = false,
            StreamUrl = plan.Stream.Url,
            AudioTrackIndex = plan.SelectedTracks.Audio?.Index ?? 0,
            DurationSeconds = plan.Source.DurationSeconds,
            StreamOriginSeconds = Math.Max(0, plan.Timeline.StreamOriginSeconds),
            PlayerStartSeconds = Math.Max(0, plan.Timeline.PlayerStartSeconds),
            TimelineOffsetSeconds = Math.Max(0, plan.Timeline.TimelineOffsetSeconds),
            CanSeekAnywhere = plan.Timeline.CanSeekAnywhere,
            SelectedSubtitleTrackId = plan.SelectedTracks.Subtitle?.Id ?? plan.Subtitle.TrackId,
            SelectedSubtitleTrackIndex = plan.SelectedTracks.Subtitle?.Index,
            SubtitleMode = plan.Subtitle.Mode,
            SelectedSubtitleArtifactUrl = plan.Subtitle.Artifact?.Url,
            SubtitleTimingOriginSeconds = plan.Subtitle.Artifact?.TimingOriginSeconds ?? 0,
            ActiveQuality = ResolveActiveQuality(plan, qualityPreference, bandwidthCapKbps, decision.ServerFeatures),
            AvailableQualities = plan.AvailableQualities,
            PlaybackInfo = new PlaybackInfo
            {
                TargetVideoBitrateKbps = plan.Delivery == "server_transcode_hls" &&
                    plan.EffectiveRecipe.BitrateKbps is > 0 ? plan.EffectiveRecipe.BitrateKbps : null,
                StreamType = hls ? "hls" : "progressive",
                TranscodeAudio = plan.Delivery is "server_transcode_hls",
                VideoCodec = plan.EffectiveRecipe.VideoCodec ?? "",
                AudioCodec = plan.EffectiveRecipe.AudioCodec ?? "",
            },
            SubtitleUrls = plan.Subtitle.Inventory.Select(track => new SubtitleTrackInfo
            {
                Id = track.StoredSubtitleId,
                StreamIndex = track.StreamIndex,
                ContainerTrackId = track.ContainerTrackId,
                NativeSelectable = track.NativeSelectable,
                Unplayable = track.Unplayable,
                SyncKey = track.SyncKey,
                TrackId = track.TrackId,
                Index = track.CombinedIndex,
                MediaFileId = plan.EffectiveMediaFileId,
                Language = track.Language ?? "",
                Codec = track.Codec,
                Label = string.IsNullOrWhiteSpace(track.Label) ? track.Language ?? "Subtitle" : track.Label,
                NativeTitle = track.Label,
                Source = track.Source,
                Url = track.Url ?? "",
                FontBundleUrl = track.FontBundleUrl,
                Forced = track.Forced,
                HearingImpaired = track.HearingImpaired,
                Delivery = track.Delivery,
            }).ToList(),
        };
    }

    public Task<PlaybackStartResponse> ReplanQualityAsync(
        string qualityPreference,
        double positionSeconds,
        CancellationToken ct = default)
        => ReplanAsync(
            "quality_change",
            positionSeconds,
            NormalizeQualityPreference(qualityPreference),
            selectedTracks => { },
            failure: null,
            ct);

    /// <summary>A no-change replan refreshes authoritative inventory without claiming a viewer choice.</summary>
    public async Task<PlaybackStartResponse?> RefreshSubtitleInventoryForOwnerAsync(double positionSeconds,
        Func<PlaybackStartResponse, bool> canUseSession,
        Func<PlaybackStartResponse, PlaybackStartResponse, bool> tryAdoptSession, CancellationToken ct = default)
    {
        await _replanGuard.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var session = CurrentSession;
            if (session == null || !canUseSession(session)) return null;
            EnsureBufferingReplanOwner();
            return await ReplanCoreForOwnerAsync("track_change", positionSeconds, _qualityPreferenceV3,
                _ => { }, null, ct, () => canUseSession(session), replacement => tryAdoptSession(session, replacement),
                inventoryRefresh: true)
                .ConfigureAwait(false);
        }
        finally { _replanGuard.Release(); }
    }

    /// <summary>Accept a session-scoped announcement without selecting it or inventing a file ordinal.</summary>
    public bool TryApplySubtitleTrack(PlaybackStartResponse session, PlaybackSubtitleInventoryV3 track)
    {
        // A response already in flight may contain a frozen inventory. Serialize
        // merges with every replan, including ones without a player busy claim.
        if (!_replanGuard.Wait(0)) return false;
        try { return TryApplySubtitleTrackCore(session, track); }
        finally { _replanGuard.Release(); }
    }

    private bool TryApplySubtitleTrackCore(PlaybackStartResponse session, PlaybackSubtitleInventoryV3 track)
    {
        lock (_trackIntentGate)
        {
            if (!ReferenceEquals(session, CurrentSession) || _currentPlanV3 == null ||
                track.CombinedIndex < 0 || string.IsNullOrWhiteSpace(track.TrackId) || string.IsNullOrWhiteSpace(track.Delivery)) return false;
            var matches = session.SubtitleUrls.Where(row => row.TrackId == track.TrackId ||
                track.StoredSubtitleId is > 0 && row.Id == track.StoredSubtitleId ||
                !string.IsNullOrWhiteSpace(track.SyncKey) && row.SyncKey == track.SyncKey).ToArray();
            // Reordering/collisions need a complete inventory, including remapping
            // the native caches. Never evict another identity at a reused ordinal.
            if (matches.Length > 1 || matches.Length == 1 && matches[0].Index != track.CombinedIndex ||
                session.SubtitleUrls.Any(row => row.Index == track.CombinedIndex && !matches.Contains(row))) return false;
            var row = matches.SingleOrDefault() ?? new SubtitleTrackInfo();
            var hasStoredIdentity = row.Id is > 0 || !string.IsNullOrWhiteSpace(row.SyncKey);
            var announcesStoredIdentity = track.StoredSubtitleId is > 0 || !string.IsNullOrWhiteSpace(track.SyncKey);
            var sharesStoredIdentity = track.StoredSubtitleId is > 0 && row.Id == track.StoredSubtitleId ||
                !string.IsNullOrWhiteSpace(track.SyncKey) && row.SyncKey == track.SyncKey;
            if (matches.Length == 1 &&
                (track.StoredSubtitleId is > 0 && row.Id > 0 && row.Id != track.StoredSubtitleId ||
                 !string.IsNullOrWhiteSpace(track.SyncKey) && !string.IsNullOrWhiteSpace(row.SyncKey) && row.SyncKey != track.SyncKey ||
                 hasStoredIdentity && announcesStoredIdentity && !sharesStoredIdentity)) return false;
            // A stored-list placeholder holds no canonical route yet. Its withheld
            // or positional one must not outlive the delivery facts announced here.
            var canonical = !string.IsNullOrWhiteSpace(row.TrackId) && !string.IsNullOrWhiteSpace(row.Delivery);
            // Optional announcement fields overlay canonical metadata, never erase it.
            track.StoredSubtitleId = track.StoredSubtitleId is > 0 ? track.StoredSubtitleId : row.Id;
            if (string.IsNullOrWhiteSpace(track.SyncKey)) track.SyncKey = row.SyncKey;
            if (canonical && string.IsNullOrWhiteSpace(track.Url)) track.Url = row.Url;
            if (track.Delivery == "sidecar" && string.IsNullOrWhiteSpace(track.Url)) return false;
            if (string.IsNullOrWhiteSpace(track.Language)) track.Language = row.Language;
            if (string.IsNullOrWhiteSpace(track.Codec)) track.Codec = row.Codec;
            if (string.IsNullOrWhiteSpace(track.Label)) track.Label = string.IsNullOrWhiteSpace(row.NativeTitle) ? row.Label : row.NativeTitle;
            track.StreamIndex ??= row.StreamIndex;
            if (string.IsNullOrWhiteSpace(track.ContainerTrackId)) track.ContainerTrackId = row.ContainerTrackId;
            track.NativeSelectable ??= row.NativeSelectable;
            if (!track.UnplayableSpecified) track.Unplayable = canonical && row.Unplayable;
            if (!track.ForcedSpecified) track.Forced = row.Forced;
            if (!track.HearingImpairedSpecified) track.HearingImpaired = row.HearingImpaired;
            if (string.IsNullOrWhiteSpace(track.FontBundleUrl)) track.FontBundleUrl = row.FontBundleUrl;
            if (string.IsNullOrWhiteSpace(track.Source)) track.Source = row.Source ?? "";
            var granted = matches.Length == 1 && (!string.IsNullOrWhiteSpace(session.SelectedSubtitleTrackId)
                ? session.SelectedSubtitleTrackId == row.TrackId : session.SelectedSubtitleTrackIndex == row.Index);
            row.Id = track.StoredSubtitleId ?? row.Id; row.TrackId = track.TrackId; row.SyncKey = track.SyncKey;
            row.Index = track.CombinedIndex; row.MediaFileId = session.MediaFileId;
            row.StreamIndex = track.StreamIndex; row.ContainerTrackId = track.ContainerTrackId;
            row.NativeSelectable = track.NativeSelectable; row.Unplayable = track.Unplayable;
            row.Language = track.Language ?? ""; row.Codec = track.Codec; row.NativeTitle = track.Label;
            row.Label = string.IsNullOrWhiteSpace(track.Label) ? track.Language ?? "Subtitle" : track.Label;
            row.Source = track.Source; row.Url = track.Url ?? ""; row.FontBundleUrl = track.FontBundleUrl;
            row.Delivery = track.Delivery; row.Forced = track.Forced; row.HearingImpaired = track.HearingImpaired;
            if (granted)
            {
                session.SelectedSubtitleTrackId = track.TrackId;
                if (_currentPlanV3.SelectedTracks.Subtitle is { } selected) selected.Id = track.TrackId;
                _currentPlanV3.Subtitle.TrackId = track.TrackId;
            }
            if (matches.Length == 0) session.SubtitleUrls = [.. session.SubtitleUrls, row];
            _currentPlanV3.Subtitle.Inventory.RemoveAll(item => item.CombinedIndex == track.CombinedIndex);
            _currentPlanV3.Subtitle.Inventory.Add(track);
            return true;
        }
    }

    public Task<PlaybackStartResponse> ReplanAudioAsync(
        int audioTrackIndex,
        double positionSeconds,
        CancellationToken ct = default)
    {
        RecordLocalAudioSelection(audioTrackIndex);
        return ReplanAsync(
            "track_change",
            positionSeconds,
            _qualityPreferenceV3,
            selectedTracks => { },
            failure: null,
            ct);
    }

    public Task<PlaybackStartResponse> ReplanSubtitleAsync(
        int? subtitleTrackIndex,
        double positionSeconds,
        CancellationToken ct = default,
        bool isAutomatic = false)
    {
        RecordLocalSubtitleSelection(subtitleTrackIndex, isAutomatic);
        return ReplanRecordedSubtitleSelectionAsync(positionSeconds, ct);
    }

    /// <summary>
    /// Submits the already recorded viewer intent after another grant has
    /// changed inventories, preserving its original file/track identity.
    /// </summary>
    public Task<PlaybackStartResponse> ReplanRecordedSubtitleSelectionAsync(double positionSeconds, CancellationToken ct = default)
        => ReplanAsync(
            "track_change",
            positionSeconds,
            _qualityPreferenceV3,
            selectedTracks => { },
            failure: null,
            ct);

    /// <summary>Replans recorded subtitle identity against the accepted inventory, never an outgoing index.</summary>
    public async Task<PlaybackStartResponse?> ReplanCurrentSubtitleAsync(
        double positionSeconds,
        CancellationToken ct = default)
        => await ReplanCurrentSubtitleForOwnerCoreAsync(positionSeconds, ct, null, null).ConfigureAwait(false);

    public Task<PlaybackStartResponse?> ReplanCurrentSubtitleForOwnerAsync(double positionSeconds,
        Func<PlaybackStartResponse, bool> canUseSession,
        Func<PlaybackStartResponse, PlaybackStartResponse, bool> tryAdoptSession, CancellationToken ct = default)
        => ReplanCurrentSubtitleForOwnerCoreAsync(positionSeconds, ct, canUseSession, tryAdoptSession);

    private async Task<PlaybackStartResponse?> ReplanCurrentSubtitleForOwnerCoreAsync(double positionSeconds,
        CancellationToken ct, Func<PlaybackStartResponse, bool>? canUseSession,
        Func<PlaybackStartResponse, PlaybackStartResponse, bool>? tryAdoptSession)
    {
        await _replanGuard.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var ownerSession = CurrentSession;
            if (canUseSession != null && (ownerSession == null || !canUseSession(ownerSession))) return null;
            lock (_trackIntentGate)
            {
                // An unmatched row is a superseded pick, not an explicit Off
                // request and not a failure of the healthy video transport.
                if (!_hasViewerSubtitle || _viewerSubtitle != null && MatchCurrentSubtitle() == null)
                    return null;
                // Even an acknowledged local choice needs a track_change when
                // the loaded video's composited subtitles differ from it.
                ++_subtitleRevision;
            }
            EnsureBufferingReplanOwner();
            return await ReplanCoreForOwnerAsync("track_change", positionSeconds, _qualityPreferenceV3,
                selectedTracks => { }, failure: null, ct,
                canUseSession == null ? null : () => ownerSession != null && canUseSession(ownerSession),
                tryAdoptSession == null ? null : response => ownerSession != null && tryAdoptSession(ownerSession, response)).ConfigureAwait(false);
        }
        finally
        {
            _replanGuard.Release();
        }
    }

    public Task<PlaybackStartResponse> ReplanSeekAsync(
        double positionSeconds,
        CancellationToken ct = default)
        => ReplanAsync(
            "seek_reanchor",
            positionSeconds,
            _qualityPreferenceV3,
            selectedTracks => { },
            failure: null,
            ct);

    public Task<PlaybackStartResponse> RecoverPlaybackFailureAsync(
        double positionSeconds,
        string classification,
        string? message = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        // A failed track-change request has not granted the viewer's choice.
        // Retry that change before considering the outgoing plan a failed route.
        // In particular, only track_change gives an omitted subtitle the meaning Off.
        if (message == "subtitle-switch-failed" && HasPendingSubtitleSelection())
            return ReplanAsync("track_change", positionSeconds, _qualityPreferenceV3,
                selectedTracks => { }, failure: null, ct);

        // The server already said this attempt is gone: neither reopen its URL nor replan it (official #5512).
        if (CurrentSessionMissing && _sessionId is { } missing)
            throw new PlaybackSessionMissingException(missing);

        // A byte-stream interruption does not invalidate codec/container support.
        // Replanning marks original_http as failed and unnecessarily escalates to
        // remux. Reopen the same executable direct plan at the requested position.
        if (classification == "playback_interrupted" &&
            CurrentSession is { CanSeekAnywhere: true } session &&
            PlaybackRecoveryPolicy.CanReloadCurrentDirectSession(
                PlaybackTransportPlanner.Plan(session).TransportKind, message ?? ""))
        {
            if (!ReferenceEquals(_directRecoverySession, session) ||
                positionSeconds >= _directRecoveryPosition + 30)
            {
                _directRecoverySession = session;
                _directRecoveryPosition = positionSeconds;
                _directRecoveryAttempts = 0;
            }
            if (_directRecoveryAttempts >= 3)
            {
                throw new PlaybackPlanTerminalException(
                    "direct_recovery_exhausted",
                    "Direct playback could not resume after three attempts. Retry to reopen it at your saved position.",
                    retryable: true);
            }
            _directRecoveryAttempts++;
            return Task.FromResult(session);
        }

        return RecoverByReplanAsync(
            positionSeconds,
            new PlaybackFailureV3
            {
                Classification = string.IsNullOrWhiteSpace(classification) ? "unknown" : classification,
                Message = message,
            },
            ct);
    }

    /// <summary>
    /// The recovery replan is the owned control check for a transport that recovers by replanning (official #5512,
    /// protocol v3 §6.2): its 404 means the attempt is gone (<see cref="PlaybackSessionMissingException"/>, so the player
    /// starts a replacement), a 5xx is retried for the same attempt a bounded number of times, and a final 410 still
    /// ends the session.
    /// </summary>
    private async Task<PlaybackStartResponse> RecoverByReplanAsync(double positionSeconds, PlaybackFailureV3? failure,
        CancellationToken ct)
    {
        var failedSession = CurrentSession;
        bool IsCurrentOwner() => !ct.IsCancellationRequested && ReferenceEquals(CurrentSession, failedSession) &&
            ReferenceEquals(_currentPlanV3, failedSession?.ProtocolPlan) &&
            string.Equals(_sessionId, failedSession?.SessionId, StringComparison.Ordinal);

        // A 5xx leaves the outcome uncertain. Keep other replans out until this
        // logical request has a result, without taking ownership of a successor.
        await _replanGuard.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            EnsureBufferingReplanOwner();
            // Reanchor a prepared stream without declaring its direct route failed or publishing progress.
            var response = await ReplanCoreForOwnerAsync(failure == null ? "seek_reanchor" : "failure_recovery", positionSeconds, _qualityPreferenceV3,
                selectedTracks => { }, failure, ct, IsCurrentOwner, tryAdopt: null, retryRecovery: true).ConfigureAwait(false);
            if (failure == null && ReferenceEquals(_directRecoverySession, failedSession) && response.SessionId == failedSession?.SessionId)
                _directRecoverySession = response; // Keep the same attempt's direct retry limit.
            return response;
        }
        finally
        {
            _replanGuard.Release();
        }
    }

    private const int RecoveryReplanRetries = 2;
    private static readonly TimeSpan RecoveryReplanRetryDelay = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Replans only when the server invalidated the plan that is still active.
    /// A late invalidation for an already-replaced plan is a successful no-op.
    /// </summary>
    public async Task<PlaybackStartResponse?> ReplanInvalidatedPlanAsync(
        string invalidatedPlanId,
        string reason,
        double positionSeconds,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(invalidatedPlanId);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);

        await _replanGuard.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_currentPlanV3 == null ||
                !string.Equals(_currentPlanV3.PlanId, invalidatedPlanId, StringComparison.Ordinal))
            {
                return null;
            }

            var classification = reason.Trim();
            if (classification.Length > 64)
                classification = classification[..64];
            return await ReplanCoreAsync(
                "failure_recovery",
                positionSeconds,
                _qualityPreferenceV3,
                selectedTracks => { },
                new PlaybackFailureV3
                {
                    Classification = classification,
                    Message = "The server invalidated this playback plan.",
                },
                ct).ConfigureAwait(false);
        }
        finally
        {
            _replanGuard.Release();
        }
    }

    private async Task<PlaybackStartResponse> ReplanAsync(
        string operation,
        double positionSeconds,
        string qualityPreference,
        Action<PlaybackSelectedTracksV3> mutateSelectedTracks,
        PlaybackFailureV3? failure,
        CancellationToken ct)
    {
        await _replanGuard.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Only track_change gives an omitted subtitle the meaning Off.
            EnsureBufferingReplanOwner();
            // Tell the server before quality_change, which preserves an omitted identity.
            if (operation == "quality_change" && NeedsExplicitSubtitleOff())
                await ReplanCoreAsync("track_change", positionSeconds, _qualityPreferenceV3,
                    selectedTracks => { }, null, ct).ConfigureAwait(false);
            return await ReplanCoreAsync(
                operation,
                positionSeconds,
                qualityPreference,
                mutateSelectedTracks,
                failure,
                ct).ConfigureAwait(false);
        }
        finally
        {
            _replanGuard.Release();
        }
    }

    private async Task<PlaybackStartResponse> ReplanCoreAsync(
        string operation,
        double positionSeconds,
        string qualityPreference,
        Action<PlaybackSelectedTracksV3> mutateSelectedTracks,
        PlaybackFailureV3? failure,
        CancellationToken ct,
        (PlaybackStartResponse Session, ApiIdentityContext Identity)? expectedOwner = null)
        => await ReplanCoreForOwnerAsync(operation, positionSeconds, qualityPreference, mutateSelectedTracks,
            failure, ct, expectedOwner is { } owner
                ? () => !ct.IsCancellationRequested && _apiClient.IsCurrentIdentityContext(owner.Identity) &&
                    ReferenceEquals(CurrentSession, owner.Session)
                : null, null).ConfigureAwait(false);

    private async Task<PlaybackStartResponse> ReplanCoreForOwnerAsync(string operation, double positionSeconds,
        string qualityPreference, Action<PlaybackSelectedTracksV3> mutateSelectedTracks,
        PlaybackFailureV3? failure, CancellationToken ct, Func<bool>? currentOwner,
        Func<PlaybackStartResponse, bool>? tryAdopt, bool inventoryRefresh = false, bool retryRecovery = false,
        bool pathFailure = false)
    {
        if (currentOwner?.Invoke() == false) throw new OperationCanceledException("Playback replan owner changed.", ct);
        var previousSession = CurrentSession;
        var identity = _apiClient.CaptureIdentityContext();
        var plan = _currentPlanV3
            ?? throw new InvalidOperationException("The active playback session does not have a protocol-v3 plan.");
        var sessionId = _sessionId
            ?? throw new InvalidOperationException("The playback session is no longer active.");
        if (CurrentSessionMissing) throw new PlaybackSessionMissingException(sessionId);
        var capabilities = _clientCapabilitiesV3
            ?? throw new InvalidOperationException("Playback capabilities are unavailable for replanning.");
        var context = _clientContextV3
            ?? throw new InvalidOperationException("Playback output context is unavailable for replanning.");
        var playbackAttemptId = _playbackAttemptIdV3
            ?? throw new InvalidOperationException("The playback attempt identity is unavailable.");

        var subtitleGrant = plan.SelectedTracks.Subtitle;
        if (subtitleGrant == null && CurrentSession is { } live && !string.IsNullOrWhiteSpace(live.SelectedSubtitleTrackId))
        {
            // Some plans grant only subtitle.track_id. A replan must not turn
            // that omission in selected_tracks into explicit Off.
            var matches = live.SubtitleUrls.Where(track => track.TrackId == live.SelectedSubtitleTrackId)
                .Take(2).ToArray();
            var index = live.SelectedSubtitleTrackIndex ?? (matches.Length == 1 ? (int?)matches[0].Index : null);
            if (index == null)
            {
                // Local inventory overlays can be incomplete or ambiguous. The
                // accepted plan is still authoritative for a unique grant ordinal.
                var canonical = plan.Subtitle.Inventory.Where(track => track.TrackId == live.SelectedSubtitleTrackId)
                    .Take(2).ToArray();
                if (canonical.Length == 1) index = canonical[0].CombinedIndex;
            }
            // Use a selection ordinal only when the accepted inventory resolves
            // it; an unresolved grant must be preserved by omission below.
            if (index is int grantedIndex && grantedIndex >= 0) subtitleGrant = new PlaybackTrackIdentityV3
            {
                Id = live.SelectedSubtitleTrackId,
                Index = grantedIndex,
            };
        }
        var selectedTracks = new PlaybackSelectedTracksV3
        {
            Audio = plan.SelectedTracks.Audio == null ? null : new PlaybackTrackIdentityV3
            {
                Id = plan.SelectedTracks.Audio.Id,
                Index = plan.SelectedTracks.Audio.Index,
            },
            Subtitle = subtitleGrant == null ? null : new PlaybackTrackIdentityV3
            {
                Id = subtitleGrant.Id,
                Index = subtitleGrant.Index,
            },
        };
        long subtitleRevision, audioRevision;
        bool keepSubtitleOff;
        lock (_trackIntentGate)
        {
            subtitleRevision = ApplyLocalSubtitleIntent(selectedTracks, operation);
            audioRevision = ApplyLocalAudioIntent(selectedTracks, operation);
            mutateSelectedTracks(selectedTracks);
            keepSubtitleOff = _hasViewerSubtitle && _viewerSubtitle == null;
            // quality_change applies explicit track picks but preserves an omitted
            // subtitle. Keep the current quality preference and audio intent without
            // inventing a subtitle ordinal or turning an unresolved grant Off.
            if (operation == "track_change" &&
                subtitleGrant == null && selectedTracks.Subtitle == null &&
                !string.IsNullOrWhiteSpace(CurrentSession?.SelectedSubtitleTrackId) && !NeedsExplicitSubtitleOff())
            {
                operation = "quality_change";
            }
        }

        // A lost direct path is a path failure, not a recipe failure (app rule 6): the plan that was playing stays eligible.
        var recoveryAttempt = failure == null ? null
            : pathFailure ? _recoveryAttemptHistory.Snapshot()
            : _recoveryAttemptHistory.PrepareFailure(plan.PlanAttemptKey);
        var request = new PlaybackReplanRequestV3
        {
            Operation = operation,
            PlaybackAttemptId = playbackAttemptId,
            ReplanRequestId = Guid.NewGuid().ToString(),
            FailedPlanId = plan.PlanId,
            PlanAttemptId = _planAttemptIdV3 ?? Guid.NewGuid().ToString(),
            PlanAttemptKey = plan.PlanAttemptKey,
            AttemptedPlanKeys = recoveryAttempt?.AttemptedPlanKeys.ToList() ?? [],
            AttemptCount = recoveryAttempt?.AttemptCount ?? 1,
            QualityPreference = qualityPreference,
            BandwidthCapKbps = _bandwidthCapKbpsV3,
            PositionSeconds = Math.Clamp(positionSeconds, 0, 31_536_000),
            Metered = false,
            SelectedTracks = selectedTracks,
            Failure = failure,
            ClientCapabilities = capabilities,
            ClientPlaybackContext = context,
        };

        ConfigureConnectionReplan(request, inventoryRefresh);
        if (request.BandwidthEstimateSource != null && previousSession?.DirectTransport is { IsUnavailable: true })
        {
            // The server records a sourced estimate as the connection's limit, and none is learned from a lost path
            // (dc-api.md rule 9). A kept step-down estimate has no source: every later replan repeats it, this one too.
            request.BandwidthEstimateKbps = null;
            request.BandwidthEstimateSource = null;
            request.ObservedThroughputKbps = null;
        }
        request.MediaTransport = ReplanMediaTransport(operation, inventoryRefresh, forceRegular: pathFailure);
        // Any replan can swap the server's HLS input before its response arrives.
        // Under _replanGuard a refusal can undo only this request's invalidation.
        var invalidateCopy = plan.Delivery == "server_remux_hls" && previousSession != null &&
            !ReferenceEquals(previousSession, _uncertainCopySession);
        if (invalidateCopy) _uncertainCopySession = previousSession;
        PlaybackDecisionResponseV3 decision;
        for (var attempt = 1; ; attempt++)
        {
            if (retryRecovery && currentOwner?.Invoke() == false)
                throw new OperationCanceledException("Playback replan owner changed.", ct);
            try
            {
                // Retry the exact request, including its replan ID and failed plan.
                decision = await _playbackApi.ReplanPlaybackV3Async(sessionId, request, ct,
                    outageOwner: pathFailure ? currentOwner : null).ConfigureAwait(false);
                break;
            }
            catch (Exception ex) when (invalidateCopy && attempt == 1 && ex is
                ApiException { ReplanPreservedTransport: true } or
                OperationCanceledException { InnerException: ApiException { ReplanPreservedTransport: true } })
            {
                _uncertainCopySession = null;
                throw;
            }
            // A final 410 must not fall through to a fresh start: the session is over.
            catch (Exception ex) when (PlaybackSessionEndRules.Classify(ex) != null)
            {
                // Choice ownership gates adoption, not a final answer for the attempt.
                // EndSession checks the captured ID and ignores a replaced session.
                throw EndSession(sessionId, ex);
            }
            catch (Exception ex) when (retryRecovery && PlaybackSessionEndRules.IsSessionMissing(ex))
            {
                RecordMissingSession(sessionId);
                throw new PlaybackSessionMissingException(sessionId, ex);
            }
            catch (ApiException ex) when (retryRecovery && ex.StatusCode >= 500 &&
                ex is not { StatusCode: 503, ErrorCode: "dependency_unavailable", RetryAfterSeconds: not null })
            {
                ct.ThrowIfCancellationRequested();
                if (currentOwner?.Invoke() == false)
                    throw new OperationCanceledException("Playback replan owner changed.", ct);
                if (attempt > RecoveryReplanRetries) throw;
                LogToStateTrace($"Recovery replan answered {ex.StatusCode}; retrying the same attempt ({attempt}/{RecoveryReplanRetries}).");
                await Task.Delay(RecoveryReplanRetryDelay * attempt, ct).ConfigureAwait(false);
            }
        }
        PlaybackStartRequestV3? replacement = null;
        PlaybackDecisionResponseV3? replacementStart = null;
        DirectConnections.DirectMediaSessionTransport? bound = null;
        var retirementStarted = false;
        var retirementConfirmed = false;
        bool OwnsReplacement() => !ct.IsCancellationRequested && _apiClient.IsCurrentIdentityContext(identity) &&
            ReferenceEquals(CurrentSession, previousSession) && _sessionId == sessionId &&
            !CurrentSessionEnded && currentOwner?.Invoke() != false;

        void CommitHistory()
        {
            if (replacement != null || recoveryAttempt == null) _recoveryAttemptHistory.Reset();
            else if (!pathFailure) _recoveryAttemptHistory.CommitFailure(recoveryAttempt);
        }
        void Publish(PlaybackStartResponse accepted, string streamUrl)
        {
            _currentPlanV3 = decision.PlaybackPlan;
            _planAttemptIdV3 = Guid.NewGuid().ToString();
            _qualityPreferenceV3 = qualityPreference;
            _sessionId = accepted.SessionId;
            CurrentSession = accepted;
            AcknowledgeGrantedSubtitleIntent(subtitleRevision);
            AcknowledgeAudioIntent(audioRevision);
            _lastReportedPosition = Math.Max(0, accepted.Position);
            StreamUrl = streamUrl;
            if (replacement != null)
            {
                _playbackAttemptIdV3 = replacement.PlaybackAttemptId;
                AcceptConnectionFeatures(replacement, retainMultipartSource: true);
                SessionRetirementPending = false;
                StartProgressReporting();
            }
            else if (pathFailure && accepted.SessionId == sessionId && !SessionRetirementPending &&
                !CurrentSessionEnded && !CurrentSessionMissing)
            {
                // The fallback owns recovery, so a keepalive failure during its retries cannot start another one.
                _consecutiveProgressFailures = 0;
                if (_progressTimer == null) StartProgressReporting();
            }
        }
        PlaybackStartResponse response;
        try
        {
            if (RequiresReplayReplacement(decision))
            {
                if (!OwnsReplacement()) throw new OperationCanceledException("Playback replan owner changed.", ct);
                replacement = new PlaybackStartRequestV3
                {
                    ClientFeatures = _connectionFeatures.ToList(),
                    FileId = plan.EffectiveMediaFileId,
                    AllowAlternateVersions = false,
                    ProfileId = identity.ProfileId ?? "",
                    StartPosition = request.PositionSeconds,
                    QualityPreference = request.QualityPreference,
                    BandwidthCapKbps = request.BandwidthCapKbps,
                    BandwidthEstimateKbps = request.BandwidthEstimateKbps,
                    BandwidthEstimateSource = request.BandwidthEstimateSource,
                    ObservedThroughputKbps = request.ObservedThroughputKbps,
                    LearnedLimit = request.LearnedLimit,
                    AudioTrackId = selectedTracks.Audio?.Id,
                    AudioTrackIndex = selectedTracks.Audio?.Index,
                    // START accepts a track ID on its own. An omitted pick
                    // instead asks for Auto, not the old attempt's grant.
                    SubtitleTrackId = keepSubtitleOff ? null : selectedTracks.Subtitle?.Id ?? previousSession?.SelectedSubtitleTrackId,
                    SubtitleTrackIndex = keepSubtitleOff ? null : selectedTracks.Subtitle?.Index,
                    ProgressPersistence = _progressPersistenceV3,
                    Origin = ForChannel ? "tv" : null,
                    MediaTransport = ReplacementMediaTransport(request.MediaTransport),
                    ClientCapabilities = capabilities,
                    ClientPlaybackContext = context,
                };

                // A caller canceled while waiting for progress leaves the
                // outgoing session and its keepalive untouched.
                await _progressGuard.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    lock (_trackIntentGate)
                    {
                        if (!OwnsReplacement() || SessionRetirementPending)
                            throw new OperationCanceledException("Playback replan owner changed.", ct);
                        SessionRetirementPending = true;
                        retirementStarted = true;
                        StopProgressReporting();
                    }
                    // Retire this exact session before starting, even at a
                    // one-stream limit. A superseding seek can't cancel DELETE.
                    using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                    try { await _playbackApi.StopPlaybackAsync(sessionId, stop.Token).ConfigureAwait(false); }
                    catch (Exception ex) when (PlaybackSessionEndRules.IsSessionMissing(ex)) { }
                    catch (Exception ex) when (PlaybackSessionEndRules.Classify(ex) != null) { throw EndSession(sessionId, ex); }
                    retirementConfirmed = true;
                }
                finally { _progressGuard.Release(); }

                if (!OwnsReplacement()) throw new OperationCanceledException("Playback replan owner changed.", ct);
                // Once dispatched, read the bounded START outcome so a canceled
                // owner can retire a playable allocation rather than lose its ID.
                using var start = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                decision = replacementStart = await StartWithReplayReplacementAsync(replacement, start.Token, identity, OwnsReplacement, ct)
                    .ConfigureAwait(false);
                playbackAttemptId = replacement.PlaybackAttemptId;
                if (!OwnsReplacement()) throw new OperationCanceledException("Playback replan owner changed.", ct);
                if (keepSubtitleOff && decision is { Outcome: "playable", PlaybackPlan: { } startedPlan } &&
                    startedPlan.Subtitle.Mode != "off")
                {
                    decision = await ReconcileReplayReplacementSubtitleOffAsync(replacement, decision, request.PositionSeconds, ct)
                        .ConfigureAwait(false);
                }
            }
            lock (_trackIntentGate)
            {
                // A switch can retire a seek after the response arrives while
                // this decision is waiting to publish its inventory.
                if (operation == "seek_reanchor") ct.ThrowIfCancellationRequested();
                if (replacement != null ? !OwnsReplacement() : currentOwner?.Invoke() == false)
                    throw new OperationCanceledException("Playback replan owner changed.", ct);
                response = AdoptProtocolV3Decision(decision, playbackAttemptId, request.QualityPreference, request.BandwidthCapKbps);
                var streamUrl = PlaybackDeliveryUrl.Resolve(_apiClient.BaseUrl, response.StreamUrl);
                BindMediaTransport(response, previousSession);
                if (!ReferenceEquals(response.DirectTransport, previousSession?.DirectTransport)) bound = response.DirectTransport;
                if (tryAdopt != null)
                {
                    var outgoing = CurrentSession;
                    CurrentSession = response;
                    var adopted = false;
                    try
                    {
                        adopted = tryAdopt(response);
                        if (!adopted) throw new OperationCanceledException("Subtitle owner retired before publication.", ct);
                    }
                    finally { if (!adopted) CurrentSession = outgoing; }
                }
                CommitHistory();
                Publish(response, streamUrl);
                bound = null;
                RetireMediaTransport(previousSession, response);
            }
        }
        catch (Exception ex)
        {
            bound?.Retire();
            // Only an explicit v3 refusal leaves the original plan authoritative. A malformed
            // response also throws PlaybackPlanTerminalException, but may hide a committed plan.
            if (replacement == null && ex is PlaybackPlanTerminalException terminal &&
                decision is { ProtocolVersion: 3, Outcome: "adaptation_unavailable", PlaybackPlan: null, Terminal: not null } &&
                terminal.Reason is not ("session_expired" or "replacement_required"))
            {
                terminal.ReplanPreservedTransport = true;
                if (invalidateCopy) _uncertainCopySession = null;
            }
            if (replacementStart != null) await RetireUnadoptedStartAsync(replacementStart).ConfigureAwait(false);
            var signalRecovery = false;
            if (retirementStarted)
            {
                lock (_trackIntentGate)
                {
                    if (_sessionId == sessionId && ReferenceEquals(CurrentSession, previousSession))
                    {
                        // Even a failed DELETE may have committed, and the API
                        // has frozen its stop body. Keep the metadata for fresh-
                        // attempt recovery, not progress or another replan.
                        if (!CurrentSessionEnded)
                        {
                            RecordMissingSession(sessionId, "replay replacement began stopping it");
                            // The old stream might still play after an uncertain
                            // stop, so mpv may not signal the need for recovery.
                            signalRecovery = !retirementConfirmed && _apiClient.IsCurrentIdentityContext(identity);
                        }
                        StreamUrl = null;
                        SessionRetirementPending = false;
                    }
                }
            }
            if (signalRecovery && _sessionId == sessionId)
            {
                try { ProgressReportingFailed?.Invoke("Playback session retirement could not be confirmed."); } catch { }
            }
            throw;
        }
        _ = RecordRouteEventAsync(response, "plan_selected");
        LogToStateTrace(
            $"Replan v3: operation={operation}, requested_quality={qualityPreference}, active_quality={response.ActiveQuality}, plan={response.PlanId}, delivery={response.Delivery}, position={response.Position:F1}");
        return response;
    }

    private async Task<PlaybackDecisionResponseV3> ReconcileReplayReplacementSubtitleOffAsync(PlaybackStartRequestV3 start,
        PlaybackDecisionResponseV3 decision, double position, CancellationToken ct)
    {
        // START has no explicit Off; only track_change clears a subtitle. Do
        // this on the new attempt before any caller can load a mismatched plan.
        var plan = decision.PlaybackPlan!;
        var sessionId = string.IsNullOrWhiteSpace(plan.SessionId) ? decision.SessionId ?? "" : plan.SessionId;
        var refined = await _playbackApi.ReplanPlaybackV3Async(sessionId, new PlaybackReplanRequestV3
        {
            Operation = "track_change",
            ClientFeatures = start.ClientFeatures.ToList(),
            PlaybackAttemptId = start.PlaybackAttemptId,
            FailedPlanId = plan.PlanId,
            PlanAttemptId = Guid.NewGuid().ToString(),
            PlanAttemptKey = plan.PlanAttemptKey,
            QualityPreference = start.QualityPreference,
            BandwidthCapKbps = start.BandwidthCapKbps,
            BandwidthEstimateKbps = start.BandwidthEstimateKbps,
            LearnedLimit = BufferingQualityMode == "never" || IgnoreConnectionMeasurements ? "ignore" : null,
            // The new attempt keeps the transport its start answered (omitted when the start omitted it).
            MediaTransport = start.MediaTransport == null ? null : DirectConnections.DirectMediaTransportValues.Normalize(plan.MediaTransport),
            PositionSeconds = position,
            SelectedTracks = new() { Audio = plan.SelectedTracks.Audio },
            ClientCapabilities = start.ClientCapabilities,
            ClientPlaybackContext = start.ClientPlaybackContext,
        }, ct).ConfigureAwait(false);
        if (refined is { Outcome: "playable", PlaybackPlan.Subtitle.Mode: not "off" })
            throw new InvalidOperationException("The replacement playback plan did not turn subtitles off.");
        return refined;
    }

    /// <summary>
    /// Starts a replacement session before retiring the active one. This mirrors
    /// the current WebUI handoff: the old stream remains usable until the server
    /// has accepted the new session, so version and quality switches do not sit
    /// behind synchronous history/scrobble cleanup on DELETE. An account-limit
    /// refusal instead retires the outgoing session and retries once.
    /// </summary>
    public Task<PlaybackStartResponse> StartReplacementSessionAsync(
        int fileId,
        double startPosition,
        bool forceStartPosition = true,
        int? audioTrackIndex = null,
        bool forceDirectAudioSelection = false,
        double? previousFinalPosition = null,
        string? qualityPreference = null,
        CancellationToken ct = default)
        => StartReplacementSessionCoreAsync(fileId, startPosition, forceStartPosition, audioTrackIndex,
            forceDirectAudioSelection, previousFinalPosition, qualityPreference, onSessionAdopted: null, ct);

    /// <summary>
    /// Reports each adopted response before awaiting a subtitle refinement, so
    /// the caller can retain its own busy ownership even if that refinement is canceled.
    /// </summary>
    public Task<PlaybackStartResponse> StartOwnedReplacementSessionAsync(
        int fileId,
        double startPosition,
        Action<PlaybackStartResponse> onSessionAdopted,
        bool forceStartPosition = true,
        int? audioTrackIndex = null,
        bool forceDirectAudioSelection = false,
        double? previousFinalPosition = null,
        string? qualityPreference = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(onSessionAdopted);
        return StartReplacementSessionCoreAsync(fileId, startPosition, forceStartPosition, audioTrackIndex,
            forceDirectAudioSelection, previousFinalPosition, qualityPreference, onSessionAdopted, ct);
    }

    private async Task<PlaybackStartResponse> StartReplacementSessionCoreAsync(
        int fileId,
        double startPosition,
        bool forceStartPosition,
        int? audioTrackIndex,
        bool forceDirectAudioSelection,
        double? previousFinalPosition,
        string? qualityPreference,
        Action<PlaybackStartResponse>? onSessionAdopted,
        CancellationToken ct)
    {
        var previousPreparation = _roomPreparation;
        if (previousPreparation != null && CurrentSession?.MediaFileId != fileId)
            throw new InvalidOperationException("A room preparation cannot change the selected file.");
        var owner = _apiClient.CaptureIdentityContext();
        var previousSessionId = _sessionId;
        var previousSession = CurrentSession;
        var retiringTranscode = previousSession?.PlayMethod == "transcode";
        CaptureReplacementSubtitleIntent();
        audioTrackIndex ??= ReplacementAudioIndex(fileId);
        var clientProgress = _progressPersistenceV3 == "client";
        var replacementIntent = SupportsMultipartTimeline ? VideoStartIntent.FilePosition : (VideoStartIntent?)null;
        async Task<PlaybackStartResponse> StartReplacementAsync()
        {
            Task<PlaybackStartResponse> Open(WatchPartyPreparation? preparation) => StartSessionAsync(
                fileId, startPosition, forceStartPosition, audioTrackIndex, forceDirectAudioSelection,
                disableProgressPersistence: clientProgress,
                qualityPreference: qualityPreference, ct: ct, preserveTrackIntent: true,
                expectedIdentityContext: owner, watchPartyPreparation: preparation, videoStartIntent: replacementIntent);

            var preparing = previousPreparation == _releasedPreparation ? null : previousPreparation;
            try { return await Open(preparing).ConfigureAwait(false); }
            catch (ApiException ex) when (ex.StatusCode == 409 && preparing != null &&
                preparing == _releasedPreparation && !ct.IsCancellationRequested &&
                _apiClient.IsCurrentIdentityContext(owner) && _sessionId == previousSessionId)
            {
                // The server released this transition while its replacement was in flight.
                return await Open(null).ConfigureAwait(false);
            }
        }

        PlaybackStartResponse response;
        try
        {
            response = await StartReplacementAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (
            !ct.IsCancellationRequested && _apiClient.IsCurrentIdentityContext(owner) &&
            !string.IsNullOrWhiteSpace(previousSessionId) &&
            ReferenceEquals(CurrentSession, previousSession) &&
            string.Equals(_sessionId, previousSessionId, StringComparison.Ordinal) &&
            ((ex is ApiException api && api.StatusCode == 429 &&
                PlaybackFailureDescription.IsAccountLimitReason(api.ErrorCode, includeTranscode: retiringTranscode)) ||
             (ex is PlaybackPlanTerminalException terminal && terminal.Retryable &&
                PlaybackFailureDescription.IsAccountLimitReason(terminal.Reason, includeTranscode: retiringTranscode))))
        {
            // Only our outgoing session can release a slot here. Other limits
            // and a second refusal propagate normally, without a retry loop.
            var retired = await TryRetireSessionAsync(previousFinalPosition ?? startPosition, ct: ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (!_apiClient.IsCurrentIdentityContext(owner))
                throw new OperationCanceledException("Playback owner changed.", ct);
            if (!retired)
                throw;
            if (_sessionId != null)
                throw new OperationCanceledException("Playback owner changed.", ct);
            previousSessionId = null;
            response = await StartReplacementAsync().ConfigureAwait(false);
        }

        onSessionAdopted?.Invoke(response);
        if (!_apiClient.IsCurrentIdentityContext(owner) || !ReferenceEquals(CurrentSession, response))
            throw new OperationCanceledException("Playback owner changed.", ct);

        if (!string.IsNullOrWhiteSpace(previousSessionId) &&
            !string.Equals(previousSessionId, response.SessionId, StringComparison.Ordinal))
        {
            _ = RetireSupersededSessionAsync(
                previousSessionId,
                previousPreparation != null ? double.NaN : Math.Max(0, previousFinalPosition ?? startPosition));
        }

        // Start omission means Auto, not Off. Reconcile any different grant
        // through the established track_change contract before loading video
        // (including burned-in subtitles). Only this plan's inventory supplies
        // positional indices; watch-detail indices never go on the wire here.
        if (HasPendingSubtitleSelection())
        {
            var acceptedStart = response;
            var subtitleRevision = CaptureSubtitleRevision();
            try
            {
                await _replanGuard.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    // The gate can outlive this replacement. Never apply its
                    // pending choice to a session adopted while it was queued.
                    if (!_apiClient.IsCurrentIdentityContext(owner) || !ReferenceEquals(CurrentSession, response))
                        throw new OperationCanceledException("Playback owner changed.", ct);
                    EnsureBufferingReplanOwner();
                    response = await ReplanCoreAsync("track_change", response.Position, _qualityPreferenceV3,
                        selectedTracks => { }, failure: null, ct, expectedOwner: (response, owner)).ConfigureAwait(false);
                }
                finally { _replanGuard.Release(); }
            }
            catch (Exception ex) when (ex is not PlaybackSessionEndedException && !CurrentSessionEnded &&
                !ct.IsCancellationRequested && _apiClient.IsCurrentIdentityContext(owner) &&
                ReferenceEquals(CurrentSession, response))
            {
                // The start was already accepted. A rejected subtitle refinement
                // (including a request timeout) must not fail that playable plan.
                // Local tracks/Off can still execute on load. For composited
                // pixels, load the grant instead, retaining identity for a later
                // replacement without retrying this failed choice on FILE_LOADED.
                if (response.IsSubtitleBurnedIn)
                    AcknowledgeSubtitleIntent(subtitleRevision);
                response.SubtitleReconciliationFailed = true;
                LogToStateTrace($"Replacement subtitle reconciliation failed; keeping accepted plan {response.PlanId}: {ex.Message}");
            }
            if (!ReferenceEquals(response, acceptedStart))
                onSessionAdopted?.Invoke(response);

        }

        return response;
    }

    private async Task RetireSupersededSessionAsync(string sessionId, double finalPosition)
    {
        if (double.IsFinite(finalPosition))
        {
            try
            {
                using var progressCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await _playbackApi.ReportProgressAsync(
                    sessionId,
                    finalPosition,
                    false,
                    progressCts.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                LocalLog.AppendLine(
                    "progress_error.txt",
                    $"Superseded session final progress failed: {ex.Message}");
            }
        }

        try
        {
            // Server stop finalization includes database history, session sync,
            // and provider scrobbling. It can legitimately outlive the visual
            // handoff, so keep it off the playback-start critical path.
            using var stopCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await _playbackApi.StopPlaybackAsync(sessionId, stopCts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LocalLog.AppendLine(
                "progress_error.txt",
                $"Superseded playback session cleanup failed: {ex.Message}");
        }
    }

    public void UpdatePosition(double position, bool isPaused)
    {
        lock (_sampleGate)
        {
            if (isPaused && !_isPaused) _pauseNumber = Interlocked.Increment(ref s_pauseNumbers);
            _lastReportedPosition = position;
            _isPaused = isPaused;
        }
    }

    private readonly record struct ProgressSample(double Position, bool IsPaused, long PauseNumber);

    // Taken as the report is sent, not as it is answered: a later pause must not lend its number to this report.
    private ProgressSample CaptureSample()
    {
        lock (_sampleGate) return new(_lastReportedPosition, _isPaused, _isPaused ? _pauseNumber : 0);
    }

    /// <summary>Sends one report. Null when the server kept a newer sample without saying which.</summary>
    private async Task<AcceptedProgressReport?> SendProgressAsync(string sessionId, ProgressSample sample, CancellationToken ct)
    {
        var receipt = await _playbackApi.ReportProgressAsync(sessionId, sample.Position, sample.IsPaused, ct).ConfigureAwait(false);
        if (receipt.Outcome != "stale_sample") return new(sessionId, receipt.Accepted?.Position ?? sample.Position, sample.IsPaused, sample.PauseNumber);
        // The server holds a newer sample than this one, and that is the one later requests are held to. Its pause is this
        // report's only when both are of a pause.
        return receipt.Accepted is { } kept
            ? new(sessionId, kept.Position, kept.IsPaused, kept.IsPaused && sample.IsPaused ? sample.PauseNumber : 0) : null;
    }

    private void RaiseProgressAccepted(AcceptedProgressReport? report)
    {
        if (report == null) return;
        try { ProgressAccepted?.Invoke(report); }
        catch (Exception ex) { LocalLog.AppendLine("progress_error.txt", $"Accepted progress handler failed: {ex.GetType().Name}"); }
    }

    /// <summary>
    /// Reports the position a request is about, and returns once the server has accepted it. Unlike
    /// <see cref="ReportProgressNowAsync"/> this report is always sent: it is never folded into another caller's. Throws
    /// <see cref="PlaybackPositionException"/> when there is no session to report to.
    /// </summary>
    public async Task<AcceptedProgressReport> ReportCurrentPositionAsync(double position, bool isPaused, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!double.IsFinite(position)) throw new PlaybackPositionException("There is no playback position to report.");
        var sessionId = _sessionId;
        UpdatePosition(position, isPaused);
        var sample = new ProgressSample(position, isPaused, isPaused ? PauseNumber : 0);
        AcceptedProgressReport? accepted;
        await _progressGuard.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (sessionId == null || sessionId != _sessionId || RoomPreparationPending || SessionRetirementPending || CurrentSessionMissing)
                throw new PlaybackPositionException("There is no playback session to report to.");
            accepted = await SendProgressAsync(sessionId, sample, ct).ConfigureAwait(false);
            _consecutiveProgressFailures = 0;
        }
        catch (Exception ex) when (sessionId != null && PlaybackSessionEndRules.Classify(ex) != null) { throw EndSession(sessionId, ex); }
        catch (Exception ex) when (sessionId != null && PlaybackSessionEndRules.IsSessionMissing(ex))
        {
            RecordMissingSession(sessionId);
            throw;
        }
        finally { _progressGuard.Release(); }
        RaiseProgressAccepted(accepted);
        return accepted ?? throw new PlaybackPositionException("The server kept a newer position.");
    }

    public async Task ReportProgressNowAsync(
        double position,
        bool isPaused,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        UpdatePosition(position, isPaused);
        if (RoomPreparationPending) return;
        // Scrubbing and repeated skips queue one report per seek, and each
        // queued report sends the latest position anyway. The next eligible
        // waiter sends the latest state. A canceled waiter must not
        // suppress a report that another caller can still deliver.
        Interlocked.Exchange(ref _immediateProgressPending, 1);
        await _progressGuard.WaitAsync(ct).ConfigureAwait(false);
        string? sessionId = null;
        AcceptedProgressReport? accepted;
        try
        {
            if (Interlocked.Exchange(ref _immediateProgressPending, 0) == 0)
                return;
            sessionId = _sessionId;
            if (sessionId == null || RoomPreparationPending || SessionRetirementPending || CurrentSessionMissing)
                return;
            accepted = await SendProgressAsync(sessionId, CaptureSample(), ct).ConfigureAwait(false);
            _consecutiveProgressFailures = 0;
        }
        catch (Exception ex) when (sessionId != null && PlaybackSessionEndRules.Classify(ex) != null)
        {
            // A pause, resume, seek or leave flush that learns the session ended reports it like a periodic report
            // would (official #5225). Nothing is re-armed: there is no session left to report to.
            throw EndSession(sessionId, ex);
        }
        catch (Exception ex)
        {
            // A 404 says the attempt is gone; the check before a reopen reads it, even when this report carried that check.
            if (sessionId != null && PlaybackSessionEndRules.IsSessionMissing(ex)) RecordMissingSession(sessionId);
            Interlocked.Exchange(ref _immediateProgressPending, 1);
            throw;
        }
        finally
        {
            _progressGuard.Release();
        }
        RaiseProgressAccepted(accepted);
    }

    /// <summary>
    /// One session check before a recovery that would reopen the same stream or start a fresh attempt without asking the
    /// server first (official protocol v3 §6.3: a media request answers 410 playback_session_ended even when the paused
    /// timeout ended the session, so only a session request learns why). Throws <see cref="PlaybackSessionEndedException"/>
    /// when the server ended the session, and <see cref="PlaybackSessionMissingException"/> when it answered 404: the
    /// attempt is gone, so the caller starts a replacement instead of reopening its URL (official #5512). An attempt
    /// a replay replacement tried to retire also cannot be reopened. A failed progress post other than those typed ends
    /// answers nothing, and recovery keeps the same attempt as before. During room preparation a replan replaces
    /// the progress post; the caller must load the returned plan rather than the outgoing URL.
    /// </summary>
    public async Task<PlaybackStartResponse?> ConfirmSessionAsync(CancellationToken ct = default, double? positionSeconds = null)
    {
        var sessionId = _sessionId;
        if (sessionId == null || SessionRetirementPending) return null;
        ThrowIfSessionEnded(sessionId);
        if (string.Equals(Volatile.Read(ref _missingSessionId), sessionId, StringComparison.Ordinal))
            throw new PlaybackSessionMissingException(sessionId);
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bounded.CancelAfter(TimeSpan.FromSeconds(5));
        if (RoomPreparationPending)
        {
            // Do not post progress for an unpublished room. A transient failure
            // proves neither expiry nor replacement of this direct attempt.
            var attempt = CurrentSession;
            try
            {
                return await RecoverByReplanAsync(positionSeconds ?? _lastReportedPosition, null, bounded.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ReferenceEquals(attempt, CurrentSession) &&
                (ex is HttpRequestException or IOException or TimeoutException or
                    ApiException { StatusCode: 408 or 429 or >= 500 } ||
                    ex is OperationCanceledException && bounded.IsCancellationRequested))
            {
                ct.ThrowIfCancellationRequested();
                ThrowIfSessionEnded(sessionId);
                if (CurrentSessionMissing) throw new PlaybackSessionMissingException(sessionId);
                if (!ReferenceEquals(attempt, CurrentSession) || SessionRetirementPending)
                    throw new OperationCanceledException("Prepared session changed.", ct);
                return null;
            }
        }
        try { await ReportProgressNowAsync(_lastReportedPosition, _isPaused, bounded.Token).ConfigureAwait(false); }
        catch (PlaybackSessionEndedException) { throw; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { LocalLog.AppendLine("progress_error.txt", $"Session check before recovery failed: {ex.Message}"); }
        // A concurrent report may have carried this check and learned the end itself.
        ThrowIfSessionEnded(sessionId);
        if (string.Equals(Volatile.Read(ref _missingSessionId), sessionId, StringComparison.Ordinal))
            throw new PlaybackSessionMissingException(sessionId);
        return null;
    }

    /// <summary>Check a captured session for a recorded server end without sending another request.</summary>
    public void ThrowIfSessionEnded(string sessionId)
    {
        if (string.Equals(Volatile.Read(ref _endedSessionId), sessionId, StringComparison.Ordinal))
            throw new PlaybackSessionEndedException(sessionId, _endedReason);
    }

    /// <summary>Whether the current attempt cannot be reused: it answered 404 or a replay replacement tried to stop it.</summary>
    public bool CurrentSessionMissing => _sessionId is { } current &&
        string.Equals(Volatile.Read(ref _missingSessionId), current, StringComparison.Ordinal);

    private void RecordMissingSession(string sessionId, string reason = "server returned 404")
    {
        // A late answer for a session already replaced says nothing about the replacement.
        if (!string.Equals(_sessionId, sessionId, StringComparison.Ordinal) ||
            string.Equals(Interlocked.Exchange(ref _missingSessionId, sessionId), sessionId, StringComparison.Ordinal)) return;
        LogToStateTrace($"Session {sessionId} cannot be reused: {reason}.");
    }

    /// <summary>
    /// A session end another channel learned (the control socket's ticket mint, official #5180). It ends the session as a
    /// progress report's 410 would, and only when <paramref name="sessionId"/> is still the current session.
    /// </summary>
    public void ReportServerEnd(string sessionId, PlaybackSessionEndReason reason) =>
        EndSession(sessionId, new PlaybackSessionEndedException(sessionId, reason));

    /// <summary>Whether the server ended the current session (a 410 on one of its requests).</summary>
    public bool CurrentSessionEnded => _sessionId is { } current && string.Equals(Volatile.Read(ref _endedSessionId), current, StringComparison.Ordinal);

    /// <summary>
    /// The typed end for a session request the server answered 410 for. Reporting stops and <see cref="SessionEnded"/>
    /// fires only while that session is still the current one, and only once for it; a late answer for a replaced session
    /// still ends its own request but never the replacement.
    /// </summary>
    private PlaybackSessionEndedException EndSession(string sessionId, Exception error)
    {
        var reason = PlaybackSessionEndRules.Classify(error) ?? PlaybackSessionEndReason.Ended;
        var ended = error as PlaybackSessionEndedException ?? new PlaybackSessionEndedException(sessionId, reason, error);
        if (!string.Equals(_sessionId, sessionId, StringComparison.Ordinal))
        {
            LogToStateTrace($"Ignored a late session end ({reason}) for replaced session {sessionId}.");
            return ended;
        }
        // The first answer names the reason; a later one for the same session neither changes it nor fires again.
        if (string.Equals(Volatile.Read(ref _endedSessionId), sessionId, StringComparison.Ordinal)) return ended;
        _endedReason = reason;
        if (string.Equals(Interlocked.Exchange(ref _endedSessionId, sessionId), sessionId, StringComparison.Ordinal))
            return ended;
        StopProgressReporting();
        LogToStateTrace($"Session {sessionId} ended by the server ({reason}).");
        try { SessionEnded?.Invoke(sessionId, reason); } catch { }
        return ended;
    }

    public LiveSessionStop StopChannelSession(double? position = null)
    {
        // Preparation can have retired a playable decision before it ever became CurrentSession.
        if (_sessionId is not { } id)
            return _channelStartRetirement ?? new LiveSessionStop(static () => Task.CompletedTask);

        var retry = _playbackApi.CaptureStopRetry(id);
        static async Task ConfirmAsync(Task<bool> result)
        {
            if (!await result.ConfigureAwait(false))
                throw new InvalidOperationException("The scheduled program stop was not confirmed.");
        }
        return new(ConfirmAsync(StopSessionAsync(position, isPaused: true)), retry);
    }

    public Task<bool> StopSessionAsync(
        double? finalPosition = null,
        bool? isPaused = null,
        CancellationToken ct = default)
        => StopSessionCoreAsync(finalPosition, isPaused, ct, preserveOnFailure: false);

    /// <summary>
    /// Returns true only after the server acknowledges retirement. An uncertain
    /// stop retains the identity so a later replacement can retry the same stop.
    /// Its transport must not be treated as a still-active playback session.
    /// </summary>
    public Task<bool> TryRetireSessionAsync(
        double? finalPosition = null,
        bool? isPaused = null,
        CancellationToken ct = default)
        => StopSessionCoreAsync(finalPosition, isPaused, ct, preserveOnFailure: true);

    private async Task<bool> StopSessionCoreAsync(
        double? finalPosition,
        bool? isPaused,
        CancellationToken ct,
        bool preserveOnFailure)
    {
        StopProgressReporting();
        var sessionId = _sessionId;
        if (sessionId == null)
            return false;
        SessionRetirementPending = true;
        var retired = false;

        var position = Math.Max(0, finalPosition ?? _lastReportedPosition);
        var paused = isPaused ?? _isPaused;
        var guardEntered = false;
        // Keep the caller's lifetime cancellation separate from the bounded
        // network operations below. The old five-second shared deadline let a
        // slow final progress POST consume three seconds and then canceled the
        // DELETE less than two seconds later. Silo's stop endpoint also flushes
        // history/session state and can legitimately take longer than that.
        // PlayerService detaches this cleanup from the visual close path, so an
        // independent stop budget improves reliable server cleanup without
        // making the player window wait.
        using var operationCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        try
        {
            // Leave time for DELETE before a profile switch retires this identity. A
            // concurrent POST already owns a lower sequence than the stop's sample.
            guardEntered = await _progressGuard.WaitAsync(TimeSpan.FromSeconds(1), operationCts.Token).ConfigureAwait(false);

            // A newer session may have replaced the captured one while an
            // older progress request was draining. Never tear that session down.
            if (!string.Equals(_sessionId, sessionId, StringComparison.Ordinal))
                return false;

            // The server already stopped this session and saved its resume position; a final
            // progress post and stop would only answer 410 again.
            if (string.Equals(_endedSessionId, sessionId, StringComparison.Ordinal))
            {
                retired = true;
                return true;
            }

            var sendPosition = double.IsFinite(position) && !RoomPreparationPending;
            if (guardEntered && sendPosition)
            {
                try
                {
                    using var progressCts = CancellationTokenSource.CreateLinkedTokenSource(operationCts.Token);
                    progressCts.CancelAfter(TimeSpan.FromSeconds(3));
                    await _playbackApi.ReportProgressAsync(
                        sessionId,
                        position,
                        paused,
                        progressCts.Token).WaitAsync(progressCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    LocalLog.AppendLine("progress_error.txt", "Final progress report timed out before session stop.");
                }
                catch (Exception ex)
                {
                    LocalLog.AppendLine("progress_error.txt", $"Final progress report failed before session stop: {ex.Message}");
                }
            }

            try
            {
                using var stopCts = CancellationTokenSource.CreateLinkedTokenSource(operationCts.Token);
                stopCts.CancelAfter(TimeSpan.FromSeconds(15));
                if (!guardEntered && sendPosition)
                    await _playbackApi.StopV2Async(sessionId, stopCts.Token, position, paused).ConfigureAwait(false);
                else
                    await _playbackApi.StopPlaybackAsync(sessionId, stopCts.Token).ConfigureAwait(false);
                retired = true;
            }
            catch (OperationCanceledException)
            {
                LocalLog.AppendLine("progress_error.txt", "Playback stop timed out.");
            }
            catch (Exception ex)
            {
                LocalLog.AppendLine("progress_error.txt", $"Playback stop failed: {ex.Message}");
            }
        }
        catch (OperationCanceledException)
        {
            LocalLog.AppendLine(
                "progress_error.txt",
                "Timed out waiting for the active progress request during playback stop.");
        }
        finally
        {
            if (guardEntered)
                _progressGuard.Release();

            if ((retired || !preserveOnFailure) &&
                string.Equals(_sessionId, sessionId, StringComparison.Ordinal))
            {
                _sessionId = null;
                _roomPreparation = null;
                CurrentSession?.DirectTransport?.Retire();
                CurrentSession = null;
                StreamUrl = null;
                SessionRetirementPending = false;
            }
        }

        // API v2 stop already persists and synchronizes the final sample.
        return retired;
    }

    public List<(SubtitleTrackInfo Track, string FullUrl)> GetSubtitleUrls(IEnumerable<SubtitleTrackInfo>? inventory = null)
    {
        lock (_trackIntentGate)
        {
            inventory ??= CurrentSession?.SubtitleUrls;
            if (inventory == null) return [];
            var baseUrl = _apiClient.BaseUrl;
            var token = _apiClient.AccessToken;
            return inventory
                .Where(s => IsServerSubtitleResource(s.Url))
                .Select(s =>
            {
                var url = PlaybackDeliveryUrl.Resolve(baseUrl, s.Url);
                // Integrated sidecars require account/viewer authentication even
                // with a reconstruction reference (st). Worker/CDN URLs carry their
                // own authority and must never receive the account credential.
                if (RequiresSubtitleAccountAuthentication(baseUrl, s.Url))
                    url = UrlHelper.AppendToken(url, token);
                return (s, url);
            }).ToList();
        }
    }

    private static bool IsServerSubtitleResource(string resource)
    {
        if (string.IsNullOrWhiteSpace(resource)) return false;
        var value = resource.Trim();
        if (value.StartsWith('\\') || value.StartsWith("//", StringComparison.Ordinal)) return false;
        return value.StartsWith('/') || !Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            uri.Scheme is "http" or "https";
    }

    /// <summary>Only integrated subtitle routes use account credentials; advertised worker/CDN URLs carry their own authority.</summary>
    public static bool RequiresSubtitleAccountAuthentication(string baseUrl, string resource)
    {
        if (!Uri.TryCreate(resource, UriKind.Absolute, out var absolute) ||
            (absolute.Scheme != Uri.UriSchemeHttp && absolute.Scheme != Uri.UriSchemeHttps))
            return true;
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var origin) ||
            absolute.Scheme != origin.Scheme || absolute.IdnHost != origin.IdnHost || absolute.Port != origin.Port ||
            !string.IsNullOrEmpty(absolute.UserInfo))
            return false;
        var prefix = origin.AbsolutePath.TrimEnd('/') + "/api/v2/stream/";
        if (!absolute.AbsolutePath.StartsWith(prefix, StringComparison.Ordinal)) return false;
        var route = absolute.AbsolutePath[prefix.Length..].Split('/');
        return route.Length is 3 or 4 && route[0].Length > 0 && route[1] == "subtitles" && route[2].Length > 0 &&
            (route.Length == 3 || route[3] == "fonts");
    }

    private void StartProgressReporting()
    {
        StopProgressReporting();
        _progressStopCts = new CancellationTokenSource();
        var stopToken = _progressStopCts.Token;
        _consecutiveProgressFailures = 0;
        var sessionId = _sessionId;
        _progressTimer = ProgressTimerClock.CreateTimer(async _ =>
        {
            if (sessionId == null || RoomPreparationPending || sessionId != _sessionId || stopToken.IsCancellationRequested) return;

            if (!_progressGuard.Wait(0)) return; // skip if previous report still in-flight
            AcceptedProgressReport? accepted = null;
            try
            {
                // Per-call 10s timeout. Without this the default HttpClient
                // timeout is 100s — long enough for the server to reap the
                // session (45s) and the stream to start 404'ing while we're
                // still hung on one progress POST. Subsequent Wait(0) checks
                // would then silently skip, so we'd never notice.
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token, stopToken);
                accepted = await SendProgressAsync(sessionId, CaptureSample(), linkedCts.Token);
                if (!stopToken.IsCancellationRequested)
                    _consecutiveProgressFailures = 0;
            }
            catch (OperationCanceledException) when (stopToken.IsCancellationRequested)
            {
                // Playback is stopping; the in-flight keepalive was intentionally canceled.
            }
            catch (Exception ex) when (PlaybackSessionEndRules.Classify(ex) != null)
            {
                // A paused timeout or generic session end is not a lost connection: no retry count,
                // no recovery into a fresh attempt (official protocol v3 §6.3).
                EndSession(sessionId, ex);
            }
            catch (Exception ex)
            {
                int failures;
                // Serialize the third failure with fallback publication: either it restarts the stopped
                // timer, or this failure belongs to a fresh count after the fallback succeeded.
                lock (_trackIntentGate)
                {
                    if (stopToken.IsCancellationRequested || sessionId != _sessionId) return;
                    failures = ++_consecutiveProgressFailures;
                    if (failures >= 3) StopProgressReporting();
                }

                // Log progress failures so we can diagnose session reaping.
                LocalLog.AppendLine(
                    "progress_error.txt",
                    $"session={sessionId} pos={_lastReportedPosition:F1} paused={_isPaused} consec={failures} err={ex.Message}");

                if (failures >= 3)
                {
                    var msg = ex is OperationCanceledException
                        ? "Playback session timed out — the server stopped responding."
                        : $"Playback session lost contact with the server: {ex.Message}";
                    try { ProgressReportingFailed?.Invoke(msg); } catch { }
                }
            }
            finally
            {
                _progressGuard.Release();
            }
            RaiseProgressAccepted(accepted);
        }, null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(7));
    }

    private void StopProgressReporting()
    {
        var stopCts = Interlocked.Exchange(ref _progressStopCts, null);
        try { stopCts?.Cancel(); } catch (ObjectDisposedException) { }
        stopCts?.Dispose();

        Interlocked.Exchange(ref _progressTimer, null)?.Dispose();
    }

    private async Task RecordRouteEventAsync(PlaybackStartResponse session, string eventName)
        => await ReportRouteEventAsync(session, eventName);

    public void MarkRoutePlanFramed(PlaybackStartResponse session) => _playbackApi.MarkRoutePlanFramed(session);

    public async Task ReportRouteEventAsync(PlaybackStartResponse session, string eventName, IReadOnlyDictionary<string, string>? diagnostics = null,
        PlaybackRouteFailure? failure = null)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await _playbackApi.ReportRouteEventAsync(session, eventName, timeout.Token, diagnostics, failure).ConfigureAwait(false);
        }
        catch { /* Server route telemetry is best effort; local diagnostics remain authoritative. */ }
    }
    private static void LogToStateTrace(string msg)
    {
        LocalLog.AppendLine("state_trace.txt", $"PlaybackManager: {msg}");
    }

    public void Dispose()
    {
        StopProgressReporting();
        var sessionId = Interlocked.Exchange(ref _sessionId, null);
        CurrentSession?.DirectTransport?.Retire();
        CurrentSession = null;
        StreamUrl = null;
        SessionRetirementPending = false;
        if (sessionId != null)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    await _playbackApi.StopPlaybackAsync(sessionId, cts.Token).ConfigureAwait(false);
                }
                catch { }
            });
        }
    }
}
