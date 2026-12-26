using SiloPlayer.Core.Services;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>Opens "One channel per genre" over a page. Null when nothing was made; otherwise what the server said of the new schedules.</summary>
internal interface IAdminTvGenreChannels
{
    Task<IReadOnlyList<string>?> ShowAsync(Page owner, MonitorAuthorityLease lease);
}
