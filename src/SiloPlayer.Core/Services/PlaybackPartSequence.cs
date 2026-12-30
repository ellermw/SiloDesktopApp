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
        => PartOf(detail, fileId) is { Count: > 1 };

    /// <summary>Zero-based index and count of the parts of the variant holding <paramref name="currentFileId"/>; null when unknown.</summary>
    public static (int Index, int Count)? PartOf(WatchDetailResponse? detail, int? currentFileId)
    {
        if (detail == null || !currentFileId.HasValue) return null;
        return PartOf(detail.Versions, detail.PlaybackVariants, currentFileId.Value);
    }

    internal static (int Index, int Count)? PartOf(IReadOnlyList<FileVersion> files,
        IReadOnlyList<PlaybackVariant>? variants, int currentFileId)
    {
        var version = files.FirstOrDefault(file => file.FileId == currentFileId);
        var total = version?.PresentationPartTotal ?? 0;
        foreach (var variant in variants ?? [])
        {
            var part = variant.Parts.FirstOrDefault(p => p.Versions.Any(file => file.FileId == currentFileId));
            if (part == null) continue;
            // Scoped inventories can omit earlier, intermediate or later parts. Never
            // renumber the remaining entries; legacy lists can start at index zero.
            total = Math.Max(total, variant.PartCount);
            foreach (var candidate in variant.Parts)
                foreach (var file in candidate.Versions)
                    total = Math.Max(total, file.PresentationPartTotal ?? 0);
            if (variant.Parts.Count == 1 && total <= 1) return (0, 1);
            var first = variant.Parts.Any(p => p.PartIndex == 0) ? 0 : 1;
            var last = variant.Parts.Max(p => p.PartIndex);
            return (part.PartIndex - first, Math.Max(total, last - first + 1));
        }
        return total > 1 ? (Math.Max(0, (version?.PresentationPartIndex ?? 1) - 1), total) : null;
    }

    public static bool IsLastPart(WatchDetailResponse? detail, int? currentFileId)
        => PartOf(detail, currentFileId) is { Count: > 1 } part && part.Index == part.Count - 1;

    public static bool HasLaterPart(WatchDetailResponse? detail, int? currentFileId)
        => PartOf(detail, currentFileId) is { } part && part.Index < part.Count - 1;

    public static int? NextFileId(WatchDetailResponse? detail, int? currentFileId)
    {
        if (detail == null || !currentFileId.HasValue) return null;
        foreach (var variant in detail.PlaybackVariants)
        {
            var current = variant.Parts.FirstOrDefault(p => p.Versions.Any(file => file.FileId == currentFileId));
            if (current == null) continue;
            var next = variant.Parts.FirstOrDefault(p => p.PartIndex == current.PartIndex + 1);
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
        static double? KnownDuration(FileVersion? file) => file is { Duration: > 0 } && double.IsFinite(file.Duration)
            ? file.Duration : null;
        double Duration(FileVersion file) => KnownDuration(detail.Versions.FirstOrDefault(v => v.FileId == file.FileId))
            ?? KnownDuration(file) ?? (file.FileId == requested.FileId ? KnownDuration(requested) : null) ?? 0;
        static double InsideCopy(double position, double duration) => duration > 0 && position >= duration
            ? Math.Max(0, duration - 1) : Math.Max(0, position);
        if (sourceVariant != null && ReferenceEquals(sourceVariant, targetVariant))
        {
            var copy = targetParts[targetIndex].Versions.First(file => file.FileId == requested.FileId);
            return (requested, sourceIndex == targetIndex ? InsideCopy(currentPosition, Duration(copy)) : 0);
        }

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
        var candidates = part.Versions.Where(file => Duration(file) <= 0 || Duration(file) > position).ToList();
        var targetFile = index == targetIndex && candidates.Any(file => file.FileId == requested.FileId)
            ? requested
            : candidates.FirstOrDefault(file => file.Resolution == requested.Resolution &&
                file.Hdr == requested.Hdr && file.CodecVideo == requested.CodecVideo)
                ?? candidates.FirstOrDefault(file => file.FileId == part.DefaultFileId)
                ?? candidates.FirstOrDefault()
                ?? (index == targetIndex ? requested : part.Versions[0]);
        var duration = Duration(part.Versions.First(file => file.FileId == targetFile.FileId));
        return (targetFile, InsideCopy(position, duration > 0 ? duration : targetDurations[index]));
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
