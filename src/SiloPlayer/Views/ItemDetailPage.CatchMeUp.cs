using System.Globalization;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.Messaging;
using SiloPlayer.Views.Dialogs;

namespace SiloPlayer.Views;

/// <summary>
/// "Catch Me Up" on a movie, series or episode page (official #6930, #6941): the More menu entry, the quiet
/// line under the track pickers and the recap dialog.
/// </summary>
public sealed partial class ItemDetailPage
{
    private TitleRecapSession? _titleRecap;
    private CancellationTokenSource? _titleRecapVisit;
    private ApiIdentityContext _titleRecapOwner;
    private SiloApiClient? _titleRecapClient;
    private AuthService? _titleRecapAuth;
    private object? _titleRecapMessages;
    // Whether the offer line has its place on this visit. It is decided once, so a late answer moves nothing.
    private bool _catchUpSlot;
    private bool _catchUpOffered, _catchUpMenuWaiting, _catchUpRefreshQueued;
    private CatchMeUpDialog? _catchUpDialog;
    private Task _titleRecapLoad = Task.CompletedTask;
    private TitleRecapSession? _reopenTitleRecap;

    private string TitleRecapContentId(MediaItemDetail item)
        => item.Type == "episode" && _selectedEpisodePart is { } part ? part.ContentId : item.ContentId;

    // As in NavigateToPlayer, the selectors belong to the watch leaf or, before it loads, the catalog leaf.
    private int? TitleRecapFile(MediaItemDetail item)
    {
        if (item.Type is not ("movie" or "episode") || _selectedVersion is not { } version
            || (_watchDetail?.ContentId ?? item.ContentId) != TitleRecapContentId(item)) return null;
        return _watchDetail != null || item.Versions?.Any(file => file.FileId == version.FileId) == true ? version.FileId : null;
    }

    private bool OwnsTitleRecap(MediaItemDetail item, TitleRecapSession session)
        => ReferenceEquals(_titleRecap, session) && ReferenceEquals(_titleRecapVisit, _navigationCts)
            && _titleRecapClient?.IsCurrentIdentityContext(_titleRecapOwner) == true && IsCurrentDetail(item.ContentId)
            && session.ContentId == TitleRecapContentId(item) && session.Language == AppStrings.Current.Language;

    private bool TitleRecapAvailable(MediaItemDetail? item)
        => item != null && _titleRecap is { Available: true } recap && OwnsTitleRecap(item, recap)
            && (item.Type != "episode" || recap.Read?.Target?.ContentId == recap.ContentId);

    private void SyncEpisodePartRecap()
    {
        if (_titleRecap is not { } session || ViewModel.Item is not { Type: "episode" } item
            || session.ContentId == TitleRecapContentId(item)) return;
        SyncTitleRecap();
        RebuildTitleRecapMenu();
    }

    private void RefreshTitleRecapLanguage()
    {
        if (_titleRecap == null || _titleRecap.Language == AppStrings.Current.Language) return;
        var reopen = _catchUpDialog != null;
        SyncTitleRecap();
        if (reopen) _reopenTitleRecap = _titleRecap;
        RebuildTitleRecapMenu();
    }

    /// <summary>Called as the hero is painted: the first paint of a visit starts its read.</summary>
    private void SyncTitleRecap()
    {
        var item = ViewModel.Item;
        if (_isEmbeddedSeason || item == null || item.Type is not ("movie" or "series" or "episode")
            || _navigationCts is not { } visit || !IsCurrentDetail(item.ContentId))
        {
            RetireTitleRecap();
            ShowCatchUpLine(null, slot: false);
            return;
        }
        var client = App.Services.GetRequiredService<SiloApiClient>();
        if (ReferenceEquals(_titleRecapVisit, visit) && !client.IsCurrentIdentityContext(_titleRecapOwner))
        {
            RetireTitleRecap();
            ShowCatchUpLine(null, slot: false);
            return;
        }
        if (_titleRecap is { } held && OwnsTitleRecap(item, held))
        {
            SyncTitleRecapVersion();
            return;
        }
        RetireTitleRecap();
        var api = TitleRecapApi.For(client);
        _titleRecapOwner = client.CaptureIdentityContext();
        var context = client.CaptureContext();
        var session = new TitleRecapSession(api, context, TitleRecapContentId(item), item.Type == "movie", AppStrings.Current.Language,
            (id, token) => ReadTitleRecapEpisodeAsync(id, context, token), fileId: TitleRecapFile(item));
        session.Changed += TitleRecapChanged;
        _titleRecap = session;
        _titleRecapVisit = visit;
        _titleRecapClient = client;
        client.ContextInvalidated += TitleRecapContextChanged;
        client.ServerChanged += TitleRecapIdentityChanged;
        _titleRecapAuth = App.Services.GetRequiredService<AuthService>();
        _titleRecapAuth.ProfileChanged += TitleRecapIdentityChanged;
        _titleRecapAuth.ProfileVerificationRequired += TitleRecapIdentityChanged;
        _titleRecapAuth.UserChanged += TitleRecapIdentityChanged;
        _titleRecapAuth.LoggedOut += TitleRecapIdentityChanged;
        ObserveTitleRecapChanges();

        var line = TitleRecapAvailable(item) ? TitleRecapRules.OfferLine(session.Read, session.IsMovie, session.Episode) : null;
        // A retained answer says whether there is a line. Without one, its place is kept for a title
        // the page already knows was started, on a server known to offer recaps.
        ShowCatchUpLine(line, session.Read != null ? line != null
            : TitleRecapRules.IsOn(api.PeekCapability(context)) && TitleStarted(item));
        _titleRecapLoad = session.LoadAsync();
    }

    private static bool TitleStarted(MediaItemDetail item) => item.Type == "series"
        ? item.UserData is { WatchedCount: > 0 } or { InProgressCount: > 0 } or { IsInProgress: true }
        : item.UserData is { PositionSeconds: > 0 };

    private void RetireTitleRecap()
    {
        if (_titleRecap is not { } session) return;
        session.Changed -= TitleRecapChanged;
        session.Dispose();
        _titleRecap = null;
        // Keep the visit's identity guard until navigation establishes the next viewer's detail.
        _reopenTitleRecap = null;
        _catchUpDialog?.Hide();
        if (_titleRecapClient != null)
        {
            _titleRecapClient.ContextInvalidated -= TitleRecapContextChanged;
            _titleRecapClient.ServerChanged -= TitleRecapIdentityChanged;
        }
        _titleRecapClient = null;
        if (_titleRecapAuth != null)
        {
            _titleRecapAuth.ProfileChanged -= TitleRecapIdentityChanged;
            _titleRecapAuth.ProfileVerificationRequired -= TitleRecapIdentityChanged;
            _titleRecapAuth.UserChanged -= TitleRecapIdentityChanged;
            _titleRecapAuth.LoggedOut -= TitleRecapIdentityChanged;
            _titleRecapAuth = null;
        }
        if (_titleRecapMessages != null) WeakReferenceMessenger.Default.UnregisterAll(_titleRecapMessages);
        _titleRecapMessages = null;
    }

    private void TitleRecapChanged()
    {
        if (_titleRecap is not { } session || ViewModel.Item is not { } item || !OwnsTitleRecap(item, session)) return;
        var available = TitleRecapAvailable(item);
        ShowCatchUpLine(available ? TitleRecapRules.OfferLine(session.Read, session.IsMovie, session.Episode) : null, _catchUpSlot);
        if (item.Type == "episode" && session.Read is { } read && read.Target?.ContentId != session.ContentId) _catchUpDialog?.Hide();
        if (available != _catchUpOffered) RebuildTitleRecapMenu();
    }

    // An open menu is never rebuilt under the pointer.
    private void RebuildTitleRecapMenu()
    {
        if (!MoreFlyout.IsOpen) { BuildMoreFlyout(); return; }
        if (_catchUpMenuWaiting) return;
        _catchUpMenuWaiting = true;
        void Closed(object? sender, object args)
        {
            MoreFlyout.Closed -= Closed;
            _catchUpMenuWaiting = false;
            if (TitleRecapAvailable(ViewModel.Item) != _catchUpOffered) BuildMoreFlyout();
        }
        MoreFlyout.Closed += Closed;
    }

    private void ShowCatchUpLine(string? text, bool slot)
    {
        _catchUpSlot = slot;
        var shown = slot && text != null;
        if (shown)
        {
            CatchUpLineText.Text = text;
            AutomationProperties.SetName(CatchUpLine, text);
        }
        CatchUpLine.Visibility = slot ? Visibility.Visible : Visibility.Collapsed;
        CatchUpLine.Opacity = shown ? 1 : 0;
        CatchUpLine.IsHitTestVisible = shown;
        CatchUpLine.IsTabStop = shown;
        AutomationProperties.SetAccessibilityView(CatchUpLine, shown
            ? Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Content : Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
    }

    private void SyncTitleRecapVersion()
    {
        if (_titleRecap is not { } session || ViewModel.Item is not { } item || !OwnsTitleRecap(item, session)
            || TitleRecapFile(item) is not { } file) return;
        _ = session.SelectFileAsync(file);
    }

    private async Task<TitleRecapPlayEpisode?> ReadTitleRecapEpisodeAsync(string contentId, ApiRequestContext context, CancellationToken ct)
    {
        var item = ViewModel.Item;
        if (item is not { Type: "episode" } || item.ContentId != contentId)
        {
            var client = App.Services.GetRequiredService<SiloApiClient>();
            item = await client.SendRequestAsync<MediaItemDetail>(context, HttpMethod.Get,
                "/api/v2/catalog/items/" + Uri.EscapeDataString(contentId), null, ct);
        }
        if (item?.SeasonNumber is not { } season || item.EpisodeNumber is not { } number) return null;
        return new(DateTimeDisplay.EpisodeLabel(item.EpisodeLabels, item.AirDate, season, number), season, number, item.Title);
    }

    // Watched, progress and catalog changes move what Play would start, as on the WebUI's title page.
    private void ObserveTitleRecapChanges()
    {
        _titleRecapMessages = new object();
        var page = new WeakReference<ItemDetailPage>(this);
        WeakReferenceMessenger.Default.Register<object, MediaSurfaceChanged>(_titleRecapMessages, (_, change) =>
        {
            if (change.Kind is MediaSurfaceChangeKind.WatchedMarked or MediaSurfaceChangeKind.WatchedCleared
                or MediaSurfaceChangeKind.PlaybackProgress or MediaSurfaceChangeKind.ItemMetadataRefreshed
                && page.TryGetTarget(out var target))
                target.QueueTitleRecapRefresh(change.ContentId, change.SeriesId);
        });
        WeakReferenceMessenger.Default.Register<object, MediaStateInvalidated>(_titleRecapMessages, (_, change) =>
        {
            if (change.RefreshDetails && page.TryGetTarget(out var target))
                target.QueueTitleRecapRefresh(change.ContentIds, change.SeriesIds);
        });
    }

    private void QueueTitleRecapRefresh(string contentId, string? seriesId)
        => QueueTitleRecapRefresh(new HashSet<string> { contentId }, new HashSet<string>(seriesId == null ? [] : [seriesId]));

    private void QueueTitleRecapRefresh(IReadOnlySet<string> contentIds, IReadOnlySet<string> seriesIds)
    {
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(() => QueueTitleRecapRefresh(contentIds, seriesIds));
            return;
        }
        if (_titleRecap is not { } session || ViewModel.Item is not { } item) return;
        var series = item.Type == "series" ? item.ContentId : item.SeriesId;
        var target = session.Read?.Target?.ContentId;
        if (contentIds.Contains(session.ContentId) || seriesIds.Contains(session.ContentId)
            || target != null && contentIds.Contains(target)
            || series is { Length: > 0 } && (contentIds.Contains(series) || seriesIds.Contains(series)))
            QueueTitleRecapRefresh();
    }

    // Several changes arrive together: they are read once.
    private void QueueTitleRecapRefresh()
    {
        if (_catchUpRefreshQueued || _titleRecap == null) return;
        _catchUpRefreshQueued = true;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            _catchUpRefreshQueued = false;
            _ = _titleRecap?.RefreshAsync();
        });
    }

    private async void RefreshTitleRecapAfterPlayback(Task saved)
    {
        try { await saved; }
        catch (Exception) { }
        QueueTitleRecapRefresh();
    }

    // Access changed, or events were missed: the recap text is dropped and read again for the same viewer.
    private void TitleRecapIdentityChanged() => QueueTitleRecapContextChange(identityOnly: true);
    private void TitleRecapContextChanged() => QueueTitleRecapContextChange(identityOnly: false);

    private void QueueTitleRecapContextChange(bool identityOnly)
    {
        var session = _titleRecap;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!ReferenceEquals(session, _titleRecap) || _titleRecapClient == null) return;
            var sameViewer = _titleRecapClient.IsCurrentIdentityContext(_titleRecapOwner);
            if (identityOnly && sameViewer) return;
            var held = _catchUpSlot;
            RetireTitleRecap();
            ShowCatchUpLine(null, slot: false);
            if (sameViewer) SyncTitleRecap();
            // The line keeps its place while the text is read again.
            if (sameViewer && held && !_catchUpSlot) ShowCatchUpLine(null, slot: true);
            RebuildTitleRecapMenu();
        });
    }

    private async void CatchUpLine_Click(object sender, RoutedEventArgs e) => await ShowCatchMeUpAsync();

    private async Task ShowCatchMeUpAsync()
    {
        if (_titleRecap is not { } session || !TitleRecapAvailable(ViewModel.Item) || XamlRoot == null || _catchUpDialog != null) return;
        var dialog = new CatchMeUpDialog(session, _selectedVersion?.PresentationPartTotal > 1);
        (TitleRecapTarget Target, DetailActionOwner Owner, int? File)? pressed = null;
        dialog.PlayRequested += target =>
        {
            if (ViewModel.Item is { } item && OwnsTitleRecap(item, session))
                pressed = (target, CaptureActionOwner(), TitleRecapFile(item));
        };
        _catchUpDialog = dialog;
        try { await dialog.OpenAsync(XamlRoot); }
        catch (System.Runtime.InteropServices.COMException error)
        {
            // WinUI shows one dialog at a time; a press while another is up opens nothing.
            LocalLog.AppendLine("media_detail_errors.txt", $"action=CatchMeUpDialog | error={error.GetType().Name} | hresult=0x{error.HResult:X8} | {error.Message.ReplaceLineEndings(" ")}");
            return;
        }
        finally
        {
            _catchUpDialog = null;
            session.Close();
        }
        if (_reopenTitleRecap is { } replacement)
        {
            _reopenTitleRecap = null;
            await _titleRecapLoad;
            await Task.Yield(); // Let WinUI release the closing dialog's slot.
            if (ReferenceEquals(replacement, _titleRecap)) await ShowCatchMeUpAsync();
            return;
        }
        // A refresh during dismissal must not substitute a different episode. Empty sections alone don't invalidate Play.
        if (pressed is { } play && ViewModel.Item is { } current && OwnsTitleRecap(current, session) && OwnsAction(play.Owner)
            && TitleRecapFile(current) == play.File && session.Read?.Target is { } latest
            && latest.ContentId == play.Target.ContentId && latest.FileId == play.Target.FileId
            && (play.File == null || play.File.Value.ToString(CultureInfo.InvariantCulture) == play.Target.FileId)
            && (current.Type != "episode" || play.Target.ContentId == session.ContentId)) PlayTitleRecap(play.Target);
    }

    // What the page's own Play would start, with its version and track picks, and no resume-or-restart question.
    private void PlayTitleRecap(TitleRecapTarget target)
    {
        int? named = int.TryParse(target.FileId, NumberStyles.None, CultureInfo.InvariantCulture, out var file) ? file : null;
        if (ViewModel.Item?.Type != "series")
        {
            NavigateToPlayer(target.ContentId, fileId: named);
            return;
        }
        // A series page: the selectors say nothing about the episode, so it plays the file the recap is about.
        var playerService = App.Services.GetRequiredService<Services.PlayerService>();
        playerService.BeginViewerPlaybackIntent();
        SetNextEpisodeHintIfApplicable(playerService, target.ContentId);
        _ = playerService.PlayAsync(target.ContentId, fileId: named, libraryId: ViewModel.LibraryId, sourceVersionPinned: false);
    }
}
