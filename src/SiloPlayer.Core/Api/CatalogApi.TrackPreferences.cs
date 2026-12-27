using SiloPlayer.Core.Models.Catalog;

namespace SiloPlayer.Core.Api;

public partial class CatalogApi
{
    private readonly SemaphoreSlim _audioPreferenceWrites = new(1, 1);

    // An accepted playback pick survives read invalidation, but must never move to another profile.
    public Task SetAudioPrefsAsync(ApiIdentityContext owner, string preferenceId, AudioPreference request, CancellationToken ct = default)
        => WriteAudioPreferenceAsync(preferenceId, path => client.SendIdentityBoundNoContentAsync(owner, HttpMethod.Put, path, request, ct),
            () => client.IsCurrentIdentityContext(owner), ct);

    public Task SetAudioPrefsAsync(ApiRequestContext owner, string preferenceId, AudioPreference request, CancellationToken ct = default)
        => WriteAudioPreferenceAsync(owner, HttpMethod.Put, preferenceId, request, ct);

    public Task DeleteAudioPrefsAsync(ApiRequestContext owner, string preferenceId, CancellationToken ct = default)
        => WriteAudioPreferenceAsync(owner, HttpMethod.Delete, preferenceId, null, ct);

    private Task WriteAudioPreferenceAsync(ApiRequestContext owner, HttpMethod method,
        string preferenceId, AudioPreference? request, CancellationToken ct)
        => WriteAudioPreferenceAsync(preferenceId, path => client.SendNoContentRequestAsync(owner, method, path, request, ct),
            () => client.IsCurrentContext(owner), ct);

    private async Task WriteAudioPreferenceAsync(string preferenceId, Func<string, Task> send, Func<bool> ownerIsCurrent, CancellationToken ct)
    {
        await _audioPreferenceWrites.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await send($"/api/v2/audio-prefs/{Uri.EscapeDataString(preferenceId)}").ConfigureAwait(false);
            if (!ownerIsCurrent()) throw new OperationCanceledException("Audio preference owner changed.", ct);
        }
        finally { _audioPreferenceWrites.Release(); }
    }
}
