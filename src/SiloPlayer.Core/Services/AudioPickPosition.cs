using SiloPlayer.Core.Models.Playback;

namespace SiloPlayer.Core.Services;

/// <summary>Where a picked audio track is in another version of the title (official <c>audioPickIndexOn</c>, #7311).</summary>
public static class AudioPickPosition
{
    /// <summary>
    /// An identical track at the same position keeps the pick, even among duplicates. A pick without a language
    /// follows a match unique in both versions, or keeps its position if the language and commentary roles allow it.
    /// Otherwise return null for language matching or Auto.
    /// </summary>
    public static int? On(IReadOnlyList<AudioTrackInfo> pickedTracks, IReadOnlyList<AudioTrackInfo> tracks, int picked)
    {
        if (picked < 0 || picked >= pickedTracks.Count) return null;
        var source = pickedTracks[picked];
        var key = Key(source);
        var index = picked;
        if (picked >= tracks.Count || Key(tracks[picked]) != key)
        {
            if (NamesLanguage(source.Language)) return null;
            var matches = Enumerable.Range(0, tracks.Count).Where(i => Key(tracks[i]) == key).Take(2).ToArray();
            if (matches.Length == 1 && pickedTracks.Count(track => Key(track) == key) == 1) index = matches[0];
            else if (picked >= tracks.Count || NamesLanguage(tracks[picked].Language) ||
                IsCommentary(tracks[picked]) != IsCommentary(source)) return null;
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
    internal static bool NamesLanguage(string? value) => Text(value) is not ("" or "und" or "mul" or "zxx" or "mis");

    internal static bool HasKnownCodec(AudioTrackInfo track) => Text(track.Codec) is not ("" or "unknown");

    internal static bool IsCommentary(AudioTrackInfo track)
        => $"{track.Title} {track.EmbeddedTitle}".Contains("commentary", StringComparison.OrdinalIgnoreCase);
}
