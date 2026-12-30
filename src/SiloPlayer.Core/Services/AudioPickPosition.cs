using SiloPlayer.Core.Models.Playback;

namespace SiloPlayer.Core.Services;

/// <summary>Where a picked audio track is in another version of the title (official <c>audioPickIndexOn</c>, #7311).</summary>
public static class AudioPickPosition
{
    /// <summary>
    /// The pick's index in <paramref name="tracks"/>, or null where its language has to find it. An identical track at the same position keeps the pick:
    /// a search would take the first of several identical ones. A pick that names no language follows its only identical track, or else keeps its position.
    /// </summary>
    public static int? On(IReadOnlyList<AudioTrackInfo> pickedTracks, IReadOnlyList<AudioTrackInfo> tracks, int picked)
    {
        if (picked < 0 || picked >= pickedTracks.Count || picked >= tracks.Count) return null;
        var key = Key(pickedTracks[picked]);
        var index = picked;
        if (Key(tracks[picked]) != key)
        {
            if (NamesLanguage(pickedTracks[picked].Language)) return null;
            var moved = pickedTracks.Count(track => Key(track) == key) == 1 ? tracks.ToList().FindIndex(track => Key(track) == key) : -1;
            if (moved >= 0) index = moved;
            else if (NamesLanguage(tracks[picked].Language)) return null;
        }
        // The server skips a track whose codec it does not know when another one is known.
        return HasKnownCodec(tracks[index]) || !tracks.Any(HasKnownCodec) ? index : null;
    }

    /// <summary>Equal for tracks with the same details, whatever the case and the spelling of the language. MP4 files say "und" where others have no tag.</summary>
    private static (string, string, string, string, string, int) Key(AudioTrackInfo track) =>
        (Language(track.Language), Text(track.Title), Text(track.EmbeddedTitle), Text(track.Codec), Text(track.Layout), track.Channels ?? 0);

    private static string Text(string? value) => value?.Trim().ToLowerInvariant() ?? "";

    private static string Language(string? value)
    {
        var text = Text(value).Replace('_', '-');
        if (text is "" or "und") return "";
        var cut = text.IndexOf('-');
        return cut < 0 ? MediaLanguageCatalog.Normalize(text) : MediaLanguageCatalog.Normalize(text[..cut]) + text[cut..];
    }

    /// <summary>False for no tag and for the codes that name no spoken language.</summary>
    private static bool NamesLanguage(string? value) => Text(value) is not ("" or "und" or "mul" or "zxx" or "mis");

    private static bool HasKnownCodec(AudioTrackInfo track) => Text(track.Codec) is not ("" or "unknown");
}
