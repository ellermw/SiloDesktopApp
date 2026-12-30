using SiloPlayer.Views.WrappedStory;

namespace SiloPlayer.Views;

// The seasonal Silo Wrapped invitation (official Home.tsx, SeasonalWrapped): it belongs to the Home the shell shows.
public sealed partial class HomePage
{
    private WrappedInvitationHost? _wrapped;

    private void OfferWrapped()
    {
        if (App.MainWindowInstance is not { } window || !ReferenceEquals(XamlRoot, window.Content?.XamlRoot)) return;
        _wrapped ??= new(this, new()
        {
            MayInvite = async (api, access, ct) => (await api.GetCapabilitiesAsync(access, ct)).CanInvite && await api.IsIntroducedAsync(access, ct),
            Quiet = () => _pageActive && HasFirstContent && App.MainWindowInstance?.IsQuietFor(this) == true,
            Playing = () => App.MainWindowInstance?.IsPlaybackShown == true,
            Text = WrappedInvitationText.Personal,
            Story = (api, access) => new PersonalWrappedSource(api, access),
        });
        _wrapped.Start();
    }

    private bool HasFirstContent
    {
        get
        {
            if (ViewModel.IsLoading || !ViewModel.HasLoadedLayout || !_contentBuilt || _isRefreshingLayout) return false;
            if (ViewModel.FeaturedSections.FirstOrDefault() is { } hero && (!hero.LoadCompleted || hero.Items.Count > 0))
                return hero.LoadCompleted;
            foreach (var slot in HomeSlots())
            {
                if (slot.Section is { } section)
                {
                    if (!section.LoadCompleted || section.Items.Count > 0) return section.LoadCompleted;
                }
                else if (slot.Row is { Gone: false } feed) return feed.Items != null || feed.Failed;
            }
            // A successfully loaded layout with no visible rows is settled too.
            return true;
        }
    }
}
