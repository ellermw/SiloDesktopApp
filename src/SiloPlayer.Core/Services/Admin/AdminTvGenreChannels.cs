using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>What the dialog shows where its table goes.</summary>
public enum AdminTvGenreView { Counting, Table, NoGenres, Failed }

/// <summary>
/// The state of one "One channel per genre" dialog (official <c>BulkGenreDialog.tsx</c>). The genres, the virtual channels and a dry run of all
/// genres are read once; the numbers are asked for whenever the choice rests; creation runs in batches and keeps what was made when a later one
/// fails. It lives on the UI thread and ends with the dialog. The lease is the page's and is not disposed here.
/// </summary>
public sealed class AdminTvGenreChannels : IDisposable
{
    private static readonly TimeSpan NumbersRest = TimeSpan.FromMilliseconds(200);

    private readonly AdminTvGenreApi _api;
    private readonly MonitorAuthorityLease _lease;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly Func<long> _seed;
    private readonly CancellationTokenSource _ended = new();
    /// <summary>Only explicit choices override the defaults, also after a channel list read again finds a new duplicate.</summary>
    private readonly Dictionary<string, bool> _picked = new(StringComparer.Ordinal);
    private readonly HashSet<string> _unconfirmed = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _numbers = new(StringComparer.Ordinal);
    private readonly List<string> _warnings = [];

    private IReadOnlyList<string>? _genres;
    private IReadOnlyList<AdminTvGenreChannel>? _channels;
    private IReadOnlyList<AdminTvGenreBulkItem>? _counts;
    private Exception? _genresError, _channelsError, _countsError;
    private bool _genresLoading, _channelsLoading, _countsLoading;
    private bool _shown, _made, _uncertain;
    private string? _asked;
    private CancellationTokenSource? _asking;
    private IReadOnlyList<AdminTvGenreRow> _rows = [];

    public AdminTvGenreChannels(AdminTvGenreApi api, MonitorAuthorityLease lease, Func<TimeSpan, CancellationToken, Task>? delay = null, Func<long>? seed = null)
    {
        (_api, _lease) = (api, lease);
        _delay = delay ?? Task.Delay;
        _seed = seed ?? AdminTvGenreRules.RandomSeed;
    }

    public event Action? Changed;

    public string Ordering { get; private set; } = AdminTvGenreRules.DefaultOrdering;
    /// <summary>The first number as typed; null while it is the server's.</summary>
    public string? TypedStart { get; private set; }
    public bool IsCurrent => _lease.IsCurrent && !_ended.IsCancellationRequested;
    public bool Creating { get; private set; }
    public bool Numbering => _asking != null;
    public string? SelectionError { get; private set; }
    public bool Unconfirmed(string genre) => _unconfirmed.Contains(genre);
    /// <summary>How many channels the creation that finished the dialog made.</summary>
    public int CreatedCount { get; private set; }
    /// <summary>Why the last creation stopped.</summary>
    public string? Error { get; private set; }
    public IReadOnlyList<AdminTvGenreRow> Rows => _rows;
    /// <summary>The latest request for numbers; done when there is none.</summary>
    public Task NumbersSettled { get; private set; } = Task.CompletedTask;

    /// <summary>A count of every genre is refused when the batch would pass the server's channel limit. Genres can still be picked, without counts.</summary>
    public bool NoRoom => _countsError is ApiException { StatusCode: 409 };
    private bool Failed => _genresError != null || _channelsError != null || (_countsError != null && !NoRoom);
    private bool Loading => _genresLoading || _channelsLoading || _countsLoading;
    private bool Read => !Failed && !Loading && _channels != null && (_counts != null || NoRoom);

    /// <summary>The table is shown with what the server last said: genres can be picked and created.</summary>
    public bool Ready => _shown && Read && !Creating;

    public AdminTvGenreView View => Failed ? AdminTvGenreView.Failed
        : !Loading && _genres is { Count: 0 } && _channels != null ? AdminTvGenreView.NoGenres
        : _shown ? AdminTvGenreView.Table
        : AdminTvGenreView.Counting;

    public string FailureText => AdminTvGenreRules.ErrorText(_genresError ?? _channelsError ?? _countsError ?? new InvalidOperationException(),
        AdminTvGenreText.T("builder.bulk.failed"));

    public bool IsTicked(AdminTvGenreRow row) => _picked.TryGetValue(row.Genre, out var on) ? on : _counts != null && AdminTvGenreRules.TickedByDefault(row);

    public IReadOnlyList<AdminTvGenreRow> Chosen => [.. _rows.Where(IsTicked)];

    /// <summary>The number a ticked genre's channel would get, once the server has said.</summary>
    public string? NumberOf(AdminTvGenreRow row) => IsTicked(row) ? _numbers.GetValueOrDefault(row.Genre) : null;

    /// <summary>The number the server offers for the first ticked genre.</summary>
    public string? Offered => _rows.FirstOrDefault(IsTicked) is { } first ? _numbers.GetValueOrDefault(first.Genre) : null;

    public bool BadStart => !string.IsNullOrWhiteSpace(TypedStart) && AdminTvGenreRules.NumberStartOf(TypedStart) == null;
    private long? StartNumber => AdminTvGenreRules.NumberStartOf(TypedStart);
    public bool CanCreate => Ready && IsCurrent && !Numbering && !BadStart && SelectionError == null && _rows.Any(IsTicked);

    /// <summary>
    /// What the page is to be told once the dialog closes: what the new schedules found, or null when certainly nothing was made. An outcome
    /// that is not known is told as made, so that the page reads its list again.
    /// </summary>
    public IReadOnlyList<string>? Outcome => _made || _uncertain ? [.. _warnings.Distinct(StringComparer.Ordinal)] : null;

    public Task LoadAsync() => Task.WhenAll(ReadGenresAsync(), ReadChannelsAsync());

    /// <summary>Repeats only what failed.</summary>
    public Task RetryAsync()
    {
        var again = new List<Task>(2);
        var counts = _genresError == null && _countsError != null && !NoRoom;
        if (_genresError != null) again.Add(ReadGenresAsync());
        if (_channelsError != null) again.Add(ReadChannelsAsync());
        if (counts) again.Add(ReadCountsAsync());
        return Task.WhenAll(again);
    }

    public void SetOrdering(string ordering)
    {
        if (Creating) return;
        Ordering = ordering;
        Update();
    }

    public void SetStart(string text)
    {
        if (Creating) return;
        TypedStart = text;
        Update();
    }

    /// <summary>The number box is left: emptied, it is the server's number again.</summary>
    public void LeaveStart()
    {
        if (Creating || TypedStart is not { } typed || typed.Trim().Length > 0) return;
        TypedStart = null;
        Update();
    }

    public void Toggle(string genre, bool on)
    {
        if (!Ready) return;
        _picked[genre] = on;
        Update();
    }

    public void ToggleAll(bool on)
    {
        if (!Ready) return;
        _picked.Clear();
        foreach (var row in _rows) _picked[row.Genre] = on && !Unconfirmed(row.Genre);
        Update();
    }

    /// <summary>True when every ticked genre has a channel now and the dialog is done.</summary>
    public async Task<bool> CreateAsync()
    {
        if (!CanCreate) return false;
        var names = Chosen.Select(row => row.Genre).ToArray();
        var drafts = names.Select(name => AdminTvGenreRules.Draft(name, Ordering, _seed())).ToArray();
        var start = StartNumber;
        (Creating, Error) = (true, null);
        CancelNumbers();
        Update();
        try
        {
            CreatedCount = (await AdminTvGenreRules.InBatchesAsync((batch, from) => _api.BulkCreateAsync(_lease, batch, false, from, _ended.Token),
                drafts, start, Sent)).Count;
            // It stays creating while the dialog closes, so that nothing is made twice.
            return true;
        }
        catch (Exception error) when (IsCurrent)
        {
            Error = error switch
            {
                ApiException { StatusCode: 409 } => AdminTvGenreText.T("channels.limitReached"),
                AdminTvGenreRules.NumberContinuationException => AdminTvGenreText.CannotContinue,
                _ => AdminTvGenreRules.ErrorText(error, AdminTvGenreRules.WasRefused(error)
                    ? AdminTvGenreText.T("common.actionFailed") : AdminTvGenreText.Unconfirmed),
            };
            Creating = false;
            // The list says which of them have a channel now, and the numbers are the server's to give again.
            _asked = null;
            await ReadChannelsAsync();
            return false;
        }
        catch (Exception) when (!IsCurrent)
        {
            _uncertain = true;
            return false;
        }

        // A read can race a late commit. Only an individual tick may resubmit an unconfirmed genre.
        void Sent(int from, int count, IReadOnlyList<AdminTvGenreBulkItem>? made)
        {
            if (made != null)
            {
                _made = true;
                _warnings.AddRange(made.SelectMany(item => item.Warnings ?? []));
            }
            else _uncertain = true;
            foreach (var name in names.Skip(from).Take(count))
            {
                _picked[name] = false;
                if (made == null) _unconfirmed.Add(name);
                else _unconfirmed.Remove(name);
            }
            Update();
        }
    }

    private async Task ReadGenresAsync()
    {
        (_genresLoading, _genresError) = (true, null);
        Update();
        try
        {
            var genres = await _api.GenresAsync(_lease, _ended.Token);
            _genres = genres;
            // Said before the genres are done, so that no moment reads as finished without counts.
            _countsLoading = genres.Count > 0;
        }
        catch (Exception error) when (!_ended.IsCancellationRequested) { _genresError = error; }
        catch (Exception) { return; }
        _genresLoading = false;
        Rebuild();
        if (_countsLoading) await ReadCountsAsync();
        else Update();
    }

    private async Task ReadChannelsAsync()
    {
        (_channelsLoading, _channelsError) = (true, null);
        Update();
        try { _channels = await _api.ScheduledChannelsAsync(_lease, _ended.Token); }
        catch (Exception error) when (!_ended.IsCancellationRequested) { _channelsError = error; }
        catch (Exception) { return; }
        _channelsLoading = false;
        Rebuild();
        Update();
    }

    private async Task ReadCountsAsync()
    {
        if (_genres is not { Count: > 0 } genres) return;
        (_countsLoading, _countsError) = (true, null);
        Update();
        try
        {
            // The counts do not depend on the order, so one dry run serves the dialog.
            var drafts = genres.Distinct(StringComparer.Ordinal).Select(genre => AdminTvGenreRules.Draft(genre, "shuffle", 0)).ToArray();
            _counts = await AdminTvGenreRules.InBatchesAsync(
                (batch, from) => _api.BulkCreateAsync(_lease, batch, true, from, _ended.Token), drafts, null, countsOnly: true);
        }
        catch (Exception error) when (!_ended.IsCancellationRequested) { _countsError = error; }
        catch (Exception) { return; }
        _countsLoading = false;
        Rebuild();
        Update();
    }

    private void Rebuild() => _rows = _genres != null && _channels != null ? AdminTvGenreRules.Rows(_genres, _counts, _channels) : [];

    /// <summary>After every change: asks for the numbers of a new choice, shows the table once it is complete, and says so.</summary>
    private void Update()
    {
        if (_ended.IsCancellationRequested) return;
        AskNumbers();
        // First shown with its numbers, so that nothing appears in it afterwards.
        if (!_shown && Read && !Numbering && _rows.Count > 0) _shown = true;
        Changed?.Invoke();
    }

    private void AskNumbers()
    {
        if (!Read || BadStart || Creating || _rows.Count == 0) return;
        var names = Chosen.Select(row => row.Genre).ToArray();
        var start = StartNumber;
        var choice = start + "\n" + string.Join('\n', names);
        if (choice == _asked) return;
        _asked = choice;
        CancelNumbers();
        // Separate dry runs reserve no slots, so check the whole choice against the complete lineup.
        SelectionError = names.Length > AdminTvGenreApi.ChannelLimit - _channels!.Count ? AdminTvGenreText.TooManyChannels : null;
        if (names.Length == 0 || SelectionError != null)
        {
            _numbers.Clear();
            return;
        }
        var asking = _asking = CancellationTokenSource.CreateLinkedTokenSource(_ended.Token);
        NumbersSettled = FetchNumbersAsync(names, start, _shown ? NumbersRest : TimeSpan.Zero, asking);
    }

    /// <summary>The request in flight is no longer wanted; it disposes its own source when it has ended.</summary>
    private void CancelNumbers()
    {
        var asking = _asking;
        _asking = null;
        asking?.Cancel();
    }

    private async Task FetchNumbersAsync(string[] names, long? start, TimeSpan rest, CancellationTokenSource asking)
    {
        // The caller finishes first: an answer at once would otherwise change the state while it is being read.
        await Task.Yield();
        var token = asking.Token;
        IReadOnlyList<AdminTvGenreBulkItem>? items = null;
        string? selectionError = null;
        try
        {
            if (rest > TimeSpan.Zero) await _delay(rest, token);
            token.ThrowIfCancellationRequested();
            // Asked without rules, so nothing is counted for it. The server passes over numbers in use.
            items = await AdminTvGenreRules.InBatchesAsync((batch, from) => _api.BulkCreateAsync(_lease, batch, true, from, token),
                [.. names.Select(AdminTvGenreRules.NumberDraft)], start);
        }
        catch (AdminTvGenreRules.NumberContinuationException) { selectionError = AdminTvGenreText.CannotContinue; }
        catch (Exception) { } // Without numbers the channels can still be created: the server numbers them.
        // A newer choice may have taken its place.
        var wanted = ReferenceEquals(asking, _asking);
        asking.Dispose();
        if (!wanted) return;
        _asking = null;
        SelectionError = selectionError;
        _numbers.Clear();
        for (var at = 0; items != null && at < items.Count; at++)
            if (!string.IsNullOrEmpty(items[at].Number)) _numbers[names[at]] = items[at].Number!;
        Update();
    }

    public void Dispose()
    {
        if (_ended.IsCancellationRequested) return;
        CancelNumbers();
        _ended.Cancel();
        Changed = null;
    }
}
