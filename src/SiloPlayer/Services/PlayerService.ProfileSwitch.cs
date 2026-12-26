namespace SiloPlayer.Services;

public partial class PlayerService
{
    private static readonly TimeSpan ProfileSwitchDrain = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Playback belongs to the profile that started it, so choosing another one ends it (official #6608). Call this before
    /// the other profile is selected: the last position and the stop are refused once the identity has changed. The wait is
    /// bounded, so a slow server cannot hold the picker. Choosing the same profile again keeps playing, and so does a
    /// SiloCast session, which plays under its own identity.
    /// </summary>
    public async Task CloseBeforeProfileSwitchAsync(string profileId)
    {
        if (HasRemoteAuthority || string.Equals(_localAuthority.Auth.SelectedProfileId, profileId, StringComparison.Ordinal)) return;
        try
        {
            using var drain = new CancellationTokenSource(ProfileSwitchDrain);
            // A start that is still being prepared has no player state yet, and its session would be the old profile's too.
            if (_closing || State != PlayerState.Idle || _playbackCts != null || _playbackManager != null || PendingReplacement() != null)
                await CloseAsync().WaitAsync(drain.Token);
            await Task.WhenAll(PendingProgressSave, Volatile.Read(ref _liveStopping)).WaitAsync(drain.Token);
        }
        catch (Exception ex) { LogToFile("state_trace.txt", $"Playback did not end cleanly before the profile switch: {ex.GetType().Name}"); }
    }
}
