using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Playback;

namespace SiloPlayer.Core.Services;

public partial class PlaybackManager
{
    private readonly AsyncLocal<PlaybackBufferingReplan?> _bufferingReplanIntent = new();
    private readonly AsyncLocal<PlaybackStartResponse?> _bufferingReplanSession = new();
    private IReadOnlyList<string> _connectionFeatures = [];
    private bool _multipartSourceRequested;
    public string BufferingQualityMode { get; set; } = "never";
    public bool SourceVersionPinned { get; set; } = true;
    public bool IgnoreConnectionMeasurements { get; set; }
    public int? KeptBufferingEstimateKbps { get; set; }
    public PlaybackPlanV3? ConnectionPlan => _currentPlanV3;
    public bool SupportsBufferingQuality => _connectionFeatures.Contains("buffering_quality_v1") && !IgnoreConnectionMeasurements;
    public bool SupportsPlanSummary => _connectionFeatures.Contains("playback_plan_summary_v1");
    public bool SupportsMultipartTimeline => _connectionFeatures.Contains(PlaybackStartRequestV3.MultipartTimelineFeature);
    public bool UsesMultipartTimeline => SupportsMultipartTimeline && CurrentSession is { } session &&
        (_multipartSourceRequested || PlaybackPartSequence.IsMultipart(WatchDetail, session.MediaFileId));
    public bool IsFinalMultipartPart => UsesMultipartTimeline &&
        PlaybackPartSequence.IsLastPart(WatchDetail, CurrentSession?.MediaFileId);
    public bool SupportsConnectionRecovery { get; private set; }
    public Action<PlaybackStartResponse>? FlushPlanSummaryBeforeStart { get; set; }
    private void AcceptConnectionFeatures(PlaybackStartRequestV3 request, bool retainMultipartSource = false)
    {
        _connectionFeatures = request.ClientFeatures.ToArray();
        _multipartSourceRequested = SupportsMultipartTimeline &&
            ((retainMultipartSource && _multipartSourceRequested) || request.MultipartStart.HasValue ||
                PlaybackPartSequence.IsMultipart(WatchDetail, request.FileId));
        SupportsConnectionRecovery = request.CapabilitySnapshot?.Capability.Features.Contains("connection_recovery_v1") == true;
    }
    private async Task ConfigureConnectionStartAsync(PlaybackStartRequestV3 request, PlaybackQualityPreferences preferences, CancellationToken ct,
        ApiIdentityContext owner)
    {
        if (!_apiClient.IsCurrentIdentityContext(owner)) throw new OperationCanceledException("Playback owner changed.", ct);
        var retry = request.StartRetry = preferences.StartRetry ?? new PlaybackStartRetryPolicy();
        var capability = preferences.CapabilitySnapshot is { } snapshot && snapshot.Owner == owner
            ? snapshot.Capability : await _playbackApi.RetryStartAsync(
                token => _playbackApi.GetConnectionCapabilityAsync(owner, token), owner, retry, ct, ct).ConfigureAwait(false);
        request.CapabilitySnapshot = (owner, capability);
        request.ClientFeatures.AddRange(new[] { "buffering_quality_v1", "connection_speed_v1", "playback_plan_summary_v1" }.Where(capability.Features.Contains));
        // Only a start whose player leaves on the paused timeout's answer may ask for it (official #5180).
        if (LeavesOnPausedTimeout && capability.Features.Contains(PlaybackSessionEndRules.PausedTimeoutFeature))
            request.ClientFeatures.Add(PlaybackSessionEndRules.PausedTimeoutFeature);
        BufferingQualityMode = preferences.BufferingQualityMode;
        if (capability.Features.Contains("buffering_quality_v1"))
        {
            if (BufferingQualityMode == "never" || IgnoreConnectionMeasurements) request.LearnedLimit = "ignore";
        }
        // The server may find a playable sibling whenever the source is automatic.
        // Quality and connection measurements are independent of choosing a file.
        request.AllowAlternateVersions = !SourceVersionPinned && !ForChannel;
        KeptBufferingEstimateKbps = null;
        if (!_apiClient.IsCurrentIdentityContext(owner)) throw new OperationCanceledException("Playback owner changed.", ct);
    }
    private void ConfigureConnectionReplan(PlaybackReplanRequestV3 request, bool inventoryRefresh = false)
    {
        request.ClientFeatures.AddRange(new[] { "buffering_quality_v1", "connection_speed_v1", "playback_plan_summary_v1" }.Where(_connectionFeatures.Contains));
        // Attempt-sticky: every replan restates what the start advertised, so the end keeps its own answer.
        if (_connectionFeatures.Contains(PlaybackSessionEndRules.PausedTimeoutFeature))
            request.ClientFeatures.Add(PlaybackSessionEndRules.PausedTimeoutFeature);
        if (!_connectionFeatures.Contains("buffering_quality_v1")) return;
        // Inventory discovery must not consume buffering intent or kept estimates,
        // but must still honor the viewer's learned-limit opt-out.
        var intent = !inventoryRefresh && request.Operation == "quality_change" ? _bufferingReplanIntent.Value : null;
        request.LearnedLimit = BufferingQualityMode == "never" || IgnoreConnectionMeasurements ? "ignore" : intent?.LearnedLimit;
        if (inventoryRefresh || IgnoreConnectionMeasurements || request.Operation == "seek_reanchor") return;
        request.BandwidthEstimateKbps = intent?.BandwidthEstimateKbps ?? (request.QualityPreference == "auto" ? KeptBufferingEstimateKbps : null);
        request.BandwidthEstimateSource = intent?.BandwidthEstimateSource;
        request.ObservedThroughputKbps = intent?.ObservedThroughputKbps;
    }
    private void EnsureBufferingReplanOwner()
    {
        if (_bufferingReplanSession.Value is { } expected && !ReferenceEquals(CurrentSession, expected))
            throw new OperationCanceledException("The playback plan changed before buffering recovery.");
    }
    public async Task<PlaybackStartResponse> ReplanBufferingQualityAsync(PlaybackBufferingReplan intent, double position, CancellationToken ct,
        PlaybackStartResponse? expectedSession = null)
    {
        if (!SupportsBufferingQuality) throw new NotSupportedException("Buffering quality is unavailable for this playback owner.");
        _bufferingReplanIntent.Value = intent;
        _bufferingReplanSession.Value = expectedSession;
        try { return await ReplanQualityAsync(intent.QualityPreference, position, ct).ConfigureAwait(false); }
        finally { _bufferingReplanIntent.Value = null; _bufferingReplanSession.Value = null; }
    }
}
