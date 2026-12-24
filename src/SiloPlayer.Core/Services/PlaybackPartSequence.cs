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
}
