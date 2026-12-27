using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Playback;

namespace SiloPlayer.Core.Api;

public partial class PlaybackApi
{
    // Keep the authority and installation of each attempt, including superseded
    // sessions still awaiting stop. Never relabel an old session after a server switch.
    private readonly ConcurrentDictionary<string, SessionState> _sessions = new();
    // Profiles share connection readings, but each report keeps its original session authority.
    private readonly Dictionary<Task, long> _planSummaries = new();
    internal TimeProvider PlanSummaryWaitClock { get; init; } = TimeProvider.System;
    internal TimeProvider DependencyRetryClock { get; init; } = TimeProvider.System;
    internal TimeProvider StartRetryClock { get; init; } = TimeProvider.System;
    private readonly ConcurrentQueue<string> _retiredSessions = new();
    private const int RetainedStopAttempts = 64;

    private sealed class SessionState(string installationId, ApiIdentityContext context, IReadOnlyList<string> features,
        bool summaryEnabled, bool multipartTimeline)
    {
        public string InstallationId { get; } = installationId;
        public ApiIdentityContext Context { get; } = context;
        public IReadOnlyList<string> Features { get; } = features;
        public bool SummaryEnabled { get; } = summaryEnabled;
        public bool MultipartTimeline { get; } = multipartTimeline;
        public object Gate { get; } = new();
        public HashSet<string> FramedPlans { get; } = [];
        public HashSet<string> FailedPlans { get; } = [];
        public long Sequence;
        public PlaybackAcceptedSample? LastSample;
        public Dictionary<string, object?>? StopBody;
    }

    private async Task<PlaybackDecisionResponseV3> StartV2Async(PlaybackStartRequestV3 request, CancellationToken ct,
        ApiIdentityContext? expectedIdentityContext, CancellationToken summaryWaitToken)
    {
        var authority = expectedIdentityContext ?? client.CaptureIdentityContext();
        if (!client.IsCurrentIdentityContext(authority))
            throw new OperationCanceledException("Playback start owner changed.", ct);
        // Validate the accepted identity at entry, then bind delivery and retries
        // atomically to this identity. An access/cache refresh is not an account
        // or profile departure and must not abandon an accepted start.
        Task<T> SendOwnedAsync<T>(HttpMethod method, string path, object? body, CancellationToken token) =>
            client.SendIdentityBoundRequestAsync<T>(authority, method, path, body, token);
        foreach (var entry in _sessions)
            if (entry.Value.Context != authority) _sessions.TryRemove(entry.Key, out _);
        var waitedForSummaries = false;
        var requestsMultipartTimeline = request.ClientFeatures.Contains(PlaybackStartRequestV3.MultipartTimelineFeature);
        // Continues what the preparing reads already waited; a new attempt below begins again.
        var retry = request.StartRetry ?? new PlaybackStartRetryPolicy();
        using var preparation = CancellationTokenSource.CreateLinkedTokenSource(ct, summaryWaitToken);
        for (var attempt = 0; ; attempt++)
        {
            var capability = attempt == 0 && request.CapabilitySnapshot is { } snapshot && snapshot.Owner == authority
                ? snapshot.Capability : await RetryStartAsync(
                    token => SendOwnedAsync<PlaybackCapabilityV3>(HttpMethod.Get, "/api/v2/playback/capabilities", null, token),
                    authority, retry, preparation.Token, preparation.Token).ConfigureAwait(false);
            EnsureAuthority(authority);
            if (!capability.Allowed || capability.State != "available" ||
                !capability.ProtocolVersions.Contains(3) || string.IsNullOrEmpty(capability.InstallationId))
                throw new InvalidOperationException("This server does not currently support native playback API v2.");
            if (!waitedForSummaries && capability.Features.Contains("playback_plan_summary_v1"))
            {
                waitedForSummaries = true;
                await WaitForPlanSummariesAsync(authority, preparation.Token).ConfigureAwait(false);
            }
            request.InstallationId = capability.InstallationId;
            // Preserve the viewer's source/timeline through seek and recovery.
            request.AllowAlternateVersions = request.WatchPartyPreparation != null ? false
                : capability.Features.Contains("fixed_media_file_v1") ? request.AllowAlternateVersions ?? false : null;
            request.ClientFeatures = NegotiateConnectionFeatures(request.ClientFeatures, capability.Features);
            // An installation change retries with a new attempt and capability document.
            if (requestsMultipartTimeline && request.ProgressPersistence != "client" && request.WatchPartyPreparation == null &&
                capability.Features.Contains(PlaybackStartRequestV3.MultipartTimelineFeature))
            {
                if (!request.ClientFeatures.Contains(PlaybackStartRequestV3.MultipartTimelineFeature))
                    request.ClientFeatures.Add(PlaybackStartRequestV3.MultipartTimelineFeature);
            }
            else
                request.ClientFeatures.Remove(PlaybackStartRequestV3.MultipartTimelineFeature);
            if (!request.ClientFeatures.Contains("buffering_quality_v1"))
            { request.BandwidthEstimateSource = null; request.ObservedThroughputKbps = null; request.LearnedLimit = null; }
            var body = StartBody(request);
            async Task<PlaybackDecisionResponseV3> DeliverAsync(CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    return await SendOwnedAsync<PlaybackDecisionResponseV3>(HttpMethod.Post, "/api/v2/playback/start", body, token)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not ApiException && ex.InnerException is not ApiException)
                {
                    // A cancelled read or retry delay alone cannot allocate a session. A lost
                    // POST can, until a decision for that same attempt resolves it.
                    request.UnansweredStart = true;
                    throw;
                }
            }
            try
            {
                var decision = await RetryStartAsync(DeliverAsync,
                    authority, retry, ct, summaryWaitToken, isStart: true).ConfigureAwait(false);
                EnsureAuthority(authority);
                var session = !string.IsNullOrWhiteSpace(decision.SessionId) ? decision.SessionId : decision.PlaybackPlan?.SessionId;
                request.UnansweredStart = decision.Outcome == "playable" && string.IsNullOrWhiteSpace(session);
                if (decision.Outcome == "playable" && !string.IsNullOrEmpty(session))
                {
                    // A replacement or installation_changed retry may have fetched a new snapshot.
                    request.CapabilitySnapshot = (authority, capability);
                    _sessions.TryAdd(session, new SessionState(capability.InstallationId, authority, capability.Features.ToArray(),
                        request.ClientFeatures.Contains("playback_plan_summary_v1"),
                        request.ClientFeatures.Contains(PlaybackStartRequestV3.MultipartTimelineFeature)));
                }
                return decision;
            }
            catch (ApiException ex) when (ex.ErrorCode == "installation_changed" && attempt == 0 && request.WatchPartyPreparation == null)
            {
                EnsureAuthority(authority);
                request.PlaybackAttemptId = Guid.NewGuid().ToString();
            }
            finally { retry.Reset(); }
        }
    }

    /// <summary>
    /// Sends one request of a playback start, repeating it unchanged while its failure looks temporary
    /// (<see cref="PlaybackStartRetryPolicy"/>). The server answers a repeated start with the decision it stored.
    /// </summary>
    /// <param name="ct">Ends the request or the wait at once.</param>
    /// <param name="viewerToken">
    /// The viewer's own intent, where <paramref name="ct"/> outlives it to learn which session to retire. Once it is
    /// canceled nothing more is asked, except two prompt repeats while a lost answer may hide a session.
    /// </param>
    internal async Task<T> RetryStartAsync<T>(Func<CancellationToken, Task<T>> deliver, ApiIdentityContext authority,
        PlaybackStartRetryPolicy retry, CancellationToken ct, CancellationToken viewerToken, bool isStart = false)
    {
        var clock = StartRetryClock;
        var began = clock.GetTimestamp();
        var spentBefore = retry.Spent;
        TimeSpan Elapsed() => spentBefore + clock.GetElapsedTime(began);
        static TimeoutException Unreachable(Exception? cause = null) => new(AppStrings.Get("web.player.error.serverUnreachable",
            fallback: "Silo couldn't reach the server. Check your connection, then try again."), cause);
        // Only this POST can hide a session. Earlier reads and definite refusals do not use its cleanup repeats.
        int? cleanupRemaining = null;
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                EnsureAuthority(authority);
                var allowance = PlaybackStartRetryPolicy.RequestTime(Elapsed());
                if (allowance <= TimeSpan.Zero) throw Unreachable();
                using var limit = new CancellationTokenSource(allowance, clock);
                using var request = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
                TimeSpan wait;
                if (cleanupRemaining is > 0) cleanupRemaining--;
                else viewerToken.ThrowIfCancellationRequested();
                try { return await deliver(request.Token).ConfigureAwait(false); }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    var timedOut = limit.IsCancellationRequested;
                    // The request limit may have interrupted only the optional problem body.
                    var failure = timedOut && ex is OperationCanceledException { InnerException: ApiException status } ? status : ex;
                    if (retry.Next(failure, timedOut, Elapsed()) is not { } next)
                    {
                        if (failure != ex) throw failure;
                        // Cancellation-shaped, but nobody canceled: say that the server did not answer.
                        if (ex is OperationCanceledException && (timedOut || ex.InnerException is TimeoutException))
                            throw Unreachable(ex);
                        throw;
                    }
                    if (isStart && retry.AnswerLost) cleanupRemaining ??= 2;
                    EnsureAuthority(authority);
                    wait = next;
                }
                // Never hold a departed viewer for an extended Retry-After, or retry sooner than requested.
                using var pause = cleanupRemaining is > 0 && wait <= TimeSpan.FromSeconds(5)
                    ? CancellationTokenSource.CreateLinkedTokenSource(ct)
                    : CancellationTokenSource.CreateLinkedTokenSource(ct, viewerToken);
                await Task.Delay(wait, clock, pause.Token).ConfigureAwait(false);
            }
        }
        finally { retry.Spent = Elapsed(); }
    }

    private static Dictionary<string, object?> StartBody(PlaybackStartRequestV3 request)
    {
        var multipartStart = request.ClientFeatures.Contains(PlaybackStartRequestV3.MultipartTimelineFeature)
            ? request.MultipartStart : null;
        var body = new Dictionary<string, object?>
        {
            ["installation_id"] = request.InstallationId,
            ["protocol_version"] = request.ProtocolVersion,
            ["client_features"] = request.ClientFeatures,
            ["file_id"] = (multipartStart?.FileId ?? request.FileId).ToString(CultureInfo.InvariantCulture),
            ["profile_id"] = request.ProfileId,
            ["playback_attempt_id"] = request.PlaybackAttemptId,
            ["quality_preference"] = request.QualityPreference,
            ["subtitle_fidelity_preference"] = request.SubtitleFidelityPreference,
            ["metered"] = request.Metered,
            ["client_capabilities"] = request.ClientCapabilities,
            ["client_playback_context"] = request.ClientPlaybackContext,
        };
        void Optional(string key, object? value) { if (value != null) body[key] = value; }
        Optional("allow_alternate_versions", request.AllowAlternateVersions);
        Optional("watch_party_preparation", request.WatchPartyPreparation);
        Optional("start_position", multipartStart is { } start ? start.Position : request.StartPosition);
        Optional("progress_persistence", request.ProgressPersistence);
        Optional("origin", request.Origin);
        Optional("audio_track_id", request.AudioTrackId);
        var fileUnchanged = multipartStart == null || multipartStart.Value.FileId == request.FileId;
        if (fileUnchanged) Optional("audio_track_index", request.AudioTrackIndex);
        Optional("subtitle_track_id", request.SubtitleTrackId);
        if (fileUnchanged) Optional("subtitle_track_index", request.SubtitleTrackIndex);
        Optional("bandwidth_estimate_kbps", request.BandwidthEstimateKbps);
        Optional("bandwidth_estimate_source", request.BandwidthEstimateSource);
        Optional("observed_throughput_kbps", request.ObservedThroughputKbps);
        Optional("learned_limit", request.LearnedLimit);
        Optional("bandwidth_cap_kbps", request.BandwidthCapKbps);
        Optional("media_transport", request.MediaTransport);
        return body;
    }

    internal async Task<PlaybackDecisionResponseV3> ReplanPlaybackV3Async(string sessionId, PlaybackReplanRequestV3 request,
        CancellationToken ct, Func<bool>? outageOwner)
    {
        var state = Session(sessionId);
        request.InstallationId = state.InstallationId;
        request.ClientFeatures = NegotiateConnectionFeatures(request.ClientFeatures, state.Features);
        request.ClientFeatures.Remove(PlaybackStartRequestV3.MultipartTimelineFeature);
        if (state.MultipartTimeline)
            request.ClientFeatures.Add(PlaybackStartRequestV3.MultipartTimelineFeature);
        if (!request.ClientFeatures.Contains("buffering_quality_v1"))
        { request.BandwidthEstimateSource = null; request.ObservedThroughputKbps = null; request.LearnedLimit = null; }
        // A lost response is ambiguous delivery. Retry this same request and ID.
        var decision = await RetryDeliveryAsync(token => client.SendIdentityBoundRequestAsync<PlaybackDecisionResponseV3>(state.Context, HttpMethod.Post,
            $"/api/v2/playback/{Uri.EscapeDataString(sessionId)}/replan", request, token),
            state.Context, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(20), ct, retryDependencyUnavailable: true,
            replan: true, outageOwner: outageOwner).ConfigureAwait(false);
        EnsureAuthority(state.Context);
        return decision;
    }

    private async Task<PlaybackMutationReceipt> ReportProgressV2Async(string sessionId, double position, bool isPaused, CancellationToken ct)
    {
        var state = Session(sessionId);
        PlaybackAcceptedSample sample;
        lock (state.Gate)
        {
            if (state.StopBody != null) throw new InvalidOperationException("Playback is already stopping.");
            sample = new() { Sequence = checked(++state.Sequence), Position = position, IsPaused = isPaused };
            state.LastSample = sample;
        }
        var receipt = await client.SendIdentityBoundRequestAsync<PlaybackMutationReceipt>(state.Context, HttpMethod.Post, $"/api/v2/playback/{Uri.EscapeDataString(sessionId)}/progress",
            new Dictionary<string, object?>
            {
                ["installation_id"] = state.InstallationId,
                ["sequence"] = sample.Sequence,
                ["position"] = sample.Position,
                ["is_paused"] = sample.IsPaused,
            }, ct).ConfigureAwait(false);
        EnsureAuthority(state.Context);
        if (receipt.Outcome is not ("applied" or "replayed" or "stale_sample"))
            throw new InvalidOperationException($"Unexpected playback progress outcome: {receipt.Outcome}");
        lock (state.Gate)
            state.Sequence = Math.Max(state.Sequence, receipt.Accepted?.Sequence ?? 0);
        return receipt;
    }

    internal async Task<PlaybackMutationReceipt> StopV2Async(string sessionId, CancellationToken ct,
        double? finalPosition = null, bool isPaused = false)
        => await StopSessionV2Async(sessionId, Session(sessionId), ct, finalPosition, isPaused).ConfigureAwait(false);

    // Retain this session's owner and write-once StopBody independently of the bounded
    // history. Capture before the first DELETE, which can itself outlive cache eviction.
    internal Func<Task> CaptureStopRetry(string sessionId)
    {
        _sessions.TryGetValue(sessionId, out var state);
        return async () =>
        {
            if (state == null) throw new InvalidOperationException("Scheduled session installation is unavailable.");
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await StopSessionV2Async(sessionId, state, budget.Token).ConfigureAwait(false);
        };
    }

    private async Task<PlaybackMutationReceipt> StopSessionV2Async(string sessionId, SessionState state, CancellationToken ct,
        double? finalPosition = null, bool isPaused = false)
    {
        Dictionary<string, object?> body;
        var newlyStopping = false;
        lock (state.Gate)
        {
            if (state.StopBody == null)
            {
                newlyStopping = true;
                state.StopBody = new()
                {
                    ["installation_id"] = state.InstallationId,
                    ["stop_id"] = Guid.NewGuid().ToString(),
                };
                // A blocked progress request need not delay retirement. Sequence the final
                // sample on DELETE itself, after any already-issued POST, even on retry.
                if (finalPosition == null && state.LastSample is { } sample)
                {
                    finalPosition = sample.Position;
                    isPaused = sample.IsPaused;
                }
                if (finalPosition is double position)
                {
                    state.StopBody["sequence"] = checked(++state.Sequence);
                    state.StopBody["position"] = position;
                    state.StopBody["is_paused"] = isPaused;
                }
            }
            body = state.StopBody;
        }
        if (newlyStopping)
        {
            // Exact stop bodies survive lost responses and teardown retries, but
            // completed viewing history must not grow this singleton forever.
            _retiredSessions.Enqueue(sessionId);
            while (_retiredSessions.Count > RetainedStopAttempts && _retiredSessions.TryDequeue(out var expired))
                _sessions.TryRemove(expired, out _);
        }
        var receipt = await RetryDeliveryAsync(token => client.SendIdentityBoundRequestAsync<PlaybackMutationReceipt>(state.Context, HttpMethod.Delete,
            $"/api/v2/playback/{Uri.EscapeDataString(sessionId)}", body, token),
            state.Context, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
        EnsureAuthority(state.Context);
        if (receipt.Outcome is not ("stopped" or "replayed"))
            throw new InvalidOperationException($"Unexpected playback stop outcome: {receipt.Outcome}");
        return receipt;
    }

    public async Task<PlaybackControlTicket> CreateControlTicketAsync(string sessionId, CancellationToken ct = default)
    {
        var state = Session(sessionId);
        var ticket = await client.SendIdentityBoundRequestAsync<PlaybackControlTicket>(state.Context, HttpMethod.Post,
            $"/api/v2/playback/sessions/{Uri.EscapeDataString(sessionId)}/control/ws-ticket",
            new Dictionary<string, object?> { ["installation_id"] = state.InstallationId }, ct).ConfigureAwait(false);
        EnsureAuthority(state.Context);
        if (ticket.Protocol != "silo.playback-control.v2" || string.IsNullOrEmpty(ticket.Ticket))
            throw new InvalidOperationException("The server returned an invalid playback control ticket.");
        return ticket;
    }

    public async Task ReportRouteEventAsync(PlaybackStartResponse session, string eventName, CancellationToken ct = default,
        IReadOnlyDictionary<string, string>? diagnostics = null, PlaybackRouteFailure? failure = null)
    {
        var state = Session(session.SessionId);
        if (eventName == "plan_summary" && !state.SummaryEnabled) return;
        if (eventName == "plan_summary" && diagnostics != null && !state.Features.Contains("connection_recovery_v1") &&
            (diagnostics.ContainsKey("clean_played_ms") || diagnostics.ContainsKey("headroom_kbps")))
        {
            diagnostics = diagnostics.Where(pair => pair.Key is not ("clean_played_ms" or "headroom_kbps"))
                .ToDictionary(pair => pair.Key, pair => pair.Value);
        }
        string? classification = null;
        if (eventName == "plan_failed")
        {
            if (failure is not { } kind || string.IsNullOrWhiteSpace(session.PlaybackAttemptId) ||
                string.IsNullOrWhiteSpace(session.PlanId)) return;
            classification = kind switch
            {
                PlaybackRouteFailure.StartupTimeout => "startup_timeout",
                PlaybackRouteFailure.MediaLoad => "file_load_error",
                PlaybackRouteFailure.DirectTransport => "direct_transport_error",
                PlaybackRouteFailure.Decoder => "decoder_error",
                _ => throw new ArgumentOutOfRangeException(nameof(failure)),
            };
            lock (state.Gate)
            {
                // A reopened plan may fail before this load's first frame even
                // though the plan has already produced output. Only a fatal
                // decoder error is a route failure in that case, as on the Web.
                if ((kind != PlaybackRouteFailure.Decoder && state.FramedPlans.Contains(session.PlanId)) ||
                    !state.FailedPlans.Add(session.PlanId)) return;
            }
        }
        else if (eventName == "first_frame" && !string.IsNullOrEmpty(session.PlanId))
        {
            lock (state.Gate) state.FramedPlans.Add(session.PlanId);
        }
        // Best effort telemetry is sent once; 202 is queue acknowledgement, and
        // retrying a dropped event must never delay playback or teardown.
        var body = new Dictionary<string, object?>
        {
            ["installation_id"] = state.InstallationId,
            ["event_id"] = Guid.NewGuid().ToString(),
            ["protocol_version"] = 3,
            ["playback_attempt_id"] = session.PlaybackAttemptId,
            ["session_id"] = session.SessionId,
            ["plan_id"] = session.PlanId,
            ["plan_attempt_key"] = session.PlanAttemptKey,
            ["event"] = eventName,
            ["diagnostics"] = diagnostics ?? new Dictionary<string, string>(),
        };
        if (classification != null) body["failure_classification"] = classification;
        TaskCompletionSource? summary = null;
        if (eventName == "plan_summary")
        {
            summary = new(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_planSummaries) _planSummaries.Add(summary.Task, state.Context.AuthenticationGeneration);
        }
        try
        {
            await client.SendIdentityBoundNoContentAsync(state.Context, HttpMethod.Post, "/api/v2/playback/route-events", body, ct).ConfigureAwait(false);
            EnsureAuthority(state.Context);
        }
        finally
        {
            if (summary != null)
            {
                lock (_planSummaries) _planSummaries.Remove(summary.Task);
                summary.TrySetResult(); // Even a failed report has settled.
            }
        }
    }

    private async Task WaitForPlanSummariesAsync(ApiIdentityContext owner, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Task[] pending;
        lock (_planSummaries)
        {
            if (_planSummaries.Count == 0) return;
            pending = _planSummaries.Where(entry => entry.Value == owner.AuthenticationGeneration)
                .Select(entry => entry.Key).ToArray();
        }
        if (pending.Length == 0) return;
        // Own the deadline so its timer is disposed before a successor can
        // continue, even when the completed summary resumes this wait inline.
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(1), PlanSummaryWaitClock);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        void RetireWait()
        {
            if (client.CaptureIdentityContext().AuthenticationGeneration == owner.AuthenticationGeneration) return;
            try { lifetime.Cancel(); } catch (ObjectDisposedException) { }
        }
        client.PlaybackConnectionAuthorityChanged += RetireWait;
        try
        {
            RetireWait();
            await Task.WhenAll(pending).WaitAsync(lifetime.Token).ConfigureAwait(false);
            lifetime.Token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            // Diagnostics must not stall playback. Caller and owner are checked below.
        }
        finally { client.PlaybackConnectionAuthorityChanged -= RetireWait; }
        ct.ThrowIfCancellationRequested();
        EnsureAuthority(owner);
    }

    internal void MarkRoutePlanFramed(PlaybackStartResponse session)
    {
        if (session.PlanId is not { Length: > 0 } planId ||
            !_sessions.TryGetValue(session.SessionId, out var state) ||
            !client.IsCurrentIdentityContext(state.Context)) return;
        lock (state.Gate) state.FramedPlans.Add(planId);
    }

    private SessionState Session(string sessionId)
    {
        if (!_sessions.TryGetValue(sessionId, out var state))
            throw new InvalidOperationException("Playback session installation is unavailable. Start a new attempt.");
        EnsureAuthority(state.Context);
        return state;
    }

    private static List<string> NegotiateConnectionFeatures(IEnumerable<string> requested, IReadOnlyList<string> available)
        => requested.Where(f => f is not ("buffering_quality_v1" or "connection_speed_v1" or "playback_plan_summary_v1" or
            PlaybackStartRequestV3.MultipartTimelineFeature) || available.Contains(f)).Distinct().ToList();

    private void EnsureAuthority(ApiIdentityContext authority)
    {
        if (!client.IsCurrentIdentityContext(authority))
            throw new OperationCanceledException("The account, profile or server changed during playback.");
    }

    // Watch Party's pending discovery/mutation reads retain their existing access-revision guard.
    private void EnsureAuthority(ApiRequestContext authority)
    {
        if (!client.IsCurrentContext(authority))
            throw new OperationCanceledException("The account, profile or server changed during playback.");
    }

    private async Task<T> RetryDeliveryAsync<T>(Func<CancellationToken, Task<T>> deliver, ApiIdentityContext authority,
        TimeSpan budget, TimeSpan perRequest, CancellationToken ct, bool retryDependencyUnavailable = false,
        bool replan = false, Func<bool>? outageOwner = null)
    {
        var ambiguousDelivery = false;
        // Only the regular fallback after a direct-path outage gets extra transport retries.
        var transportRetries = outageOwner == null ? 2 : 9;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(budget);
        var started = Stopwatch.GetTimestamp();
        for (var attempt = 0; ; attempt++)
        {
            deadline.Token.ThrowIfCancellationRequested();
            EnsureAuthority(authority);
            if (outageOwner?.Invoke() == false) throw new OperationCanceledException("Playback replan owner changed.", ct);
            using var request = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            request.CancelAfter(perRequest);
            try { return await deliver(request.Token).ConfigureAwait(false); }
            catch (ApiException ex) when (replan && !ambiguousDelivery &&
                ex is { StatusCode: 429, ErrorCode: "rate_limited" })
            {
                // Admission failed before the replan handler ran. Do not retry a 429.
                EnsureAuthority(authority);
                ex.ReplanPreservedTransport = true;
                throw;
            }
            catch (ApiException ex) when (retryDependencyUnavailable &&
                ex is { StatusCode: 503, ErrorCode: "dependency_unavailable", RetryAfterSeconds: { } waitSeconds } &&
                !deadline.IsCancellationRequested)
            {
                EnsureAuthority(authority);
                // The lease was released without a commit, but a lost earlier delivery
                // could still hide a replacement. Only the wait is safe to cancel.
                ex.ReplanPreservedTransport = replan && !ambiguousDelivery;
                if (attempt >= 2 || waitSeconds >= (budget - Stopwatch.GetElapsedTime(started)).TotalSeconds)
                    throw;
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(waitSeconds), DependencyRetryClock, deadline.Token).ConfigureAwait(false);
                    deadline.Token.ThrowIfCancellationRequested();
                }
                catch (OperationCanceledException) when (ex.ReplanPreservedTransport && ct.IsCancellationRequested)
                {
                    EnsureAuthority(authority);
                    throw new OperationCanceledException("Playback replan canceled before retry.", ex, ct);
                }
            }
            catch (Exception ex) when (attempt < transportRetries && !deadline.IsCancellationRequested &&
                (ex is HttpRequestException or IOException ||
                 ex is System.Text.Json.JsonException && attempt < 2 ||
                 ex is TimeoutException && outageOwner != null ||
                 ex is OperationCanceledException && (request.IsCancellationRequested || ex.InnerException is TimeoutException)))
            {
                ambiguousDelivery = true;
                EnsureAuthority(authority);
                // A lost direct path can also take HTTPS down. After the two fast retries, give the same
                // fallback request ~24s for connectivity to return, still inside the delivery deadline.
                var delay = attempt < 2 ? TimeSpan.FromMilliseconds(300 * (attempt + 1))
                    : TimeSpan.FromSeconds(attempt switch { 2 => 1, 3 => 2, _ => 4 });
                await Task.Delay(delay, deadline.Token).ConfigureAwait(false);
            }
        }
    }
}
