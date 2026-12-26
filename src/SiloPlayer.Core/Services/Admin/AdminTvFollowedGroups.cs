using System.Text;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Admin;
using Text = SiloPlayer.Core.Services.Admin.AdminTvSourcesText;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>A group of a source, to follow or not.</summary>
/// <param name="CanToggle">False for one more than a source may follow.</param>
/// <param name="Facts">Its channels and how many are enabled, or that the source does not list it now.</param>
public sealed record AdminTvFollowedGroupRow(string Name, string Label, bool IsFollowed, bool CanToggle, string Facts);

/// <summary>
/// The groups of a source, each one to follow or not (WebUI <c>FollowedGroups</c>): a followed group's channels are enabled when the source is saved,
/// and its new ones as they arrive. The server lists and searches the groups a page at a time, so a source may have any number of them; when one page
/// holds them all, they are searched here.
/// </summary>
public sealed class AdminTvFollowedGroups : IDisposable
{
    private static readonly TimeSpan SearchWait = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan Fresh = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan PreviewEvery = TimeSpan.FromSeconds(10);
    /// <summary>What a search may hold, in UTF-8.</summary>
    private const int SearchBytes = 200;
    /// <summary>So many groups, listed and followed, are worth a search box.</summary>
    private const int WorthSearching = 8;
    private const int PageSize = AdminTvSourcesApi.GroupPageSize;

    private sealed record GroupPage(IReadOnlyList<AdminTvSourcesGroup> Items, string? NextCursor);

    private readonly AdminTvSourceEditor _page;
    private readonly MonitorAuthorityLease _owner;
    private readonly Asked<GroupPage> _first;
    private readonly Asked<GroupPage> _shownPage;
    private readonly Asked<IReadOnlyList<AdminTvSourcesGroup>> _saved;
    private readonly Asked<IReadOnlyList<AdminTvSourcesGroup>> _preview;
    private readonly AdminTvSourcesTurn _typing = new();
    private readonly List<string> _cursors = [];
    private string _search = "";
    private bool _onlyFollowed;
    private int _followedPage = 1;
    private IReadOnlyList<AdminTvFollowedGroupRow> _rows = [];
    private bool _disposed;

    internal AdminTvFollowedGroups(AdminTvSourceEditor page, MonitorAuthorityLease owner)
    {
        _page = page;
        _owner = owner;
        _first = new(this, Fresh);
        _shownPage = new(this, Fresh);
        _saved = new(this, Fresh);
        // What a pending change would do is asked every time: every selection is a question of its own.
        _preview = new(this, TimeSpan.Zero, () => _page.Shown ? PreviewEvery : null);
    }

    private IReadOnlyList<string> Followed => _page.Draft?.FollowedGroups ?? [];
    private IReadOnlyList<string> NewlyFollowed => _page is { Draft: { } draft, Record: { } record } ? draft.NewlyFollowed(record) : [];

    /// <summary>One page holds every group of the source.</summary>
    private bool IsComplete => _first.Value is { NextCursor: null };
    private bool IsPaged => _first.Value?.NextCursor != null || Followed.Count > PageSize;

    // --- What is shown -------------------------------------------------------------------

    /// <summary>There are two views: all groups of the source, or the followed ones.</summary>
    public bool OffersViews => IsPaged || ShowsFollowed;
    public bool ShowsFollowed => _onlyFollowed && (IsPaged || Followed.Count > 0);
    public string Typed { get; private set; } = "";
    public bool OffersSearch => OffersViews || (Read.Value?.Items.Count ?? 0) + Followed.Count > WorthSearching || Typed.Length > 0;
    private bool IsSearching => Typed.Trim() != _search;

    private string? Cursor => _cursors.Count > 0 ? _cursors[^1] : null;
    /// <summary>The list on screen is not the first page as it is: another page, or a search the server does.</summary>
    private bool IsRemote => !IsComplete && !ShowsFollowed && (Cursor != null || _search.Length > 0);
    private Asked<GroupPage> Read => IsRemote ? _shownPage : _first;

    // Followed names are bounded by the setting. They stay in reach even when a refresh removes them, or the source has thousands of other groups.
    private IReadOnlyList<string> WantedFollowed => ShowsFollowed ? [.. Followed.Where(Matches)] : [];
    private int FollowedPages => (WantedFollowed.Count + PageSize - 1) / PageSize;
    private int ShownFollowedPage => Math.Max(1, Math.Min(FollowedPages, _followedPage));
    private IReadOnlyList<string> FollowedNames => [.. WantedFollowed.Skip((ShownFollowedPage - 1) * PageSize).Take(PageSize)];

    private static string LabelOf(string name) => name.Length == 0 ? Text.T("live.field.noGroup") : name;
    private bool Matches(string name) => LabelOf(name).ToLower(AppStrings.FormatCulture).Contains(Typed.Trim().ToLower(AppStrings.FormatCulture), StringComparison.Ordinal);

    /// <summary>The groups could not be read.</summary>
    public bool Failed => ShowsFollowed && FollowedNames.Count > 0 ? _saved.Error != null : Read.Error != null;
    /// <summary>The rows shown are of the question before, or there are none yet: the answer is on its way.</summary>
    public bool IsWaiting => ShowsFollowed ? _saved.IsPending : Read.IsPending || !IsComplete && IsSearching;

    /// <summary>The rows, of the last answer until the next is in.</summary>
    public IReadOnlyList<AdminTvFollowedGroupRow> Rows
    {
        get
        {
            if (Failed) return [];
            // A checkbox is by name, so the rows of the answer before stay of use while the next is on its way.
            if (IsWaiting) return [.. _rows.Select(row => RowOf(row.Name, row.Facts))];
            _rows = BuildRows();
            return _rows;
        }
    }

    /// <summary>What stands in place of rows; null while there are any, or the answer is on its way.</summary>
    public string? EmptyText => Failed || IsWaiting || Rows.Count > 0 ? null
        : Text.T(!ShowsFollowed && Typed.Trim().Length == 0 && IsComplete ? "live.field.followedGroupsNone" : "live.field.followedGroupsNoMatch");

    private IReadOnlyList<AdminTvFollowedGroupRow> BuildRows()
    {
        // A followed group that the source does not list now is a row of its own, counting none.
        static AdminTvSourcesGroup Gone(string name) => new() { Name = name };
        IEnumerable<AdminTvSourcesGroup> shown;
        if (ShowsFollowed) shown = FollowedNames.Select(name => _saved.Value?.FirstOrDefault(row => row.Name == name) ?? Gone(name));
        else
        {
            var listed = Read.Value?.Items ?? [];
            shown = !IsComplete ? listed
                : listed.Concat(IsPaged ? [] : Followed.Where(name => listed.All(row => row.Name != name)).Select(Gone))
                    .Where(row => Matches(row.Name)).OrderBy(row => row.Name, StringComparer.Create(AppStrings.FormatCulture, ignoreCase: false));
        }
        return [.. shown.Select(row => _preview.Value?.FirstOrDefault(fresh => fresh.Name == row.Name) ?? row).Select(row => RowOf(row.Name, FactsOf(row)))];
    }

    private AdminTvFollowedGroupRow RowOf(string name, string facts)
    {
        var followed = Followed.Contains(name, StringComparer.Ordinal);
        return new(name, LabelOf(name), followed, followed || !IsFull, facts);
    }

    // A group whose channels a refresh marked absent is still counted, but not listed now.
    private static string FactsOf(AdminTvSourcesGroup row) => row.PresentCount > 0
        ? Text.Counted("live.field.followedGroupCount", row.ChannelCount, ("on_text", Text.Number(row.EnabledCount))) : Text.T("live.field.followedGroupGone");

    private bool IsFull => Followed.Count >= AdminTvSourceDraft.MaxFollowedGroups;
    public string? LimitText => IsFull ? Text.Counted("live.field.followedGroupsLimit", AdminTvSourceDraft.MaxFollowedGroups) : null;

    /// <summary>The channels a save would enable could not be counted.</summary>
    public bool PreviewFailed => _preview.Error != null;
    /// <summary>"Saving will enable 12 channels."; null when it enables none, or that is not counted yet.</summary>
    public string? TurnsOnText => _preview.Value?.Sum(row => row.ChannelCount - row.EnabledCount) is > 0 and var count
        ? Text.Counted("live.field.followedGroupsTurnsOn", count) : null;
    /// <summary>The save would follow groups anew, so there may be something to say of it: its line has its room.</summary>
    public bool HasPreview => NewlyFollowed.Count > 0;

    // --- Paging ---------------------------------------------------------------------------

    public bool HasPager => ShowsFollowed ? FollowedPages > 1 : _cursors.Count > 0 || Read.Value?.NextCursor != null;
    public int PageNumber => ShowsFollowed ? ShownFollowedPage : _cursors.Count + 1;
    /// <summary>How many pages there are, where that is known.</summary>
    public int? PageCount => ShowsFollowed ? FollowedPages : null;
    public bool CanGoBack => PageNumber > 1;
    public bool CanGoNext => ShowsFollowed ? ShownFollowedPage < FollowedPages : Read.Value?.NextCursor != null && !IsWaiting;

    public void NextPage()
    {
        if (!CanGoNext) return;
        if (ShowsFollowed) _followedPage = ShownFollowedPage + 1;
        else _cursors.Add(Read.Value!.NextCursor!);
        Changed();
    }

    public void PreviousPage()
    {
        if (!CanGoBack) return;
        if (ShowsFollowed) _followedPage = ShownFollowedPage - 1;
        else _cursors.RemoveAt(_cursors.Count - 1);
        Changed();
    }

    // --- Choosing --------------------------------------------------------------------------

    public void Toggle(string name, bool follow)
    {
        var followed = Followed.Contains(name, StringComparer.Ordinal);
        if (follow == followed || follow && IsFull) return;
        _page.SetFollowedGroups(follow ? [.. Followed, name] : [.. Followed.Where(group => group != name)]);
        Changed();
    }

    public void ShowFollowed(bool only)
    {
        if (only == _onlyFollowed) return;
        _onlyFollowed = only;
        _followedPage = 1;
        SetTyped("");
        Changed();
    }

    public void SetTyped(string text)
    {
        text = Bounded(text);
        if (text == Typed) return;
        Typed = text;
        _followedPage = 1;
        _cursors.Clear();
        Changed();
        _ = SearchWhenRestedAsync();
    }

    private async Task SearchWhenRestedAsync()
    {
        var turn = _typing.Begin(_owner);
        try { await Task.Delay(SearchWait, _page.Time, turn.Token); }
        catch (OperationCanceledException) { }
        if (!_typing.End(turn) || _disposed) return;
        _search = Typed.Trim();
        Changed();
    }

    /// <summary>Keeps a search within what the server takes, without splitting a character.</summary>
    internal static string Bounded(string text)
    {
        if (Encoding.UTF8.GetByteCount(text) <= SearchBytes) return text;
        var (kept, bytes) = (0, 0);
        foreach (var rune in text.EnumerateRunes())
        {
            if (bytes + rune.Utf8SequenceLength > SearchBytes) break;
            bytes += rune.Utf8SequenceLength;
            kept += rune.Utf16SequenceLength;
        }
        return text[..kept];
    }

    // --- Reading ----------------------------------------------------------------------------

    /// <summary>Asks for what is shown now, and for nothing that is there already.</summary>
    internal void Follow()
    {
        if (_disposed) return;
        _first.Ask("", ct => PageAsync("", null, ct));
        var (search, cursor) = (_search, Cursor);
        _shownPage.Ask(IsRemote && !IsSearching ? search + "\n" + cursor : null, ct => PageAsync(search, cursor, ct));
        var names = ShowsFollowed ? FollowedNames : [];
        _saved.Ask(names.Count > 0 ? KeyOf(names) : null, ct => _page.Api.GroupCountsAsync(_owner, _page.Id, names, ct));
        var newly = NewlyFollowed;
        _preview.Ask(newly.Count > 0 ? KeyOf(newly) : null, ct => _page.Api.GroupCountsAsync(_owner, _page.Id, newly, ct));
    }

    // Group names hold no line break: a playlist gives a channel one line.
    private static string KeyOf(IReadOnlyList<string> names) => string.Join('\n', names.Prepend(names.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)));

    private async Task<GroupPage> PageAsync(string search, string? cursor, CancellationToken ct)
    {
        var (items, next) = await _page.Api.GroupsAsync(_owner, _page.Id, search, cursor, ct);
        return new(items, next);
    }

    /// <summary>A write or a refresh moved the counts: what is shown is read again, and stays until then.</summary>
    internal void Invalidate()
    {
        if (_disposed) return;
        _first.Invalidate();
        _shownPage.Invalidate();
        _saved.Invalidate();
        _preview.Invalidate();
    }

    public Task RetryAsync() => (ShowsFollowed && FollowedNames.Count > 0) ? _saved.ReadAsync() : Read.ReadAsync();
    public Task RetryPreviewAsync() => _preview.ReadAsync();

    private void Changed()
    {
        if (_disposed) return;
        Follow();
        _page.Raise();
    }

    public void Dispose()
    {
        _disposed = true;
        _typing.Dispose();
        _first.Dispose();
        _shownPage.Dispose();
        _saved.Dispose();
        _preview.Dispose();
    }

    /// <summary>The answer to one question at a time. A question that was answered a moment ago is not asked again.</summary>
    private sealed class Asked<T>(AdminTvFollowedGroups groups, TimeSpan fresh, Func<TimeSpan?>? every = null) : IDisposable where T : class
    {
        private const int Kept = 20;
        private readonly AdminTvSourcesTurn _turn = new();
        private readonly Dictionary<string, (T Value, DateTimeOffset ReadAt)> _answers = new(StringComparer.Ordinal);
        private Func<CancellationToken, Task<T>>? _read;
        private string? _key;
        private CancellationTokenSource? _wait;

        public T? Value { get; private set; }
        public Exception? Error { get; private set; }
        public bool IsPending => _key != null && Value == null && Error == null;

        public void Ask(string? key, Func<CancellationToken, Task<T>> read)
        {
            _read = read;
            if (key == _key)
            {
                Schedule();
                return;
            }
            _key = key;
            _turn.Dispose();
            (Value, Error) = (null, null);
            if (key != null && _answers.TryGetValue(key, out var known))
            {
                Value = known.Value;
                if (groups._page.Time.GetUtcNow() - known.ReadAt < fresh) return;
            }
            if (key == null) StopWaiting();
            else _ = ReadAsync();
        }

        public async Task ReadAsync()
        {
            if (_key is not { } key || _read is not { } read || groups._disposed || !groups._owner.IsCurrent) return;
            StopWaiting();
            var turn = _turn.Begin(groups._owner);
            T? value = null;
            Exception? failed = null;
            try { value = await read(turn.Token); }
            catch (Exception error) { failed = error; }
            if (!_turn.End(turn) || groups._disposed) return;
            Error = failed;
            if (value != null)
            {
                Value = value;
                if (_answers.Count >= Kept) _answers.Clear();
                if (fresh > TimeSpan.Zero) _answers[key] = (value, groups._page.Time.GetUtcNow());
            }
            Schedule();
            groups.Changed();
        }

        /// <summary>Reads it again by itself, where that is wanted.</summary>
        private void Schedule()
        {
            if (every == null) return;
            if (_key == null || every() is not { } after) StopWaiting();
            else if (_wait == null && !_turn.IsRunning) _ = WaitAsync(after);
        }

        private async Task WaitAsync(TimeSpan after)
        {
            var wait = _wait = CancellationTokenSource.CreateLinkedTokenSource(groups._owner.Token);
            try { await Task.Delay(after, groups._page.Time, wait.Token); }
            catch (OperationCanceledException) { return; }
            if (!ReferenceEquals(_wait, wait)) return;
            _wait = null;
            await ReadAsync();
        }

        private void StopWaiting()
        {
            var wait = _wait;
            _wait = null;
            wait?.Cancel();
        }

        public void Invalidate()
        {
            _answers.Clear();
            _ = ReadAsync();
        }

        public void Dispose()
        {
            _turn.Dispose();
            StopWaiting();
        }
    }
}
