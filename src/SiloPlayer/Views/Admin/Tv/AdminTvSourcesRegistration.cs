using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Views.Admin.Tv;

namespace SiloPlayer.Views.Admin;

public static class AdminTvSourcesRegistration
{
    public static IServiceCollection AddAdminTvSources(this IServiceCollection services)
    {
        services.TryAddSingleton<AdminTvAvailability>();
        services.AddSingleton(provider =>
        {
            var availability = provider.GetRequiredService<AdminTvAvailability>();
            return new AdminPageRegistration(AdminRoute.TvSources, typeof(AdminTvSourcesPage), () => availability.Current)
            {
                // Existing sources only. In particular, do not advertise the ?add=tuner import workflow.
                SupportsRequest = request => request.Query is not { Count: > 0 },
            };
        });
        return services;
    }
}
