using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Navigation;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>
/// The page of one guide source (official WebUI <c>pages/admin-tv/live/AdminTvGuideSourceDetail.tsx</c> at
/// cd3a4e46d89a192bf62cc5f32da2b9dc5d6ee565).
/// </summary>
public sealed partial class AdminTvGuideSourcePage : Page, IAdminGutterScrollPage, IAdminPageSuspension, IAdminNavigationGuard
{
    private readonly AdminTvSourcesHost _host;

    FrameworkElement IAdminGutterScrollPage.ScrollContent => _host.Body;
    public AdminTvGuideSourceEditor? Model => _host.Model as AdminTvGuideSourceEditor;
    /// <summary>The placeholders are gone and what was read is on screen.</summary>
    public bool IsDrawn => _host.IsDrawn;

    public AdminTvGuideSourcePage() : this(App.Services.GetRequiredService<AdminTvSourcesApi>(), App.Services.GetRequiredService<AdminTvSourcesStore>(),
        App.Services.GetRequiredService<AdminMonitorAuthority>()) { }

    public AdminTvGuideSourcePage(AdminTvSourcesApi api, AdminTvSourcesStore store, AdminMonitorAuthority authority)
    {
        InitializeComponent();
        NavigationCacheMode = NavigationCacheMode.Disabled;
        AutomationProperties.SetAutomationId(this, "AdminTvGuideSourcePage");
        _host = new(this, AdminRoute.TvGuideSource, authority, host => new AdminTvGuideSourceDetailView(host, new(api, store, authority), host.Request.Segment(0) ?? ""));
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
