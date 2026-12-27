using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Services;

public partial class PlayerService
{
    private readonly object _markerDetailsGate = new();
    private MarkerDetailsPreferences _markerDetails = new();
    private PlaybackAuthorityScope? _markerDetailsAuthority;
    private ApiRequestContext? _markerDetailsContext;
    private long _markerDetailsGeneration;
    public MarkerDetailsPreferences MarkerDetails
    {
        get
        {
            lock (_markerDetailsGate)
                return ReferenceEquals(_markerDetailsAuthority, _activeAuthority) &&
                    _markerDetailsContext is { } context && _activeAuthority.ApiClient.IsCurrentContext(context) ? _markerDetails : new();
        }
    }
    public event Action? MarkerDetailsChanged;

    private void ApplyLiveMarkerDetails(PlaybackAuthorityScope authority, ApiRequestContext context,
        MarkerDetailsPreferences preferences)
    {
        lock (_markerDetailsGate)
        {
            ++_markerDetailsGeneration;
            _markerDetails = preferences;
            _markerDetailsAuthority = authority;
            _markerDetailsContext = context;
            SendMarkerDetailsToOsc();
        }
        InvokeSubscribersSafely(MarkerDetailsChanged, nameof(MarkerDetailsChanged));
    }

    public async Task RefreshMarkerDetailsPreferencesAsync(CancellationToken ct = default)
    {
        var authority = _activeAuthority;
        var context = authority.ApiClient.CaptureContext();
        var playback = Volatile.Read(ref _playRequestGeneration);
        var fileGeneration = Volatile.Read(ref _fileLoadGeneration);
        long generation;
        lock (_markerDetailsGate) generation = ++_markerDetailsGeneration;
        bool Current() => generation == Volatile.Read(ref _markerDetailsGeneration) &&
            fileGeneration == Volatile.Read(ref _fileLoadGeneration) &&
            playback == Volatile.Read(ref _playRequestGeneration) && ReferenceEquals(authority, _activeAuthority) &&
            authority.ApiClient.IsCurrentContext(context);
        MarkerDetailsPreferences preferences;
        try { preferences = await authority.SettingsApi.GetMarkerDetailsPreferencesAsync(context, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }
        catch { return; } // A failed optional read must not replace accepted preferences.
        lock (_markerDetailsGate)
        {
            if (ct.IsCancellationRequested || !Current()) return;
            _markerDetails = preferences; _markerDetailsAuthority = authority; _markerDetailsContext = context;
            SendMarkerDetailsToOsc();
        }
        _subtitleDispatcher?.TryEnqueue(() =>
        {
            lock (_markerDetailsGate)
                if (Current()) InvokeSubscribersSafely(MarkerDetailsChanged, nameof(MarkerDetailsChanged));
        });
    }

    private void ResetMarkerDetails()
    {
        lock (_markerDetailsGate)
        {
            ++_markerDetailsGeneration;
            // Retire in-flight reads and old labels, not this owner's accepted preferences.
            SendMarkerDetailsToOsc(clear: true);
        }
    }

    // A channel plays what its schedule says from where that is: nothing of a program is marked or skipped.
    private IEnumerable<FileVersion> MarkerVersions() => _tvProgram != null ? [] : Versions
        .Concat(WatchDetail?.Versions ?? [])
        .Concat((WatchDetail?.PlaybackVariants ?? []).SelectMany(variant => variant.Parts ?? [])
            .SelectMany(part => part.Versions ?? [])).Distinct();

    private FileVersion? CurrentMarkerVersion => MarkerVersions().FirstOrDefault(version =>
        version.FileId == (_playbackManager?.CurrentSession?.MediaFileId ?? 0));

    // A file's missing marker is authoritative. The WebUI uses the first
    // inventory version only when it cannot resolve the active file at all.
    private TimeRange? MarkerTimingFor(string kind)
    {
        var version = CurrentMarkerVersion ?? MarkerVersions().FirstOrDefault();
        return kind switch
        {
            "intro" => version?.Intro,
            "recap" => version?.Recap,
            "credits" => version?.Credits,
            "preview" => version?.Preview,
            _ => null,
        };
    }

    private TimeRange? MarkerProvenanceFor(string kind)
    {
        // A version with no provenance must not inherit another version's
        // primary-file metadata from the top-level compatibility projection.
        var version = CurrentMarkerVersion;
        if (version is null && _playbackManager?.CurrentSession is not null) return null;
        return kind switch
        {
            "intro" => version is not null ? version.Intro : WatchDetail?.Intro,
            "recap" => version is not null ? version.Recap : WatchDetail?.Recap,
            "credits" => version is not null ? version.Credits : WatchDetail?.Credits,
            "preview" => version is not null ? version.Preview : WatchDetail?.Preview,
            _ => null,
        };
    }

    private void SendMarkerDetailsToOsc(bool clear = false)
    {
        lock (_markerDetailsGate)
        {
            var player = _mpv;
            if (player is null) return;
            var authority = _activeAuthority;
            var context = authority.ApiClient.CaptureContext();
            var content = ContentId ?? WatchDetail?.ContentId ?? "";
            var file = _playbackManager?.CurrentSession?.MediaFileId ?? 0;
            var load = Volatile.Read(ref _fileLoadGeneration);
            var labels = new Dictionary<string, object?>
            {
                ["content_id"] = content, ["file_id"] = file, ["load_generation"] = load,
                ["preference_generation"] = _markerDetailsGeneration,
            };
            foreach (var kind in new[] { "intro", "recap", "credits", "preview" }) labels[kind] = clear ? "" : GetMarkerDetailsLabel(kind) ?? "";
            if (!ReferenceEquals(player, _mpv) || !ReferenceEquals(authority, _activeAuthority) || !authority.ApiClient.IsCurrentContext(context)
                || load != Volatile.Read(ref _fileLoadGeneration) || file != (_playbackManager?.CurrentSession?.MediaFileId ?? 0)
                || content != (ContentId ?? WatchDetail?.ContentId ?? "")) return;
            // The receiver validates this owner too: a delayed send may arrive
            // after the next load's reset even when composition was current.
            player.SendScriptMessage("osc-set-marker-details", JsonSerializer.Serialize(labels));
        }
    }

    public string? GetMarkerDetailsLabel(string kind)
    {
        lock (_markerDetailsGate)
        {
            var preferences = MarkerDetails;
            return MarkerProvenance.Label(MarkerProvenanceFor(kind), preferences.ShowConfidence, preferences.ShowSource);
        }
    }
}
