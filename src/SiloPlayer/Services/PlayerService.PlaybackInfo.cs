using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Services.LiveTv;
using SiloPlayer.Services.PlaybackMenus;

namespace SiloPlayer.Services;

public partial class PlayerService
{
    private PlaybackStatsAnnouncements? _playbackInfoAnnouncements;
    // The mpv instance whose OSC last reported an open Playback Info panel, so
    // a panel from a previous player is never reported as shown.
    private object? _playbackInfoShownOn;

    private bool IsPlaybackInfoShown => _mpv != null && ReferenceEquals(_playbackInfoShownOn, _mpv);

    private void ResetPlaybackInfoAnnouncements()
    {
        _playbackInfoAnnouncements?.Dispose();
        _playbackInfoAnnouncements = null;
    }

    /// <summary>
    /// Playback Info is drawn by the OSC as an ASS overlay, which has no UI
    /// Automation peers. The OSC hands over its displayed rows when the panel
    /// opens and again whenever they change. Opening announces every row's
    /// label and value through the main window; later refreshes announce every
    /// row whose displayed value differs from the one last spoken, so the
    /// spoken text follows the panel. Live counters that change on nearly
    /// every refresh catch up at most once per interval instead of every second.
    /// </summary>
    private void AnnouncePlaybackInfoRows(string reason, string json)
    {
        if (reason is "close" or "open" || !IsPlaybackInfoShown)
        {
            ResetPlaybackInfoAnnouncements();
            _playbackInfoShownOn = null;
        }
        if (reason is "open" or "update") _playbackInfoShownOn = _mpv;
        // Rows already in transit when the list took focus are no longer displayed.
        var channel = _channel; // Still owns the tray while a scheduled program owns mpv.
        if (_closing || _mpv == null || channel?.IsBrowsing == true || reason is not ("open" or "update") ||
            App.MainWindowInstance?.Content is not UIElement root) return;
        var rows = PlaybackStatsSnapshot.Parse(json);
        if (rows == null || rows.Count == 0) return;
        if (_playbackInfoAnnouncements != null)
        {
            _playbackInfoAnnouncements.Update(rows);
            return;
        }
        var clock = new SynchronizationContextLiveClock(new DispatcherQueueSynchronizationContext(root.DispatcherQueue));
        var generation = Volatile.Read(ref _closeGeneration);
        var live = _live;
        var key = channel?.InfoKey;
        _playbackInfoAnnouncements = new(clock, rows, changed =>
        {
            if (_closing || !IsPlaybackInfoShown || generation != Volatile.Read(ref _closeGeneration) ||
                channel != _channel || channel?.IsBrowsing == true || live != _live || key != channel?.InfoKey ||
                App.MainWindowInstance?.Content is not UIElement current) return;
            SpeakPlaybackInfo(current, "update", "Playback info updated. " + string.Join("; ", changed.Select(Spoken)) + ".");
        });
        SpeakPlaybackInfo(root, "open", HudText("web.player.info.heading", "Playback info") + ". " + string.Join(" ", rows.GroupBy(row => row.Section).Select(section =>
            section.Key + ": " + string.Join("; ", section.Select(Spoken)) + ".")));
    }

    private void SpeakPlaybackInfo(UIElement root, string reason, string text)
    {
        // Queue updates behind the opening read instead of cutting it off.
        var processing = reason == "open" ? AutomationNotificationProcessing.ImportantMostRecent : AutomationNotificationProcessing.ImportantAll;
        try
        {
            var peer = PlaybackInfoAnnouncer(root);
            if (peer == null) { LogToFile("state_trace.txt", "Playback info announcement: no automation peer"); return; }
            peer.RaiseNotificationEvent(AutomationNotificationKind.Other, processing, text,
                reason == "open" ? "SiloPlaybackInfo" : "SiloPlaybackInfoUpdate");
        }
        catch (Exception ex) { LogToFile("state_trace.txt", $"Playback info announcement: {ex.GetType().Name}"); }
    }

    // A row without a label goes on from the one above, as the reasons of a live channel do.
    private static string Spoken(PlaybackMenus.PlaybackStatsRow row) => row.Label.Length == 0 ? row.Value : row.Label + ", " + row.Value;

    /// <summary>
    /// The main window's root is a Grid, and panels have no automation peer,
    /// so a notification raised on it is silently dropped. Use the first
    /// visible element in the tree that does produce a peer.
    /// </summary>
    private static AutomationPeer? PlaybackInfoAnnouncer(UIElement root)
    {
        var pending = new Queue<DependencyObject>();
        pending.Enqueue(root);
        while (pending.Count > 0)
        {
            var node = pending.Dequeue();
            if (node is UIElement element)
            {
                if (element.Visibility != Visibility.Visible) continue;
                if ((FrameworkElementAutomationPeer.FromElement(element) ??
                     FrameworkElementAutomationPeer.CreatePeerForElement(element)) is { } peer) return peer;
            }
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++) pending.Enqueue(VisualTreeHelper.GetChild(node, i));
        }
        return null;
    }
}
