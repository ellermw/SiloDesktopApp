using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Navigation;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Services;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>
/// Live › Sources (official WebUI <c>pages/admin-tv/live/AdminTvSources.tsx</c> at cd3a4e46d89a192bf62cc5f32da2b9dc5d6ee565), and with an id in its
/// address the page of one channel source (<c>AdminTvSourceDetail.tsx</c>).
/// </summary>
public sealed partial class AdminTvSourcesPage : Page, IAdminGutterScrollPage, IAdminPageSuspension, IAdminNavigationGuard
{
    private readonly AdminTvSourcesHost _host;

    FrameworkElement IAdminGutterScrollPage.ScrollContent => _host.Body;
    /// <summary>What the page holds: an <see cref="AdminTvSourcesController"/> for the lists, an <see cref="AdminTvSourceEditor"/> for one source.</summary>
    public AdminTvSourcesModel? Model => _host.Model;
    /// <summary>The placeholders are gone and what was read is on screen.</summary>
    public bool IsDrawn => _host.IsDrawn;

    public AdminTvSourcesPage() : this(App.Services.GetRequiredService<AdminTvSourcesApi>(), App.Services.GetRequiredService<AdminTvSourcesStore>(),
        App.Services.GetRequiredService<AdminMonitorAuthority>()) { }

    public AdminTvSourcesPage(AdminTvSourcesApi api, AdminTvSourcesStore store, AdminMonitorAuthority authority)
    {
        InitializeComponent();
        NavigationCacheMode = NavigationCacheMode.Disabled;
        AutomationProperties.SetAutomationId(this, "AdminTvSourcesPage");
        _host = new(this, AdminRoute.TvSources, authority, host => host.Request.Segment(0) is { } id
            ? new AdminTvSourceDetailView(host, new(api, store, authority), id)
            : new AdminTvSourcesListView(host, new(api, store, authority)));
        Content = _host.Root;
    }

    protected override void OnNavigatedTo(NavigationEventArgs args)
    {
        base.OnNavigatedTo(args);
        _host.NavigatedTo(args.Parameter as AdminRouteRequest);
    }

    protected override void OnNavigatedFrom(NavigationEventArgs args)
    {
        _host.NavigatedFrom();
        base.OnNavigatedFrom(args);
    }

    public void SuspendAdminPage() => _host.Suspend();
    public bool RequiresLeaveConfirmation => _host.RequiresLeaveConfirmation;
    public Task<bool> CanLeaveAsync() => _host.CanLeaveAsync();
}

/// <summary>Keep the event subscription with the section owned by the source detail view.</summary>
internal sealed class AdminTvRealtimeSourceChannels : IAdminTvSourceChannels
{
    private readonly AdminTvSourceChannelsContext _context;
    private readonly IAdminTvSourceChannels _section;
    private readonly IAdminRealtimeChannel _realtime;
    private readonly IDisposable? _subscription;
    private bool _disposed;

    public AdminTvRealtimeSourceChannels(AdminTvSourceChannelsContext context, IAdminTvSourceChannels section, IAdminRealtimeChannel realtime)
    {
        _context = context;
        _section = section;
        _realtime = realtime;
        _subscription = _realtime.Subscribe("tv_admin", "tv");
        _realtime.EventReceived += OnRealtimeEvent;
    }

    public FrameworkElement Root => _section.Root;
    public void Show(JsonObject source, IReadOnlyList<JsonObject> guideSources) => _section.Show(source, guideSources);
    public void LineupChanged() => _section.LineupChanged();
    public void ChannelsAdded() => _section.ChannelsAdded();
    public void MatchNow() => _section.MatchNow();

    private void OnRealtimeEvent(string channel, string name, JsonElement data)
    {
        if ((channel, name) is ("tv_admin", "tv.source_updated" or "tv.admin_lineup_changed") or ("tv", "tv.guide_changed" or "tv.collections_changed"))
            _context.Page.DispatcherQueue.TryEnqueue(() =>
            {
                if (_disposed || !_context.Owner.IsCurrent) return;
                _section.LineupChanged();
                _context.SourceChanged();
            });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _realtime.EventReceived -= OnRealtimeEvent;
        _subscription?.Dispose();
        _section.Dispose();
    }
}
