using Microsoft.Extensions.DependencyInjection;
using SiloPlayer.Controls.Live;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Tv;
using SiloPlayer.Helpers;

namespace SiloPlayer.Services;

internal static class LiveTvServices
{
    /// <summary>Everything the Live page is built on, one of each for the app, and the page for whoever opens it.</summary>
    internal static IServiceCollection AddLiveTv(this IServiceCollection services) => services
        .AddSingleton(sp => new TvApi(sp.GetRequiredService<SiloApiClient>()))
        .AddSingleton(sp => new LiveTvCapabilityStore(sp.GetRequiredService<TvApi>(), sp.GetRequiredService<SiloApiClient>(), sp.GetRequiredService<AuthService>()))
        .AddSingleton(_ => new TvServerClock())
        .AddSingleton(sp => new TvReadCoordinator(sp.GetRequiredService<TvApi>(), sp.GetRequiredService<SiloApiClient>(), sp.GetRequiredService<LiveTvCapabilityStore>(),
            sp.GetRequiredService<TvServerClock>(), sp.GetRequiredService<AuthService>(), sp.GetRequiredService<EventChannelClient>()))
        .AddSingleton(sp => new LivePageSettings(sp.GetRequiredService<SettingsApi>(), sp.GetRequiredService<SiloApiClient>()))
        .AddSingleton(sp => new LivePageHost(sp.GetRequiredService<NavigationService>(), sp.GetRequiredService<LivePageSettings>()))
        .AddSingleton<ILivePage>(sp => sp.GetRequiredService<LivePageHost>());
}

/// <summary>
/// The Live page for whoever wants to open it, or to stand it beside a picture. It also keeps what the page needs to know to be
/// drawn in place at once: the profile's zone and the channel it watched last, asked for as the sidebar's entry appears.
/// UI thread only.
/// </summary>
internal sealed class LivePageHost(NavigationService navigation, LivePageSettings settings) : ILivePage
{
    /// <summary>The acting profile's settings as last read; null when they have not been.</summary>
    internal LivePageSettingsValues? KnownSettings => settings.Known;

    public bool CanShowInGuide => true;

    public void Open(string? browse, string? profileId) => navigation.Navigate<LivePage>(new LivePageArgs(browse, profileId));

    public void OpenFromDock(LiveDockVisit visit, string? profileId) => navigation.Navigate<LivePage>(new LivePageArgs(visit.Browse, profileId) { Dock = new(visit.Choices) });

    public ILiveDock CreateDock(string channelId, string? browse) => new Dock(channelId, browse);

    /// <summary>Asks for the page's settings ahead of it. A failure is the page's own to meet.</summary>
    internal async Task PrepareAsync()
    {
        if (KnownSettings != null) return;
        try { await settings.GetAsync(); }
        catch (Exception) { }
    }

    /// <summary>The page beside the picture, as the Full Guide unless the address names a view. It reads while it is in a window.</summary>
    private sealed class Dock : ILiveDock
    {
        private readonly Border _frame = new();
        private readonly LiveBrowserView _view;
        private string _channelId;

        internal Dock(string channelId, string? browse)
        {
            _channelId = channelId;
            var address = LiveBrowse.Parse(browse);
            _view = new LiveBrowserView(address with { View = address.View ?? LiveView.Guide }, channelId);
            _frame.Child = _view;
            _frame.Loaded += (_, _) => _view.Activate();
            _frame.Unloaded += (_, _) => { if (!_frame.IsLoaded) _view.Deactivate(); };
        }

        public object View => _frame;
        public string Browse => _view.Browse;
        public LiveDockVisit CaptureVisit() => _view.CaptureVisit();
        public Task CatchUpAfterReconnectAsync() => _view.CatchUpAfterReconnectAsync();

        public void SetChannel(string channelId)
        {
            if (_channelId == channelId) return;
            _channelId = channelId;
            _view.SetDockedChannel(channelId);
        }

        public void RestoreChannel(string channelId, LiveBrowse address)
        {
            _channelId = channelId;
            _view.SetDockedChannel(channelId, address);
        }

        public bool TryHandleKey(int virtualKey) => _view.TryHandleKey(virtualKey);

        public void Dispose()
        {
            _view.Dispose();
            _frame.Child = null;
        }
    }
}

/// <summary>One identity per Stop, even when two visits start at the same address.</summary>
internal sealed class LiveDockEntry(LiveGuideChoices? choices)
{
    internal LiveBrowse? CurrentBrowse { get; set; }

    internal void DiscardChoices() => choices = null;

    // Only the first opening takes the dock's preferences. Later openings still have an exact
    // address (including All), but use the retained or newly loaded profile choices.
    internal LiveGuideChoices TakeChoices(LiveGuideChoices current)
    {
        var opening = choices ?? current;
        DiscardChoices();
        return opening;
    }
}
