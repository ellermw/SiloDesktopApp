using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Services.LiveTv;

namespace SiloPlayer.Services.LiveTv;

// The playback information of a live channel. The controls own the panel and say when it opens and closes;
// while it is open its rows are built here once a second from the session's latest answer and what the player
// measures, and said when something in them changed. The controls offer it only for a session that plays
// (the "info" member of osc-live-set): a new session, another channel or an end closes it.
public sealed partial class LiveChannelPlayback
{
    private const long InfoMs = 1_000;

    private bool _infoShown;
    // Counts the readings: one that was asked for before the panel closed is dropped.
    private long _infoReads;
    private IDisposable? _infoTimer;
    private string _saidInfo = "";

    public void SetInfoShown(bool shown)
    {
        if (_stopped || shown == _infoShown) return;
        _infoShown = shown;
        _infoReads++;
        _infoTimer?.Dispose();
        _infoTimer = null;
        // A panel that opens again has nothing, whatever was said before.
        _saidInfo = "";
        if (shown) ReadInfo();
    }

    private void ReadInfo()
    {
        _infoTimer = null;
        if (_stopped || !_infoShown) return;
        var read = ++_infoReads;
        _clock.Observe(_surface.ReadPlayerAsync, reading => SayInfo(read, reading), _ => SayInfo(read, new()));
    }

    private void SayInfo(long read, LivePlayerReading reading)
    {
        if (_stopped || !_infoShown || read != _infoReads) return;
        _infoTimer = _clock.After(InfoMs, ReadInfo);
        if (Mine is not LivePlaying { Session: var session }) return;
        // Before the first picture mpv may still name what it played before.
        var player = _load is { Started: true }
            ? reading with { BehindLive = BehindLiveEdge() }
            : new LivePlayerReading(reading.PlayerWidth, reading.PlayerHeight);
        Say("osc-live-info", new Dictionary<string, object?>
        {
            ["title"] = AppStrings.Get("web.player.info.heading", null, "Playback info"),
            ["sections"] = LiveInfoSections.Build(session.Id, session.Playback, player, _controller.Stalls),
        }, ref _saidInfo);
    }

    /// <summary>Seconds from the picture to the playlist's end as it stands now; null where the picture has no place.</summary>
    private double? BehindLiveEdge()
        => Place() is { } place ? Math.Max(0, (_edge.End(_clock.NowMs) ?? place.End) - place.At) : null;
}
