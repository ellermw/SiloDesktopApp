using SiloPlayer.Core.Services.LiveTv;

namespace SiloPlayer.Services.LiveTv;

// The source's own HEVC may turn out not to play here: it is then left out for the channel, which starts
// anew as H.264 (LiveSessionController.PlayerFailed), at the place the viewer had gone back to.
public sealed partial class LiveChannelPlayback
{
    /// <summary>How long the picture may be missing. After an outage it often stands two or three seconds longer than the sound.</summary>
    private const long PictureMissingMs = 8_000;

    /// <summary>What has come to mpv since the picture moved last: how much, since when without a long gap, and when the newest of it.</summary>
    private (Loaded? Load, long AdvancedMs, LivePictureDelivery Delivery, long SinceMs, long NewestMs, double MediaMs) _arriving;

    /// <summary>The moment the viewer had gone back to in the HEVC that another stream takes over from.</summary>
    private long? _leftAtMs;
    private bool _leftDirect;

    /// <summary>
    /// Whether a decoder gives no picture and reports no error: segments of the source's HEVC keep coming,
    /// and the picture stands still or never showed. Asked with every look at the picture.
    /// </summary>
    private bool PictureMissing(Loaded load, long now)
    {
        if (!load.WatchPicture) return false;
        var delivery = load.Relay.PictureDelivery;
        var advanced = _arriving.Load != load || _arriving.AdvancedMs != load.LastAdvanceMs;
        if (advanced || _arriving.Delivery.Generation != delivery.Generation)
        {
            // After a break, even deliveries between samples belong only to the new run.
            var baseline = advanced && load.Started ? delivery : delivery with { Seconds = 0 };
            _arriving = (load, load.LastAdvanceMs, baseline, 0, 0, 0);
        }
        var freshMs = (delivery.Seconds - _arriving.Delivery.Seconds) * 1_000;
        if (freshMs <= 0) return false;
        // Allow a late segment, including on channels with long segments, but never count silence
        // toward the diagnosis. Only a fresh delivery can complete the observation interval.
        var window = load.Relay.Window;
        var segment = window?.Segment ?? 2;
        // As in LiveFollow, hold-back beyond three segments allows for a whole burst.
        var burst = Math.Max(0, (window?.HoldBack ?? 0) - 3 * segment);
        // The relay waits one target duration between polls when the playlist grows, so a gap
        // that long between batches of shorter segments is normal, not an outage. Only the
        // previous segment sets the jitter allowance; buffered media cannot extend it.
        var last = _arriving.Delivery.LastDuration;
        var cadence = Math.Max(Math.Max(Math.Max(last, delivery.LastDuration), segment), burst);
        var jitterMs = last * 500 + SampleMs;
        var gapMs = Math.Clamp(cadence * 1_000 + jitterMs, 3_000, GiveUpMs / 2);
        if (_arriving.NewestMs == 0 || now - _arriving.NewestMs > gapMs ||
            now - _arriving.SinceMs > _arriving.MediaMs + jitterMs)
            _arriving = _arriving with { SinceMs = now, MediaMs = 0 };
        _arriving.MediaMs += freshMs;
        _arriving.Delivery = delivery;
        _arriving.NewestMs = now;
        return now - _arriving.SinceMs >= PictureMissingMs && _arriving.MediaMs >= PictureMissingMs;
    }

    /// <summary>Keeps the place of a viewer who has gone back, for the stream that may take over from this one.</summary>
    private void NotePlace(Loaded load)
    {
        // The two streams can have different hold-backs. Date the picture from the media edge, not the live button.
        if (!load.WatchPicture) return;
        _leftDirect = load.Direct;
        _leftAtMs = !_following && !_paused && Place() is { } now
            ? _clock.NowMs - (long)(((_edge.End(_clock.NowMs) ?? now.End) - now.At) * 1000) : null;
    }

    /// <summary>
    /// Under the cover still: a stream that takes over from the HEVC goes to the place the viewer had gone
    /// back to first, or says that it is live again. True while it is on its way there.
    /// </summary>
    private bool ReturnsToPlace(Loaded load)
    {
        if (load.Direct || load.Hevc && !_leftDirect || _leftAtMs is not { } left) return false;
        _leftAtMs = null;
        if (Followed is not { ReliableSeeks: true } window || WindowSeconds < LiveTimelineView.MinWindowSeconds)
        {
            SayRestarted();
            return false;
        }
        var edge = _edge.End(_clock.NowMs) ?? window.End;
        var now = LivePosition.Of(window, edge, _surface.Position, WindowSeconds);
        var place = edge - (_clock.NowMs - left) / 1000d;
        if (place < now.Earliest || place >= window.End)
        {
            SayRestarted();
            return false;
        }
        load.LastAdvanceMs = _clock.NowMs;
        Seek(place);
        _following = false;
        return true;
    }
}
