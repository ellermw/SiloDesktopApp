using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Helpers;
using SiloPlayer.Views.Admin.Tv;

namespace SiloPlayer.Views.Admin;

public static class AdminTvSourceChannelsRegistration
{
    /// <summary>
    /// Registers the channels of a live source. They are a section of the source's page, not a page of their own: it asks for
    /// <see cref="IAdminTvSourceChannelsFactory"/>, and nothing of it shows without that page.
    /// </summary>
    public static IServiceCollection AddAdminTvSourceChannels(this IServiceCollection services)
    {
        AdminTvSourceChannelsText.DateAndTime = value => DateTimeDisplay.FormatDate(value, medium: true) + ", " + DateTimeDisplay.FormatTime(value);
        services.TryAddSingleton<AdminTvSourceChannelsApi>();
        services.TryAddSingleton<IAdminTvSourceChannelsFactory>(provider => new Factory(provider.GetRequiredService<AdminTvSourceChannelsApi>()));
        return services;
    }

    private sealed class Factory(AdminTvSourceChannelsApi api) : IAdminTvSourceChannelsFactory
    {
        public IAdminTvSourceChannels Create(AdminTvSourceChannelsContext context) => new AdminTvSourceChannelsSection(api, context);
    }
}
