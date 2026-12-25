using SiloPlayer.Core.Models.Playback;

namespace SiloPlayer.Core.Services;

public enum VideoStartIntent
{
    Resume,
    FromStart,
    FilePosition,
}

public static class PlaybackPartSequence
{
    public static bool IsMultipart(WatchDetailResponse? detail, int fileId)
    {
        var variant = detail?.PlaybackVariants.FirstOrDefault(candidate => candidate.Parts.Any(
            part => part.Versions.Any(version => version.FileId == fileId)));
        return variant is { PartCount: > 1 } || variant?.Parts.Count > 1 ||
            detail?.Versions.Any(version => version.FileId == fileId && version.PresentationPartTotal > 1) == true ||
            variant?.Parts.Any(part => part.Versions.Any(version => version.PresentationPartTotal > 1)) == true;
    }

    /// <summary>Zero-based index and count of the parts of the variant holding <paramref name="currentFileId"/>; null when unknown.</summary>
    public static (int Index, int Count)? PartOf(WatchDetailResponse? detail, int? currentFileId)
    {
        if (detail == null || !currentFileId.HasValue) return null;
        foreach (var variant in detail.PlaybackVariants)
        {
            var parts = variant.Parts.OrderBy(part => part.PartIndex).ToList();
            var index = parts.FindIndex(part => part.Versions.Any(version => version.FileId == currentFileId));
            if (index >= 0) return (index, parts.Count);
        }
        return null;
    }

    public static bool IsLastPart(WatchDetailResponse? detail, int? currentFileId)
    {
        if (detail == null || !currentFileId.HasValue) return false;
        var version = detail.Versions.FirstOrDefault(file => file.FileId == currentFileId);
        foreach (var variant in detail.PlaybackVariants)
        {
            foreach (var part in variant.Parts)
            {
                var file = part.Versions.FirstOrDefault(file => file.FileId == currentFileId);
                if (file == null) continue;
                var declaredCount = Math.Max(variant.PartCount, file.PresentationPartTotal ?? version?.PresentationPartTotal ?? 0);
                if (declaredCount > 1) return part.PartIndex == declaredCount;
                return variant.Parts.Count > 1 && part.PartIndex == variant.Parts.Max(candidate => candidate.PartIndex);
            }
        }
        return version is { PresentationPartTotal: > 1 } &&
            version.PresentationPartIndex == version.PresentationPartTotal;
    }

    public static int? NextFileId(WatchDetailResponse? detail, int? currentFileId)
    {
        if (detail == null || !currentFileId.HasValue) return null;
        foreach (var variant in detail.PlaybackVariants)
        {
            var parts = variant.Parts.OrderBy(part => part.PartIndex).ToList();
            var index = parts.FindIndex(part => part.Versions.Any(version => version.FileId == currentFileId));
            if (index < 0) continue;
            var next = parts.ElementAtOrDefault(index + 1);
            return next?.DefaultFileId ?? next?.Versions.FirstOrDefault()?.FileId;
        }
        return null;
    }

    /// <summary>Preserves the point in the item when switching between editions with different part boundaries.</summary>
    public static (FileVersion File, double Position) ResolveVersionSwitch(
        WatchDetailResponse detail, int currentFileId, FileVersion requested, double currentPosition)
    {
        if (!double.IsFinite(currentPosition)) currentPosition = 0;
        var source = ResolveParts(detail, currentFileId);
        var target = ResolveParts(detail, requested.FileId);
        if (source == null || target == null)
            return (requested, currentPosition);

        var (sourceVariant, sourceParts, sourceIndex) = source.Value;
        var (targetVariant, targetParts, targetIndex) = target.Value;
        if (sourceVariant != null && ReferenceEquals(sourceVariant, targetVariant))
            return (requested, sourceIndex == targetIndex ? currentPosition : 0);

        if (!TryReadDurations(sourceVariant, sourceParts, out var sourceDurations) ||
            !TryReadDurations(targetVariant, targetParts, out var targetDurations))
            return (requested, currentPosition);

        var position = sourceDurations.Take(sourceIndex).Sum() + Math.Clamp(currentPosition, 0, sourceDurations[sourceIndex]);
        var index = 0;
        while (index + 1 < targetParts.Length && position >= targetDurations[index])
        {
            position -= targetDurations[index];
            index++;
        }

        var part = targetParts[index];
        double Duration(FileVersion file) => detail.Versions.FirstOrDefault(
            version => version.FileId == file.FileId && double.IsFinite(version.Duration) && version.Duration > 0)?.Duration
            ?? (double.IsFinite(file.Duration) && file.Duration > 0 ? file.Duration : 0);
        var candidates = part.Versions.Where(file => Duration(file) <= 0 || Duration(file) > position).ToList();
        var targetFile = index == targetIndex && candidates.Any(file => file.FileId == requested.FileId)
            ? requested
            : candidates.FirstOrDefault(file => file.Resolution == requested.Resolution &&
                file.Hdr == requested.Hdr && file.CodecVideo == requested.CodecVideo)
                ?? candidates.FirstOrDefault(file => file.FileId == part.DefaultFileId)
                ?? candidates.FirstOrDefault()
                ?? (index == targetIndex ? requested : part.Versions[0]);
        var duration = Duration(targetFile);
        if (duration <= 0) duration = targetDurations[index];
        return (targetFile, position < duration ? position : Math.Max(0, duration - 1));
    }

    private static (PlaybackVariant? Variant, PlaybackVariantPart[] Parts, int Index)? ResolveParts(
        WatchDetailResponse detail, int fileId)
    {
        foreach (var variant in detail.PlaybackVariants)
        {
            var parts = variant.Parts.OrderBy(part => part.PartIndex).ToArray();
            var index = Array.FindIndex(parts, part => part.Versions.Any(file => file.FileId == fileId));
            if (index >= 0) return (variant, parts, index);
        }
        var version = detail.Versions.FirstOrDefault(file => file.FileId == fileId);
        return version != null && !IsMultipart(detail, fileId)
            ? (null, [new() { Versions = [version], TotalDuration = version.Duration }], 0)
            : null;
    }

    private static bool TryReadDurations(PlaybackVariant? variant, PlaybackVariantPart[] parts, out double[] durations)
    {
        durations = parts.Select(part => part.TotalDuration.GetValueOrDefault()).ToArray();
        var declaredCount = Math.Max(variant?.PartCount ?? 0, parts.SelectMany(part => part.Versions)
            .Select(file => file.PresentationPartTotal ?? 0).DefaultIfEmpty().Max());
        return declaredCount <= parts.Length && parts.All(part => part.Versions.Count > 0) &&
            durations.All(duration => double.IsFinite(duration) && duration > 0);
    }
}
