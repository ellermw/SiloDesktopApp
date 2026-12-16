using SiloPlayer.Core.Models.Playback;

namespace SiloPlayer.Core.Services;

/// <summary>The original file and source ordinal verified on a loaded direct stream.</summary>
public sealed record DirectAudioSource(FileVersion Version, int Index);

/// <summary>Maps source audio ordinals to the tracks actually delivered to mpv.</summary>
public static class NativeAudioSelection
{
    public static DirectAudioSource? Apply(PlaybackTransportKind transport, int sourceIndex,
        IReadOnlyList<int> audioTrackIds, Action<int> select, Func<int> readSelected, FileVersion? version = null)
    {
        if (audioTrackIds.Count == 0)
            return null; // Silent video is valid.

        // original_http carries the source inventory unchanged. Packaged
        // transports already contain the audio chosen by the server.
        var ordinal = transport == PlaybackTransportKind.DirectProgressive ? sourceIndex : 0;
        if (ordinal < 0 || ordinal >= audioTrackIds.Count)
            throw new InvalidOperationException("The selected audio track is missing from the loaded stream.");

        var id = audioTrackIds[ordinal];
        select(id);
        if (readSelected() != id)
            throw new InvalidOperationException("The player could not activate the selected audio track.");

        // Delivered ordinal zero on a packaged stream says nothing about the source ordinal.
        return transport == PlaybackTransportKind.DirectProgressive && version != null
            ? new DirectAudioSource(version, ordinal) : null;
    }
}
