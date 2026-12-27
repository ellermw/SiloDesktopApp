using System.Globalization;
using SiloPlayer.Core.Models.Admin;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>Live sessions and active scans as the dashboard reads them.</summary>
public sealed record DashboardActivityFeedSnapshot(
    bool SessionsLoaded,
    string? SessionsError,
    IReadOnlyList<DashboardSession> Sessions,
    bool ScansLoaded,
    IReadOnlyList<DashboardActiveScan> Scans);

/// <summary>
/// The shared activity data the dashboard consumes. The app's single
/// <see cref="ServerActivityStore"/> owns the admin channel lease, the strict
/// session drain and the 5s event coalescing; the dashboard never opens a
/// second subscription or a second sessions read.
/// </summary>
public interface IDashboardActivityFeed
{
    DashboardActivityFeedSnapshot Current { get; }
    /// <summary>Raised after the shared data changes, on any thread.</summary>
    event Action? Changed;
    /// <summary>Declares demand for the shared reads while the dashboard is mounted.</summary>
    IDisposable AcquireReads();
    Task EnsureSessionsAsync();
    Task RefreshSessionsAsync();
}

/// <summary>Adapter over the app-lifetime <see cref="ServerActivityStore"/>.</summary>
public sealed class ServerActivityDashboardFeed : IDashboardActivityFeed, IDisposable
{
    private readonly ServerActivityStore _store;
    private readonly object _gate = new();
    private ServerActivitySnapshot? _source;
    private DashboardActivityFeedSnapshot? _mapped;
    private DashboardActivityFeedSnapshot? _notified;

    public ServerActivityDashboardFeed(ServerActivityStore store)
    {
        _store = store;
        Update(_store.Current);
        _notified = _mapped;
        _store.Changed += OnChanged;
    }

    public event Action? Changed;

    public DashboardActivityFeedSnapshot Current
    {
        get
        {
            var source = _store.Current;
            lock (_gate)
            {
                Update(source);
                return _mapped!;
            }
        }
    }

    public IDisposable AcquireReads() => _store.AcquireReads();
    public Task EnsureSessionsAsync() => _store.EnsureSessionsAsync();
    public Task RefreshSessionsAsync() => _store.RefreshSessionsAsync();

    private void OnChanged(ServerActivitySnapshot snapshot)
    {
        lock (_gate)
        {
            Update(snapshot);
            // Current may have mapped this publication before the event arrived.
            if (ReferenceEquals(_notified, _mapped)) return;
            _notified = _mapped;
        }
        Changed?.Invoke();
    }

    private void Update(ServerActivitySnapshot source)
    {
        var before = _source;
        if (before != null && source.Version < before.Version) return;
        var sessionsChanged = before == null || source.Epoch != before.Epoch || !ReferenceEquals(source.Sessions, before.Sessions);
        var scansChanged = before == null || source.Epoch != before.Epoch || !source.Scans.SequenceEqual(before.Scans);
        var changed = sessionsChanged || scansChanged || before!.SessionsLoaded != source.SessionsLoaded ||
            before.SessionsError != source.SessionsError || before.ScansLoaded != source.ScansLoaded;
        _source = source;
        if (!changed) return;
        _mapped = new(source.SessionsLoaded, source.SessionsError,
            sessionsChanged ? source.Sessions.Select(MapSession).ToArray() : _mapped!.Sessions,
            source.ScansLoaded, scansChanged ? MapScans(source) : _mapped!.Scans);
    }

    public static DashboardActivityFeedSnapshot Map(ServerActivitySnapshot snapshot)
        => new(snapshot.SessionsLoaded, snapshot.SessionsError,
            snapshot.Sessions.Select(MapSession).ToArray(), snapshot.ScansLoaded, MapScans(snapshot));

    private static IReadOnlyList<DashboardActiveScan> MapScans(ServerActivitySnapshot snapshot)
        => snapshot.Scans.Select(scan => new DashboardActiveScan(scan.Id, scan.LibraryId, scan.Mode, scan.Path, "", scan.Status, null,
            scan.Result?.TotalFiles, scan.Result?.FilesProcessed, scan.Result?.Message)).ToArray();

    public static DashboardSession MapSession(AdminActivitySession session) => new()
    {
        SessionId = session.SessionId,
        UserId = session.UserId,
        Username = session.Username,
        ProfileId = session.ProfileId,
        ProfileName = session.ProfileName,
        MediaFileId = session.MediaFileId,
        MediaTitle = session.MediaTitle,
        MediaType = session.MediaType,
        MediaItemId = session.MediaItemId,
        PosterUrl = session.PosterUrl,
        SeriesTitle = session.SeriesTitle,
        SeasonNumber = session.SeasonNumber,
        EpisodeNumber = session.EpisodeNumber,
        StartedAt = DateTimeOffset.TryParse(session.StartedAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var started) ? started : null,
        PositionSeconds = session.PositionSeconds,
        PositionUpdatedAt = session.PositionUpdatedAt,
        FileDuration = session.FileDuration,
        IsPaused = session.IsPaused,
        HasPlaybackControl = session.HasPlaybackControl,
        PlayMethod = session.PlayMethod,
        EffectivePlayMethod = session.EffectivePlayMethod,
        VideoDecision = session.VideoDecision,
        AudioDecision = session.AudioDecision,
        TranscodeAudio = session.TranscodeAudio,
        IsJellyfinClient = session.IsJellyfinClient,
        Origin = session.Origin,
        ClientLabel = session.ClientLabel,
        ClientName = session.ClientName,
        ClientVersion = session.ClientVersion,
        ClientBuild = session.ClientBuild,
        ClientUserAgent = session.ClientUserAgent,
        MediaTransport = session.MediaTransport,
        StreamLocation = session.StreamLocation,
        RoutingNetworkProvider = session.RoutingNetworkProvider,
        RoutingWorkload = session.RoutingWorkload,
        RoutingExecution = session.RoutingExecution,
        RoutingExecutionNodeId = session.RoutingExecutionNodeId,
        RoutingExecutionNodeName = session.RoutingExecutionNodeName,
        RoutingEgress = session.RoutingEgress,
        RoutingEgressNodeId = session.RoutingEgressNodeId,
        RoutingEgressNodeName = session.RoutingEgressNodeName,
        ReportingNode = session.ReportingNode,
        NodeDisplayName = session.NodeDisplayName,
    };

    public void Dispose()
    {
        _store.Changed -= OnChanged;
        Changed = null;
    }
}
