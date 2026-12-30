using SiloPlayer.Core.Models.Playback;

namespace SiloPlayer.Core.Services;

/// <summary>Detail-page Auto intent and explicit viewer picks.</summary>
public sealed class DetailVersionSelection
{
    public string? EditionKey { get; private set; }
    public int? ManualFileId { get; private set; }
    public string Quality { get; private set; } = "auto";
    public bool QualitySettled { get; private set; }

    public void SetQuality(string? quality, bool settled)
    {
        Quality = PlaybackQualityPreferences.Normalize(quality);
        QualitySettled = settled;
    }

    public void SelectEdition(string key) { EditionKey = key; ManualFileId = null; }
    public void SelectFile(FileVersion file) { EditionKey = file.EditionKey ?? EditionKey ?? ""; ManualFileId = file.FileId; }
    public void SelectAuto() => ManualFileId = null;

    public FileVersion? Resolve(IReadOnlyList<FileVersion> versions, IReadOnlyList<PlaybackVariant>? variants,
        WatchUserData? history, string? effectiveEditionKey = null)
    {
        if (ManualFileId is int id && versions.FirstOrDefault(file => file.FileId == id) is { } pinned)
            return pinned;
        ManualFileId = null;
        var selected = DetailVersionRanking.Select(versions, variants, history, Quality, EditionKey, effectiveEditionKey);
        if (QualitySettled && selected != null)
            EditionKey = DetailVersionRanking.Editions(versions, variants)
                .FirstOrDefault(edition => edition.AllVersions.Any(file => file.FileId == selected.FileId))?.Key
                ?? selected.EditionKey ?? "";
        return selected;
    }
}

/// <summary>Web detail Auto ranking: edition first, actual-file quality second, first parts only.</summary>
public static class DetailVersionRanking
{
    public sealed record Edition(string Key, string? Raw, List<FileVersion> Versions, List<FileVersion> AllVersions);

    public static int ResolutionScore(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "8k" or "4320p" => 6,
        "360p" => 0,
        _ => VersionRanking.ResolutionScore(value?.Trim()) is var score && score >= 0 ? score + 1 : -1,
    };

    public static List<Edition> Editions(IReadOnlyList<FileVersion> files, IReadOnlyList<PlaybackVariant>? variants)
    {
        var editions = new List<Edition>();
        void Add(string? key, string? raw, IEnumerable<FileVersion> first, IEnumerable<FileVersion> all)
        {
            var edition = editions.FirstOrDefault(e => Same(e.Key, key));
            if (edition == null) { edition = new(key?.Trim() ?? "", raw, [], []); editions.Add(edition); }
            edition.Versions.AddRange(first);
            edition.AllVersions.AddRange(all);
        }
        if (variants is { Count: > 0 })
        {
            foreach (var variant in variants)
            {
                var parts = variant.Parts.OrderBy(part => part.PartIndex).ToList();
                if (parts.FirstOrDefault() is not { Versions.Count: > 0 } first) continue;
                Add(variant.EditionKey, variant.EditionRaw, first.Versions, parts.SelectMany(part => part.Versions));
            }
        }
        else foreach (var file in files) Add(file.EditionKey, file.EditionRaw, [file], [file]);
        var order = files.Select((file, index) => (file.FileId, index))
            .GroupBy(entry => entry.FileId).ToDictionary(group => group.Key, group => group.First().index);
        foreach (var edition in editions)
        {
            RestoreServerOrder(edition.Versions);
            RestoreServerOrder(edition.AllVersions);
        }
        return editions;

        void RestoreServerOrder(List<FileVersion> versions)
        {
            var sorted = versions.OrderBy(file => order.GetValueOrDefault(file.FileId, int.MaxValue)).ToList();
            versions.Clear();
            versions.AddRange(sorted);
        }
    }

    public static FileVersion? Select(IReadOnlyList<FileVersion> files, IReadOnlyList<PlaybackVariant>? variants,
        WatchUserData? history, string? quality, string? preferredEditionKey = null, string? effectiveEditionKey = null)
    {
        var editions = Editions(files, variants);
        var picked = preferredEditionKey == null ? null : editions.FirstOrDefault(e => Same(e.Key, preferredEditionKey));
        if (picked == null && variants?.FirstOrDefault() is { } recommended)
        {
            // An explicit file scope can promote a non-head file without reordering its part.
            foreach (var part in recommended.Parts)
                if (part.DefaultFileId is int id && part.Versions.FirstOrDefault()?.FileId != id
                    && part.Versions.FirstOrDefault(file => file.FileId == id) is { } scoped)
                    return scoped;
        }

        var edition = picked ?? (effectiveEditionKey == null ? null : editions.FirstOrDefault(e => Same(e.Key, effectiveEditionKey)))
            ?? (history?.LastEditionKey == null ? null : editions.FirstOrDefault(e => Same(e.Key, history.LastEditionKey)))
            ?? editions.FirstOrDefault(e => e.AllVersions.Any(file => file.FileId == history?.LastFileId))
            ?? editions.FirstOrDefault();
        if (edition == null) return null;

        var later = history?.PositionSeconds > 0
            ? edition.AllVersions.FirstOrDefault(file => file.FileId == history.LastFileId
                && edition.Versions.All(first => first.FileId != file.FileId)) : null;
        return later ?? Rank(edition.Versions, quality);
    }

    public static FileVersion? Rank(IReadOnlyList<FileVersion> files, string? quality)
    {
        // Native quality tiers (1080p-high, etc.) share the same resolution cap.
        var cap = ResolutionScore(quality?.Split('-')[0]);
        FileVersion? closest = null;
        var closestRank = int.MaxValue;
        foreach (var file in files)
        {
            var rank = ResolutionScore(file.Resolution);
            if (rank < 0) continue;
            if (cap < 0 || rank <= cap) return file;
            if (rank >= closestRank) continue;
            closest = file;
            closestRank = rank;
        }
        return closest ?? files.FirstOrDefault();
    }

    /// <summary>Chooses a single-file copy of the scheduled edition with the same running time.</summary>
    public static FileVersion? SelectChannelVersion(int scheduledFileId, IReadOnlyList<FileVersion> files,
        IReadOnlyList<PlaybackVariant>? variants, string? quality)
        => Rank(ChannelVersions(scheduledFileId, files, variants), quality);

    /// <summary>Check the plan against the tune, not against a potentially different client pick.</summary>
    public static FileVersion? ResolveChannelVersion(FileVersion scheduled, WatchDetailResponse detail, PlaybackStartResponse session)
    {
        if (session.MediaFileId == scheduled.FileId) return scheduled;
        if (session.DurationSeconds is double duration && duration > 0 && !SameRuntime(scheduled, duration)) return null;
        return ChannelVersions(scheduled.FileId, detail.Versions, detail.PlaybackVariants)
            .FirstOrDefault(file => file.FileId == session.MediaFileId && SameRuntime(scheduled, file.Duration));
    }

    private static bool SameRuntime(FileVersion scheduled, double duration) =>
        scheduled.Duration > 0 && duration > 0 && Math.Abs(duration - scheduled.Duration) <= 5;

    private static IReadOnlyList<FileVersion> ChannelVersions(int scheduledFileId, IReadOnlyList<FileVersion> files,
        IReadOnlyList<PlaybackVariant>? variants)
    {
        var edition = Editions(files, variants)
            .FirstOrDefault(candidate => candidate.Versions.Any(file => file.FileId == scheduledFileId));
        var scheduled = files.FirstOrDefault(file => file.FileId == scheduledFileId)
            ?? variants?.SelectMany(variant => variant.Parts).SelectMany(part => part.Versions)
                .FirstOrDefault(file => file.FileId == scheduledFileId);
        if (scheduled == null) return [];
        bool Single(FileVersion file) => PlaybackPartSequence.PartOf(files, variants, file.FileId) is not { Count: > 1 };
        if (scheduled.Duration <= 0 || edition == null || !Single(scheduled)) return [scheduled];

        return edition.Versions.Select(version => files.FirstOrDefault(file => file.FileId == version.FileId) ?? version)
            .Where(file => file.FileId == scheduledFileId || (Single(file) && SameRuntime(scheduled, file.Duration))).ToArray();
    }

    public static FileVersion? StartVersion(FileVersion? selected, IReadOnlyList<PlaybackVariant>? variants, string? quality)
    {
        if (selected == null) return null;
        var first = PresentationParts(selected, variants).FirstOrDefault();
        return first == null || first.Versions.Any(file => file.FileId == selected.FileId)
            ? selected : Rank(first.Versions, quality) ?? selected;
    }

    public static List<FileVersion> DownloadFiles(FileVersion? selected, IReadOnlyList<PlaybackVariant>? variants, string? quality)
    {
        if (selected == null) return [];
        var parts = PresentationParts(selected, variants);
        return parts.Count == 0 ? [selected] : parts.Select(part =>
            part.Versions.Any(file => file.FileId == selected.FileId) ? selected : Rank(part.Versions, quality))
            .OfType<FileVersion>().ToList();
    }

    private static List<PlaybackVariantPart> PresentationParts(FileVersion file, IReadOnlyList<PlaybackVariant>? variants)
        => variants?.FirstOrDefault(variant => variant.Parts.Any(part => part.Versions.Any(candidate => candidate.FileId == file.FileId)))
            ?.Parts.OrderBy(part => part.PartIndex).ToList() ?? [];

    private static bool Same(string? left, string? right) => string.Equals(left?.Trim() ?? "", right?.Trim() ?? "", StringComparison.OrdinalIgnoreCase);
}
