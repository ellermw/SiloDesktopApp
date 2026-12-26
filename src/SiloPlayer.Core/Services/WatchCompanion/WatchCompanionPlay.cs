using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Playback;

namespace SiloPlayer.Core.Services.WatchCompanion;

/// <summary>What is playing, for whom. Another title, file or profile starts the companion over; another attempt at the same file keeps the panel.</summary>
/// <param name="AttemptId">The playback attempt recaps and questions are asked for in. Without one nothing is asked.</param>
/// <param name="SplitFilm">The file is one part of a film split across files.</param>
/// <param name="LaterPart">That part is not the first.</param>
public sealed record WatchCompanionPlay(ApiIdentityContext Owner, string ContentId, int FileId, string SessionId, string? AttemptId,
    bool SplitFilm = false, bool LaterPart = false)
{
    internal bool SameFile(WatchCompanionPlay? other) => other != null && other.Owner == Owner && other.ContentId == ContentId && other.FileId == FileId;
}

/// <summary>What the companion needs of the player.</summary>
public interface IWatchCompanionHost
{
    /// <summary>
    /// Reports the playhead now, with the video's own pause state, and returns once the server has accepted it. Throws
    /// <see cref="PlaybackPositionException"/> when the video has no position to report.
    /// </summary>
    Task<AcceptedProgressReport> ReportPositionAsync();
    /// <summary>
    /// Seeks as the viewer. <paramref name="line"/> names the subtitle line the seek is for, so the intro or recap that holds it is
    /// not skipped on its own. False when the player refused.
    /// </summary>
    bool Seek(double seconds, double? line);
}

/// <summary>Where the viewer was when they left for a line of an earlier episode or part. Memory only.</summary>
public sealed record WatchCompanionReturn(string ContentId, int FileId, double Seconds);

/// <summary>How a play starts for a line an answer cites: in the line's own file, pinned to that version, from just before it.</summary>
/// <param name="LineSeconds">The line itself. The start is earlier, and 0 at the start of the file.</param>
public sealed record CitedLinePlay(string ContentId, int FileId, double StartSeconds, double LineSeconds, WatchCompanionReturn Return)
{
    private const double LeadSeconds = 2;

    /// <summary>Where a play for a line at <paramref name="lineSeconds"/> starts, so its first word is heard.</summary>
    public static double StartFor(double lineSeconds) => Math.Max(0, Math.Round(lineSeconds - LeadSeconds, 3, MidpointRounding.AwayFromZero));

    internal static CitedLinePlay? For(WatchAnswerSource source, WatchCompanionReturn from) =>
        source.ContentId.Length > 0 && int.TryParse(source.FileId, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var file)
            ? new(source.ContentId, file, StartFor(source.StartSeconds), source.StartSeconds, from) : null;
}
