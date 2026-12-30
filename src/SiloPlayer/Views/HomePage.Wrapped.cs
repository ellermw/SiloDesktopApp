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

    // The first thing on the page has what it shows: the banner, or the first row.
    private bool HasFirstContent => !ViewModel.IsLoading && ViewModel.HasLoadedLayout
        && (ViewModel.FeaturedSections.FirstOrDefault() ?? ViewModel.Sections.FirstOrDefault()) is { LoadCompleted: true };
}
