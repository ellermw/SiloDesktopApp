using Microsoft.Extensions.DependencyInjection;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Auth;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using SiloPlayer.Views;
using SiloPlayer.Views.Admin;

namespace SiloPlayer;

/// <summary>
/// View as user in the app shell (official App.tsx AppChrome and AdminUserImpersonationDialog): the whole app becomes the account,
/// starting at its profile picker, under a banner that ends the session and returns the administrator to where they started.
/// </summary>
public sealed partial class MainWindow
{
    private const double ActivityButtonTop = 24;

    private void InitializeViewAs()
    {
        _authService.ViewAsChanged += OnViewAsChanged;
        ViewAsBannerControl.EndRequested += () => _ = EndViewAsAsync();
        ViewAsBannerControl.SizeChanged += (_, _) => PlaceActivityButton();
        ViewAsBannerControl.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) => PlaceActivityButton());
    }

    // Server Activity is pinned to the window, above the page but below both shell rows.
    private void PlaceActivityButton()
    {
        var bannerHeight = ViewAsBannerControl.Visibility == Visibility.Visible ? ViewAsBannerControl.ActualHeight : 0;
        var margin = new Thickness(0, ActivityButtonTop + bannerHeight + (_liveDockBar?.Height ?? 0), 20, 0);
        if (MainServerActivityButton.Margin != margin) MainServerActivityButton.Margin = margin;
    }

    /// <summary>
    /// Makes the app the account <paramref name="session"/> names and opens its profile picker. False when the administrator who
    /// asked is no longer signed in (<paramref name="expectedGeneration"/>); the caller then revokes the session.
    /// </summary>
    internal async Task<bool> EnterViewAsAsync(LoginResponse session, string returnRoute, long expectedGeneration)
    {
        // What is playing belongs to the administrator: its last report goes out as them.
        await CloseOwnPlaybackAsync();
        if (_windowClosed) return false;
        _settingsService.HoldPersonalChoices();
        var entered = false;
        try { entered = await _authService.BeginViewAsAsync(session, returnRoute, expectedGeneration); }
        finally { if (!entered) RestorePersonalChoices(); }
        return entered;
    }

    private async Task EndViewAsAsync()
    {
        if (ViewAsBannerControl.IsEnding || !_authService.IsViewingAs) return;
        ViewAsBannerControl.IsEnding = true;
        try
        {
            await CloseOwnPlaybackAsync();
            await _authService.EndViewAsAsync();
        }
        catch (Exception ex)
        {
            LocalLog.AppendLine("auth_errors.txt", $"view_as_end_failed | type={ex.GetType().Name}");
            var message = ex.DisplayMessage();
            App.Services.GetRequiredService<ToastService>().Error(string.IsNullOrWhiteSpace(message)
                ? AppStrings.Get("web.common.shell.endImpersonationFailed", fallback: "Failed to end impersonation") : message);
        }
        finally { ViewAsBannerControl.IsEnding = false; }
    }

    private async Task CloseOwnPlaybackAsync()
    {
        try
        {
            using var drain = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await _playerService.CloseAsync().WaitAsync(drain.Token);
            // Video close queues the final progress and stop under the outgoing identity.
            await _playerService.AllPendingProgressSaves.WaitAsync(drain.Token);
        }
        catch { /* A failed last report must not keep the administrator from changing who the app is. */ }
    }

    // The new session is in place and nothing has read with it yet: leave the previous person's page first.
    private void OnViewAsChanged(ViewAsChange change)
    {
        void Apply() => TryShellAction("view_as", () => ApplyViewAsChange(change));
        if (DispatcherQueue.HasThreadAccess) Apply();
        else DispatcherQueue.TryEnqueue(Apply);
    }

    private void ApplyViewAsChange(ViewAsChange change)
    {
        // A refused session can be followed by another sign-in before this runs.
        if (_windowClosed || !_authService.IsLoggedIn || _authService.IsViewingAs != change.Active) return;
        // The temporary picker may never resolve a profile, even though it belongs to a different session.
        _navigationService.ReconcileHistory(sessionChanged: true);
        RetireAppLanguageOwner();
        _catalogApi.InvalidateLibraryCache();
        _catalogApi.InvalidateFilterCache();
        _catalogApi.InvalidateRatingCapability();
        App.Services.GetService<ItemDetailPrefetchCache>()?.Clear();
        _pendingAccessRefresh = false;
        UpdateViewAsBanner();
        if (change.Active)
        {
            HideMainNavigation();
            _navigationService.Navigate<ProfileSelectPage>();
            return;
        }

        // A session the server refused ends without the banner's button, possibly with something still playing.
        if (_playerService.State != PlayerState.Idle) _ = CloseOwnPlaybackAsync();
        RestorePersonalChoices();
        if (!CanExposeAuthenticatedNavigation)
        {
            HideMainNavigation();
            _navigationService.Navigate<ProfileSelectPage>();
            return;
        }
        // An Admin area that was open for the viewed administrator starts over for this one before it takes the location.
        if (ContentFrame.Content is AdminShellPage shell) shell.ReconcileFrameOwner();
        if (AdminShellPage.TryOpenHref(change.ReturnRoute) is { OpensRoute: true }) return;
        if (!AdminShellPage.Open(new AdminRouteRequest(AdminRoute.Users)))
            TryEnterAuthenticatedPage(typeof(HomePage), null, out _);
    }

    // Decoration of a session that is already in place: a failure to draw it never stops the page change that goes with it.
    private void UpdateViewAsBanner() => TryShellAction("view_as_banner", () =>
        ViewAsBannerControl.Show(_authService.IsViewingAs ? _authService.CurrentUser?.Username : null, _authService.ViewAsAdminName));

    /// <summary>The administrator's own text size, language cache and last profile come back with them.</summary>
    private void RestorePersonalChoices()
    {
        var shown = _settingsService.Load();
        var before = (shown.UiTextScale, shown.UiTextWeight, shown.UiHighContrast);
        if (!_settingsService.RestorePersonalChoices()) return;
        var own = _settingsService.Load();
        if (before == (own.UiTextScale, own.UiTextWeight, own.UiHighContrast)) return;
        TryShellAction("view_as_appearance", () => App.Services.GetRequiredService<AccessibilityService>()
            .Apply(own.UiTextScale, own.UiTextWeight, own.UiHighContrast));
    }
}
