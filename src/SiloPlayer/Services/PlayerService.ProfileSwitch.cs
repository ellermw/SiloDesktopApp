namespace SiloPlayer.Services;

public partial class PlayerService
{
    private static readonly TimeSpan ProfileSwitchDrain = TimeSpan.FromSeconds(5);
    private int _profileSwitches;
    private bool LocalStartsBlocked => Volatile.Read(ref _profileSwitches) != 0;

    private sealed class ProfileSwitch(PlayerService player) : IDisposable
    {
        private PlayerService? _player = player;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _player, null) is { } owner)
                Interlocked.Decrement(ref owner._profileSwitches);
        }
    }

    /// <summary>
    /// Hold the returned lease through SelectProfile, including when abandoning a superseded choice.
    /// A local close must succeed; only the outgoing network writes may outlive the switch.
    /// </summary>
    public async Task<IDisposable?> CloseBeforeProfileSwitchAsync(string profileId)
    {
        if (string.Equals(_localAuthority.Auth.SelectedProfileId, profileId, StringComparison.Ordinal)) return null;
        Interlocked.Increment(ref _profileSwitches);
        var lease = new ProfileSwitch(this);
        try
        {
            if (HasRemoteAuthority) return lease;
            // A start in preparation may not yet have a visible player. Timing out this wait
            // does not stop mpv, so never turn that timeout into a successful selection.
            if (_closing || State != PlayerState.Idle || IsLiveTv || _playbackCts != null || _playbackManager != null ||
                _playRequestCts != null || PendingReplacement() != null)
                await CloseLocalAsync().WaitAsync(ProfileSwitchDrain);

            try { await Task.WhenAll(PendingProgressSave, Volatile.Read(ref _liveStopping)).WaitAsync(ProfileSwitchDrain); }
            catch (Exception ex) { LogToFile("state_trace.txt", $"Final playback writes did not finish before the profile switch: {ex.GetType().Name}"); }

            if (!HasRemoteAuthority && (_closing || State != PlayerState.Idle || IsLiveTv || _playbackManager != null || _playbackCts != null))
                throw new InvalidOperationException("Local playback is still active.");
            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }
}
