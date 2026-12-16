namespace SiloPlayer.Core.Models.Playback;

/// <summary>
/// The server's semantic playback decision. This describes why the selected
/// file is being delivered and must not be used as a proxy for the wire
/// transport: a remux can be delivered either progressively or over HLS.
/// </summary>
public enum PlaybackSemanticMethod
{
    Direct,
    Remux,
    Transcode,
}

/// <summary>The concrete transport the native player must open.</summary>
public enum PlaybackTransportKind
{
    DirectProgressive,
    RemuxProgressive,
    RemuxHls,
    TranscodeHls,
}

/// <summary>
/// A transport decision derived from a playback-start response.
/// </summary>
public sealed record PlaybackTransportPlan(
    PlaybackSemanticMethod SemanticMethod,
    PlaybackTransportKind TransportKind,
    bool RequiresTranscodeStartPreparation)
{
    // This bound belongs to the loaded transport. A replan can replace the manager's
    // current session before libmpv has actually switched playlists.
    internal (double Start, double End)? PlannedCopyWindow { get; init; }
    public bool HasPlannedCopyWindow => PlannedCopyWindow.HasValue;
    public bool ContainsPlannedCopyPosition(double sourceSeconds) =>
        PlannedCopyWindow is { } window && sourceSeconds >= window.Start && sourceSeconds <= window.End;

    public bool IsHls => TransportKind is PlaybackTransportKind.RemuxHls
        or PlaybackTransportKind.TranscodeHls;
}
