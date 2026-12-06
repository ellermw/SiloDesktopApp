using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Playback;

namespace SiloPlayer.Core.Services;

/// <summary>
/// Port of web/src/player/utils/subtitleSort.ts + subtitleMode.ts.
/// Resolves which subtitle track to auto-select at playback start, given
/// the user's subtitle mode (off/auto/always), preferred language, audio
/// language. The profile display language never stands in for unknown audio.
/// Used to show "Auto: ENG" feedback in
/// the pre-play subtitles popover before playback actually begins.
/// </summary>
public static class SubtitleAutoSelect
{
    private const string OriginalLanguageSentinel = "original";

    private static readonly Dictionary<string, int> SourcePriority = new(StringComparer.OrdinalIgnoreCase)
    {
        ["embedded"] = 0,
        ["external"] = 1,
        ["downloaded"] = 2,
    };

    public static string NormalizeSubtitleMode(string? mode) => mode switch
    {
        "off" or "auto" or "always" => mode,
        _ => "auto",
    };

    private static string Normalize(string? value) => (value ?? "").Trim().ToLowerInvariant();

    private static string? NormalizeConcreteLanguage(string? value)
    {
        var n = Normalize(value);
        if (string.IsNullOrEmpty(n) || n is OriginalLanguageSentinel or "x-silo-original" or "und") return null;
        return n;
    }

    private static string? CanonicalLanguageTag(string? language)
    {
        var tag = AppLanguageMatcher.Canonicalize(NormalizeConcreteLanguage(language));
        if (tag == null) return null;
        var separator = tag.IndexOf('-');
        var primary = MediaLanguageCatalog.Normalize(tag);
        // Media uses the catalog's Norwegian code for both Norwegian and Bokmål tags.
        if (primary is "nb" or "nob") primary = "no";
        return separator < 0 ? primary : primary + tag[separator..];
    }

    private static int LanguageMatchRank(string? candidate, string? preferredTag)
    {
        var tag = CanonicalLanguageTag(candidate);
        if (tag == null || preferredTag == null) return -1;
        if (tag == preferredTag) return 0;
        if (MediaLanguageCatalog.Normalize(tag) != MediaLanguageCatalog.Normalize(preferredTag)) return -1;
        return tag.Contains('-') ? 2 : 1;
    }

    public record SubtitleCandidate(
        int OriginalIndex,
        string? Language,
        string? Source,
        bool Forced,
        string? Codec = null,
        string? Label = null,
        bool HearingImpaired = false,
        bool BurnIn = false);

    private static bool IsBitmapCodec(string? codec)
        => Normalize(codec) is "pgs" or "pgssub" or "hdmv_pgs_subtitle" or "sup" or "dvb_teletext"
            || NeedsBitmapBurnIn(codec);

    private static bool NeedsBitmapBurnIn(string? codec)
        => Normalize(codec) is "dvdsub" or "dvd_subtitle" or "vobsub" or "dvbsub" or "dvb_subtitle";

    private static bool CanServerDeliverCodec(string? codec)
        => Normalize(codec) is "" or "srt" or "subrip" or "vtt" or "webvtt" or "ass" or "ssa"
            or "mov_text" or "tx3g" or "eia_608" or "eia608" or "cea_608" or "cea608"
            || IsBitmapCodec(codec);

    private static int TrackPriority(SubtitleCandidate track)
    {
        // Each flag outweighs all subsequent flags and the source priority combined.
        return (track.BurnIn || NeedsBitmapBurnIn(track.Codec) ? 32 : 0)
            + (track.Forced ? 16 : 0)
            + (track.HearingImpaired ? 8 : 0)
            + (IsBitmapCodec(track.Codec) ? 4 : 0)
            + SourcePriority.GetValueOrDefault(Normalize(track.Source));
    }

    private static bool MatchesSignature(SubtitleCandidate track, SubtitleTrackSignature? signature)
    {
        if (signature == null) return false;
        return Normalize(track.Source) == Normalize(signature.Source) &&
            Normalize(track.Language) == Normalize(signature.Language) &&
            Normalize(track.Codec) == Normalize(signature.Codec) &&
            (Normalize(signature.Label) == "" || Normalize(track.Label) == Normalize(signature.Label)) &&
            track.Forced == signature.Forced &&
            track.HearingImpaired == signature.HearingImpaired;
    }

    private static int SignatureFallbackScore(SubtitleCandidate track, SubtitleTrackSignature? signature)
    {
        if (signature == null) return 0;
        var score = 0;
        if (Normalize(track.Source) == Normalize(signature.Source)) score += 4;
        if (track.Forced == signature.Forced) score += 2;
        if (track.HearingImpaired == signature.HearingImpaired) score += 2;
        if (Normalize(track.Codec) == Normalize(signature.Codec)) score += 1;
        if (Normalize(track.Label) == Normalize(signature.Label)) score += 1;
        return score;
    }

    /// <summary>
    /// Prefer the exact language tag, then the bare language, then another variant.
    /// Track priority resolves ties within a language rank. Returns -1 without a match.
    /// </summary>
    public static int FindPreferredSubtitleIndex(
        IReadOnlyList<SubtitleCandidate> tracks, string language)
        => FindPreferredSubtitleIndexWithSignature(tracks, language, null);

    private static int? FindForcedSubtitleIndex(
        IReadOnlyList<SubtitleCandidate> tracks, string? language)
    {
        if (string.IsNullOrEmpty(language)) return null;
        var forcedOnly = tracks.Where(t => t.Forced).ToList();
        var match = FindPreferredSubtitleIndex(forcedOnly, language);
        return match >= 0 ? match : null;
    }

    public record Options(
        string Mode,
        IReadOnlyList<SubtitleCandidate> Tracks,
        string? PreferredLanguage,
        string? AudioLanguage,
        string? ProfileLanguage,
        bool ShowForcedSubtitles,
        SubtitleTrackSignature? PreferredTrackSignature = null);

    private static int FindPreferredSubtitleIndexWithSignature(
        IReadOnlyList<SubtitleCandidate> tracks,
        string language,
        SubtitleTrackSignature? signature)
    {
        var preferredTag = CanonicalLanguageTag(language);
        var bestIndex = -1;
        var bestRank = (Language: int.MaxValue, Signature: 0, Track: 0);
        foreach (var track in tracks)
        {
            var languageRank = LanguageMatchRank(track.Language, preferredTag);
            if (languageRank < 0) continue;
            var rank = (languageRank, -SignatureFallbackScore(track, signature), TrackPriority(track));
            if (rank.CompareTo(bestRank) >= 0) continue;
            bestIndex = track.OriginalIndex;
            bestRank = rank;
        }
        return bestIndex;
    }

    /// <summary>
    /// Determine which subtitle track should auto-select on playback start.
    /// Returns the track's original backend index, or null if none should be selected.
    /// </summary>
    public static int? Resolve(Options options)
    {
        if (options.Tracks.Count == 0) return null;

        var mode = NormalizeSubtitleMode(options.Mode);
        var preferredSubtitleLang = NormalizeConcreteLanguage(options.PreferredLanguage);
        var effectiveAudioLang = NormalizeConcreteLanguage(options.AudioLanguage);
        int? ForcedForAudio() => options.ShowForcedSubtitles
            ? FindForcedSubtitleIndex(options.Tracks, effectiveAudioLang)
            : null;

        if (mode == "off") return ForcedForAudio();

        if (options.PreferredTrackSignature is { } signature &&
            options.Tracks.FirstOrDefault(track => MatchesSignature(track, signature)) is { } exact)
            return exact.OriginalIndex;

        if (options.PreferredLanguage == "") return null;
        if (mode == "auto" && (preferredSubtitleLang == null ||
            LanguageMatchRank(effectiveAudioLang, CanonicalLanguageTag(preferredSubtitleLang)) >= 0))
            return ForcedForAudio();

        var match = preferredSubtitleLang == null ? -1 : FindPreferredSubtitleIndexWithSignature(
            options.Tracks, preferredSubtitleLang, options.PreferredTrackSignature);
        return match >= 0 ? match : mode == "auto" ? ForcedForAudio() : null;
    }

    /// <summary>
    /// Convenience: build <see cref="SubtitleCandidate"/> list from a version's
    /// watch-detail subtitle tracks. Keep the original positions for older responses
    /// that omit the index. libmpv may render embedded formats the server cannot deliver.
    /// </summary>
    public static List<SubtitleCandidate> BuildCandidates(IEnumerable<VersionSubtitleTrack>? tracks)
    {
        var result = new List<SubtitleCandidate>();
        if (tracks == null) return result;
        var i = 0;
        foreach (var t in tracks)
        {
            var external = t.External == true;
            if (!external || CanServerDeliverCodec(t.Codec))
                result.Add(new SubtitleCandidate(
                    OriginalIndex: t.Index ?? i,
                    Language: t.Language,
                    Source: external ? "external" : "embedded",
                    Forced: t.Forced == true,
                    Codec: t.Codec,
                    Label: t.Title ?? t.EmbeddedTitle,
                    HearingImpaired: t.HearingImpaired == true));
            i++;
        }
        return result;
    }

    public static List<SubtitleCandidate> BuildCandidates(IEnumerable<SubtitleTrackInfo>? tracks)
    {
        if (tracks == null) return [];
        return tracks.Where(t => !t.Unplayable && (Normalize(t.Source) is "" or "embedded"
            || CanServerDeliverCodec(t.Codec) || !string.IsNullOrWhiteSpace(t.Url))).Select(t => new SubtitleCandidate(
            OriginalIndex: t.Index,
            Language: t.Language,
            Source: t.Source,
            Forced: t.Forced,
            Codec: t.Codec,
            Label: t.Label,
            HearingImpaired: t.HearingImpaired,
            BurnIn: string.Equals(t.Delivery, "burn_in_only", StringComparison.OrdinalIgnoreCase))).ToList();
    }
}
