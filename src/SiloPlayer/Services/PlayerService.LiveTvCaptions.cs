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
        private readonly string _captionOwner = Guid.NewGuid().ToString("N");
        private int _captionShows;

        public void ShowCaptions(bool shown)
        {
            var show = Interlocked.Increment(ref _captionShows);
            if (shown) _ = ShowCaptionsAsync(show);
            else InLine(_ => Send("osc-live-captions", "false", _captionOwner));
        }

        private async Task ShowCaptionsAsync(int show)
        {
            // The preference session is the only cache. Retiring a scheduled program clears it.
            if (player._subtitleAppearance != null) Show(null);
            else
            {
                var reading = player.ReadCaptionLookAsync(_over.Token);
                if (await Task.WhenAny(reading, Task.Delay(CaptionLookWaitMs)) != reading) Show(null);
                Show(await reading);
            }

            bool Current() => Mine && show == Volatile.Read(ref _captionShows) && player._live != null;

            void Show((SubtitleAppearance Look, SubtitleBrightness Brightness)? read)
            {
                if (!Current()) return;
                // Kept where a title's are: a change of the display's range finds them there, and so does a look saved
                // meanwhile. A program of a scheduled channel takes its own away with it.
                if (player._subtitleAppearance == null && read is { } known) (player._subtitleAppearance, player._subtitleBrightness) = known;
                var look = player._subtitleAppearance ?? new();
                InLine(_ =>
                {
                    if (!Current()) return;
                    player.PushSubtitleAppearanceToMpv(look);
                    if (Current()) Send("osc-live-captions", "true", _captionOwner);
                });
            }
        }
    }
}
