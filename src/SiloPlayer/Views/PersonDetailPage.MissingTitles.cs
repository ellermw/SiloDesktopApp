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
    private readonly RequestsApi? _missingRequests = App.Services.GetService<RequestsApi>();
    private RequestDiscoveryOwner _missingOwner;
    private CancellationTokenSource? _missingReads;
    private bool _discoveryRevoked;
    private RequestFeatureStatus? _missingFeatures;
    private bool _missingStatusFailed;
    private bool _maskMissingTitles;
    private bool _missingFootQueued;
    private int _featureRead;
    private readonly HashSet<(RequestDiscoveryOwner Owner, string Type, int Id, bool Bookmark)> _pendingMissingWrites = [];
    private bool _showsMissing;
    private bool _missingOnScreen;
    // The latest answer for this visit; null until one is known. Anything but true hides the switch.
    private bool? _canListMissing;
    // Decided when the person is first shown, so that a later answer never moves the heading or the filters.
    private bool _switchDecided;
    private bool _switchReserved;

    private bool PersonLinked => !string.IsNullOrWhiteSpace(ViewModel.Person?.TmdbId);
    private bool ShowsMissingList => _showsMissing && _canListMissing == true && PersonLinked;
    private bool HasMissingDiscovery => _missingRequests?.IsCurrentDiscoveryOwner(_missingOwner) != false;

    private void ObserveMissingAuthority()
    {
        _missingReads = new();
        _discoveryRevoked = false;
        if (_missingRequests == null) return;
        _missingOwner = _missingRequests.CaptureDiscoveryOwner();
        _missingRequests.StatusChanged += MissingStatusChanged;
        App.Services.GetRequiredService<AuthService>().ProfileChanged += MissingProfileChanged;
    }

    private void StopObservingMissingAuthority()
    {
        if (_missingRequests != null)
        {
            _missingRequests.StatusChanged -= MissingStatusChanged;
            App.Services.GetRequiredService<AuthService>().ProfileChanged -= MissingProfileChanged;
        }
        CancelMissingReads();
    }

    private void CancelMissingReads()
    {
        _missingReads?.Cancel();
        _missingReads?.Dispose();
        _missingReads = null;
    }

    // Profile refreshes also fire on window activation. Only a status change needs to update mounted cards.
    private void MissingProfileChanged() => QueueMissingAuthorityCheck(statusChanged: false);
    private void MissingStatusChanged() => QueueMissingAuthorityCheck(statusChanged: true);

    private void QueueMissingAuthorityCheck(bool statusChanged)
    {
        var visit = _visit;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_isActive || visit != _visit || _missingRequests == null) return;
            if (!_discoveryRevoked && !HasMissingDiscovery) ApplyFilmographyView();
            if (!_missingRequests.DiscoveryAllowed) return;
            if (_discoveryRevoked)
            {
                // An access change may restore this profile, but never transfer a kept view to another viewer.
                var owner = _missingRequests.CaptureDiscoveryOwner();
                if (owner.Identity != _missingOwner.Identity) return;
                _missingOwner = owner;
                _discoveryRevoked = false;
                _ = ReadMissingCapabilityAsync(visit);
            }
            else if (statusChanged && ShowsMissingList) _ = ReadMissingFeaturesAsync(_missingRequests);
        });
    }

    private void RetireMissingTitles()
    {
        // Rotate the page's generation too: an invalidated shared capability flight can still answer its callers.
        CancelMissingReads();
        _missingReads = new();
        _canListMissing = _showsMissing = false;
        if (_entry is { } entry) entry.ShowsMissing = false;
        _missingFeatures = null;
        _missingStatusFailed = _maskMissingTitles = false;
        if (_missing?.Key != null) _missing.Reset();
        if (App.Services.GetService<PeopleApi>() is { } people)
        {
            people.MissingTitles.Clear();
            if (_discoveryRevoked) people.InvalidateMissingTitlesCapability();
        }
    }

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
        if (_missingReads == null || App.Services.GetService<PeopleApi>() is not { } people) return;
        if (_discoveryRevoked)
        {
            // A previously disabled status may itself have expired while away.
            if (_missingRequests is { ProfileRequestsAllowed: true, DiscoveryAllowed: false })
                await ReadMissingFeaturesAsync(_missingRequests);
            return;
        }
        var ct = _missingReads.Token;
        var owner = people.CaptureMissingTitlesOwner();
        bool can;
        try { can = await people.CanListMissingTitlesAsync(ct); }
        catch (OperationCanceledException) { return; }
        if (!_isActive || visit != _visit || ct.IsCancellationRequested || !people.IsCurrentMissingTitlesOwner(owner)) return;
        _canListMissing = can;
        if (!can) RetireMissingTitles();
        ApplyFilmographyView();
    }

    private void FilmographyView_Click(object sender, RoutedEventArgs e)
    {
        if (_isActive && _canListMissing == true) SetFilmographyView(ReferenceEquals(sender, MissingViewButton));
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
        if (!_discoveryRevoked && !HasMissingDiscovery)
        {
            _discoveryRevoked = true;
            RetireMissingTitles();
        }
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
        var requests = _missingRequests;
        if (_missing == null)
        {
            var session = _missing = new PersonMissingTitlesSession(people, () => requests?.StatusRevision ?? 0);
            session.Changed += MissingTitles_Changed;
            session.Refused += MissingTitles_Refused;
            MissingRepeater.ItemsSource = session.Slots;
        }
        var features = requests == null ? Task.CompletedTask : ReadMissingFeaturesAsync(requests);
        if (!ShowsMissingList || !HasMissingDiscovery) return;
        if (!features.IsCompleted)
        {
            // Withhold cached cards only when showing a list, never during a background status check.
            // Keep their rows so the scroll offset on Back is not clamped.
            _maskMissingTitles = _missing.Key == key || people.MissingTitles.Find(people.CaptureMissingTitlesOwner(), key) != null;
            _missingFeatures = null;
            _missingStatusFailed = false;
            UpdateMissingNotice();
            RebuildMissingCards();
        }
        await Task.WhenAll(_missing.ShowAsync(key), features);
        QueueMissingFootCheck();
    }

    // What the cards may offer: the watchlist bookmark, and whether requests are open to this viewer.
    private async Task ReadMissingFeaturesAsync(RequestsApi requests)
    {
        if (_missingReads == null) return;
        var ct = _missingReads.Token;
        var read = ++_featureRead;
        RequestFeatureStatus? features;
        try { features = await requests.GetStatusAsync(ct); }
        catch (Exception) { features = null; }
        if (ct.IsCancellationRequested || read != _featureRead) return;
        if (!HasMissingDiscovery) { ApplyFilmographyView(); return; }
        var changed = _maskMissingTitles || features?.RequestsEnabled != _missingFeatures?.RequestsEnabled
            || features?.Allowed != _missingFeatures?.Allowed
            || features?.WatchlistTitlesSupported != _missingFeatures?.WatchlistTitlesSupported;
        _maskMissingTitles = false;
        _missingStatusFailed = features == null;
        _missingFeatures = features;
        UpdateMissingNotice();
        if (changed) RebuildMissingCards();
        QueueMissingFootCheck();
    }

    private void UpdateMissingNotice()
    {
        var show = (_missingStatusFailed || _missingFeatures?.Allowed == false)
            && _missing?.Slots.OfType<PersonMissingTitle>().Any() == true;
        MissingStatusText.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (show) MediaItemCardActions.BindText(MissingStatusText, "Text", element => element.Text = _missingStatusFailed
            ? AppStrings.Get("web.person.missingRequestStatusFailed", fallback: "Can't check whether requests are on, so these titles can't be requested right now.")
            : AppStrings.Get("web.person.missingRequestsOff"));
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
        UpdateMissingNotice();
        QueueMissingFootCheck();
    }

    private void QueueMissingFootCheck()
    {
        // A grid that does not reach past the fold has its foot in view: the next page follows once it is laid out.
        if (_missingFootQueued || !_isActive || !ShowsMissingList || _maskMissingTitles
            || _missing is not { HasMore: true, IsLoadingMore: false, IsRefreshing: false, MoreError: null }) return;
        _missingFootQueued = DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            _missingFootQueued = false;
            if (!_isActive || !ShowsMissingList || !ContentScroll.IsLoaded) return;
            ContentScroll.UpdateLayout();
            ReadMissingFootInReach();
        });
    }

    private void ReadMissingFootInReach()
    {
        if (_maskMissingTitles || !HasMissingDiscovery) return;
        if (_missing is not { HasMore: true, MoreError: null } session || ContentScroll.ViewportHeight <= 0) return;
        if (ContentScroll.ExtentHeight - (ContentScroll.VerticalOffset + ContentScroll.ViewportHeight) < 600)
            _ = session.LoadMoreAsync();
    }

    // Requests went off while the list was open: back to the library, with no error, and read what is allowed again.
    private void MissingTitles_Refused()
    {
        RetireMissingTitles();
        ApplyFilmographyView();
        if (_missingRequests is { } requests)
        {
            requests.InvalidateStatus();
            _ = ReadMissingFeaturesAsync(requests);
        }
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

    private void RebuildMissingCards(PersonMissingTitle? changed = null)
    {
        if (_missing is not { } session) return;
        for (var index = 0; index < session.Slots.Count; index++)
        {
            if (changed != null && (session.Slots[index] is not PersonMissingTitle item
                || item.MediaType != changed.MediaType || item.TmdbId != changed.TmdbId)) continue;
            if (MissingRepeater.TryGetElement(index) is ContentControl host) SetMissingCard(host, session.Slots[index]);
        }
    }

    private void SetMissingCard(ContentControl host, object slot)
    {
        var width = Math.Floor(_filmographyCardWidth);
        host.Content = !_maskMissingTitles && slot is PersonMissingTitle title ? BuildMissingCard(title, width) : BuildMissingPlaceholder(width);
    }

    private FrameworkElement BuildMissingCard(PersonMissingTitle title, double width)
    {
        bool Pending(bool bookmark) => _pendingMissingWrites.Contains((_missingOwner, title.MediaType, title.TmdbId, bookmark));
        return ExternalTitleCard.Build(title, width,
            request: CanSubmitMissing && !Pending(false) ? () => WriteMissingTitleAsync(title, bookmark: false) : null,
            watchlist: _missingFeatures?.WatchlistTitlesSupported == true && !Pending(true) ? () => WriteMissingTitleAsync(title, bookmark: true) : null,
            detailLine: title.RolesText);
    }

    private bool CanSubmitMissing => _missingFeatures is { RequestsEnabled: true, Allowed: not false }
        && _missingRequests?.SubmissionAllowed == true;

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

    private async Task WriteMissingTitleAsync(PersonMissingTitle title, bool bookmark)
    {
        static string? Given(string value) => string.IsNullOrEmpty(value) ? null : value;
        if (!_isActive || !ShowsMissingList || !HasMissingDiscovery || _missingRequests is not { } requests
            || _missing?.Slots.Contains(title) != true || (bookmark ? _missingFeatures?.WatchlistTitlesSupported != true
                : !CanSubmitMissing || !title.Request.Requestable)) return;
        var owner = _missingOwner;
        var write = (owner, title.MediaType, title.TmdbId, bookmark);
        if (!_pendingMissingWrites.Add(write)) return;
        try
        {
            if (bookmark)
            {
                var target = title.InWatchlist != true;
                if (target) await requests.AddWatchlistTitleAsync(title.MediaType, title.TmdbId);
                else await requests.RemoveWatchlistTitleAsync(title.MediaType, title.TmdbId);
                if (!requests.IsCurrentDiscoveryOwner(owner)) return;
                ApplyConfirmed(item => item.InWatchlist = target);
                App.Services.GetService<WatchlistViewModel>()?.InvalidateExternalTitles();
            }
            else
            {
                var result = await requests.CreateAsync(new CreateMediaRequestInput
                {
                    MediaType = title.MediaType, TmdbId = title.TmdbId, Title = title.Title, Year = title.Year is > 0 ? title.Year : null,
                    Overview = Given(title.Overview), PosterPath = Given(title.PosterPath), BackdropPath = Given(title.BackdropPath),
                });
                if (!requests.IsCurrentDiscoveryOwner(owner)) return;
                ApplyConfirmed(item => item.Request = new RequestState
                {
                    RequestId = result.Id, Status = result.Status, State = result.State, RequestedByViewer = true, Requestable = false,
                });
                App.Services.GetService<ToastService>()?.Success(AppStrings.Get("web.common.requests.toast.submitted", fallback: "Request submitted"));
            }
        }
        finally
        {
            _pendingMissingWrites.Remove(write);
            if (_missingOwner == owner && HasMissingDiscovery) RebuildMissingCards(title);
        }
        if (_isActive && _missingOwner == owner && _missing is { } session) await session.RefreshAsync();

        // The reread is best effort. Commit the write to the title and any other loaded filter first.
        void ApplyConfirmed(Action<PersonMissingTitle> update)
        {
            update(title);
            App.Services.GetService<PeopleApi>()?.MissingTitles.UpdateTitle(owner, title, update);
        }
    }

    private void ApplyMissingLayout(int columns, double gap, bool resized)
    {
        var width = Math.Floor(_filmographyCardWidth);
        MissingGridLayout.MinColumnSpacing = MissingGridLayout.MinRowSpacing = gap;
        MissingGridLayout.MaximumRowsOrColumns = columns;
        MissingGridLayout.MinItemWidth = width;
        MissingGridLayout.MinItemHeight = width * 1.5 + MissingCaptionHeight;
        if (resized) RebuildMissingCards();
        QueueMissingFootCheck();
    }
}
