using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using P = SiloPlayer.Core.Services.Admin.AdminDirectConnectionsPeerRules;
using T = SiloPlayer.Core.Services.Admin.AdminDirectConnectionsText;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>
/// The connected devices of the Direct connections section (official <c>useAdminDirectConnectionPeers</c>,
/// <c>useSearchedDirectConnectionPeers</c> and <c>useDirectConnectionPeerList</c> of <c>directConnections.ts</c>). Two lists: the live list, whose
/// loaded pages the 15 s poll reads again in order (each from the cursor the page before it just returned), and the pages of a search, which only the
/// search text, Load more and Try again read. Every read is bound to the page owner's lease and cancelable; a result is applied only for the read that
/// is still current, so a page of a search that was left, or of an owner that was retired, never shows.
/// </summary>
public sealed partial class AdminDirectConnectionsController
{
    /// <summary>A search's first page came from a replica that does not run the engine: it has no devices, which says nothing about the matches.</summary>
    private sealed class SearchWithoutEngineException() : Exception("The search was answered by a replica without the engine.");

    private sealed class PeerList
    {
        internal AdminPeerPages Pages = AdminPeerPages.Empty;
        /// <summary>A read of the loaded pages in flight (the first read, a poll, Try again).</summary>
        internal CancellationTokenSource? Read;
        /// <summary>A Load more in flight.</summary>
        internal CancellationTokenSource? More;
        internal AdminFailureKind? Failure, MoreFailure;
        internal string? FailureDetail, MoreDetail;
        internal DateTimeOffset ReadAt = DateTimeOffset.MinValue;

        internal void CancelReads()
        {
            try { Read?.Cancel(); } catch (ObjectDisposedException) { }
            try { More?.Cancel(); } catch (ObjectDisposedException) { }
            Read = null; More = null;
        }
    }

    private PeerList _live = new();
    private PeerList _found = new();
    private string _search = "";
    private bool _searchShown;
    private bool LivePeersPaged => _live.Pages.First is { Paged: true };

    /// <summary>Reads the live list's loaded pages again (the first read, and each poll). A search does not poll.</summary>
    private void StartPeersReadLocked(MonitorAuthorityLease owner)
    {
        if (_peersUnsupported) return;
        StartListReadLocked(_live, null, owner);
    }

    private void StartListReadLocked(PeerList list, string? search, MonitorAuthorityLease owner)
    {
        list.CancelReads();
        var read = CancellationTokenSource.CreateLinkedTokenSource(owner.Token);
        list.Read = read;
        var depth = Math.Max(1, list.Pages.Pages.Count);
        _ = Task.Run(async () =>
        {
            AdminPeerPages? result = null;
            Exception? failure = null;
            try { result = search == null ? await ReadLoadedAsync(owner, null, depth, read.Token).ConfigureAwait(false) : await ReadSearchAsync(owner, search, depth, read.Token).ConfigureAwait(false); }
            catch (Exception error) { failure = error; }
            lock (_gate)
            {
                read.Dispose();
                if (!ReferenceEquals(list.Read, read)) return;
                list.Read = null;
                if (_disposed || !_lifetime.IsCurrent(owner) || !ReferenceEquals(_owner, owner) || !_state.DiagnosticsVisible) return;
                list.ReadAt = _time.GetUtcNow();
                if (failure == null)
                {
                    list.Pages = P.Merge(list.Pages, result!);
                    list.Failure = null; list.FailureDetail = null; list.MoreFailure = null; list.MoreDetail = null;
                }
                else if (search == null && failure is ApiException { StatusCode: 404 or 405 })
                {
                    // The server has no peers list: stop reading it for this page owner.
                    _peersUnsupported = true;
                    list.Pages = AdminPeerPages.Empty; list.Failure = null; list.FailureDetail = null;
                }
                else
                {
                    list.Failure = failure is SearchWithoutEngineException ? AdminFailureKind.Transport : ClassifyRead(failure, owner);
                    list.FailureDetail = failure is SearchWithoutEngineException ? T.T("web.common.ui.loadError.generic") : (failure as ApiException)?.ProblemDetail;
                }
                // If a live poll switches to an old server, drop the search and show the whole unpaged list.
                if (search == null && !LivePeersPaged && (_searchShown || _search.Length > 0)) ClearPeerSearchLocked();
                Derive();
            }
            Raise();
        });
    }

    private Task<AdminPeerPages> ReadLoadedAsync(MonitorAuthorityLease owner, string? search, int depth, CancellationToken ct) =>
        P.ReadLoadedAsync(depth, async cursor =>
        {
            var page = await _direct.GetPeerPageAsync(owner, search, cursor, ct).ConfigureAwait(false);
            if (search != null && cursor == null && page.SaysNothing) throw new SearchWithoutEngineException();
            return page;
        });

    /// <summary>
    /// A search read. Only a first page from a replica without the engine is asked again (after one second, then two); a failed read is not retried,
    /// so each read the administrator asks for costs one read of every name on the server.
    /// </summary>
    private async Task<AdminPeerPages> ReadSearchAsync(MonitorAuthorityLease owner, string search, int depth, CancellationToken ct)
    {
        for (var failures = 0; ; failures++)
        {
            try { return await ReadLoadedAsync(owner, search, depth, ct).ConfigureAwait(false); }
            catch (SearchWithoutEngineException) when (failures < P.SearchWithoutEngineRetries)
            {
                await Task.Delay(P.SearchRetryDelay(failures), _time, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Loads the next page of the list shown and adds it. A poll in flight is superseded; a failed read leaves the rows and Load more.</summary>
    public void LoadMorePeers()
    {
        lock (_gate)
        {
            if (_owner is not { } owner || !_lifetime.IsCurrent(owner) || !_state.PeersVisible) return;
            var list = _search.Length > 0 ? _found : _live;
            if (!list.Pages.HasMore || list.More != null || list.Failure != null) return;
            var search = _search.Length > 0 ? _search : null;
            var cursor = list.Pages.NextCursor;
            list.CancelReads();
            list.MoreFailure = null; list.MoreDetail = null;
            var more = CancellationTokenSource.CreateLinkedTokenSource(owner.Token);
            list.More = more;
            _ = Task.Run(async () =>
            {
                AdminDirectConnectionPeerPage? page = null;
                Exception? failure = null;
                try { page = await _direct.GetPeerPageAsync(owner, search, cursor, more.Token).ConfigureAwait(false); }
                catch (Exception error) { failure = error; }
                lock (_gate)
                {
                    more.Dispose();
                    if (!ReferenceEquals(list.More, more)) return;
                    list.More = null;
                    if (_disposed || !_lifetime.IsCurrent(owner) || !ReferenceEquals(_owner, owner) || !_state.DiagnosticsVisible) return;
                    if (failure == null) list.Pages = P.Append(list.Pages, page!);
                    else { list.MoreFailure = ClassifyRead(failure, owner); list.MoreDetail = (failure as ApiException)?.ProblemDetail; }
                    Derive();
                }
                Raise();
            });
            Derive();
        }
        Raise();
    }

    /// <summary>
    /// Applies the search text (the page sends it 250 ms after the last keystroke): a new search reads its own first page, and an empty one returns to
    /// the live list. A search that was left is dropped, so typing it again reads a fresh first page.
    /// </summary>
    public void SetPeerSearch(string? text)
    {
        var search = P.NormalizeSearch(text);
        lock (_gate)
        {
            if (search == _search || !LivePeersPaged) return;
            if (_owner is not { } owner || !_lifetime.IsCurrent(owner) || !_state.PeersVisible) return;
            _found.CancelReads();
            _found = new();
            _search = search;
            if (search.Length > 0) StartListReadLocked(_found, search, owner);
            Derive();
        }
        Raise();
    }

    /// <summary>Try again of a failed list: reads the list shown again from its first page (a search never refetches on its own).</summary>
    public void RetryPeers()
    {
        lock (_gate)
        {
            if (_owner is not { } owner || !_lifetime.IsCurrent(owner) || !_state.PeersVisible) return;
            var list = _search.Length > 0 ? _found : _live;
            if (list.Read != null || list.More != null) return;
            if (_search.Length > 0) StartListReadLocked(_found, _search, owner);
            else StartPeersReadLocked(owner);
            Derive();
        }
        Raise();
    }

    private void ClearPeersLocked()
    {
        _live.CancelReads(); _live = new();
        ClearPeerSearchLocked();
    }

    private void ClearPeerSearchLocked()
    {
        _found.CancelReads(); _found = new();
        _search = ""; _searchShown = false;
    }

    /// <summary>The peers part of the published state. Caller holds the gate.</summary>
    private AdminDirectConnectionsState DerivePeersLocked(AdminDirectConnectionsState state, bool listVisible)
    {
        var countVisible = state.DiagnosticsVisible;
        var shown = _search.Length > 0 ? _found : _live;
        var liveTotal = _live.Pages.Total;
        var livePaged = LivePeersPaged;
        if (listVisible && livePaged && (liveTotal ?? 0) > P.PageSize) _searchShown = true;
        var failed = shown.Failure != null;
        return state with
        {
            PeersLoading = listVisible && shown.Pages.IsEmpty && !failed,
            Peers = listVisible && !failed && !shown.Pages.IsEmpty ? shown.Pages.Rows : null,
            PeersFailure = listVisible ? shown.Failure : null,
            PeersErrorDetail = listVisible ? shown.FailureDetail : null,
            PeersSearch = listVisible ? _search : "",
            PeersSearchVisible = listVisible && livePaged && P.SearchVisible(_searchShown, liveTotal, _search),
            PeersTotal = listVisible ? shown.Pages.Total : null,
            // A failed live read hides the count until a read succeeds; a failed Load more leaves it.
            PeersCount = countVisible && !_peersUnsupported && _live.Failure == null ? P.SummaryCount(_live.Pages) : null,
            PeersCountLoading = countVisible && !_peersUnsupported && _live.Pages.IsEmpty && _live.Failure == null,
            PeersHasMore = listVisible && !failed && shown.Pages.HasMore,
            PeersLoadingMore = listVisible && shown.More != null,
            PeersLoadMoreFailure = listVisible && !failed ? shown.MoreFailure : null,
            PeersLoadMoreDetail = listVisible && !failed ? shown.MoreDetail : null,
            PeersRetrying = listVisible && shown.Read != null,
        };
    }
}
