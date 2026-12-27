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

    private async Task DrainOutgoingPlaybackAsync()
    {
        var live = _liveRetirement is { } retirement && _localAuthority.ApiClient.IsCurrentIdentityContext(retirement.Owner)
            ? retirement.Drain : Task.CompletedTask;
        try { await Task.WhenAll(PendingProgressSave, live).WaitAsync(ProfileSwitchDrain); }
        catch (Exception ex)
        {
            // An already-issued write may outlive the switch. A late live start or a
            // queued book overwrite still needs the outgoing identity to dispatch.
            if (!live.IsCompleted) throw;
            lock (_progressSaveGate)
                if (_bookWrites.Any(write => !write.Dispatched && _localAuthority.ApiClient.IsCurrentIdentityContext(write.Identity)))
                    throw;
            LogToFile("state_trace.txt", $"Final playback writes did not finish before the profile switch: {ex.GetType().Name}");
        }
    }

    internal async Task LogoutAfterPlaybackAsync()
    {
        var auth = _localAuthority.Auth;
        var session = auth.SessionGeneration;
        Interlocked.Increment(ref _profileSwitches);
        using var lease = new ProfileSwitch(this);
        try
        {
            await CloseLocalAsync().WaitAsync(ProfileSwitchDrain);
            await DrainOutgoingPlaybackAsync();
        }
        catch (Exception ex)
        {
            // Explicit sign-out remains possible even when the server is unreachable.
            LogToFile("state_trace.txt", $"Playback cleanup before logout: {ex.GetType().Name}");
        }
        if (session == auth.SessionGeneration) await auth.LogoutAsync();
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
            // A start in preparation may not yet have a visible player. Timing out this wait
            // does not stop mpv, so never turn that timeout into a successful selection.
            if (!HasRemoteAuthority && (_closing || State != PlayerState.Idle || IsLiveTv || _playbackCts != null || _playbackManager != null ||
                _playRequestCts != null || PendingReplacement() != null))
                await CloseLocalAsync().WaitAsync(ProfileSwitchDrain);

            // A remote player can have taken over while a local channel start was still in flight.
            await DrainOutgoingPlaybackAsync();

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
