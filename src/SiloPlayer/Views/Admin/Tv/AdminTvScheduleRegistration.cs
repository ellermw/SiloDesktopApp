using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SiloPlayer.Core.Api;
using SiloPlayer.Views.Admin.Tv;

namespace SiloPlayer.Views.Admin;

public static class AdminTvScheduleRegistration
{
    /// <summary>
    /// Registers the schedule section of a virtual channel's page. It has no page and no gate of its own: a server that serves the page's routes serves what
    /// the section asks for, and without the page nothing asks for the section.
    /// </summary>
    public static IServiceCollection AddAdminTvSchedule(this IServiceCollection services)
    {
        // One for the app: what one channel's page read a moment ago is there for the next.
        services.TryAddSingleton<AdminTvScheduleApi>();
        services.TryAddSingleton<IAdminTvScheduleSectionFactory, AdminTvScheduleSectionFactory>();
        return services;
    }
}

internal sealed class AdminTvScheduleSectionFactory(AdminTvScheduleApi api) : IAdminTvScheduleSectionFactory
{
    public IAdminTvScheduleSection Create(AdminTvScheduleContext context) => new AdminTvScheduleSection(api, context);
}
