using SiloPlayer.Core.Models.Home;

namespace SiloPlayer.Core.Services;

/// <summary>The poster status corner is independent of overlay preferences.</summary>
public static class CardWatchStatus
{
    public static int? RemainingEpisodes(UserState? state, bool showUnstarted = false) =>
        state is { Played: false, UnplayedCount: > 0, WatchedCount: int watched } &&
        (watched > 0 || (showUnstarted && watched == 0)) ? state.UnplayedCount : null;

    public static string? AccessibleName(UserState? state, bool showUnstarted = false) => state?.Played == true ? "Watched"
        : RemainingEpisodes(state, showUnstarted) is { } left ? $"{left} {(left == 1 ? "episode" : "episodes")} left" : null;
}
