using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using SiloPlayer.Views.Admin.Tv;

namespace SiloPlayer.Views.Admin;

public static class AdminTvSourcesRegistration
{
    private sealed class SourcesRegistered { }

    /// <summary>
    /// Registers Live › Sources, the page of one guide source, the mark beside Sources in the sidebar and what the Dashboard says of sources that need
    /// attention. The pages open only on a server that has the Live TV administration routes.
    /// </summary>
    public static IServiceCollection AddAdminTvSources(this IServiceCollection services)
    {
        if (services.Any(service => service.ServiceType == typeof(SourcesRegistered))) return services;
        services.AddSingleton(new SourcesRegistered());
        AdminTvSourcesText.DateAndTime = value => DateTimeDisplay.FormatDate(value, medium: true) + ", " + DateTimeDisplay.FormatTime(value);
        AdminTvSourcesText.TimeOfDay = value => DateTimeDisplay.FormatTime(value);
        services.TryAddSingleton<AdminTvAvailability>();
        services.TryAddSingleton<AdminTvSourcesApi>();
        services.TryAddSingleton(provider => new AdminTvSourcesStore(provider.GetRequiredService<AdminTvSourcesApi>(), provider.GetRequiredService<AdminMonitorAuthority>()));
        services.TryAddSingleton<AdminTvSourceAttention>();
        services.AddSingleton<IAdminNavBadgeSource>(provider => provider.GetRequiredService<AdminTvSourceAttention>());
        services.AddSingleton(provider =>
        {
            var availability = provider.GetRequiredService<AdminTvAvailability>();
            return new AdminPageRegistration(AdminRoute.TvSources, typeof(AdminTvSourcesPage), () => availability.Current);
        });
        services.AddSingleton(provider =>
        {
            var availability = provider.GetRequiredService<AdminTvAvailability>();
            return new AdminPageRegistration(AdminRoute.TvGuideSource, typeof(AdminTvGuideSourcePage), () => availability.Current);
        });

        // The detail view already creates and disposes the channel section through this factory.
        var channels = services.LastOrDefault(service => service.ServiceType == typeof(IAdminTvSourceChannelsFactory) && !service.IsKeyedService);
        if (channels != null)
        {
            services[services.IndexOf(channels)] = ServiceDescriptor.Describe(channels.ServiceType, provider =>
            {
                var factory = (IAdminTvSourceChannelsFactory)(channels.ImplementationInstance ?? channels.ImplementationFactory?.Invoke(provider)
                    ?? ActivatorUtilities.CreateInstance(provider, channels.ImplementationType!));
                return provider.GetService<AdminTvChannelsRealtime>()?.Channel is { } realtime ? new RealtimeFactory(factory, realtime) : factory;
            }, channels.Lifetime);
        }
        return services;
    }

    private sealed class RealtimeFactory(IAdminTvSourceChannelsFactory factory, IAdminRealtimeChannel realtime) : IAdminTvSourceChannelsFactory
    {
        public IAdminTvSourceChannels Create(AdminTvSourceChannelsContext context) => new AdminTvRealtimeSourceChannels(context, factory.Create(context), realtime);
    }
}
