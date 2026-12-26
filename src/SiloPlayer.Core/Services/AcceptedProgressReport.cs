namespace SiloPlayer.Core.Services;

/// <summary>A progress report the server accepted.</summary>
/// <param name="Position">The position the server holds for it, in seconds from the start of the file.</param>
/// <param name="PauseNumber">The pause the report belongs to (<see cref="PlaybackManager.PauseNumber"/> as it was sent); 0 for a report of play.</param>
public sealed record AcceptedProgressReport(string SessionId, double Position, bool IsPaused, long PauseNumber);

/// <summary>
/// The video has no position that stands for what the viewer sees: there is no session to report to, or the video has not caught up
/// with the playhead on screen.
/// </summary>
public sealed class PlaybackPositionException(string message) : Exception(message);
