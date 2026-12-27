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
        var owner = _localAuthority.ApiClient.CaptureIdentityContext();
        _liveRetirements.RemoveAll(entry => entry.Owner != owner || entry.Cleanup.Confirmed);
        var retrying = _liveRetirements.Any(entry => entry.Cleanup.Checked);
        var live = Task.WhenAll(_liveRetirements.Select(entry => entry.Cleanup.ForSwitch()));
        async Task ConfirmBookSavesAsync()
        {
            Task<bool[]> books;
            lock (_progressSaveGate)
                books = Task.WhenAll(_finalBookSaves.Where(entry => entry.Key.Owner == owner).Select(entry => entry.Value.Done.Task));
            if ((await books).Contains(false)) throw new InvalidOperationException("The last audiobook position was not confirmed.");
        }
        var confirmation = signingOut ? ConfirmBookSavesAsync() : Task.CompletedTask;
        // A retried DELETE has its own five-second cancellation budget. Allow its transport
        // and retirement continuations to unwind before checking for outstanding work.
        var deadline = retrying ? ProfileSwitchDrain + TimeSpan.FromSeconds(2) : ProfileSwitchDrain;
        try { await Task.WhenAll(PendingProgressSave, live, confirmation).WaitAsync(deadline); }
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
                // Dispatch alone does not cover a 401 refresh and replay. Keep the
                // outgoing credentials until the final result or explicit consent.
                await Task.WhenAll(live, confirmation, dispatch).WaitAsync(TimeSpan.FromSeconds(40));
            }
            else if (!dispatch.IsCompletedSuccessfully || !live.IsCompleted) throw;
            else if (!live.IsCompletedSuccessfully)
            {
                // No start or stop is still in flight. An unanswered start may have
                // left no session id at all; only the viewer can accept that uncertainty.
                if (!retrying || (!HasRemoteAuthority && (_closing || State != PlayerState.Idle || IsLiveTv || _playbackManager != null || _playbackCts != null)) ||
                    !_localAuthority.ApiClient.IsCurrentIdentityContext(owner) || !await ConfirmUncertainCleanupAsync(false) ||
                    !_localAuthority.ApiClient.IsCurrentIdentityContext(owner)) throw;
            }
            LogToFile("state_trace.txt", $"Final playback writes did not finish before the profile switch: {ex.GetType().Name}");
        }
    }

    private static async Task<bool> ConfirmUncertainCleanupAsync(bool signingOut)
    {
        if (App.MainWindowInstance?.Content?.XamlRoot is not { } root) return false;
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = "Playback cleanup couldn't be confirmed",
            Content = signingOut ? "A stream may still be active on the server or your last position may not be saved."
                : "A Live TV stream may still be active on the server. Stay on this profile to retry cleanup later.",
            PrimaryButtonText = signingOut ? "Sign out anyway" : "Switch anyway",
            CloseButtonText = signingOut ? "Stay signed in" : "Stay on this profile",
            DefaultButton = ContentDialogButton.Close,
        };
        try { return await dialog.ShowAsync() == ContentDialogResult.Primary; }
        catch (Exception) { return false; } // Another dialog or a closing shell cannot grant consent.
    }

    internal async Task LogoutAfterPlaybackAsync()
    {
        var auth = _localAuthority.Auth;
        var session = auth.SessionGeneration;
        Interlocked.Increment(ref _profileSwitches);
        using var lease = new ProfileSwitch(this);
        try
        {
            // Retry only failures from an earlier close, never loop on this attempt's final save.
            RetryFailedBookSaves(_localAuthority.ApiClient.CaptureIdentityContext());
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
            if (_liveRetirements.Any(entry => !entry.Cleanup.Settled))
            {
                App.Services.GetService<ToastService>()?.Error("Playback is still stopping. Try signing out again.");
                return;
            }
            if (session != auth.SessionGeneration || !await ConfirmUncertainCleanupAsync(true)) return;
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
