using System.Globalization;
using Microsoft.UI.Dispatching;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Models.Settings;
using SiloPlayer.Player;

namespace SiloPlayer.Services;

/// <summary>
/// Subtitle brightness by dynamic range (official #5994, settings revision 32). The web dims its subtitle layers with
/// CSS <c>filter: brightness(p)</c>. Here the same multiply is applied to the colours mpv draws styled text subtitles
/// with, and image subtitles on an HDR video get a proportionally lower <c>image-subs-hdr-peak</c>. ASS subtitles keep
/// their authored colours: libmpv has no brightness control for them that leaves the OSC and the authored styling alone.
/// </summary>
public partial class PlayerService
{
    private SubtitleBrightness _subtitleBrightness = SubtitleBrightness.Default;
    private SubtitleDynamicRange _subtitleDynamicRange = SubtitleDynamicRange.Sdr;
    private MpvPlayer? _imageSubtitlePeakOwner;
    private int? _imageSubtitlePeakBaseline;
    private MpvPlayer? _dynamicRangeSource;
    private Action? _mpvDynamicRangeHandler;

    /// <summary>The range of what is on screen now, from mpv's measured output and video transfer.</summary>
    public SubtitleDynamicRange ActiveSubtitleDynamicRange => _subtitleDynamicRange;
    /// <summary>The brightness the player applies (100% everywhere until a revision-32 server answers).</summary>
    public SubtitleBrightness ActiveSubtitleBrightness => _subtitleBrightness;
    /// <summary>Raised on the UI thread when the on-screen range changes.</summary>
    public event Action? SubtitleDynamicRangeChanged;

    private int ActiveSubtitleBrightnessPercent => _subtitleBrightness.For(_subtitleDynamicRange);

    /// <summary>Live preview from the in-player panel, under the same owner guards as <see cref="ApplySubtitleAppearance(Core.Models.Settings.SubtitleAppearance, PlaybackAuthorityScope, ApiRequestContext)"/>.</summary>
    public void ApplySubtitleBrightness(SubtitleBrightness brightness, PlaybackAuthorityScope authority, ApiRequestContext context)
    {
        if (!ReferenceEquals(authority, _activeAuthority) || !authority.ApiClient.IsCurrentContext(context)) return;
        if (_subtitleBrightness == brightness) return;
        _subtitleBrightness = brightness;
        if (_mpv != null && _subtitleAppearance != null) PushSubtitleAppearanceToMpv(_subtitleAppearance);
    }

    private string DimSubtitleColor(string color) => SubtitleBrightnessRendering.ScaleColor(color, ActiveSubtitleBrightnessPercent);

    private void PushImageSubtitlePeak(MpvPlayer mpv)
    {
        try
        {
            if (!ReferenceEquals(_imageSubtitlePeakOwner, mpv))
            {
                // mpv's own default is 100%; it is read once per player before this ever writes the property.
                _imageSubtitlePeakOwner = mpv;
                _imageSubtitlePeakBaseline = double.TryParse(mpv.GetPropertyText("image-subs-hdr-peak"), NumberStyles.Float,
                    CultureInfo.InvariantCulture, out var nits) && nits >= 10 ? (int)Math.Round(nits) : null;
            }
            if (_imageSubtitlePeakBaseline is not int baseline) return;
            mpv.SetProperty("image-subs-hdr-peak", SubtitleBrightnessRendering
                .ImageSubtitlePeak(baseline, ActiveSubtitleBrightnessPercent).ToString(CultureInfo.InvariantCulture));
        }
        catch (Exception ex) { LogToFile("state_trace.txt", $"Image subtitle brightness error: {ex.Message}"); }
    }

    private void WireSubtitleDynamicRange(MpvPlayer mpv)
    {
        UnwireSubtitleDynamicRange();
        _dynamicRangeSource = mpv;
        _mpvDynamicRangeHandler = () =>
        {
            if (_subtitleDispatcher == null) { RefreshSubtitleDynamicRange(mpv); return; }
            _subtitleDispatcher.TryEnqueue(DispatcherQueuePriority.Low, () => RefreshSubtitleDynamicRange(mpv));
        };
        mpv.VideoDynamicRangeChanged += _mpvDynamicRangeHandler;
    }

    private void UnwireSubtitleDynamicRange()
    {
        if (_dynamicRangeSource != null && _mpvDynamicRangeHandler != null)
            _dynamicRangeSource.VideoDynamicRangeChanged -= _mpvDynamicRangeHandler;
        _dynamicRangeSource = null;
        _mpvDynamicRangeHandler = null;
    }

    /// <summary>Runs only when mpv reports a transfer change, never per frame.</summary>
    private void RefreshSubtitleDynamicRange(MpvPlayer mpv)
    {
        if (!ReferenceEquals(mpv, _mpv)) return;
        var signals = mpv.ReadVideoDynamicRangeSignals();
        SetSubtitleDynamicRange(signals == null ? SubtitleDynamicRange.Sdr
            : SubtitleBrightnessRendering.ResolveRange(signals.TargetTransfer, signals.SourceTransfer, signals.DolbyVisionProfile));
    }

    private void SetSubtitleDynamicRange(SubtitleDynamicRange range)
    {
        if (range == _subtitleDynamicRange) return;
        var before = ActiveSubtitleBrightnessPercent;
        _subtitleDynamicRange = range;
        if (_mpv != null && _subtitleAppearance != null && before != ActiveSubtitleBrightnessPercent) PushSubtitleAppearanceToMpv(_subtitleAppearance);
        InvokeSubscribersSafely(SubtitleDynamicRangeChanged, nameof(SubtitleDynamicRangeChanged));
    }
}
