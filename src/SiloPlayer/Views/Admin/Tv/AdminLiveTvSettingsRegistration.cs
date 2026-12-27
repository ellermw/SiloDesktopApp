using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Core.Services.Tv;
using SiloPlayer.Views.Admin.Tv;

namespace SiloPlayer.Views.Admin;

public static class AdminLiveTvSettingsRegistration
{
    /// <summary>Registers Live > Settings. It opens, and its topic shows, only on a server that has the Live TV administration routes.</summary>
    public static IServiceCollection AddAdminLiveTvSettings(this IServiceCollection services)
    {
        services.TryAddSingleton<AdminTvAvailability>();
        services.TryAddSingleton<AdminLiveTvSettingsApi>();
        services.TryAddSingleton<AdminServerSettingsApi>();
        services.TryAddSingleton(_ => new AdminLiveTvSettingsCache());
        services.AddTransient(provider => new AdminLiveTvSettingsController(
            provider.GetRequiredService<AdminLiveTvSettingsApi>(), provider.GetRequiredService<AdminServerSettingsApi>(),
            provider.GetRequiredService<AdminLiveTvSettingsCache>(), provider.GetRequiredService<AdminMonitorAuthority>(),
            // The viewer's own Live answer follows a change made here without waiting for its five minutes.
            provider.GetService<LiveTvCapabilityStore>() is { } viewer ? viewer.Refresh : null,
            lineupChanged: provider.GetService<TvReadCoordinator>()?.CaptureLineupInvalidation(),
            availability: provider.GetRequiredService<AdminTvAvailability>(),
            sourcesChanged: provider.GetService<AdminTvSourcesStore>() is { } sources ? sources.Settings.Invalidate : null,
            liveViewers: provider.GetService<AdminLiveViewersStore>()));
        services.AddSingleton(provider =>
        {
            var availability = provider.GetRequiredService<AdminTvAvailability>();
            return new AdminPageRegistration(AdminRoute.LiveTvSettings, typeof(AdminLiveTvSettingsPage), () => availability.Current);
        });
        return services;
    }
}
