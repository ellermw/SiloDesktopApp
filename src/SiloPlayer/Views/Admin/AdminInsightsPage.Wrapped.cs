using Microsoft.Extensions.DependencyInjection;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Core.Services.Wrapped;
using SiloPlayer.Views.WrappedStory;

namespace SiloPlayer.Views.Admin;

/// <summary>
/// Server Wrapped (official <c>ServerWrapped.tsx</c>, #7124): the header's button and the administrator's seasonal invitation. Both
/// follow the page's one capabilities answer; a server whose Insights has no breakdowns has neither.
/// </summary>
public sealed partial class AdminInsightsPage
{
    private readonly WrappedLauncher _wrapped = new(server: true);
    private WrappedInvitationHost? _wrappedInvitation;
    private bool _wrappedInvitations;

    /// <summary>The capabilities have answered, or are read no longer (null).</summary>
    private void OfferWrapped(AdminInsightsCapabilities? capabilities)
    {
        var client = App.Services.GetService<SiloApiClient>();
        if (capabilities is not { State: "available", Allowed: true, Breakdowns: true } || client == null || _insights is not { } insights || _authority is not { } authority)
        {
            _wrappedInvitations = false;
            _wrapped.Withdraw();
            _wrappedInvitation?.Stop();
            // The year that is being told was read whole: only another person at the keyboard, or leaving the page, ends it.
            if (!_active || _authority?.IsAvailable != true)
                foreach (var overlay in new[] { _wrapped.Overlay, _wrappedInvitation?.Story, _wrappedInvitation?.Card }) overlay?.Close();
            return;
        }
        var access = WrappedApi.For(client).Capture();
        _wrappedInvitations = capabilities.Invitations;
        WrappedStorySource Story(WrappedAccess _) => new ServerWrappedSource(insights, authority, capabilities.Titles, OpenWrappedPeople);
        _wrapped.Offer(access, capabilities.Invitations, Story);
        if (!capabilities.Invitations || App.MainWindowInstance is not { } window || !ReferenceEquals(XamlRoot, window.Content?.XamlRoot)) return;
        _wrappedInvitation ??= new(this, new()
        {
            Server = true,
            MayInvite = (_, _, _) => Task.FromResult(_active && _wrappedInvitations),
            Quiet = () => _active && !AdminInsightsFilters.ParseDetail(Location).IsOpen && App.MainWindowInstance?.IsQuietFor(this) == true,
            Playing = () => App.MainWindowInstance?.IsPlaybackShown == true,
            Text = WrappedInvitationText.Server,
            Story = (_, owner) => Story(owner),
        });
        _wrappedInvitation.Start();
    }

    /// <summary>The story's link: every profile of that year, in the People tab.</summary>
    private void OpenWrappedPeople(int year)
    {
        var window = ServerWrappedReads.Window(year, LocalTimezone);
        ReplaceLocation(new AdminRouteRequest(AdminRoute.Insights, new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["tab"] = AdminInsightsTab.People.Wire(), ["range"] = window.Range.Wire(), ["from"] = window.FromDate!, ["to"] = window.ToDate!, ["tz"] = window.Tz,
        }));
    }
}

/// <summary>Server Wrapped over the Insights reads, for the administrator who opened it.</summary>
internal sealed class ServerWrappedSource(AdminInsightsApi api, AdminMonitorAuthority authority, bool titles, Action<int> openPeople) : WrappedStorySource
{
    private readonly ServerWrappedReads _reads = new(api);

    public override string Title => ServerWrappedScenes.Title;
    public override Action<int>? OpenPeople => openPeople;

    public override async Task<Func<IReadOnlyList<WrappedScene>>> ReadAsync(int year, string tz, CancellationToken ct)
    {
        using var lease = authority.Capture(ct);
        var snapshot = await _reads.ReadAsync(lease, year, tz, titles, ct);
        return () => ServerWrappedScenes.For(snapshot, Dates());
    }
}
