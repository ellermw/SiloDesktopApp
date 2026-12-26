using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services.DirectConnections;

namespace SiloPlayer.Core.Services;

/// <summary>
/// Direct connections on the playback side: which <c>media_transport</c> a start, replan or replay replacement asks for, and which
/// transport each accepted plan's media goes over. Without <see cref="DirectMedia"/> (another authority, no helper, no service)
/// nothing here changes a request or a session.
/// </summary>
public partial class PlaybackManager
{
    /// <summary>The account's direct-media routing. Set only on managers of the signed-in desktop account.</summary>
    public DirectMediaRouting? DirectMedia { get; set; }

    /// <summary>Classification of the replan that moves an <c>automatic</c> session off a direct path that became unavailable.</summary>
    public const string DirectPathUnavailableClassification = "direct_path_unavailable";

    /// <summary>The attempt whose direct path was lost: its later replans stay on the regular path.</summary>
    private string? _directLostAttempt;

    /// <summary>A new session's <c>media_transport</c>. Only a <c>direct_only</c> device waits here, for a helper that is still coming up.</summary>
    private async Task<string?> StartMediaTransportAsync(CancellationToken ct)
    {
        if (DirectMedia is { } routing) await routing.WaitForFirstPathAsync(_apiClient.BaseUrl, ct).ConfigureAwait(false);
        return StartMediaTransport();
    }

    private string? StartMediaTransport()
    {
        if (DirectMedia is not { } routing) return null;
        var decision = routing.ForStart(_apiClient.BaseUrl);
        if (decision.RefusedDirectOnly) throw routing.DirectOnlyTerminal("start_without_direct_path");
        return decision.Field;
    }

    /// <summary>
    /// A replan keeps the session's transport, with one move onto the direct path: a track or quality change of a regular session
    /// asks for <c>direct</c> when a start would (dc-api.md rule 4), unless this attempt already lost a direct path. The media is
    /// loaded again for those anyway. A seek and an inventory refresh keep the loaded file's path, and a failure on the regular
    /// path is not known to be the path's, so its recovery stays there and the server judges the recipe (dc-api.md "Media
    /// Transport"). A <c>direct_only</c> device has no regular path to stay on, so its recovery asks too.
    /// </summary>
    private string? ReplanMediaTransport(string operation, bool inventoryRefresh, bool forceRegular)
    {
        if (DirectMedia is not { } routing) return null;
        var current = CurrentSession?.DirectTransport;
        var mayMove = !inventoryRefresh && operation != "seek_reanchor" && (routing.IsDirectOnly ||
            operation != "failure_recovery" && (_directLostAttempt == null || _directLostAttempt != _playbackAttemptIdV3));
        var decision = routing.ForReplan(_apiClient.BaseUrl, current, forceRegular, mayMove);
        if (current != null && decision.Field != DirectMediaTransportValues.Direct) _directLostAttempt = _playbackAttemptIdV3;
        if (decision.RefusedDirectOnly) throw routing.DirectOnlyTerminal("replan_without_direct_path");
        return decision.Field;
    }

    /// <summary>
    /// A replay replacement's start asks for what the replan asked for, but a new session must pass the start rule: a direct
    /// request becomes whatever <see cref="DirectMediaRouting.ForStart"/> allows now.
    /// </summary>
    private string? ReplacementMediaTransport(string? replanned)
    {
        if (replanned != DirectMediaTransportValues.Direct) return replanned;
        return StartMediaTransport();
    }

    /// <summary>
    /// Records what the plan answered and binds its transport. A direct plan keeps <paramref name="previous"/>'s transport when
    /// that is still on the current gateway (seek, re-anchor, track change), otherwise gets a new one. A <c>direct_only</c> device
    /// given a regular plan throws the typed terminal; the caller retires an unadopted start.
    /// </summary>
    private void BindMediaTransport(PlaybackStartResponse response, PlaybackStartResponse? previous)
    {
        if (DirectMedia is not { } routing)
        {
            response.MediaTransport = DirectMediaTransportValues.Regular;
            return;
        }
        var answered = DirectMediaTransportValues.Normalize(response.ProtocolPlan?.MediaTransport);
        response.MediaTransport = answered;
        response.DirectTransport = routing.Bind(_apiClient.BaseUrl, answered, previous?.DirectTransport);
    }

    /// <summary>Stops tracking the outgoing session's transport once a session that no longer uses it is published.</summary>
    private static void RetireMediaTransport(PlaybackStartResponse? outgoing, PlaybackStartResponse? incoming)
    {
        if (outgoing?.DirectTransport is { } transport && !ReferenceEquals(transport, incoming?.DirectTransport)) transport.Retire();
    }

    /// <summary>
    /// App rule 6 for <c>automatic</c>: the direct path of <paramref name="expectedSession"/> became unavailable, so replan once
    /// with <c>media_transport=regular</c> at <paramref name="positionSeconds"/>. A path failure, not a recipe failure: the plan
    /// that was playing is not added to the attempted plans, and nothing is reported that the server would learn a limit from.
    /// A <c>direct_only</c> device never calls this.
    /// </summary>
    public async Task<PlaybackStartResponse> ReplanRegularAfterDirectLossAsync(double positionSeconds,
        PlaybackStartResponse expectedSession, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(expectedSession);
        if (DirectMedia is { IsDirectOnly: true } routing) throw routing.DirectOnlyTerminal("direct_only_fallback_refused");
        bool IsCurrentOwner() => !ct.IsCancellationRequested && ReferenceEquals(CurrentSession, expectedSession);
        await _replanGuard.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!IsCurrentOwner()) throw new OperationCanceledException("The playback plan changed before the direct fallback.", ct);
            return await ReplanCoreForOwnerAsync("failure_recovery", positionSeconds, _qualityPreferenceV3,
                selectedTracks => { }, new PlaybackFailureV3 { Classification = DirectPathUnavailableClassification }, ct,
                IsCurrentOwner, tryAdopt: null, retryRecovery: true, pathFailure: true).ConfigureAwait(false);
        }
        finally
        {
            _replanGuard.Release();
        }
    }
}
