using SiloPlayer.Core.Localization;

namespace SiloPlayer.Core.Services;

/// <summary>
/// One in-player audio pick being saved (official <c>useTrackChoicePersistence</c>). The pick plays whether or not the
/// save lands, so a failed save is only reported: never retried, and not at all once the profile that made it is gone.
/// </summary>
public static class AudioPreferenceSave
{
    /// <summary>Runs the write and returns the message to show when it failed for the profile that made it.</summary>
    public static async Task<string?> RunAsync(Func<Task> write, Func<bool> ownerIsCurrent, Action<Exception> failed)
    {
        try
        {
            await write().ConfigureAwait(false);
            return null;
        }
        catch (Exception ex)
        {
            failed(ex);
            return ownerIsCurrent()
                ? ReadableErrorText.Get(ex, AppStrings.Get("web.player.tracks.saveAudioFailed", fallback: "Failed to save audio preference"))
                : null;
        }
    }
}
