using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Views.Admin.Tv;

namespace SiloPlayer.Views.Admin;

/// <summary>The shared realtime channel the Channels page leases <c>tv_admin</c> on. Nothing here opens another socket.</summary>
public sealed class AdminTvChannelsRealtime(IAdminRealtimeChannel channel)
{
    public IAdminRealtimeChannel Channel { get; } = channel;
}

public static class AdminTvChannelsRegistration
{
    /// <summary>Registers Live > Channels. It opens, and its topic shows, only on a server that has the Live TV administration routes.</summary>
    public static IServiceCollection AddAdminTvChannels(this IServiceCollection services)
    {
        services.TryAddSingleton<AdminTvAvailability>();
        services.TryAddSingleton<AdminTvChannelsApi>();
        services.TryAddSingleton(provider => new AdminTvChannelsRealtime(
            new EventChannelAdminRealtime(provider.GetRequiredService<EventChannelClient>())));
        services.AddSingleton(provider =>
        {
            var availability = provider.GetRequiredService<AdminTvAvailability>();
            return new AdminPageRegistration(AdminRoute.TvChannels, typeof(AdminTvChannelsPage), () => availability.Current);
        });
        return services;
    }
}
