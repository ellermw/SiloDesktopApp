using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Downloads;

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
    private ApiIdentityContext? _viewer;
    private DownloadCapability? _capability;
    private bool? _itemsBatch;
    private readonly Dictionary<string, DownloadCard> _cards = new(StringComparer.Ordinal);
    // Ids whose title was asked for, answered or not.
    private readonly HashSet<string> _asked = new(StringComparer.Ordinal);
    // Rows removed while a read that still lists them may be in flight.
    private readonly HashSet<string> _removed = new(StringComparer.Ordinal);
    // Completions the server has not heard: the file is here whether or not the report arrived.
    private readonly Dictionary<string, (DateTimeOffset At, int Revision)> _unsent = new(StringComparer.Ordinal);

    public DownloadsViewModel(DownloadsApi downloadsApi)
    {
        _downloadsApi = downloadsApi;
    }

    public ObservableCollection<Download> Downloads { get; } = [];

    /// <summary>A row already in <see cref="Downloads"/> reads differently now.</summary>
    public event Action<Download>? EntryChanged;

    public bool HasLoaded => _loaded;
    public bool HasPreparing => Downloads.Any(entry => entry.Status == "preparing");

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private bool _isEmpty;

    [ObservableProperty]
    private string? _errorMessage;

    /// <summary>The entry's own card (an episode's, or a movie's), its series' card, and whether both were asked for.</summary>
    public (DownloadCard? Card, DownloadCard? Series, bool Read) TitlesFor(Download entry)
    {
        var episode = !string.IsNullOrWhiteSpace(entry.EpisodeId);
        _cards.TryGetValue(episode ? entry.EpisodeId! : entry.ContentId, out var card);
        DownloadCard? series = null;
        if (episode) _cards.TryGetValue(entry.ContentId, out series);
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
        var viewer = _downloadsApi.CaptureViewer();
        if (_viewer is { } previous && previous != viewer) Reset();
        _viewer = viewer;
        // Keep populated rows visible during a background refresh. Replacing
        // the entire page with a spinner on every visit creates a visible
        // reload even when the cached data is already usable.
        IsLoading = Downloads.Count == 0 && !_loaded;
        if (page) SetLocalizedMessage(nameof(ErrorMessage), () => null, value => ErrorMessage = value);
        _removed.Clear();

        try
        {
            await SendUnsentReportsAsync(viewer, ct);
            var capability = page || _capability == null ? ReadCapabilityAsync(ct) : Task.CompletedTask;
            var batch = page || _itemsBatch == null ? ReadBatchSupportAsync(ct) : Task.CompletedTask;
            var response = await _downloadsApi.GetDownloadsAsync(ct);
            await capability;
            await batch;
            ct.ThrowIfCancellationRequested();
            if (!_downloadsApi.IsCurrentViewer(viewer)) return;

            var wanted = response.Downloads.SelectMany(IdsOf).Distinct(StringComparer.Ordinal)
                .Where(id => page || !_asked.Contains(id)).ToList();
            // One request fetches a page of titles, so rows first appear with them. Without it each title
            // is its own read: show the rows and fill their fixed lines as the titles arrive.
            if (_itemsBatch == true) await ReadCardBatchesAsync(wanted, viewer, ct);
            Apply(response.Downloads, wanted.ToHashSet(StringComparer.Ordinal));
            _loaded = true;
            IsLoading = false;
            IsEmpty = Downloads.Count == 0;
            if (_itemsBatch != true) await ReadCardsOneByOneAsync(wanted, viewer, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The page was left.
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
        _unsent.Clear();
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

    private async Task ReadCardBatchesAsync(List<string> ids, ApiIdentityContext viewer, CancellationToken ct)
    {
        foreach (var chunk in ids.Chunk(CardBatch))
        {
            try
            {
                var read = await _downloadsApi.GetCardsAsync(chunk, ct);
                if (!_downloadsApi.IsCurrentViewer(viewer)) return;
                foreach (var card in read.Items) _cards[card.ContentId] = card;
                foreach (var id in read.MissingIds) _cards.Remove(id);
            }
            catch (Exception) when (!ct.IsCancellationRequested) { /* The rows stand without these titles. */ }
            _asked.UnionWith(chunk);
        }
    }

    private async Task ReadCardsOneByOneAsync(List<string> ids, ApiIdentityContext viewer, CancellationToken ct)
    {
        foreach (var chunk in ids.Chunk(6))
        {
            await Task.WhenAll(chunk.Select(async id =>
            {
                try
                {
                    var card = await _downloadsApi.GetCardAsync(id, ct);
                    if (_downloadsApi.IsCurrentViewer(viewer)) _cards[id] = card;
                }
                catch (ApiException ex) when (ex.StatusCode == 404) { _cards.Remove(id); }
                catch (Exception) when (!ct.IsCancellationRequested) { /* The row stands without this title. */ }
            }));
            ct.ThrowIfCancellationRequested();
            if (!_downloadsApi.IsCurrentViewer(viewer)) return;
            _asked.UnionWith(chunk);
            var read = chunk.ToHashSet(StringComparer.Ordinal);
            foreach (var entry in Downloads.Where(entry => IdsOf(entry).Any(read.Contains)).ToList())
                EntryChanged?.Invoke(entry);
        }
    }

    // Rows are matched by id and keep their object, so the list moves nothing that did not move.
    private void Apply(List<Download> entries, HashSet<string> reread)
    {
        var incoming = entries.Where(entry => !_removed.Contains(entry.Id)).DistinctBy(entry => entry.Id).ToList();
        var ids = incoming.Select(entry => entry.Id).ToHashSet(StringComparer.Ordinal);
        for (var index = Downloads.Count - 1; index >= 0; index--)
            if (!ids.Contains(Downloads[index].Id)) Downloads.RemoveAt(index);
        for (var index = 0; index < incoming.Count; index++)
        {
            var found = -1;
            for (var at = index; at < Downloads.Count && found < 0; at++)
                if (Downloads[at].Id == incoming[index].Id) found = at;
            if (found < 0)
            {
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
            if (row.UpdateFrom(incoming[index]) | IdsOf(row).Any(reread.Contains)) EntryChanged?.Invoke(row);
        }
    }

    private void Take(Download updated)
    {
        var row = Downloads.FirstOrDefault(entry => entry.Id == updated.Id);
        if (row != null && row.UpdateFrom(updated)) EntryChanged?.Invoke(row);
    }

    /// <summary>
    /// Tells the server this device started or finished saving the bytes of <paramref name="revision"/>.
    /// Sent only to a server with ordered status, for this device's own entry, by the viewer who saved.
    /// </summary>
    public Task ReportStatusAsync(Download entry, string status, int revision, ApiIdentityContext viewer)
        => _capability?.OrderedStatus != true || string.IsNullOrEmpty(entry.DeviceId) || revision < 1
            || !_downloadsApi.IsCurrentViewer(viewer)
            ? Task.CompletedTask
            : SendReportAsync(entry.Id, status, DateTimeOffset.UtcNow, revision, viewer, CancellationToken.None);

    private async Task SendReportAsync(string id, string status, DateTimeOffset at, int revision, ApiIdentityContext viewer, CancellationToken ct)
    {
        try
        {
            var updated = await _downloadsApi.ReportStatusAsync(id, status, at, revision, ct);
            if (status == "completed") _unsent.Remove(id);
            if (_downloadsApi.IsCurrentViewer(viewer)) Take(updated);
        }
        catch (ApiException ex) when (ex.StatusCode == 409)
        {
            // The entry was replaced: these bytes are no longer the ones it names.
            _unsent.Remove(id);
            if (!_loadInProgress) await RefreshAsync(page: false, _token);
        }
        catch (ApiException ex) when (ex.StatusCode is >= 400 and < 500 and not (401 or 408 or 429))
        {
            _unsent.Remove(id);
        }
        catch (Exception)
        {
            // Sent again with the same time and revision before the next read.
            if (status == "completed" && _downloadsApi.IsCurrentViewer(viewer)) _unsent[id] = (at, revision);
        }
    }

    private async Task SendUnsentReportsAsync(ApiIdentityContext viewer, CancellationToken ct)
    {
        foreach (var (id, report) in _unsent.ToList())
            await SendReportAsync(id, "completed", report.At, report.Revision, viewer, ct);
    }

    public bool CanPrepareAgain => _capability?.PrepareAgain == true;

    /// <summary>Asks the server to prepare a cleaned-up file again; answers the entry as it now stands.</summary>
    public async Task<Download> PrepareAgainAsync(string id, CancellationToken cancellationToken)
    {
        var updated = await _downloadsApi.PrepareAgainAsync(id, cancellationToken);
        Take(updated);
        return updated;
    }

    [RelayCommand]
    private async Task DeleteDownloadAsync(string id, CancellationToken cancellationToken)
    {
        SetLocalizedMessage(nameof(ErrorMessage), () => null, value => ErrorMessage = value);
        try
        {
            await _downloadsApi.DeleteDownloadAsync(id, cancellationToken);
            Remove(id);
        }
        catch (ApiException ex) when (ex.StatusCode == 404)
        {
            // Hidden titles and missing records both return 404. Retire only
            // this viewer's stale row; this does not confirm server deletion.
            Remove(id);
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

    private void Remove(string id)
    {
        _removed.Add(id);
        _unsent.Remove(id);
        var item = Downloads.FirstOrDefault(d => d.Id == id);
        if (item != null)
            Downloads.Remove(item);

        IsEmpty = Downloads.Count == 0;
    }
}
