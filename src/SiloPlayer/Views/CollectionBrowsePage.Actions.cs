using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Collections;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;

namespace SiloPlayer.Views;

/// <summary>
/// The hero's More actions menu (pinned WebUI <c>CollectionPageActions</c>): Sync now and Delete… for the owner of a personal
/// collection, Add to my library page for everyone else. The policy, words and confirmation are shared with the Collections card
/// menu (<see cref="CollectionHeroActions"/>, <see cref="CollectionDeleteDialog"/>). Every handler re-checks that the header it was
/// built for is still the page's header, so an action started on a page the viewer has left or an account that changed does nothing.
/// </summary>
public sealed partial class CollectionBrowsePage
{
    /// <summary>The page state one header (and the menu built from it) belongs to.</summary>
    private sealed record HeroScope(NavArgs Args, int Generation, ApiRequestContext Context, CancellationTokenSource Header);

    private HeroScope? _hero;
    private bool _heroActionBusy;
    private bool _syncing;

    private bool HeroCurrent(HeroScope scope)
        => ReferenceEquals(_hero, scope) && _isNavigated && scope.Generation == _navigationGeneration && _currentArgs == scope.Args
           && !scope.Header.IsCancellationRequested && _apiClient.IsCurrentContext(scope.Context);

    private CollectionAllowance? _heroAllowance;
    private HeroScope? _heroAllowanceScope;

    /// <summary>
    /// Official #5951: the allowance answer of the header's visit, for a server collection only (the web's AddToMyHomeActions
    /// <c>collection.source === "library"</c>). A personal collection's page keeps its own entries.
    /// </summary>
    private CollectionAllowance? HeroAllowance(HeroScope? scope)
    {
        if (scope == null || scope.Args.IsUserCollection) return null;
        if (ReferenceEquals(_heroAllowanceScope, scope)) return _heroAllowance;
        ClearHeroAllowance();
        var allowance = new CollectionAllowance(this, () => HeroCurrent(scope));
        allowance.Changed += () => DispatcherQueue.TryEnqueue(() =>
        {
            if (!_isNavigated || !ReferenceEquals(_hero, scope)) return;
            if (!allowance.OffersServer) CollectionMoreButton.Flyout?.Hide();
            UpdateMoreMenu(_header.Access);
        });
        _heroAllowanceScope = scope; _heroAllowance = allowance;
        allowance.Request();
        return allowance;
    }

    private void UpdateMoreMenu(CollectionPageAccess access)
    {
        var scope = _hero;
        var plan = scope == null ? CollectionHeroMenu.Empty : CollectionHeroActions.Menu(access);
        var allowance = HeroAllowance(scope);
        var allow = allowance is { OffersServer: true };
        CollectionMoreButton.Flyout = (plan.HasEntries || allow) && scope != null ? BuildMoreMenu(plan, access, scope, allow ? allowance : null) : null;
        CollectionMoreButton.Visibility = CollectionMoreButton.Flyout == null ? Visibility.Collapsed : Visibility.Visible;
    }

    private MenuFlyout BuildMoreMenu(CollectionHeroMenu plan, CollectionPageAccess access, HeroScope scope, CollectionAllowance? allowance = null)
    {
        var menu = CollectionText.Direct(new MenuFlyout { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight });
        CollectionActionMenuPresentation.Configure(menu);
        MenuFlyoutItem? sync = null, delete = null;
        if (plan.ShowSync)
        {
            sync = Entry(CollectionText.Get("web.collections.copy.syncNow", "Sync now"), "refresh-cw");
            sync.Click += async (_, _) => await SyncAsync(scope);
            menu.Items.Add(sync);
        }
        if (plan.LibraryPages.Count == 1)
        {
            var page = plan.LibraryPages[0];
            var item = Entry(CollectionText.Get("web.collections.pageActions.addToMyLibraryPage", CollectionHeroActions.AddToLibraryPage(page.Name), ("library", page.Name)), "library");
            item.Click += (_, _) => AddToLibraryPage(scope, page);
            menu.Items.Add(item);
        }
        else if (plan.LibraryPages.Count > 1)
        {
            var group = new MenuFlyoutSubItem { Text = CollectionText.Get("web.collections.copy.addToMyLibraryPage", CollectionHeroActions.AddToLibraryPageGroup), Icon = WebUiIcon.Navigation("library", 16, (Brush)Application.Current.Resources["SecondaryTextBrush"]) };
            foreach (var page in plan.LibraryPages)
            {
                var item = new MenuFlyoutItem { Text = CollectionText.Get("web.collections.copy.libraryPage", CollectionHeroActions.LibraryPage(page.Name), ("library", page.Name)) };
                CollectionActionMenuPresentation.Configure(item);
                item.Click += (_, _) => AddToLibraryPage(scope, page);
                group.Items.Add(item);
            }
            menu.Items.Add(group);
        }
        if (allowance != null)
        {
            // Allow for… follows Add to my library page after a divider, as the WebUI's menu lists it.
            if (menu.Items.Count > 0) menu.Items.Add(new MenuFlyoutSeparator());
            var allow = CollectionAllowance.MenuEntry();
            allow.Click += async (_, _) => await allowance.RunAsync(() => allowance.OpenServerAsync(scope.Args.CollectionId, scope.Args.Title));
            menu.Items.Add(allow);
        }
        if (plan.ShowDelete && access.Personal is { } own)
        {
            if (menu.Items.Count > 0) menu.Items.Add(new MenuFlyoutSeparator());
            delete = Entry(CollectionText.Get("web.collections.actions.delete", "Delete…"), "trash-2", destructive: true);
            delete.Click += async (_, _) => await DeleteAsync(scope, own);
            menu.Items.Add(delete);
        }
        menu.Opened += (_, _) =>
        {
            if (sync != null) { sync.IsEnabled = !_heroActionBusy; sync.Text = _syncing ? CollectionText.Get("web.collections.actions.syncing", "Syncing…") : CollectionText.Get("web.collections.copy.syncNow", "Sync now"); }
            if (delete != null) delete.IsEnabled = !_heroActionBusy;
        };
        return menu;

        static MenuFlyoutItem Entry(string text, string icon, bool destructive = false)
        {
            var item = new MenuFlyoutItem { Text = text, Icon = WebUiIcon.Navigation(icon, 16, (Brush)Application.Current.Resources[destructive ? "ErrorBrush" : "SecondaryTextBrush"]) };
            CollectionActionMenuPresentation.Configure(item, null, destructive);
            return item;
        }
    }

    private void AddToLibraryPage(HeroScope scope, CollectionPageLibrary library)
    {
        if (!HeroCurrent(scope)) return;
        // Opens Settings > Home Screen on that library page with Add row on this collection; nothing changes until that row is added.
        App.Services.GetRequiredService<NavigationService>().Navigate<CustomizeHomePage>(
            new CustomizeHomeNavigationArgs(scope.Args.CollectionId, scope.Args.Title, library.Id, ServerCollection: !scope.Args.IsUserCollection, LibraryName: library.Name));
    }

    private async Task SyncAsync(HeroScope scope)
    {
        if (!HeroCurrent(scope) || _heroActionBusy) return;
        var identity = _apiClient.CaptureIdentityContext();
        _heroActionBusy = _syncing = true;
        SetActionStatus(CollectionText.Get("web.collections.actions.syncing", "Syncing…"), error: false);
        UserCollectionSyncResult? result = null;
        string? failure = null;
        try { result = await _collectionsApi.SyncCollectionAsync(scope.Args.CollectionId); }
        catch (Exception ex) { failure = $"Failed to sync collection: {CollectionText.Problem(ex)}"; }
        finally { _heroActionBusy = _syncing = false; }
        failure ??= CollectionHeroActions.SyncFailure(result!);
        if (failure != null)
        {
            if (HeroCurrent(scope)) SetActionStatus(failure, error: true);
            return;
        }
        if (_currentArgs != scope.Args || !_apiClient.IsCurrentIdentityContext(identity)) return;
        // Settlement belongs to this collection, even if the visit that started it is gone.
        _changes.Record();
        _kept.MarkStale();
        if (!_isNavigated || !_apiClient.IsCurrentContext(scope.Context)) return;
        if (HeroCurrent(scope)) SetActionStatus(CollectionHeroActions.SyncSuccess(result!), error: false);
        _ = LoadHeaderAsync(scope.Args, _navigationGeneration, refresh: true);
        await LoadFirstPageAsync(retainWindow: true);
    }

    private async Task DeleteAsync(HeroScope scope, PersonalCollectionFacts own)
    {
        if (!HeroCurrent(scope) || _heroActionBusy) return;
        _heroActionBusy = true;
        bool deleted;
        try
        {
            deleted = await CollectionDeleteDialog.ShowAsync(XamlRoot, own.Name, own.IsShared, async () =>
            {
                // A dialog left open over a page the viewer has since left must not delete on its behalf.
                if (!HeroCurrent(scope)) return "This collection's page is no longer open.";
                try { await _collectionsApi.DeleteCollectionAsync(scope.Args.CollectionId); return null; }
                catch (Exception ex) { return $"Failed to delete collection: {CollectionText.Problem(ex)}"; }
            });
        }
        finally { _heroActionBusy = false; }
        if (!deleted || !HeroCurrent(scope)) return;
        // Back to where collections are listed, without leaving the deleted collection in Back history.
        App.Services.GetRequiredService<NavigationService>().NavigateReplacingCurrentEntry<CollectionsPage>();
    }

    private void SetActionStatus(string? text, bool error)
    {
        CollectionActionStatus.Text = text ?? "";
        CollectionActionStatus.Foreground = (Brush)Application.Current.Resources[error ? "ErrorBrush" : "SecondaryTextBrush"];
        CollectionActionStatus.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ClearHeroAllowance()
    {
        _heroAllowance?.Dispose();
        _heroAllowance = null; _heroAllowanceScope = null;
    }

    private void ClearHeroActions()
    {
        _hero = null;
        ClearHeroAllowance();
        CollectionMoreButton.Flyout?.Hide();
        CollectionMoreButton.Flyout = null;
        CollectionMoreButton.Visibility = Visibility.Collapsed;
        SetActionStatus(null, error: false);
    }
}
