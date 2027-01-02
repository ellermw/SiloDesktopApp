using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Auth;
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

    // The picker calls an untagged subtitle "unknown". It is neither a
    // language tag nor a wildcard for a track that has a real language.
    public static string PreferenceLanguage(string? language) =>
        Normalize(language) == "unknown" ? "" : language?.Trim() ?? "";

    public static string? CatalogTitle(VersionSubtitleTrack track) =>
        new[] { track.Title, track.EmbeddedTitle, track.FileName }
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim();

    public static string CatalogLabel(VersionSubtitleTrack track) =>
        CatalogTitle(track) ?? PreferenceLanguage(track.Language);

    public static int CatalogPreferenceIndex(IReadOnlyList<VersionSubtitleTrack> catalog, int position)
    {
        var track = catalog[position];
        if (track.External != true) return track.Index ?? position;
        if (track.Index is int index)
            return index >= 0 && catalog.Count(t => t.External == true && t.Index == index) == 1 ? index : -1;

        // Watch omits zero. Reserve all supplied indexes before inferring the
        // only remaining slot; only wholly indexless sections use row order.
        var external = catalog.Where(t => t.External == true).ToArray();
        var reserved = external.Where(t => t.Index.HasValue).Select(t => t.Index!.Value).ToHashSet();
        if (reserved.Count == 0) return catalog.Take(position).Count(t => t.External == true);
        if (reserved.Count != external.Length - 1 || reserved.Any(i => i < 0 || i >= external.Length)) return -1;
        return Enumerable.Range(0, external.Length).First(i => !reserved.Contains(i));
    }

    private static SubtitleTrackSignature.ExternalRow ExternalIdentity(VersionSubtitleTrack track) =>
        new(track.Index, Normalize(PreferenceLanguage(track.Language)), CanonicalCodec(track.Codec),
            Normalize(CatalogTitle(track)), track.FileName ?? "", track.Forced == true,
            track.HearingImpaired == true, track.Default == true);

    public static int BindExplicitStream(SubtitleTrackSignature signature, int fileId,
        IReadOnlyList<VersionSubtitleTrack> catalog, int position)
    {
        var track = catalog[position];
        var index = CatalogPreferenceIndex(catalog, position);
        signature.ExplicitStream = track.External == true || track.Index.HasValue ? (fileId, index) : null;
        signature.InferredExternal = track.External == true && !track.Index.HasValue
            ? (catalog.Take(position).Count(t => t.External == true),
                catalog.Where(t => t.External == true).Select(ExternalIdentity).ToArray()) : null;
        return index;
    }

    internal static string? NormalizeConcreteLanguage(string? value)
    {
        var n = Normalize(value);
        if (string.IsNullOrEmpty(n) || n is OriginalLanguageSentinel or "x-silo-original" or "und" or "unknown") return null;
        return n;
    }

    public static bool IsConcreteLanguage(string? value) =>
        !string.IsNullOrWhiteSpace(value) && MediaLanguageCatalog.IsLanguageTag(value) &&
        NormalizeConcreteLanguage(value) != null && MediaLanguageCatalog.Normalize(value) != "und";

    /// <summary>A selectable tag must name a language playback can use, not a sentinel such as und.</summary>
    public static bool IsConcreteLanguageTag(string? language) => ConcreteLanguageTag(language) != null;

    internal static string? ConcreteLanguageTag(string? language) =>
        IsConcreteLanguage(language) ? CanonicalLanguageTag(language) : null;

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
        bool BurnIn = false,
        string? LegacyLabel = null,
        int? PreferenceIndex = null);

    public static bool IsBitmapCodec(string? codec)
        => Normalize(codec) is "pgs" or "pgssub" or "hdmv_pgs_subtitle" or "sup" or "dvb_teletext"
            || NeedsBitmapBurnIn(codec);

    private static bool NeedsBitmapBurnIn(string? codec)
        => Normalize(codec) is "dvdsub" or "dvd_subtitle" or "vobsub" or "dvbsub" or "dvb_subtitle";

    public static bool CanServerDeliverCodec(string? codec)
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

    internal static string CanonicalCodec(string? codec) => Normalize(codec) switch
    {
        "subrip" => "srt",
        "webvtt" => "vtt",
        "ssa" => "ass",
        "hdmv_pgs_subtitle" => "pgs",
        "dvd_subtitle" => "dvd",
        "dvb_subtitle" => "dvb",
        var other => other,
    };

    private static bool MatchesSignature(SubtitleCandidate track, SubtitleTrackSignature signature, bool portable)
    {
        var label = Normalize(signature.Label);
        return ((portable && string.IsNullOrWhiteSpace(signature.Source)) || Normalize(track.Source) == Normalize(signature.Source)) &&
            Normalize(PreferenceLanguage(track.Language)) == Normalize(PreferenceLanguage(signature.Language)) &&
            ((portable && string.IsNullOrWhiteSpace(signature.Codec)) || CanonicalCodec(track.Codec) == CanonicalCodec(signature.Codec)) &&
            (label == "" || Normalize(track.Label) == label ||
                (string.IsNullOrWhiteSpace(track.Label) && Normalize(track.LegacyLabel) == label)) &&
            track.Forced == signature.Forced &&
            track.HearingImpaired == signature.HearingImpaired;
    }

    public static bool HasAmbiguousAnonymousMatch(FileVersion version, SubtitleTrackSignature signature) =>
        version.SubtitleTracks is { Count: > 1 } tracks && BuildCandidates(tracks)
            .Where(t => string.IsNullOrWhiteSpace(t.Label) && MatchesSignature(t, signature, false)).Skip(1).Any();

    public static int? FindSignatureMatch(IEnumerable<SubtitleCandidate> tracks, SubtitleTrackSignature signature,
        int? currentTrackIndex = null, bool portable = false)
    {
        // Only an already compatible row gets the index tie-breaker. In
        // particular, an empty language must never match a named language.
        var codec = Normalize(signature.Codec);
        var label = Normalize(signature.Label);
        int? first = null, unnamed = null, literal = null, literalUnnamed = null;
        int? titled = null, literalTitled = null;
        foreach (var track in tracks)
        {
            if (!MatchesSignature(track, signature, portable)) continue;
            if (track.OriginalIndex == currentTrackIndex) return track.OriginalIndex;
            var literalCodec = codec.Length > 0 && Normalize(track.Codec) == codec;
            first ??= track.OriginalIndex;
            if (literalCodec) literal ??= track.OriginalIndex;
            // A real title takes precedence over a generated legacy number.
            if (label.Length > 0 && Normalize(track.Label) == label)
            {
                titled ??= track.OriginalIndex;
                if (literalCodec) literalTitled ??= track.OriginalIndex;
            }
            else if (string.IsNullOrWhiteSpace(track.Label))
            {
                unnamed ??= track.OriginalIndex;
                if (literalCodec) literalUnnamed ??= track.OriginalIndex;
            }
        }
        return literalTitled ?? titled ?? literalUnnamed ?? unnamed ?? literal ?? first;
    }

    // Locate the original identity before comparing metadata: even one compatible
    // row cannot disambiguate two claims to the same stream or sidecar.
    public static int? ResolveExplicitPosition(FileVersion version, SubtitleTrackSignature signature)
    {
        if (signature.ExplicitStream is not { } picked || picked.FileId != version.FileId ||
            version.SubtitleTracks is not { } catalog) return null;
        if (picked.StreamIndex < 0) return null;
        var external = Normalize(signature.Source) == "external";
        int position;
        if (external && signature.InferredExternal is { } original)
        {
            var positions = Enumerable.Range(0, catalog.Count).Where(i => catalog[i].External == true).ToArray();
            var current = positions.Select(i => ExternalIdentity(catalog[i])).ToArray();
            var ordinal = original.Ordinal;
            if (!current.SequenceEqual(original.Order))
            {
                // An empty click label is normally a wildcard. After an order
                // change require an exact row unique in both inventories.
                var row = original.Order[ordinal];
                if (original.Order.Count(t => t == row) != 1 || current.Count(t => t == row) != 1) return null;
                ordinal = Array.IndexOf(current, row);
            }
            position = positions[ordinal];
            if (CatalogPreferenceIndex(catalog, position) < 0) return null;
        }
        else
        {
            var matches = Enumerable.Range(0, catalog.Count).Where(i => (catalog[i].External == true) == external &&
                catalog[i].Index == picked.StreamIndex).Take(2).ToArray();
            if (matches.Length != 1) return null;
            position = matches[0];
        }
        var track = catalog[position];
        // Watch may omit codec metadata; the granted row still has to match the click.
        var candidate = new SubtitleCandidate(position, track.Language, external ? "external" : "embedded",
            track.Forced == true, track.Codec ?? signature.Codec, CatalogLabel(track), track.HearingImpaired == true);
        return MatchesSignature(candidate, signature, portable: true) ? position : null;
    }

    private static bool CompatibleMetadata(VersionSubtitleTrack track, SubtitleTrackInfo row)
    {
        var title = string.IsNullOrWhiteSpace(track.Title) ? track.EmbeddedTitle : track.Title;
        return Normalize(PreferenceLanguage(track.Language)) == Normalize(PreferenceLanguage(row.Language)) &&
            (string.IsNullOrWhiteSpace(track.Codec) || string.IsNullOrWhiteSpace(row.Codec) || CanonicalCodec(track.Codec) == CanonicalCodec(row.Codec)) &&
            (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(row.NativeTitle) || Normalize(title) == Normalize(row.NativeTitle)) &&
            (track.Forced == true) == row.Forced && (track.HearingImpaired == true) == row.HearingImpaired;
    }

    /// <summary>Translate a catalog position into a compatible row of this playback inventory.</summary>
    public static SubtitleTrackInfo? ResolveExplicit(FileVersion version, PlaybackStartResponse session,
        int? catalogPosition, SubtitleTrackSignature signature)
    {
        var inventory = session.SubtitleUrls;
        var candidates = BuildCandidates(inventory, version.FileId == session.MediaFileId ? version.SubtitleTracks : null);
        SubtitleTrackInfo? MatchStream(VersionSubtitleTrack track)
        {
            var matches = inventory.Where(t => Normalize(t.Source) == "embedded" && t.StreamIndex == track.Index).Take(2).ToArray();
            if (matches.Length != 1 || matches[0].Unplayable || !CompatibleMetadata(track, matches[0])) return null;
            return candidates.Any(t => t.OriginalIndex == matches[0].Index && MatchesSignature(t, signature, true))
                ? matches[0] : null;
        }

        // A refreshed watch response may have removed or reused the clicked position.
        if (signature.ExplicitStream is { } original)
        {
            if (original.FileId == session.MediaFileId)
            {
                catalogPosition = ResolveExplicitPosition(version, signature);
                if (catalogPosition == null) return null;
                if (Normalize(signature.Source) == "embedded") return MatchStream(version.SubtitleTracks![catalogPosition.Value]);
            }
            else catalogPosition = null;
        }
        int? current = null;
        if (catalogPosition is >= 0 && version.FileId == session.MediaFileId &&
            version.SubtitleTracks?.ElementAtOrDefault(catalogPosition.Value) is { } picked)
        {
            var source = picked.External == true ? "external" : "embedded";
            var group = inventory.Where(t => Normalize(t.Source) == source).ToArray();
            if (picked.External == true)
            {
                var mapped = MapCatalogPositions(source, group, version.SubtitleTracks);
                var row = Array.IndexOf(mapped, catalogPosition.Value);
                if (row < 0 || group[row].Unplayable) return null;
                return candidates.Any(t => t.OriginalIndex == group[row].Index && MatchesSignature(t, signature, true))
                    ? group[row] : null;
            }
            if (picked.Index.HasValue && group.Any(t => t.StreamIndex.HasValue))
                return MatchStream(picked);
            else
            {
                // The server combines sources. Preserve a position only within
                // a matching source inventory and never across a version switch.
                var catalog = version.SubtitleTracks.Where(t => (t.External == true) == (picked.External == true)).ToArray();
                if (group.Length == catalog.Length)
                {
                    var ordinal = version.SubtitleTracks.Take(catalogPosition.Value)
                        .Count(t => (t.External == true) == (picked.External == true));
                    if (group[ordinal].Unplayable) return null;
                    current = group[ordinal].Index;
                }
            }
        }
        var index = FindSignatureMatch(candidates, signature, current, portable: true);
        if (index == null && Normalize(signature.Source) == "downloaded")
        {
            // Older inventories identify downloaded sidecars as external.
            index = FindSignatureMatch(candidates.Where(t => Normalize(t.Source) == "external")
                .Select(t => t with { Source = "downloaded" }), signature, portable: true);
        }
        return index == null ? null : inventory.FirstOrDefault(t => !t.Unplayable && t.Index == index);
    }

    public static int? GrantedIndex(PlaybackStartResponse session)
    {
        if (string.IsNullOrWhiteSpace(session.SelectedSubtitleTrackId)) return session.SelectedSubtitleTrackIndex;
        var matches = session.SubtitleUrls.Where(t => t.TrackId == session.SelectedSubtitleTrackId).Take(2).ToArray();
        return matches.Length == 1 && !matches[0].Unplayable ? matches[0].Index : null;
    }

    private static int SignatureFallbackScore(SubtitleCandidate track, SubtitleTrackSignature? signature)
    {
        if (signature == null) return 0;
        var score = 0;
        if (Normalize(track.Source) == Normalize(signature.Source)) score += 4;
        if (track.Forced == signature.Forced) score += 2;
        if (track.HearingImpaired == signature.HearingImpaired) score += 2;
        if (CanonicalCodec(track.Codec) == CanonicalCodec(signature.Codec)) score += 1;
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
        SubtitleTrackSignature? PreferredTrackSignature = null,
        int? CurrentTrackIndex = null,
        int? SavedTrackIndex = null,
        string? FallbackLanguage = null);

    public static Options ForPlayback(WatchDetailResponse detail, FileVersion version,
        PlaybackStartResponse session, Profile? profile, bool showForced, int? selectedAudioTrackIndex = null)
    {
        var mode = detail.EffectiveSubtitleMode;
        var preferred = detail.EffectiveSubtitleLanguage;
        if (string.IsNullOrWhiteSpace(mode)) mode = profile?.SubtitleMode;
        if (preferred == null && !string.IsNullOrWhiteSpace(profile?.SubtitleLanguage))
            preferred = profile.SubtitleLanguage;

        var audioTracks = version.AudioTracks ?? [];
        var audioIndex = session.ProtocolVersion >= 3 ? session.AudioTrackIndex :
            selectedAudioTrackIndex ?? version.EffectiveAudioTrackIndex ?? audioTracks.FindIndex(track => track.Default);
        if (audioIndex < 0) audioIndex = 0;
        var audioLanguage = audioTracks.ElementAtOrDefault(audioIndex)?.Language;
        if (string.IsNullOrWhiteSpace(audioLanguage) && version.EffectiveAudioTrackIndex == audioIndex)
            audioLanguage = version.EffectiveAudioLanguage;

        return new Options(NormalizeSubtitleMode(mode), BuildCandidates(session.SubtitleUrls, version.SubtitleTracks),
            preferred, audioLanguage, profile?.Language, showForced,
            detail.EffectiveSubtitleTrackSignature, GrantedIndex(session), detail.SavedSubtitleTrackIndex,
            detail.EffectiveSubtitleFallbackLanguage);
    }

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

        if (options.PreferredTrackSignature is { } signature)
        {
            if (options.SavedTrackIndex is >= 0 && options.Tracks.FirstOrDefault(t =>
                t.PreferenceIndex == options.SavedTrackIndex && string.IsNullOrWhiteSpace(t.Label) &&
                MatchesSignature(t, signature, false)) is { } saved) return saved.OriginalIndex;
            if (FindSignatureMatch(options.Tracks, signature, options.CurrentTrackIndex) is int exact) return exact;
        }

        var fallback = NormalizeConcreteLanguage(options.FallbackLanguage);
        // Older servers omit the fallback field. Keep their explicit None and Always behavior.
        if (preferredSubtitleLang == null)
            return fallback != null || (mode == "auto" && options.PreferredLanguage != "")
                ? ForcedForAudio() : null;

        var preferredTag = CanonicalLanguageTag(preferredSubtitleLang);
        if (mode == "auto" && LanguageMatchRank(effectiveAudioLang, preferredTag) >= 0)
            return ForcedForAudio();

        var match = FindPreferredSubtitleIndexWithSignature(
            options.Tracks, preferredSubtitleLang, options.PreferredTrackSignature);
        if (fallback != null && LanguageMatchRank(fallback, preferredTag) < 0 &&
            (mode == "always" || LanguageMatchRank(effectiveAudioLang, CanonicalLanguageTag(fallback)) < 0))
        {
            if (match < 0)
                match = FindPreferredSubtitleIndexWithSignature(options.Tracks, fallback, options.PreferredTrackSignature);
            else if (!options.Tracks.Any(t => !t.Forced && LanguageMatchRank(t.Language, preferredTag) >= 0))
            {
                // Signs alone give way only to full dialogue. Exact saved tracks already won above.
                var full = FindPreferredSubtitleIndexWithSignature(
                    options.Tracks.Where(t => !t.Forced).ToArray(), fallback, options.PreferredTrackSignature);
                if (full >= 0) return full;
            }
        }
        return match >= 0 ? match : mode == "auto" ? ForcedForAudio() : null;
    }

    /// <summary>Display ordering shared by the picker and its legacy section numbering.</summary>
    public static IEnumerable<(VersionSubtitleTrack Track, int Index)> DisplayOrder(IEnumerable<VersionSubtitleTrack> tracks) =>
        tracks.Select((track, index) => (Track: track, Index: index))
            .OrderBy(row => MediaLanguageCatalog.Label(PreferenceLanguage(row.Track.Language)), StringComparer.CurrentCultureIgnoreCase)
            .ThenByDescending(row => row.Track.Forced == true)
            .ThenByDescending(row => row.Track.Default == true)
            .ThenBy(row => CatalogTitle(row.Track) ?? row.Track.Codec?.Trim() ?? "", StringComparer.CurrentCultureIgnoreCase);

    private static int[] LegacyNumbers(VersionSubtitleTrack[] catalog)
    {
        // Older pickers numbered anonymous tracks in the displayed order
        // within each section. Modern signatures use the catalog order.
        var legacyNumbers = new int[catalog.Length];
        int embeddedNumber = 0, externalNumber = 0;
        foreach (var row in DisplayOrder(catalog))
            legacyNumbers[row.Index] = row.Track.External == true ? ++externalNumber : ++embeddedNumber;
        return legacyNumbers;
    }

    public static List<SubtitleCandidate> BuildCandidates(IEnumerable<VersionSubtitleTrack>? tracks, bool catalogPositions = false)
    {
        var result = new List<SubtitleCandidate>();
        if (tracks == null) return result;
        var catalog = tracks.ToArray();
        var legacyNumbers = LegacyNumbers(catalog);
        for (var i = 0; i < catalog.Length; i++)
        {
            var t = catalog[i];
            var external = t.External == true;
            var preferenceIndex = CatalogPreferenceIndex(catalog, i);
            if (!external || CanServerDeliverCodec(t.Codec))
                result.Add(new SubtitleCandidate(
                    OriginalIndex: catalogPositions ? i : t.Index ?? i,
                    Language: t.Language,
                    Source: external ? "external" : "embedded",
                    Forced: t.Forced == true,
                    Codec: t.Codec,
                    Label: CatalogLabel(t),
                    HearingImpaired: t.HearingImpaired == true,
                    LegacyLabel: $"Subtitle {legacyNumbers[i]}",
                    PreferenceIndex: preferenceIndex >= 0 ? preferenceIndex : null));
        }
        return result;
    }

    public static string PlaybackLabel(SubtitleTrackInfo track)
    {
        var label = track.NativeTitle ?? track.Label ?? "";
        if (track.NativeTitle == null && string.IsNullOrEmpty(PreferenceLanguage(track.Language)) &&
            (Normalize(label) == "unknown" || (label == "Subtitle" && track.TrackId != null)))
            return "";
        return label.Trim();
    }

    // Preferences use the picker identity, never an embedded track's combined playback index.
    public static int PlaybackPreferenceIndex(SubtitleTrackInfo track, PlaybackStartResponse? session, WatchDetailResponse? detail)
    {
        var source = Normalize(track.Source ?? "embedded");
        if (source is not ("embedded" or "external")) return track.Index;
        var catalog = detail?.Versions.FirstOrDefault(v => v.FileId == session?.MediaFileId)?.SubtitleTracks;
        if (session != null && catalog is { Count: > 0 })
        {
            var rows = session.SubtitleUrls.Where(t => Normalize(t.Source ?? "embedded") == source).ToArray();
            var ordinal = Array.IndexOf(rows, track);
            if (ordinal >= 0)
            {
                var position = MapCatalogPositions(source, rows, catalog)[ordinal];
                if (position >= 0) return CatalogPreferenceIndex(catalog, position);
            }
        }
        // Without a reliable mapping, retain only the signature (as for a
        // picker download) rather than claiming another catalog row's index.
        return source == "embedded" ? track.StreamIndex ?? -1 : -1;
    }

    private static int[] MapCatalogPositions(string source, SubtitleTrackInfo[] rows, IReadOnlyList<VersionSubtitleTrack> catalog)
    {
        var positions = Enumerable.Range(0, catalog.Count)
            .Where(i => (catalog[i].External == true ? "external" : "embedded") == source).ToArray();
        var externalIndices = source == "external" ? positions.Select(p => CatalogPreferenceIndex(catalog, p)).ToArray() : [];
        var mapped = Enumerable.Repeat(-1, rows.Length).ToArray();
        for (var i = 0; i < rows.Length; i++)
        {
            if (source == "external")
            {
                // External routes occupy the first combined ordinals, regardless
                // of inventory serialization order. Watch may omit index zero.
                var row = rows[i];
                if (row.Index < 0 || row.Index >= positions.Length || rows.Count(t => t.Index == row.Index) != 1)
                    continue;
                var matches = positions.Where((_, ordinal) => externalIndices[ordinal] == row.Index).Take(2).ToArray();
                if (matches.Length != 1) continue;
                var externalPosition = matches[0];
                if (!CompatibleMetadata(catalog[externalPosition], row)) continue;
                mapped[i] = externalPosition;
                continue;
            }
            var position = positions.Length == rows.Length ? positions[i] : -1;
            if (source == "embedded" && rows[i].StreamIndex is int stream)
            {
                var matches = positions.Where(p => catalog[p].Index == stream).Take(2).ToArray();
                if (matches.Length > 0 || (position >= 0 && catalog[position].Index.HasValue))
                    position = matches.Length == 1 && rows.Count(t => t.StreamIndex == stream) == 1 ? matches[0] : -1;
            }
            else if (source == "embedded" && position >= 0 && catalog[position].Index is int claimed &&
                rows.Any(t => t.StreamIndex == claimed))
                position = -1;
            mapped[i] = position;
        }
        return mapped;
    }

    public static List<SubtitleCandidate> BuildCandidates(IEnumerable<SubtitleTrackInfo>? tracks,
        IEnumerable<VersionSubtitleTrack>? versionTracks = null, Func<SubtitleTrackInfo, bool>? hasRoute = null)
    {
        if (tracks == null) return [];
        var inventory = tracks.ToArray();
        var catalog = versionTracks?.ToArray() ?? [];
        var numbers = LegacyNumbers(catalog);
        var identities = new Dictionary<SubtitleTrackInfo, (int? Number, int? PreferenceIndex)>();
        // Number the full section before dropping unavailable rows. Only watch
        // detail supplies default flags, so prefer its order when we can map it.
        foreach (var section in inventory.GroupBy(t => Normalize(t.Source)))
        {
            var rows = section.ToArray();
            var positions = MapCatalogPositions(section.Key, rows, catalog);
            // Mixing two numbering schemes can give a new row the same label
            // as a mapped stream. Fall back only for an entirely unmapped section.
            var fallback = positions.Any(p => p >= 0) || (section.Key == "external" && catalog.Any(t => t.External == true))
                ? null : LegacyNumbers(rows.Select(t => new VersionSubtitleTrack
            {
                Language = t.Language, Forced = t.Forced, Title = PlaybackLabel(t), Codec = t.Codec,
            }).ToArray());
            for (var i = 0; i < rows.Length; i++)
            {
                var row = rows[i];
                var position = positions[i];
                if (position >= 0)
                    identities[row] = (numbers[position], CatalogPreferenceIndex(catalog, position));
                else
                    identities[row] = (fallback?[i], section.Key == "external" ? null : row.StreamIndex);
            }
        }
        return inventory.Where(t => !t.Unplayable && (hasRoute == null || hasRoute(t)) && (Normalize(t.Source) is "" or "embedded"
            || CanServerDeliverCodec(t.Codec) || !string.IsNullOrWhiteSpace(t.Url))).Select(t => new SubtitleCandidate(
            OriginalIndex: t.Index,
            Language: t.Language,
            Source: t.Source,
            Forced: t.Forced,
            Codec: t.Codec,
            Label: PlaybackLabel(t),
            LegacyLabel: identities[t].Number is int number ? $"Subtitle {number}" : null,
            PreferenceIndex: identities[t].PreferenceIndex,
            HearingImpaired: t.HearingImpaired,
            BurnIn: string.Equals(t.Delivery, "burn_in_only", StringComparison.OrdinalIgnoreCase))).ToList();
    }
}
