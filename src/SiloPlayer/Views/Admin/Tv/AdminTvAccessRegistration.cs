using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Views.Admin;

/// <summary>The Live access parts of the access group, account and profile pages. They have no page of their own.</summary>
public static class AdminTvAccessRegistration
{
    public static IServiceCollection AddAdminTvAccess(this IServiceCollection services)
    {
        services.TryAddSingleton<AdminTvAvailability>();
        services.AddSingleton<AdminTvAccessApi>();
        services.AddSingleton<AdminTvAccessGate>();
        return services;
    }
}
