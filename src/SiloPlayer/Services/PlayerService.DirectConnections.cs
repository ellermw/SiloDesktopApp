using System.Net;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.DirectConnections;

namespace SiloPlayer.Services;

/// <summary>
/// Direct connections in the player: every media fetcher of a session whose plan answered <c>direct</c> uses that session's
/// transport (app rule 5), a lost direct path becomes one regular replan (<c>automatic</c>) or a typed stop (<c>direct_only</c>)
/// through the existing stream recovery (rule 6), and the current path label is published for the UI (rule 9).
/// </summary>
public partial class PlayerService
{
    public const string DirectPathUnavailableRecoveryReason = "direct-path-unavailable";

    private DirectMediaSessionTransport? _watchedDirectTransport;
    private string _connectionPathLabel = DirectConnectionPathLabel.Regular;
    private DirectMediaRouting? _directMedia;

    /// <summary>The signed-in account's direct-media routing; null when direct connections are not available in this app.</summary>
    public DirectMediaRouting? DirectMedia
    {
        get => _directMedia;
        set
        {
            if (ReferenceEquals(_directMedia, value)) return;
            if (_directMedia != null) { _directMedia.Changed -= UpdateConnectionPathLabel; _directMedia.Changed -= SendConnectionPathToOsc; }
            _directMedia = value;
            if (value != null) { value.Changed += UpdateConnectionPathLabel; value.Changed += SendConnectionPathToOsc; }
            // The desktop account's speed test runs the paired test while the device is enrolled.
            PlaybackConnectionService.For(_localAuthority.PlaybackApi).DirectMedia = value;
            UpdateConnectionPathLabel();
        }
    }

    /// <summary>
    /// The path the current media uses (rule 9): <c>Direct</c>, <c>Direct (mapped port)</c> or <c>Regular</c>. Regular when
    /// nothing plays. Holds no secret.
    /// </summary>
    public string ConnectionPathLabel => Volatile.Read(ref _connectionPathLabel);

    /// <summary>Raised (on any thread) after <see cref="ConnectionPathLabel"/> changed.</summary>
    public event Action? ConnectionPathLabelChanged;

    /// <summary>The handler a direct session's stream proxies use for a request that is not routed: the proxies' own default.</summary>
    private static HttpMessageHandler CreateRegularMediaHandler() => PlaybackDeliveryHttp.CreateHandler();

    /// <summary>The in-process direct reader's handler for a direct session; its regular part matches the reader's default.</summary>
    private static HttpMessageHandler CreateDirectReaderHandler(DirectMediaSessionTransport transport)
        => transport.CreateHandler(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
        });

    /// <summary>Follows the transport of the media mpv is about to load. A regular load stops following any.</summary>
    private void WatchDirectTransport(DirectMediaSessionTransport? transport)
    {
        var previous = Interlocked.Exchange(ref _watchedDirectTransport, transport);
        if (!ReferenceEquals(previous, transport))
        {
            if (previous != null) previous.Unavailable -= OnDirectTransportUnavailable;
            if (transport != null)
            {
                transport.Unavailable += OnDirectTransportUnavailable;
                // A transport that was already unavailable raised its event before anyone listened.
                if (transport.IsUnavailable)
                    OnDirectTransportUnavailable(transport, transport.UnavailableReason ?? DirectMediaPathClassifier.GatewayUnavailable);
            }
        }
        UpdateConnectionPathLabel();
    }

    private void OnDirectTransportUnavailable(DirectMediaSessionTransport transport, string reason)
    {
        UpdateConnectionPathLabel();
        if (!ReferenceEquals(Volatile.Read(ref _watchedDirectTransport), transport)) return;
        LogToFile("state_trace.txt", $"Direct path unavailable ({reason}); {(DirectMedia?.IsDirectOnly == true ? "stopping (direct_only)" : "replanning on the regular path")}");
        void Recover()
        {
            if (_closing || State == PlayerState.Idle || _playbackTerminalState != null ||
                !ReferenceEquals(Volatile.Read(ref _watchedDirectTransport), transport)) return;
            // The accepted plan already left this path and its load is on the way: there is nothing to recover.
            if (_playbackManager?.CurrentSession is { } accepted && !ReferenceEquals(accepted.DirectTransport, transport) &&
                (_switchingContent || IsLoading)) return;
            _ = RecoverInterruptedStreamAsync(PlaybackRecoveryPosition, DirectPathUnavailableRecoveryReason);
        }
        var dispatcher = App.MainWindowInstance?.DispatcherQueue;
        if (dispatcher == null || dispatcher.HasThreadAccess) Recover();
        else dispatcher.TryEnqueue(Recover);
    }

    /// <summary>True when the session's media is on a direct path that became unavailable.</summary>
    private static bool IsDirectPathLost(Core.Models.Playback.PlaybackStartResponse? session)
        => session?.DirectTransport is { IsUnavailable: true };

    private void UpdateConnectionPathLabel()
    {
        var transport = Volatile.Read(ref _watchedDirectTransport);
        var label = transport is { IsUnavailable: false }
            ? DirectConnectionPathLabel.For(DirectMediaTransportValues.Direct, DirectMedia?.PathClass ?? DirectConnectionPathClass.None)
            : DirectConnectionPathLabel.Regular;
        if (Interlocked.Exchange(ref _connectionPathLabel, label) == label) return;
        try { ConnectionPathLabelChanged?.Invoke(); } catch { }
        SendConnectionPathToOsc();
    }

    /// <summary>
    /// The stats overlay's "Connection" row: <see cref="ConnectionPathLabel"/> while direct connections apply to the signed-in
    /// server, otherwise empty, which leaves the overlay as it was. Sent from the UI thread so the last value sent is the current
    /// one. Carries only the label.
    /// </summary>
    private void SendConnectionPathToOsc()
    {
        var dispatcher = App.MainWindowInstance?.DispatcherQueue;
        if (dispatcher != null && !dispatcher.HasThreadAccess) { dispatcher.TryEnqueue(SendConnectionPathToOsc); return; }
        _mpv?.SendScriptMessage("osc-set-connection-path", DirectConnectionPresentation.OverlayValue(DirectMedia, ConnectionPathLabel));
    }

    /// <summary>
    /// "Switch to Automatic" on a <c>direct_only</c> stop: saves <c>automatic</c>, then retries the same item from the same
    /// position through the viewer's retry.
    /// </summary>
    private async Task SwitchToAutomaticFromTerminalAsync()
    {
        if (_playbackTerminalState is not { SwitchToAutomatic: true }) return;
        LogToFile("state_trace.txt", "Viewer switched the connection path to automatic after a direct_only stop");
        SetConnectionPath(Core.Models.DirectConnections.DirectConnectionValues.PathAutomatic);
        await RetryPlaybackFromTerminalAsync();
    }

    /// <summary>
    /// The shell's start error has no action besides going back, so a <c>direct_only</c> stop there says where to change the
    /// setting instead of offering the switch.
    /// </summary>
    private static PlaybackFailurePresentation ForShellErrorSurface(PlaybackFailurePresentation description, string? reason)
        => reason == DirectMediaRouting.DirectOnlyUnavailableReason
            ? description with { Message = DirectConnectionPresentation.NoActionDetail }
            : description;

    /// <summary>The client-local <c>playback.connection_path</c> (<c>automatic</c> or <c>direct_only</c>).</summary>
    public string ConnectionPath => DirectMedia?.ConnectionPath ?? Core.Models.DirectConnections.DirectConnectionValues.PathAutomatic;

    /// <summary>Persists <c>playback.connection_path</c> and tells the direct-connection service (it enrolls again).</summary>
    public void SetConnectionPath(string? value) => DirectMedia?.SetConnectionPath(value);
}
