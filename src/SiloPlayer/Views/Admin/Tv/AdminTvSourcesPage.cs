using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Navigation;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;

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
