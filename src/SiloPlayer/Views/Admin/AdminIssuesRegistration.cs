using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Views.Admin;

public static class AdminIssuesRegistration
{
    public static IServiceCollection AddAdminIssues(this IServiceCollection services)
    {
        services.AddSingleton(provider =>
        {
            var api = new AdminIssuesApi(provider.GetRequiredService<SiloApiClient>());
            api.ReportingSettingsChanged += provider.GetRequiredService<IssueStatusStore>().Reset;
            return api;
        });
        services.TryAddSingleton<AdminRequestsApi>();
        services.TryAddSingleton<AdminPluginsApi>();
        services.AddSingleton<AdminIssueCountStore>();
        services.AddSingleton<IAdminNavBadgeSource>(provider => provider.GetRequiredService<AdminIssueCountStore>());
        services.AddSingleton(provider =>
        {
            var counts = provider.GetRequiredService<AdminIssueCountStore>();
            return new AdminPageRegistration(AdminRoute.IssueQueue, typeof(AdminIssuesPage), () => counts.QueueAvailable);
        });
        services.AddSingleton<AdminIssueSettingsAvailability>();
        services.AddTransient<AdminIssueSettingsController>();
        services.AddSingleton(provider =>
        {
            var availability = provider.GetRequiredService<AdminIssueSettingsAvailability>();
            return new AdminPageRegistration(AdminRoute.IssueSettings, typeof(AdminIssueSettingsPage), () => availability.Current);
        });
        return services;
    }
}
