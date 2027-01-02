using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Requests;
using SiloPlayer.Core.Services;
using SiloPlayer.Services;
using SiloPlayer.ViewModels;

namespace SiloPlayer.Views;

// "Not in library": the person's titles outside the library (official PersonDetail and PersonMissingTitles, #6929).
public sealed partial class PersonDetailPage
{
    // A card's title, type, year and roles under its poster, at the viewer's text size. Every card and loading card takes
    // the same slot, so rows do not move when titles arrive.
    private static double MissingCaptionHeight => Math.Ceiling(76 * (App.Services.GetService<AccessibilityService>()?.TextScaleFactor ?? 1));

    private PersonMissingTitlesSession? _missing;
    private RequestFeatureStatus _missingFeatures = new();
    private bool _showsMissing;
    private bool _missingOnScreen;
    // The latest answer for this visit; null until one is known. Anything but true hides the switch.
    private bool? _canListMissing;
    // Decided when the person is first shown, so that a later answer never moves the heading or the filters.
    private bool _switchDecided;
    private bool _switchReserved;

    private bool PersonLinked => !string.IsNullOrWhiteSpace(ViewModel.Person?.TmdbId);
    private bool ShowsMissingList => _showsMissing && _canListMissing == true && PersonLinked;

    // A new entry starts on the library; the same history entry mounted again (an access reread) keeps its view.
    private void StartMissingTitles(int visit)
    {
        _missing?.Reset();
        _showsMissing = _entry?.ShowsMissing == true;
        _missingOnScreen = _switchDecided = _switchReserved = false;
        _canListMissing = App.Services.GetService<PeopleApi>()?.KnownCanListMissingTitles;
        ApplyFilmographyView();
        _ = ReadMissingCapabilityAsync(visit);
    }

    private async Task ReadMissingCapabilityAsync(int visit)
    {
        if (App.Services.GetService<PeopleApi>() is not { } people) return;
        bool can;
        try { can = await people.CanListMissingTitlesAsync(); }
        catch (OperationCanceledException) { return; }
        if (!_isActive || visit != _visit) return;
        _canListMissing = can;
        // Requests turned off send the viewer back to the library, and turning them on again does not reopen the list.
        if (!can && _showsMissing) SetFilmographyView(missing: false);
        else ApplyFilmographyView();
    }

    private void FilmographyView_Click(object sender, RoutedEventArgs e)
    {
        if (_isActive) SetFilmographyView(ReferenceEquals(sender, MissingViewButton));
    }

    private void SetFilmographyView(bool missing)
    {
        _showsMissing = missing;
        if (_entry is { } entry) entry.ShowsMissing = missing;
        ApplyFilmographyView();
    }

    // Swaps the shown list in place, and reads the shown one when it became visible or its person or filter changed.
    private void ApplyFilmographyView()
    {
        UpdateViewSwitch();
        var missing = ShowsMissingList;
        // A history entry left on the other list and mounted again waits for the answer rather than showing the library first.
        var waiting = _showsMissing && _canListMissing == null;
        LibraryFilmography.Visibility = missing || waiting ? Visibility.Collapsed : Visibility.Visible;
        MissingFilmography.Visibility = missing ? Visibility.Visible : Visibility.Collapsed;
        UpdateFilmographyFailure();
        var appeared = missing && !_missingOnScreen;
        _missingOnScreen = missing;
        if (!missing || ViewModel.Person is not { TmdbId: { } tmdbId } person) return;
        var type = ViewModel.SelectedTypeFilter is "movie" or "series" ? ViewModel.SelectedTypeFilter : null;
        var key = new PersonMissingKey(person.Id, tmdbId, type);
        if (appeared || _missing?.Key != key) _ = ShowMissingTitlesAsync(key);
    }

    private void UpdateViewSwitch()
    {
        var shown = PersonLinked && _canListMissing == true;
        if (!_switchDecided && ViewModel.Person != null && !ViewModel.IsLoading)
        {
            _switchDecided = true;
            _switchReserved = PersonLinked && _canListMissing != false;
        }
        _switchReserved |= shown;
        FilmographyViewSwitch.Visibility = shown || (_switchReserved && PersonLinked) ? Visibility.Visible : Visibility.Collapsed;
        FilmographyViewSwitch.Opacity = shown ? 1 : 0;
        FilmographyViewSwitch.IsHitTestVisible = shown;
        var foreground = ((SolidColorBrush)Application.Current.Resources["PrimaryTextBrush"]).Color;
        var border = ((SolidColorBrush)Application.Current.Resources["BorderBrush"]).Color;
        FilmographyViewSwitch.Background = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(8, foreground.R, foreground.G, foreground.B));
        FilmographyViewSwitch.BorderBrush = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(26, border.R, border.G, border.B));
        var selected = _showsMissing ? MissingViewButton : LibraryViewButton;
        foreach (var button in new[] { LibraryViewButton, MissingViewButton })
        {
            var on = ReferenceEquals(button, selected);
            button.IsChecked = on;
            // The checked state of a ToggleButton keeps the colors set here: the template draws no state fill of its own.
            button.Foreground = (Brush)Application.Current.Resources[on ? "PrimaryTextBrush" : "SecondaryTextBrush"];
            button.Background = new SolidColorBrush(on
                ? Microsoft.UI.ColorHelper.FromArgb(26, foreground.R, foreground.G, foreground.B)
                : Microsoft.UI.Colors.Transparent);
            // A reserved place is not something to reach.
            button.IsEnabled = shown;
            AutomationProperties.SetAccessibilityView(button, shown ? AccessibilityView.Content : AccessibilityView.Raw);
        }
    }

    private async Task ShowMissingTitlesAsync(PersonMissingKey key)
    {
        if (App.Services.GetService<PeopleApi>() is not { } people) return;
        var requests = App.Services.GetService<RequestsApi>();
        if (_missing == null)
        {
            var session = _missing = new PersonMissingTitlesSession(people, () => requests?.StatusRevision ?? 0);
            session.Changed += MissingTitles_Changed;
            session.Refused += MissingTitles_Refused;
            MissingRepeater.ItemsSource = session.Slots;
        }
        var features = requests == null ? Task.CompletedTask : ReadMissingFeaturesAsync(requests);
        await Task.WhenAll(_missing.ShowAsync(key), features);
    }

    // What the cards may offer: the watchlist bookmark, and whether requests are open to this viewer.
    private async Task ReadMissingFeaturesAsync(RequestsApi requests)
    {
        var visit = _visit;
        RequestFeatureStatus features;
        try { features = await requests.GetStatusAsync(); }
        catch (Exception) { return; }
        if (!_isActive || visit != _visit) return;
        var changed = features.WatchlistTitlesSupported != _missingFeatures.WatchlistTitlesSupported;
        _missingFeatures = features;
        if (changed) RebuildMissingCards();
    }

    private void MissingTitles_Changed()
    {
        if (_missing is not { } session) return;
        MissingRepeater.Visibility = session.Slots.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        MissingFailedPanel.Visibility = session.Error != null ? Visibility.Visible : Visibility.Collapsed;
        MissingMorePanel.Visibility = session.MoreError != null && !session.IsRefreshing ? Visibility.Visible : Visibility.Collapsed;
        if (session.IsEmpty)
            MediaItemCardActions.BindText(MissingEmptyText, "Text", element => element.Text = session.TmdbLinked
                ? AppStrings.Get("web.person.missingEmpty", fallback: "No titles to show outside the library.")
                : AppStrings.Get("web.person.missingUnlinked", fallback: "This person isn't linked to TMDB, so titles outside the library can't be listed."));
        MissingEmptyText.Visibility = session.IsEmpty ? Visibility.Visible : Visibility.Collapsed;
        // A grid that does not reach past the fold has its foot in view: the next page follows once it is laid out.
        if (session.HasMore && !session.IsLoadingMore && !session.IsRefreshing && session.MoreError == null)
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (!_isActive || !ShowsMissingList || !ContentScroll.IsLoaded) return;
                ContentScroll.UpdateLayout();
                ReadMissingFootInReach();
            });
    }

    private void ReadMissingFootInReach()
    {
        if (_missing is not { HasMore: true, MoreError: null } session || ContentScroll.ViewportHeight <= 0) return;
        if (ContentScroll.ExtentHeight - (ContentScroll.VerticalOffset + ContentScroll.ViewportHeight) < 600)
            _ = session.LoadMoreAsync();
    }

    // Requests went off while the list was open: back to the library, with no error, and read what is allowed again.
    private void MissingTitles_Refused()
    {
        if (App.Services.GetService<RequestsApi>() is { } requests)
        {
            requests.InvalidateStatus();
            _ = ReadMissingFeaturesAsync(requests);
        }
        SetFilmographyView(missing: false);
        _ = ReadMissingCapabilityAsync(_visit);
    }

    private async void RetryMissing_Click(object sender, RoutedEventArgs e)
    {
        if (_isActive && _missing is { } session) await session.RetryAsync();
    }

    private void MissingRepeater_ElementPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        if (args.Element is ContentControl host && _missing is { } session && args.Index < session.Slots.Count)
            SetMissingCard(host, session.Slots[args.Index]);
    }

    private void MissingRepeater_ElementClearing(ItemsRepeater sender, ItemsRepeaterElementClearingEventArgs args)
    {
        if (args.Element is ContentControl host) host.Content = null;
    }

    private void RebuildMissingCards()
    {
        if (_missing is not { } session) return;
        for (var index = 0; index < session.Slots.Count; index++)
            if (MissingRepeater.TryGetElement(index) is ContentControl host) SetMissingCard(host, session.Slots[index]);
    }

    private void SetMissingCard(ContentControl host, object slot)
    {
        var width = Math.Floor(_filmographyCardWidth);
        host.Content = slot is PersonMissingTitle title ? BuildMissingCard(title, width) : BuildMissingPlaceholder(width);
    }

    private FrameworkElement BuildMissingCard(PersonMissingTitle title, double width)
    {
        var requests = App.Services.GetService<RequestsApi>();
        return ExternalTitleCard.Build(title, width,
            request: requests == null ? null : () => RequestMissingTitleAsync(requests, title),
            watchlist: requests != null && _missingFeatures.WatchlistTitlesSupported ? () => ToggleMissingWatchlistAsync(requests, title) : null,
            detailLine: title.RolesText);
    }

    // A card's own size and places: its poster, then a bar on the title line and one on the type line.
    private static FrameworkElement BuildMissingPlaceholder(double width)
    {
        var card = new StackPanel { Width = width, Height = width * 1.5 + MissingCaptionHeight };
        card.Children.Add(new SkeletonBox { Height = width * 1.5, CornerRadius = new CornerRadius(16) });
        card.Children.Add(new SkeletonBox { Width = width * .75, Height = 16, Margin = new Thickness(4, 14, 0, 0), HorizontalAlignment = HorizontalAlignment.Left, CornerRadius = new CornerRadius(4) });
        card.Children.Add(new SkeletonBox { Width = width * .5, Height = 12, Margin = new Thickness(4, 10, 0, 0), HorizontalAlignment = HorizontalAlignment.Left, CornerRadius = new CornerRadius(4) });
        AutomationProperties.SetAccessibilityView(card, AccessibilityView.Raw);
        return card;
    }

    private async Task RequestMissingTitleAsync(RequestsApi requests, PersonMissingTitle title)
    {
        static string? Given(string value) => string.IsNullOrEmpty(value) ? null : value;
        await requests.CreateAsync(new CreateMediaRequestInput
        {
            MediaType = title.MediaType, TmdbId = title.TmdbId, Title = title.Title, Year = title.Year is > 0 ? title.Year : null,
            Overview = Given(title.Overview), PosterPath = Given(title.PosterPath), BackdropPath = Given(title.BackdropPath),
        });
        App.Services.GetService<ToastService>()?.Success(AppStrings.Get("web.common.requests.toast.submitted", fallback: "Request submitted"));
        // The card stays "Sending" until the reread list shows its status.
        if (_missing is { } session && _isActive) await session.RefreshAsync();
    }

    private async Task ToggleMissingWatchlistAsync(RequestsApi requests, PersonMissingTitle title)
    {
        if (title.InWatchlist == true) await requests.RemoveWatchlistTitleAsync(title.MediaType, title.TmdbId);
        else await requests.AddWatchlistTitleAsync(title.MediaType, title.TmdbId);
        title.InWatchlist = title.InWatchlist != true;
        App.Services.GetService<WatchlistViewModel>()?.InvalidateExternalTitles();
        if (_missing is { } session && _isActive) _ = session.RefreshAsync();
    }

    private void ApplyMissingLayout(int columns, double gap, bool resized)
    {
        var width = Math.Floor(_filmographyCardWidth);
        MissingGridLayout.MinColumnSpacing = MissingGridLayout.MinRowSpacing = gap;
        MissingGridLayout.MaximumRowsOrColumns = columns;
        MissingGridLayout.MinItemWidth = width;
        MissingGridLayout.MinItemHeight = width * 1.5 + MissingCaptionHeight;
        if (resized) RebuildMissingCards();
    }
}
