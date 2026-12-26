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
        .AddSingleton(sp => new LivePageHost(sp.GetRequiredService<NavigationService>(), sp.GetRequiredService<LivePageSettings>(), sp.GetRequiredService<SiloApiClient>()))
        .AddSingleton<ILivePage>(sp => sp.GetRequiredService<LivePageHost>());
}

/// <summary>
/// The Live page for whoever wants to open it, or to stand it beside a picture. It also keeps what the page needs to know to be
/// drawn in place at once: the profile's zone and the channel it watched last, asked for as the sidebar's entry appears.
/// UI thread only.
/// </summary>
internal sealed class LivePageHost(NavigationService navigation, LivePageSettings settings, SiloApiClient client) : ILivePage
{
    private (ApiIdentityContext Owner, LivePageSettingsValues Values)? _known;

    /// <summary>The acting profile's settings as last read; null when they have not been.</summary>
    internal LivePageSettingsValues? KnownSettings => _known is { } known && known.Owner == client.CaptureIdentityContext() ? known.Values : null;

    public void Open(string? browse, string? profileId) => navigation.Navigate<LivePage>(new LivePageArgs(browse, profileId));

    public ILiveDock CreateDock(string channelId, string? browse) => new Dock(channelId, browse);

    /// <summary>Asks for the page's settings ahead of it. A failure is the page's own to meet.</summary>
    internal async Task PrepareAsync()
    {
        var owner = client.CaptureIdentityContext();
        if (_known?.Owner == owner) return;
        try
        {
            var values = await settings.GetAsync();
            Keep(owner, values);
        }
        catch (Exception) { }
    }

    /// <summary>What the page itself read since.</summary>
    internal void Keep(string? profileId, LivePageSettingsValues values)
    {
        var owner = client.CaptureIdentityContext();
        if (owner.ProfileId == profileId) _known = (owner, values);
    }

    private void Keep(ApiIdentityContext owner, LivePageSettingsValues values)
    {
        if (client.IsCurrentIdentityContext(owner)) _known = (owner, values);
    }

    /// <summary>The page beside the picture. It opens on what the address says, and reads while it is in a window.</summary>
    private sealed class Dock : ILiveDock
    {
        private readonly Border _frame = new();
        private readonly LiveBrowserView _view;
        private string _channelId;

        internal Dock(string channelId, string? browse)
        {
            _channelId = channelId;
            _view = new LiveBrowserView(LiveBrowse.Parse(browse), channelId);
            _frame.Child = _view;
            _frame.Loaded += (_, _) => _view.Activate();
            _frame.Unloaded += (_, _) => { if (!_frame.IsLoaded) _view.Deactivate(); };
        }

        public object View => _frame;
        public string Browse => _view.Browse;

        public void SetChannel(string channelId)
        {
            if (_channelId == channelId) return;
            _channelId = channelId;
            _view.SetDockedChannel(channelId);
        }

        public bool TryHandleKey(int virtualKey) => _view.TryHandleKey(virtualKey);

        public void Dispose()
        {
            _view.Dispose();
            _frame.Child = null;
        }
    }
}
