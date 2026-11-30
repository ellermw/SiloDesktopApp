using Microsoft.Extensions.DependencyInjection;
using SiloPlayer.Core.Models.Issues;
using SiloPlayer.Helpers;

namespace SiloPlayer.Views;

public sealed partial class IssuesPage
{
    /// <summary>A row opens its issue (<c>issueReportHref</c>), keyed by the report id.</summary>
    partial void OpenReport(IssueReport report) =>
        App.Services.GetRequiredService<NavigationService>().Navigate<IssueDetailPage>(report.Id);
}
