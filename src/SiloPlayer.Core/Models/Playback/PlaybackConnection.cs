namespace SiloPlayer.Core.Models.Playback;

public sealed class PlaybackConnectionState
{
    public PlaybackConnectionProbe? Probe { get; set; }
    public PlaybackConnectionSample? PlaybackSample { get; set; }
    public int? AutoBudgetKbps { get; set; }
    public string Connection { get; set; } = "";
    public PlaybackLearnedLimit? LearnedLimit { get; set; }
    public DateTimeOffset? RetestAfter { get; set; }
}
public class PlaybackConnectionSample
{
    public int Kbps { get; set; }
    public DateTimeOffset MeasuredAt { get; set; }
}
public sealed class PlaybackConnectionProbe : PlaybackConnectionSample
{
    public bool LowerBound { get; set; }
    public string Transport { get; set; } = "other";
    /// <summary>The <c>media_transport</c> the probe asked for; null when the field was not sent.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public string? MediaTransport { get; set; }
    /// <summary>
    /// The probe host's <c>Silo-Connection-Receipt</c> (a secret token, at most 2,048 characters). Posted as
    /// <c>connection_receipt</c> and never logged or shown.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore] public string? ConnectionReceipt { get; set; }
    /// <summary>The bytes came over the direct-connection gateway.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public bool MeasuredDirect { get; set; }

    public override string ToString() => $"PlaybackProbeResult {{ Kbps = {Kbps}, MediaTransport = {MediaTransport}, Receipt = {(ConnectionReceipt == null ? "none" : "<redacted>")} }}";
}
public sealed class PlaybackLearnedLimit
{
    public int Kbps { get; set; }
    public DateTimeOffset ObservedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
}
public sealed class PlaybackBandwidthLimit
{
    public int Kbps { get; set; }
    public string Source { get; set; } = "";
    public DateTimeOffset ExpiresAt { get; set; }
}
public sealed record PlaybackBufferingReplan(string QualityPreference, int? BandwidthEstimateKbps = null,
    string? BandwidthEstimateSource = null, int? ObservedThroughputKbps = null, string? LearnedLimit = null);

public sealed class PlaybackProbeResult
{
    public int Kbps { get; set; }
    public long Bytes { get; set; }
    public int DurationMs { get; set; }
    public bool LowerBound { get; set; }
    public bool Manual { get; set; }
    public string Transport { get; set; } = "other";
    /// <summary>The <c>media_transport</c> the probe asked for; null when the field was not sent.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public string? MediaTransport { get; set; }
    /// <summary>
    /// The probe host's <c>Silo-Connection-Receipt</c> (a secret token, at most 2,048 characters). Posted as
    /// <c>connection_receipt</c> and never logged or shown.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore] public string? ConnectionReceipt { get; set; }
    /// <summary>The bytes came over the direct-connection gateway.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public bool MeasuredDirect { get; set; }

    public override string ToString() => $"PlaybackProbeResult {{ Kbps = {Kbps}, MediaTransport = {MediaTransport}, Receipt = {(ConnectionReceipt == null ? "none" : "<redacted>")} }}";
}
