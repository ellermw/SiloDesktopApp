using static SiloPlayer.Player.MpvInterop;

namespace SiloPlayer.Player;

/// <summary>The measured inputs for subtitle brightness by dynamic range (official #5994).</summary>
public sealed record VideoDynamicRangeSignals(string? TargetTransfer, string? SourceTransfer, int? DolbyVisionProfile);

public sealed partial class MpvPlayer
{
    private const ulong UdVideoTransfer = 9, UdTargetTransfer = 10;

    /// <summary>
    /// Raised on mpv's event thread when the decoded video's or the output target's transfer changes: a new file, a
    /// reconfigured output, or the window moving to a display with HDR turned on or off. Never raised per frame.
    /// </summary>
    public event Action? VideoDynamicRangeChanged;

    private void ObserveVideoDynamicRange()
    {
        mpv_observe_property(_mpvHandle, UdVideoTransfer, "video-params/gamma", MPV_FORMAT_NONE);
        mpv_observe_property(_mpvHandle, UdTargetTransfer, "video-target-params/gamma", MPV_FORMAT_NONE);
    }

    private void HandleVideoDynamicRangeChange() => InvokeSafely(VideoDynamicRangeChanged, nameof(VideoDynamicRangeChanged));

    /// <summary>Reads only transfer names and the selected video track's Dolby Vision profile.</summary>
    public VideoDynamicRangeSignals? ReadVideoDynamicRangeSignals()
    {
        using var lease = EnterNative();
        if (!lease.Active) return null;
        string? Read(string property) => GetPropertyText(property);
        int? profile = null;
        var trackCount = Math.Clamp((int)GetPropertyDouble("track-list/count"), 0, 128);
        for (var index = 0; index < trackCount; index++)
        {
            if (Read($"track-list/{index}/type") != "video" || Read($"track-list/{index}/selected") != "yes") continue;
            if (int.TryParse(Read($"track-list/{index}/dolby-vision-profile"), out var value) && value > 0) profile = value;
            break;
        }
        return new(Read("video-target-params/gamma"), Read("video-params/gamma"), profile);
    }
}
