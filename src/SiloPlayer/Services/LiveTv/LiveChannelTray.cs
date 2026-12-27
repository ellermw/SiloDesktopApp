using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.LiveTv;
using SiloPlayer.Core.Services.Tv;

namespace SiloPlayer.Services.LiveTv;

/// <summary>
/// The channel list of the player: opened by its button or by a digit typed while watching, closed by a pick, by its cross, by
/// Escape and by a press on the picture. A channel change closes the list but leaves the guide docked beside the new picture.
/// UI thread only.
/// </summary>
public sealed class LiveChannelTray(PlayerService player, TvReadCoordinator reads, SettingsService settings) : ITvChannelTray
{
    private ChannelTrayWindow? _open;
    private bool _following;

    /// <summary>The list on screen, for the tests.</summary>
    internal ChannelTrayWindow? Open => _open;

    public void Toggle(LiveChannelPlayback channel)
    {
        if (_open != null) Close();
        else Show(channel, null);
    }

    public void Type(LiveChannelPlayback channel, string digit)
    {
        if (_open?.Dock is { } dock) dock.TryHandleKey(digit[0]);
        else if (_open?.Panel is { } panel) panel.Type(digit);
        else Show(channel, digit);
    }

    public void Close() => _open?.Close();

    public string? FollowingGuide => _following ? _open?.Dock?.Browse : null;

    public void ChannelChanged(string channelId, LiveBrowse? restore = null)
    {
        _following = false;
        if (_open?.Dock is not { } dock) Close();
        else if (restore != null) dock.RestoreChannel(channelId, restore);
        else dock.SetChannel(channelId);
    }

    internal bool TryOpenGuide(LiveChannelPlayback channel, ILivePage page, string browse)
    {
        if (player.LiveStage is not { } stage || channel.ChannelId is not { } current) return false;
        Close();
        ILiveDock? dock = null;
        try
        {
            dock = page.CreateDock(current, browse);
            // A program chosen in search has its own destination, independent of the tune.
            _following = browse == channel.GuideAddress.ToString();
            Present(new(player, stage, channel, null, dock));
        }
        catch (NotSupportedException) when (dock == null) { return false; }
        catch (Exception error)
        {
            LocalLog.AppendException("errors.txt", error, "live_guide_dock");
            if (_open != null) Close();
            else dock?.Dispose();
        }
        return true;
    }

    private void Present(ChannelTrayWindow window)
    {
        window.Closed += () => { if (ReferenceEquals(_open, window)) _open = null; };
        _open = window;
        window.Show();
    }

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
                    var browse = window?.Panel?.Model.PickBrowse ?? LiveBrowse.Everything;
                    // A switch closes the list inside Move, deferring the browsing update
                    // until the outgoing program is retired. Only a re-pick needs dismissal.
                    if (id == channel.ChannelId) Close();
                    channel.Pick(id, browse);
                },
                ShowInGuide = (id, at) =>
                {
                    Close();
                    channel.ShowInGuide(id, at);
                },
                Close = Close,
            });
            Present(window);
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
