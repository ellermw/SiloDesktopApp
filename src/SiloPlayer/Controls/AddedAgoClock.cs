namespace SiloPlayer.Controls;

/// <summary>
/// Keeps every "Added 3 minutes ago" line on screen current (official hooks/useTimeAgo.ts): one timer for all of them, often
/// enough that a line is never far behind the minute it should show, running only while a card with such a line is loaded.
/// UI thread only.
/// </summary>
internal static class AddedAgoClock
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);
    private static readonly Dictionary<FrameworkElement, Action> Lines = [];
    private static DispatcherTimer? _timer;

    /// <param name="shown">Whether the card is loaded and shows a date-added line now.</param>
    /// <param name="refresh">Rewrites that line alone.</param>
    internal static void Follow(FrameworkElement card, bool shown, Action refresh)
    {
        if (!shown)
        {
            if (Lines.Remove(card) && Lines.Count == 0) _timer?.Stop();
            return;
        }
        Lines[card] = refresh;
        if (_timer == null)
        {
            _timer = new DispatcherTimer { Interval = Interval };
            _timer.Tick += (_, _) => { foreach (var line in Lines.Values.ToArray()) line(); };
        }
        if (!_timer.IsEnabled) _timer.Start();
    }
}
