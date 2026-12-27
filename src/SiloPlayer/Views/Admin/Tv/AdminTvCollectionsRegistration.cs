using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Views.Admin.Tv;

namespace SiloPlayer.Views.Admin;

public static class AdminTvCollectionsRegistration
{
    /// <summary>Registers Live > Channel collections. It opens, and its topic shows, only on a server that has the Live TV administration routes.</summary>
    public static IServiceCollection AddAdminTvCollections(this IServiceCollection services)
    {
        services.TryAddSingleton<AdminTvAvailability>();
        services.TryAddSingleton<AdminTvCollectionsApi>();
        services.TryAddSingleton(provider => new AdminTvCollectionsStore(
            provider.GetRequiredService<AdminTvCollectionsApi>(), provider.GetRequiredService<AdminMonitorAuthority>()));
        services.AddSingleton(provider =>
        {
            var availability = provider.GetRequiredService<AdminTvAvailability>();
            return new AdminPageRegistration(AdminRoute.TvCollections, typeof(AdminTvCollectionsPage), () => availability.Current);
        });
        return services;
    }
}
