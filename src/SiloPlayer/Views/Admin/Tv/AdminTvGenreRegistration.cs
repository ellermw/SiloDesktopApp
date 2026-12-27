using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SiloPlayer.Core.Api;
using SiloPlayer.Views.Admin.Tv;

namespace SiloPlayer.Views.Admin;

public static class AdminTvGenreRegistration
{
    /// <summary>
    /// Registers "One channel per genre". The Channels page offers it once it is registered; it is only reached from that page, which only
    /// opens on a server that has the Live TV administration routes.
    /// </summary>
    public static IServiceCollection AddAdminTvGenreChannels(this IServiceCollection services)
    {
        services.TryAddSingleton<AdminTvGenreApi>();
        services.TryAddSingleton<IAdminTvGenreChannels>(provider => new AdminTvGenreChannelsDialog(provider.GetRequiredService<AdminTvGenreApi>()));
        return services;
    }
}
