namespace SiloPlayer.Services;

public partial class PlayerService
{
    private static readonly TimeSpan ProfileSwitchDrain = TimeSpan.FromSeconds(5);

    // A start that is still being prepared may not have a visible player yet.
    private bool NeedsProfileSwitchClose => _closing || State != PlayerState.Idle || IsLiveTv ||
        _playbackCts != null || _playbackManager != null || PendingReplacement() != null;

    /// <summary>
    /// Playback belongs to the profile that started it, so choosing another one ends it (official #6608). Call this before
    /// the other profile is selected: the last position and the stop are refused once the identity has changed. The wait is
    /// bounded, but only remote writes may outlive a successful switch. A false result leaves the current profile selected.
    /// Choosing the same profile again keeps playing, and so does a SiloCast session, which plays under its own identity.
    /// </summary>
    public async Task<bool> CloseBeforeProfileSwitchAsync(string profileId)
    {
        if (HasRemoteAuthority || string.Equals(_localAuthority.Auth.SelectedProfileId, profileId, StringComparison.Ordinal)) return true;
        using var drain = new CancellationTokenSource(ProfileSwitchDrain);
        if (NeedsProfileSwitchClose)
        {
            try { await CloseAsync().WaitAsync(drain.Token); }
            catch (Exception ex)
            {
                // WaitAsync cancels only the wait. The ongoing close can still own native output.
                LogToFile("state_trace.txt", $"Profile switch blocked by playback close: {ex.GetType().Name}");
                return false;
            }
        }
        try
        {
            await Task.WhenAll(PendingProgressSave, Volatile.Read(ref _liveStopping)).WaitAsync(drain.Token);
        }
        catch (Exception ex) { LogToFile("state_trace.txt", $"Final playback writes did not finish before the profile switch: {ex.GetType().Name}"); }
        // Another local start may have arrived while the final writes were pending.
        return HasRemoteAuthority || !NeedsProfileSwitchClose;
    }
}
