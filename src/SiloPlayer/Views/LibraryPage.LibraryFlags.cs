using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Navigation;
using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.Services;

namespace SiloPlayer.Views;

public sealed partial class LibraryPage
{
    private long _libraryFlagsVisit;
    private CancellationTokenSource? _libraryFlagsCancellation;
    private long _libraryFlagsRead;
    private long _libraryFlagsAttemptedVisit = -1;
    private bool _libraryFlagsDirty;
    // Keep the frame's intent even when there is no active library to display.
    private object? _libraryRoute;
    private int? RequestedLibraryId => ((_libraryRoute as NavigationArgs)?.Library ?? _libraryRoute as Library)?.Id;
    private NavigationMode? _pendingLibraryNavigation;

    private void AttachLibraryFlagsEvents()
    {
        _libraryFlagsVisit++;
        _libraryFlagsCancellation?.Cancel();
        _libraryFlagsCancellation?.Dispose();
        _libraryFlagsCancellation = new();
        var catalog = App.Services.GetRequiredService<CatalogApi>();
        catalog.LibraryCacheInvalidated -= LibraryFlagsChanged;
        catalog.LibraryCacheInvalidated += LibraryFlagsChanged;
    }

    private void DetachLibraryFlagsEvents()
    {
        _libraryFlagsVisit++; Interlocked.Increment(ref _libraryFlagsRead);
        _libraryFlagsCancellation?.Cancel();
        _libraryFlagsCancellation?.Dispose();
        _libraryFlagsCancellation = null;
        App.Services.GetRequiredService<CatalogApi>().LibraryCacheInvalidated -= LibraryFlagsChanged;
    }

    private static bool LibraryScopeChanged(Library? previous, Library current) => previous is null
        || previous.Id != current.Id || previous.Enabled != current.Enabled || previous.Type != current.Type;

    private void ShowLibraryUnavailable()
    {
        _pendingLibraryNavigation = null;
        ++_stateVisit;
        _libraryStateApplied = false;
        _activeLibraryId = null;
        _stateIdentity = null;
        _stateEntryParameter = null;
        _stateSnapshot = null;
        _retainedSearch = null;
        _temporaryGenreView = false;
        DetachLibraryStateEvents();
        RetireLibraryFilters();
        StopCatalogContentRefresh(retainDirty: false);
        _libraryCatalogLoaded = false;
        ViewModel.CancelCatalogLoads();
        ResetCollections();
        ViewModel.Library = null;
        ResetRecommendedContent();
        ResetAudiobookGroups();
        ClearVirtualCards();
        LibraryUnavailableState.Visibility = Visibility.Visible;
        HeaderGrid.Visibility = FilterBar.Visibility = ActiveFiltersBar.Visibility = Visibility.Collapsed;
        LibraryContentArea.Visibility = RecommendedPanel.Visibility = CollectionsPanel.Visibility = AudiobookGroupsPanel.Visibility = Visibility.Collapsed;
        UpdateLibraryArtworkActivity();
        IsEnabled = true;
        LibraryRoot.Opacity = 1;
        // Back only when there is a page behind this one; without it Go home leads.
        var canGoBack = App.Services.GetRequiredService<NavigationService>().CanGoBack;
        LibraryUnavailableBackButton.Visibility = canGoBack ? Visibility.Visible : Visibility.Collapsed;
        LibraryUnavailableHomeButton.Style = (Style)Application.Current.Resources[canGoBack ? "OutlineButtonStyle" : "AccentButtonStyle"];
    }

    private void LibraryUnavailableBack_Click(object sender, RoutedEventArgs e)
        => App.Services.GetRequiredService<NavigationService>().GoBack();

    private void LibraryUnavailableHome_Click(object sender, RoutedEventArgs e)
        => App.Services.GetRequiredService<NavigationService>().Navigate<HomePage>();

    private void LibraryFlagsChanged()
    {
        var visit = _libraryFlagsVisit;
        var read = Interlocked.Increment(ref _libraryFlagsRead);
        DispatcherQueue.TryEnqueue(async () =>
        {
            if (!_isNavigated || visit != _libraryFlagsVisit || read != _libraryFlagsRead) return;
            _libraryFlagsDirty = true;
            await RefreshLibraryFlagsAsync();
        });
    }

    private async Task<Library?> ReadVisibleLibraryAsync(CatalogApi catalog, ApiRequestContext context, int libraryId)
    {
        // Visibility precedes state restoration, even on a brand new page.
        var ct = _libraryFlagsCancellation?.Token ?? new CancellationToken(canceled: true);
        using var timing = LibraryPerformanceTrace.Measure("library-visibility");
        var listing = catalog.GetLibrariesAsync(ct, forceRefresh: true);
        if (string.IsNullOrEmpty(context.ProfileId))
            return (await listing).FirstOrDefault(x => x.Id == libraryId && x.Enabled);

        // Both checks are profile-wide and independent. Even on Back, wait for
        // both before revealing any retained cards or accepting input.
        const string key = "ui.disabled_library_ids";
        using var pending = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var visibility = _stateSettings.GetEffectiveSettingsAsync(context, [key], pending.Token);
        Library? library = null;
        try
        {
            library = (await listing).FirstOrDefault(x => x.Id == libraryId && x.Enabled);
            if (library == null) return null;
        }
        finally
        {
            // A missing or failed list is conclusive. Don't make it wait for
            // preferences, and observe any fault from that abandoned read.
            if (library == null)
            {
                pending.Cancel();
                _ = visibility.ContinueWith(t => { _ = t.Exception; },
                    CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            }
        }
        var preferences = await visibility;
        var value = preferences.Settings.Single(entry => entry.Key == key).EffectiveValue;
        return !string.IsNullOrWhiteSpace(value) && JsonSerializer.Deserialize<int[]>(value)?.Contains(libraryId) == true
            ? null : library;
    }

    private async Task RefreshLibraryFlagsAsync()
    {
        if (!_isNavigated) return;
        if (RequestedLibraryId is not { } libraryId) { ShowLibraryUnavailable(); return; }
        var visit = _libraryFlagsVisit;
        var read = Interlocked.Increment(ref _libraryFlagsRead);
        var catalog = App.Services.GetRequiredService<CatalogApi>();
        var identity = _stateSettings.CaptureSettingsIdentityContext();
        bool IsCurrent() => _isNavigated && visit == _libraryFlagsVisit && read == _libraryFlagsRead;
        Library? current = null;
        while (IsCurrent() && _stateSettings.IsCurrentSettingsIdentityContext(identity))
        {
            var context = catalog.CaptureContext();
            try
            {
                var result = await ReadVisibleLibraryAsync(catalog, context, libraryId);
                if (!IsCurrent()) return;
                if (!catalog.IsCurrentContext(context)) continue;
                current = result;
                _libraryFlagsDirty = false;
                // Only confirmed unavailability invalidates a shared sidebar read.
                if (current == null) catalog.RetireLibraryCollectionRead(libraryId);
            }
            catch (Exception ex)
            {
                if (!IsCurrent()) return;
                if (!catalog.IsCurrentContext(context)) continue;
                _libraryFlagsDirty = true;
                _libraryFlagsAttemptedVisit = visit;
                LocalLog.AppendException("catalog_errors.txt", ex, "library_flags_refresh");
                App.Services.GetRequiredService<ToastService>().Error(ex, SiloPlayer.Controls.MediaItemCardActions.Problem(ex));
                // A failed background read is not a removal. Never trust a cached
                // window on navigation or across a change of profile.
                if (_pendingLibraryNavigation == null && _libraryStateApplied && _stateIdentity == identity &&
                    IsLibraryStateVisitCurrent(_stateVisit, identity, libraryId)) return;
            }
            break;
        }
        if (!IsCurrent()) return;
        var mode = _pendingLibraryNavigation;
        _pendingLibraryNavigation = null;
        if (current == null || !_stateSettings.IsCurrentSettingsIdentityContext(identity)) { ShowLibraryUnavailable(); return; }
        if (mode == null && _stateIdentity == identity && !LibraryScopeChanged(ViewModel.Library, current)) return;
        await ActivateLibraryAsync(current, identity, _libraryRoute, mode);
    }
}
