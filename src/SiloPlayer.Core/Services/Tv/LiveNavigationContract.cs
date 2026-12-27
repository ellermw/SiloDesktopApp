namespace SiloPlayer.Core.Services.Tv;

/// <summary>A channel to play. The id is all the player needs; the rest is the way back.</summary>
public sealed record LiveChannelRequest(string ChannelId, string? ProfileId, string? Browse = null, bool Replace = false);

/// <summary>Plays a Live channel. Registered by the player; null when this build has none.</summary>
public interface ILiveChannelPlayer
{
    Task OpenAsync(LiveChannelRequest request, CancellationToken cancellationToken = default);
}

/// <summary>The Live page. Registered by the guide; null when this build has none.</summary>
public interface ILivePage
{
    /// <summary>The page can display a guide target at a specific channel and time, not just On Now.</summary>
    bool CanShowInGuide => false;

    /// <summary>Opens the page at an address (the query string <see cref="LiveChannelRequest.Browse"/> carries).</summary>
    void Open(string? browse, string? profileId);

    void OpenFromDock(LiveDockVisit visit, string? profileId) => Open(visit.Browse, profileId);

    /// <summary>The page as a view to stand beside the picture. The caller hosts <see cref="ILiveDock.View"/>.</summary>
    ILiveDock CreateDock(string channelId, string? browse);
}

/// <summary>Each Stop is a new visit, even when the previous entry had the same address.</summary>
public sealed class LiveDockVisit(string browse, LiveGuideChoices? choices)
{
    public string Browse { get; } = browse;
    public LiveGuideChoices? Choices { get; } = choices;
}

public interface ILiveDock : IDisposable
{
    /// <summary>A FrameworkElement; typed as object because Core has no UI types.</summary>
    object View { get; }
    string Browse { get; }
    LiveDockVisit CaptureVisit() => new(Browse, null);
    Task CatchUpAfterReconnectAsync() => Task.CompletedTask;
    void SetChannel(string channelId);
    /// <summary>Reopen the playing channel's list when a switch was refused.</summary>
    void RestoreChannel(string channelId, LiveBrowse address) => SetChannel(channelId);
    /// <summary>Page Up, Page Down and digits pressed outside the guide. True when it took the key.</summary>
    bool TryHandleKey(int virtualKey);
}

/// <summary>What this session learned by trying a channel. Overrides the server's word for a day.</summary>
public static class LiveChannelFindings
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (bool Playable, DateTimeOffset Until)> Found = new();
    public static event Action<string>? Changed;

    public static void Note(string? profileId, string channelId, bool playable)
    {
        Found[profileId + "\n" + channelId] = (playable, DateTimeOffset.UtcNow.AddDays(1));
        Changed?.Invoke(channelId);
    }

    public static bool IsUnplayable(string? profileId, string channelId, bool serverSaysSo)
        => Found.TryGetValue(profileId + "\n" + channelId, out var found) && found.Until > DateTimeOffset.UtcNow
            ? !found.Playable : serverSaysSo;
}
