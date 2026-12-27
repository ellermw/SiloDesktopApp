using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.LiveTv;
using SiloPlayer.Core.Services.Tv;

namespace SiloPlayer.Services.LiveTv;

/// <summary>
/// The channel list of the player: opened by its button or by a digit typed while watching, closed by a pick, by its cross, by
/// Escape and by a press on the picture. It belongs to the channel it was opened from: another one, or leaving, closes it.
/// UI thread only.
/// </summary>
public sealed class LiveChannelTray(PlayerService player, TvReadCoordinator reads, SettingsService settings) : ITvChannelTray
{
    private ChannelTrayWindow? _open;

    /// <summary>The list on screen, for the tests.</summary>
    internal ChannelTrayWindow? Open => _open;

    public void Toggle(LiveChannelPlayback channel)
    {
        if (_open != null) Close();
        else Show(channel, null);
    }

    public void Type(LiveChannelPlayback channel, string digit)
    {
        if (_open is { } open) open.Panel.Type(digit);
        else Show(channel, digit);
    }

    public void Close() => _open?.Close();

    private void Show(LiveChannelPlayback channel, string? number)
    {
        if (player.LiveStage is not { } stage || channel.ChannelId is not { } current) return;
        var (server, profile) = player.LiveViewer;
        ChannelTrayWindow? window = null;
        try
        {
            window = new(player, stage, channel, new()
            {
                Reads = reads,
                ProfileId = profile,
                Times = player.LiveTimeWords,
                Options = new(current)
                {
                    InitialNumber = number,
                    ByGroup = LiveGuidePreferences.ListByGroup(settings.Load(), server, profile),
                    CurrentGroup = channel.ChannelGroup,
                    RememberByGroup = byGroup => Remember(server, profile, byGroup),
                    CanShowInGuide = channel.CanShowInGuide,
                },
                Pick = id =>
                {
                    // A switch closes the list inside Move, deferring the browsing update
                    // until the outgoing program is retired. Only a re-pick needs dismissal.
                    if (id == channel.ChannelId) Close();
                    channel.Pick(id);
                },
                ShowInGuide = (id, at) =>
                {
                    Close();
                    channel.ShowInGuide(id, at);
                },
                Close = Close,
            });
            window.Closed += () => { if (ReferenceEquals(_open, window)) _open = null; };
            _open = window;
            window.Show();
        }
        catch (Exception error)
        {
            // The channel plays on without its list.
            LocalLog.AppendException("errors.txt", error, "live_channel_list");
            window?.Close();
            _open = null;
        }
    }

    private void Remember(string server, string? profile, bool byGroup)
    {
        var saved = settings.Load();
        if (!LiveGuidePreferences.SetListByGroup(saved, server, profile, byGroup)) return;
        _ = settings.SaveInBackground(saved).ContinueWith(static write => LocalLog.AppendException("errors.txt", write.Exception!, "live_channel_list_group"),
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
    }
}
