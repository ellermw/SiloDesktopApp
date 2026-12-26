using SiloPlayer.Core.Models.Settings;

namespace SiloPlayer.Services;

public partial class PlayerService
{
    // Captions are not kept waiting for a slow answer any longer than this.
    private const int CaptionLookWaitMs = 2_000;

    /// <summary>
    /// The profile's subtitle look, for a channel's captions. A title reads it with its other subtitle
    /// preferences; its timing is for titles and stays out of a channel. Null when it cannot be read.
    /// </summary>
    private async Task<(SubtitleAppearance Look, SubtitleBrightness Brightness)?> ReadCaptionLookAsync(CancellationToken cancellationToken)
    {
        try
        {
            var state = await _localAuthority.SettingsApi.Subtitles.LoadAsync(_localAuthority.ApiClient.CaptureContext(), cancellationToken).ConfigureAwait(false);
            return (state.Appearance.Clone(), state.EffectiveBrightness);
        }
        catch (Exception error)
        {
            if (!cancellationToken.IsCancellationRequested) LogToFile("state_trace.txt", $"Caption look not read: {error.GetType().Name}");
            return null;
        }
    }

    private sealed partial class LiveSurface
    {
        // Read once for the time the viewer spends with channels, and again if it could not be had.
        private Task<(SubtitleAppearance Look, SubtitleBrightness Brightness)?>? _captionLook;
        private bool _captionLookMissed;
        private int _captionShows;

        public void ShowCaptions(bool shown)
        {
            var show = ++_captionShows;
            if (shown) _ = ShowCaptionsAsync(show);
            else InLine(_ => Send("osc-live-captions", "false"));
        }

        private async Task ShowCaptionsAsync(int show)
        {
            if (_captionLook == null || _captionLookMissed) _captionLook = player.ReadCaptionLookAsync(_over.Token);
            _captionLookMissed = false;
            var reading = _captionLook;
            if (await Task.WhenAny(reading, Task.Delay(CaptionLookWaitMs)) != reading) Show(null);
            var read = await reading;
            if (reading == _captionLook) _captionLookMissed = read == null;
            Show(read);

            void Show((SubtitleAppearance Look, SubtitleBrightness Brightness)? read)
            {
                if (!Mine || show != _captionShows || player._live == null) return;
                // Kept where a title's are: a change of the display's range finds them there, and so does a look saved
                // meanwhile. A program of a scheduled channel takes its own away with it.
                if (player._subtitleAppearance == null && read is { } known) (player._subtitleAppearance, player._subtitleBrightness) = known;
                var look = player._subtitleAppearance ?? new();
                InLine(_ =>
                {
                    player.PushSubtitleAppearanceToMpv(look);
                    Send("osc-live-captions", "true");
                });
            }
        }
    }
}
