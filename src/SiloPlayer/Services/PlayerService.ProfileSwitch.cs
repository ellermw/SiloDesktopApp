using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Controls;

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

    private async Task DrainOutgoingPlaybackAsync(bool signingOut = false)
    {
        var live = _liveRetirement is { } retirement && _localAuthority.ApiClient.IsCurrentIdentityContext(retirement.Owner)
            ? retirement.Drain : Task.CompletedTask;
        try { await Task.WhenAll(PendingProgressSave, live).WaitAsync(ProfileSwitchDrain); }
        catch (Exception ex)
        {
            // An already-issued write may outlive the switch. A late live start or a
            // queued book overwrite still needs the outgoing identity to dispatch.
            Task dispatch;
            lock (_progressSaveGate)
                dispatch = Task.WhenAll(_bookWrites.Where(write => _localAuthority.ApiClient.IsCurrentIdentityContext(write.Identity))
                    .Select(write => write.Sent.Task));
            if (signingOut)
            {
                // Allow the live start deadline plus time for its DELETE. Do not wait
                // another full request timeout for already dispatched catalog writes.
                await Task.WhenAll(live, dispatch).WaitAsync(TimeSpan.FromSeconds(40));
            }
            else if (!live.IsCompletedSuccessfully || !dispatch.IsCompletedSuccessfully) throw;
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
            // A timeout cannot stop a player still waiting for its transport gate.
            await CloseLocalAsync();
        }
        catch (Exception ex)
        {
            LogToFile("state_trace.txt", $"Local close before logout: {ex.GetType().Name}");
            App.Services.GetService<ToastService>()?.Error("Couldn't stop playback. Try signing out again.");
            return;
        }
        try { await DrainOutgoingPlaybackAsync(signingOut: true); }
        catch (Exception ex)
        {
            LogToFile("state_trace.txt", $"Playback cleanup before logout: {ex.GetType().Name}");
            if (session != auth.SessionGeneration || App.MainWindowInstance?.Content?.XamlRoot is not { } root) return;
            var dialog = new ContentDialog
            {
                XamlRoot = root,
                Title = "Playback cleanup couldn't be confirmed",
                Content = "A stream may still be active on the server or your last position may not be saved.",
                PrimaryButtonText = "Sign out anyway",
                CloseButtonText = "Stay signed in",
                DefaultButton = ContentDialogButton.Close,
            };
            try { if (await dialog.ShowAsync() != ContentDialogResult.Primary) return; }
            catch (Exception) { return; } // Another dialog or a closing shell cannot grant consent.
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
