using System.Net;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Tests;

public sealed class AdminTvAvailabilityTests
{
    [Theory]
    [InlineData(200, true)]
    [InlineData(404, false)]
    [InlineData(405, false)]
    [InlineData(501, false)]
    [InlineData(500, true)]
    [InlineData(403, true)]
    public async Task ServerHasTheRoutesUnlessItSaysItDoesNot(int status, bool supported)
    {
        using var kit = AdminMonitorKit.Create();
        kit.Http.Respond = (_, _) => Task.FromResult(AdminMonitorKit.Json("""{"enabled":false,"live_enabled":false}""", (HttpStatusCode)status));
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        var availability = new AdminTvAvailability(kit.Client, authority);
        var changes = 0;
        availability.Changed += () => changes++;
        Assert.Null(availability.Current);

        using var owner = authority.Capture();
        await availability.ProbeAsync(owner);
        Assert.Equal(supported, availability.Current);
        Assert.Equal(1, changes);
        // Asked once: the answer is the authority's.
        await availability.ProbeAsync(owner);
        Assert.Equal(["GET /api/v2/admin/tv/settings"], kit.Http.Requests);

        authority.Retire();
        Assert.Null(availability.Current);
    }

    [Fact]
    public async Task ShellAndGroupListShareAnOutstandingSettingsRead()
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        using var owner = authority.Capture();
        var availability = new AdminTvAvailability(kit.Client, authority);
        var gate = new AdminTvAccessGate(availability, authority);
        var response = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        kit.Http.Respond = (_, _) => response.Task;
        var shell = availability.ProbeAsync(owner);
        var list = gate.SettingsAsync(owner);
        response.SetResult(AdminMonitorKit.Json("""{"enabled":true,"access_mode":"restricted"}"""));
        await shell;
        Assert.Equal("restricted", (await list)?.AccessMode);
        Assert.Single(kit.Http.Requests);
    }

    [Fact]
    public void RecordPagesHighlightTheirListAndAreNotListed()
    {
        Assert.Equal(AdminRoute.TvChannels, AdminTvNavigation.SidebarRoute(AdminRoute.TvChannelEditor));
        Assert.Equal(AdminRoute.TvSources, AdminTvNavigation.SidebarRoute(AdminRoute.TvGuideSource));
        Assert.Equal(AdminRoute.Users, AdminTvNavigation.SidebarRoute(AdminRoute.Users));
        Assert.DoesNotContain(AdminRouteCatalog.Leaves, leaf => leaf.Route is AdminRoute.TvChannelEditor or AdminRoute.TvGuideSource);
        // A record page always names its record, and nothing deeper is a page.
        Assert.False(AdminRouteCatalog.IsValid(new AdminRouteRequest(AdminRoute.TvChannelEditor)));
        Assert.True(AdminRouteCatalog.TryResolve("/admin/live/channels/4/5", out var deeper));
        Assert.True(deeper.IsCatchAll);
        Assert.Equal("Live", AdminNavigation.HeaderTitle(AdminRoute.TvChannelEditor));
        Assert.Equal("Channels", AdminNavigation.TabTitle(AdminRoute.TvChannels));
        Assert.Equal("Channel collections", AdminNavigation.TabTitle(AdminRoute.TvCollections));
        Assert.Equal("Settings", AdminNavigation.SidebarLabel(AdminRoute.LiveTvSettings));
    }
}
