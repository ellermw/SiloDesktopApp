using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Views.Admin;

public static class AdminLiveViewersRegistration
{
    /// <summary>The people watching live channels, shared by Activity, the Dashboard and the sidebar count. It adds no page.</summary>
    public static IServiceCollection AddAdminLiveViewers(this IServiceCollection services)
    {
        services.TryAddSingleton<AdminTvAvailability>();
        services.TryAddSingleton<AdminLiveViewersApi>();
        services.TryAddSingleton(provider => new AdminLiveViewersStore(provider.GetRequiredService<AdminLiveViewersApi>(),
            provider.GetRequiredService<SiloPlayer.Core.Services.AdminMonitorAuthority>(), provider.GetRequiredService<AdminTvAvailability>()));
        return services;
    }
}
