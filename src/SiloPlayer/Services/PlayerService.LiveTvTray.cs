using SiloPlayer.Core.Services.Tv;

namespace SiloPlayer.Services;

public partial class PlayerService
{
    /// <summary>The window a channel is on in, while something can stand beside its picture; null in a small or hidden player.</summary>
    internal MpvVideoWindow? LiveStage => _live != null && State is PlayerState.Expanded or PlayerState.Fullscreen && _videoWindow is { } video && video.Hwnd != IntPtr.Zero ? video : null;

    internal (string Server, string? ProfileId) LiveViewer => (_liveOwner.BaseUrl, _liveOwner.ProfileId);

    /// <summary>The words for times, in the zone and the hours the controls use.</summary>
    internal LiveTimeText LiveTimeWords()
    {
        var times = LiveTimesNow();
        return new(times.Zone.Id, times.ClockPreference);
    }

    /// <summary>
    /// Moves the picture into what is left beside the channel list. The window, and so its swap chain and its fullscreen, stay
    /// as they are: mpv draws the picture smaller in it. With no share it has the whole window again.
    /// </summary>
    /// <param name="right">The share of the window's width taken at the right.</param>
    /// <param name="bottom">The share of its height taken at the bottom.</param>
    internal void InsetLivePicture(double right, double bottom)
    {
        if (_mpv is not { } mpv) return;
        // In turn and off the UI thread, as everything that has mpv draw anew.
        _liveOutput = _liveOutput.ContinueWith(_ =>
        {
            try
            {
                mpv.SetProperty("video-margin-ratio-right", Share(right));
                mpv.SetProperty("video-margin-ratio-bottom", Share(bottom));
            }
            catch (ObjectDisposedException) { }
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);

        // mpv shows no picture at all where nothing is left for it.
        static string Share(double share) => Math.Clamp(share, 0, .95).ToString("0.#####", System.Globalization.CultureInfo.InvariantCulture);
    }
}
