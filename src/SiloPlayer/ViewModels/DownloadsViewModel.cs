using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Downloads;
using SiloPlayer.Core.Services;

namespace SiloPlayer.ViewModels;

/// <summary>
/// The device's download registry entries with their titles. A read updates the rows it already has in
/// place (<see cref="EntryChanged"/>), so nothing on screen is rebuilt. UI thread only.
/// </summary>
public partial class DownloadsViewModel : ObservableObject
{
    private const int CardBatch = 100;
    private readonly DownloadsApi _downloadsApi;
    private bool _loadInProgress;
    private Task _load = Task.CompletedTask;
    private CancellationToken _token;
    private bool _again;
    private bool _againPage;
    private bool _loaded;
    private SettingsIdentityContext? _owner;
    private DownloadCapability? _capability;
    private bool? _itemsBatch;
    private readonly Dictionary<string, DownloadCard> _cards = new(StringComparer.Ordinal);
    // Only a card or an explicit missing answer settles a title.
    private readonly HashSet<string> _asked = new(StringComparer.Ordinal);
    // Rows removed while a read that still lists them may be in flight.
    private readonly HashSet<string> _removed = new(StringComparer.Ordinal);
    private readonly HashSet<DownloadsApi.StatusReport> _sending = new(ReferenceEqualityComparer.Instance);
    // A revision identifies the file, not its status. Order reads by dispatch and writes by acknowledgement.
    private long _sequence;
    private readonly Dictionary<string, long> _changed = new(StringComparer.Ordinal);

    public DownloadsViewModel(DownloadsApi downloadsApi)
    {
        _downloadsApi = downloadsApi;
    }

    public ObservableCollection<Download> Downloads { get; } = [];

    /// <summary>A row already in <see cref="Downloads"/> reads differently now.</summary>
    public event Action<Download>? EntryChanged;

    public bool HasLoaded => _loaded;
    public bool NeedsTitleRetry { get; private set; }
    public bool HasPreparing => Downloads.Any(entry => entry.Status == "preparing");

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private bool _isEmpty;

    [ObservableProperty]
    private string? _errorMessage;

    /// <summary>The entry's own card (an episode's, or a movie's), its series' card, and whether both were answered.</summary>
    public (DownloadCard? Card, DownloadCard? Series, bool Read) TitlesFor(Download entry)
    {
        var episode = !string.IsNullOrWhiteSpace(entry.EpisodeId);
        var content = entry.ContentId == null ? null : _cards.GetValueOrDefault(entry.ContentId);
        var card = episode ? _cards.GetValueOrDefault(entry.EpisodeId!) : content;
        var series = episode ? content : null;
        return (card, series, IdsOf(entry).All(_asked.Contains));
    }

    /// <summary>
    /// Reads the registry. <paramref name="page"/> is a visit to the page: capabilities and titles are read
    /// again, and a failure is reported. A read asked for while one runs follows it.
    /// </summary>
    public Task RefreshAsync(bool page, CancellationToken cancellationToken)
    {
        _token = cancellationToken;
        _againPage |= page;
        if (_loadInProgress)
        {
            _again = true;
            return _load;
        }
        _loadInProgress = true;
        return _load = RunAsync();
    }

    private async Task RunAsync()
    {
        try
        {
            do
            {
                var page = _againPage;
                _again = _againPage = false;
                await LoadOnceAsync(page, _token);
            } while (_again);
        }
        finally
        {
            _loadInProgress = false;
        }
    }

    private async Task LoadOnceAsync(bool page, CancellationToken ct)
    {
        var owner = _downloadsApi.CaptureOwner();
        if (_owner is { } previous && previous != owner) Reset();
        _owner = owner;
        var retryingTitles = !page && NeedsTitleRetry;
        NeedsTitleRetry = false;
        // Keep populated rows visible during a background refresh. Replacing
        // the entire page with a spinner on every visit creates a visible
        // reload even when the cached data is already usable.
        IsLoading = Downloads.Count == 0 && !_loaded;
        if (page) SetLocalizedMessage(nameof(ErrorMessage), () => null, value => ErrorMessage = value);
        _removed.Clear();

        try
        {
            foreach (var report in _downloadsApi.PendingCompletions(owner))
            {
                ct.ThrowIfCancellationRequested();
                if (!_sending.Contains(report)) await SendReportAsync(owner, report, ct);
            }
            ct.ThrowIfCancellationRequested();
            if (!_downloadsApi.IsCurrentOwner(owner)) return;
            var capability = page || _capability == null ? ReadCapabilityAsync(ct) : Task.CompletedTask;
            var batch = page || _itemsBatch == null ? ReadBatchSupportAsync(ct) : Task.CompletedTask;
            var read = ++_sequence;
            var response = await _downloadsApi.GetDownloadsAsync(ct);
            await capability;
            await batch;
            ct.ThrowIfCancellationRequested();
            if (!_downloadsApi.IsCurrentOwner(owner)) return;

            var wanted = response.Downloads.SelectMany(IdsOf).Distinct(StringComparer.Ordinal)
                .Where(id => page || !_asked.Contains(id)).ToList();
            // One request fetches a page of titles, so rows first appear with them. Without it each title
            // is its own read: show the rows and fill their fixed lines as the titles arrive.
            var cards = _itemsBatch == true ? await ReadCardBatchesAsync(wanted, owner, ct) : null;
            ct.ThrowIfCancellationRequested();
            if (!_downloadsApi.IsCurrentOwner(owner)) return;
            _asked.ExceptWith(wanted);
            if (cards != null) AcceptCards(cards);
            Apply(response.Downloads, wanted.ToHashSet(StringComparer.Ordinal), read);
            _loaded = true;
            IsLoading = false;
            IsEmpty = Downloads.Count == 0;
            if (_itemsBatch != true) await ReadCardsOneByOneAsync(wanted, owner, ct);
            // Give an otherwise idle page one timer retry. Normal events and polls still retry unanswered ids.
            NeedsTitleRetry = !retryingTitles && _downloadsApi.IsCurrentOwner(owner) && wanted.Any(id => !_asked.Contains(id));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || !_downloadsApi.IsCurrentOwner(owner))
        {
            // The page or its owner was left.
        }
        catch (Exception ex)
        {
            // A background poll that fails says nothing: the next one, or the next visit, reads again.
            if (page || Downloads.Count == 0)
                SetLocalizedMessage(nameof(ErrorMessage), () => $"Failed to load downloads: {(ex is SiloPlayer.Core.Api.ApiException problem ? SiloPlayer.Core.Localization.ApiProblemText.Display(problem) : ex.Message)}", value => ErrorMessage = value);
        }
        finally
        {
            IsLoading = false;
        }
    }

    private static IEnumerable<string> IdsOf(Download entry)
    {
        if (!string.IsNullOrWhiteSpace(entry.ContentId)) yield return entry.ContentId;
        if (!string.IsNullOrWhiteSpace(entry.EpisodeId)) yield return entry.EpisodeId;
    }

    private void Reset()
    {
        Downloads.Clear();
        _cards.Clear();
        _asked.Clear();
        _changed.Clear();
        _capability = null;
        _itemsBatch = null;
        _loaded = false;
    }

    // A server without the route, or a read that failed, offers nothing new.
    private async Task ReadCapabilityAsync(CancellationToken ct)
    {
        try { _capability = await _downloadsApi.GetCapabilityAsync(ct); }
        catch (Exception) when (!ct.IsCancellationRequested) { _capability = null; }
    }

    private async Task ReadBatchSupportAsync(CancellationToken ct)
    {
        try { _itemsBatch = await _downloadsApi.SupportsItemsBatchAsync(ct); }
        catch (Exception) when (!ct.IsCancellationRequested) { _itemsBatch = null; }
    }

    private void AcceptCards(Dictionary<string, DownloadCard?> answers)
    {
        foreach (var (id, card) in answers)
        {
            if (card == null) _cards.Remove(id);
            else _cards[id] = card;
            _asked.Add(id);
        }
    }

    private async Task<Dictionary<string, DownloadCard?>> ReadCardBatchesAsync(List<string> ids, SettingsIdentityContext owner, CancellationToken ct)
    {
        var answers = new Dictionary<string, DownloadCard?>(StringComparer.Ordinal);
        foreach (var chunk in ids.Chunk(CardBatch))
        {
            ct.ThrowIfCancellationRequested();
            if (!_downloadsApi.IsCurrentOwner(owner)) break;
            try
            {
                var read = await _downloadsApi.GetCardsAsync(owner, chunk, ct);
                foreach (var card in read.Items) answers[card.ContentId] = card;
                foreach (var id in read.MissingIds) answers[id] = null;
            }
            catch (Exception) when (!ct.IsCancellationRequested) { /* Retry unanswered ids on the next read. */ }
        }
        return answers;
    }

    private async Task ReadCardsOneByOneAsync(List<string> ids, SettingsIdentityContext owner, CancellationToken ct)
    {
        foreach (var chunk in ids.Chunk(6))
        {
            ct.ThrowIfCancellationRequested();
            if (!_downloadsApi.IsCurrentOwner(owner)) return;
            var answers = new Dictionary<string, DownloadCard?>(StringComparer.Ordinal);
            await Task.WhenAll(chunk.Select(async id =>
            {
                try { answers[id] = await _downloadsApi.GetCardAsync(owner, id, ct); }
                catch (ApiException ex) when (ex.StatusCode == 404) { answers[id] = null; }
                catch (Exception) when (!ct.IsCancellationRequested) { /* Retry on the next read. */ }
            }));
            ct.ThrowIfCancellationRequested();
            if (!_downloadsApi.IsCurrentOwner(owner)) return;
            AcceptCards(answers);
            var read = chunk.ToHashSet(StringComparer.Ordinal);
            foreach (var entry in Downloads.Where(entry => IdsOf(entry).Any(read.Contains)).ToList())
                EntryChanged?.Invoke(entry);
        }
    }

    // Rows are matched by id and keep their object, so the list moves nothing that did not move.
    private void Apply(List<Download> entries, HashSet<string> reread, long read)
    {
        var incoming = entries.Where(entry => !_removed.Contains(entry.Id)).DistinctBy(entry => entry.Id).ToList();
        var ids = incoming.Select(entry => entry.Id).ToHashSet(StringComparer.Ordinal);
        for (var index = Downloads.Count - 1; index >= 0; index--)
        {
            var id = Downloads[index].Id;
            if (ids.Contains(id)) continue;
            if (_changed.GetValueOrDefault(id) > read) { _again = true; continue; }
            _changed.Remove(id);
            Downloads.RemoveAt(index);
        }
        for (var index = 0; index < incoming.Count; index++)
        {
            var found = -1;
            for (var at = index; at < Downloads.Count && found < 0; at++)
                if (Downloads[at].Id == incoming[index].Id) found = at;
            if (found < 0)
            {
                _changed[incoming[index].Id] = read;
                Downloads.Insert(index, incoming[index]);
                continue;
            }
            var row = Downloads[found];
            if (found != index)
            {
                // A list view does not follow a Move; the same object is taken out and put back.
                Downloads.RemoveAt(found);
                Downloads.Insert(index, row);
            }
            var next = incoming[index];
            var overlap = next.Revision == row.Revision && _changed.GetValueOrDefault(row.Id) > read;
            // Either answer could be newer on the server. Reconcile even when the write replied first.
            if (overlap && (next.Status != row.Status || next.Preparation != row.Preparation || next.BytesSent != row.BytesSent))
                _again = true;
            var changed = next.Revision >= row.Revision && !overlap && row.UpdateFrom(next);
            if (changed) _changed[row.Id] = read;
            if (changed || IdsOf(row).Any(reread.Contains)) EntryChanged?.Invoke(row);
        }
    }

    private Task ReconcileAsync()
    {
        if (!_loadInProgress) return RefreshAsync(page: false, _token);
        // A retry can be part of the current load; never await that load from itself.
        _again = true;
        return Task.CompletedTask;
    }

    private async Task TakeAsync(Download updated, long sent)
    {
        var row = Downloads.FirstOrDefault(entry => entry.Id == updated.Id);
        if (row == null || updated.Revision < row.Revision) return;
        if (updated.Revision == row.Revision && _changed.GetValueOrDefault(row.Id) > sent)
        {
            if (row.Status != updated.Status) await ReconcileAsync();
            return;
        }
        _changed[row.Id] = ++_sequence;
        if (row.UpdateFrom(updated)) EntryChanged?.Invoke(row);
    }

    /// <summary>
    /// Tells the server this device started or finished saving the bytes of <paramref name="revision"/>.
    /// Sent only to a server with ordered status, for this device's own entry, by the viewer who saved.
    /// </summary>
    public Task ReportStatusAsync(Download entry, string status, int revision, ApiIdentityContext viewer, Task? after = null)
    {
        if (_capability?.OrderedStatus != true || string.IsNullOrEmpty(entry.DeviceId) || revision < 1
            || _owner is not { } owner || owner.Identity != viewer || !_downloadsApi.IsCurrentOwner(owner))
            return Task.CompletedTask;
        var report = new DownloadsApi.StatusReport(entry.Id, status, DateTimeOffset.UtcNow, revision);
        // Queue at commit, not after a potentially slow downloading acknowledgement.
        if (status == "completed" && !_downloadsApi.QueueCompletion(owner, report)) return Task.CompletedTask;
        return SendReportAsync(owner, report, CancellationToken.None, after);
    }

    private async Task SendReportAsync(SettingsIdentityContext owner, DownloadsApi.StatusReport report, CancellationToken ct, Task? after = null)
    {
        _sending.Add(report);
        try
        {
            if (after != null) await after;
            var sent = ++_sequence;
            var updated = await _downloadsApi.ReportStatusAsync(owner, report, ct);
            if (_downloadsApi.IsCurrentOwner(owner)) await TakeAsync(updated, sent);
        }
        catch (ApiException ex) when (ex.StatusCode == 409)
        {
            if (_downloadsApi.IsCurrentOwner(owner)) await ReconcileAsync();
        }
        catch (Exception) { /* Retryable completions stay in the shared API until the next read. */ }
        finally { _sending.Remove(report); }
    }

    public ApiRequestContext SaveAuthority => _downloadsApi.CaptureSaveAuthority();
    public bool IsCurrentOwner => _owner is { } owner && _downloadsApi.IsCurrentOwner(owner);

    public Task ReportStartedAsync(Download entry, int revision, ApiIdentityContext viewer, HttpResponseMessage response)
    {
        DownloadFileTransfer.EnsureSuccessfulResponse(response);
        return entry.Status == "completed" ? Task.CompletedTask : ReportStatusAsync(entry, "downloading", revision, viewer);
    }

    public bool CanPrepareAgain => _capability?.PrepareAgain == true;

    /// <summary>Asks the server to prepare a cleaned-up file again; answers the entry as it now stands.</summary>
    public async Task<Download> PrepareAgainAsync(string id, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_owner is not { } owner) throw new OperationCanceledException();
        var context = _downloadsApi.RequestFor(owner);
        var sent = ++_sequence;
        var updated = await _downloadsApi.PrepareAgainAsync(context, id, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (_downloadsApi.RequestFor(owner) != context) throw new OperationCanceledException();
        await TakeAsync(updated, sent);
        return Downloads.FirstOrDefault(entry => entry.Id == id) ?? updated;
    }

    public async Task<(bool Error, string Message)> ResolveConflictAsync(string id, CancellationToken ct)
    {
        const string unavailable = "This download can no longer be saved. It was revoked or is no longer available.";
        if (!CanPrepareAgain)
        {
            await ReconcileAsync();
            return (true, "This file is no longer ready. Refresh Downloads or request it again.");
        }
        try
        {
            var entry = await PrepareAgainAsync(id, ct);
            if (entry.Status == "preparing")
            {
                await ReconcileAsync();
                return (false, "The server removed its prepared copy and is preparing the file again. Save it when it is ready.");
            }
            if (DownloadPresentation.CanSave(entry.Status)) return (false, "The file is ready. Try saving it again.");
            if (entry.Status == "revoked") return (true, unavailable);
            if (entry.Status == "failed") return (true, "Preparation failed. Remove it and download it again.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return (false, ""); }
        catch (ApiException ex) when (ex.StatusCode == 429) { return (true, DownloadFileTransfer.LimitMessage); }
        catch (ApiException ex) when (ex.StatusCode == 501)
        {
            return (true, "The server can no longer prepare this quality. Remove the download and request it again.");
        }
        catch (ApiException ex) when (ex.StatusCode is 403 or 404)
        {
            await ReconcileAsync();
            return (true, unavailable);
        }
        catch (Exception) { /* The server may have accepted the request before the connection failed. */ }
        if (!ct.IsCancellationRequested && IsCurrentOwner) await ReconcileAsync();
        return (true, "Could not confirm file preparation. Check Downloads and try again.");
    }

    [RelayCommand]
    public async Task DeleteDownloadAsync(string id, CancellationToken cancellationToken)
    {
        var owner = _owner ?? _downloadsApi.CaptureOwner();
        if (!_downloadsApi.IsCurrentOwner(owner)) return;
        SetLocalizedMessage(nameof(ErrorMessage), () => null, value => ErrorMessage = value);
        try
        {
            await _downloadsApi.DeleteDownloadAsync(id, cancellationToken);
            Remove(id, owner);
        }
        catch (ApiException ex) when (ex.StatusCode == 404)
        {
            // Hidden titles and missing records both return 404. Retire only
            // this viewer's stale row; this does not confirm server deletion.
            Remove(id, owner);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Explicit cancellation leaves the registry row intact. A network
            // timeout without user cancellation still reports a failure.
        }
        catch (Exception ex)
        {
            SetLocalizedMessage(nameof(ErrorMessage), () => ex is ApiException { StatusCode: 403 }
                ? "You do not have permission to delete this download. It is still listed. Check your profile permissions and try again."
                : "Could not delete the download from the server. It is still listed; check your connection and try again.", value => ErrorMessage = value);
        }
    }

    private void Remove(string id, SettingsIdentityContext owner)
    {
        if (!_downloadsApi.IsCurrentOwner(owner)) return;
        _removed.Add(id);
        _changed.Remove(id);
        _downloadsApi.ForgetCompletion(owner, id);
        var item = Downloads.FirstOrDefault(d => d.Id == id);
        if (item != null)
            Downloads.Remove(item);

        IsEmpty = Downloads.Count == 0;
    }
}
