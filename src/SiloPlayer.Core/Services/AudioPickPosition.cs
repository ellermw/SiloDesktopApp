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
        // The server skips a track whose codec it does not know when another one is known.
        var requireKnownCodec = tracks.Any(HasKnownCodec);
        bool Eligible(int i) => !requireKnownCodec || HasKnownCodec(tracks[i]);
        var exactIndex = picked;
        if (picked >= tracks.Count || Key(tracks[picked]) != key)
        {
            if (NamesLanguage(source.Language)) return null;
            var matches = Enumerable.Range(0, tracks.Count).Where(i => Key(tracks[i]) == key).Take(2).ToArray();
            exactIndex = matches.Length == 1 && pickedTracks.Count(track => Key(track) == key) == 1 ? matches[0] : -1;
        }
        if (exactIndex >= 0 && Eligible(exactIndex)) return exactIndex;

        // A special tag can identify a moved track even when its encoding or title changed.
        var tag = Text(source.Language);
        if (tag is "mul" or "zxx" or "mis")
        {
            bool MatchesTag(int i) => Eligible(i) && Text(tracks[i].Language) == tag &&
                IsCommentary(tracks[i]) == IsCommentary(source);
            if (picked < tracks.Count && MatchesTag(picked)) return picked;
            var tagged = Enumerable.Range(0, tracks.Count).Where(MatchesTag).Take(2).ToArray();
            if (tagged.Length > 0) return tagged.Length == 1 ? tagged[0] : null;
        }
        if (exactIndex >= 0 || picked >= tracks.Count || !Eligible(picked) || NamesLanguage(tracks[picked].Language) ||
            IsCommentary(tracks[picked]) != IsCommentary(source)) return null;
        return picked;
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
