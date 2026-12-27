using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Helpers;
using SiloPlayer.Views.Admin.Tv;

namespace SiloPlayer.Views.Admin;

public static class AdminTvChannelPageRegistration
{
    /// <summary>
    /// Registers the page of one channel, new or existing. It opens only on a server that has the Live TV administration routes. What a virtual channel
    /// plays belongs to another part of the app (<c>IAdminTvScheduleSectionFactory</c>): without it the page has everything else.
    /// </summary>
    public static IServiceCollection AddAdminTvChannelPage(this IServiceCollection services)
    {
        services.TryAddSingleton<AdminTvAvailability>();
        services.TryAddSingleton<AdminTvChannelPageApi>();
        services.AddSingleton(provider =>
        {
            var availability = provider.GetRequiredService<AdminTvAvailability>();
            return new AdminPageRegistration(AdminRoute.TvChannelEditor, typeof(AdminTvChannelPage), () => availability.Current);
        });
        AdminTvChannelPageText.DateAndTime = value => DateTimeDisplay.FormatDate(value, medium: true) + ", " + DateTimeDisplay.FormatTime(value);
        return services;
    }
}
