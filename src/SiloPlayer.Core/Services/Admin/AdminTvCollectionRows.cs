using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using Presentation = SiloPlayer.Core.Services.Admin.AdminTvChannelsPresentation;
using Text = SiloPlayer.Core.Services.Admin.AdminTvCollectionsText;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>
/// The channels a page has read, kept while it is open: a channel that comes back into view, on another page, in another order or put back, is named
/// at once. What is known to be deleted stays known: a deleted channel's id is never another channel's.
/// </summary>
internal sealed class AdminTvCollectionKnown(TimeProvider time)
{
    private readonly Dictionary<string, (AdminTvListChannel Channel, DateTimeOffset ReadAt, int Round)> _channels = new(StringComparer.Ordinal);
    private readonly HashSet<string> _gone = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AdminTvCollectionGroupKey> _supplied = new(StringComparer.Ordinal);
    private int _round;

    internal event Action? Updated;

    internal void Supplied(AdminTvCollectionGroupKey group, IEnumerable<string> ids)
    {
        foreach (var id in ids) _supplied[id] = group;
        Updated?.Invoke();
    }

    // True with no group means the channel is known not to contribute to a synced group.
    internal bool TryGroup(string id, out AdminTvCollectionGroupKey? key)
    {
        key = null;
        if (_supplied.TryGetValue(id, out var supplied)) { key = supplied; return true; }
        if (!_channels.TryGetValue(id, out var entry) || entry.Round != _round) return IsGone(id);
        var channel = entry.Channel;
        if (channel.Enabled && channel.Live is { Present: true, SourceGroup: { } group } live) key = new(live.Source.Id, group);
        return true;
    }

    public AdminTvListChannel? Find(string id) => _channels.TryGetValue(id, out var known) ? known.Channel : null;
    public bool IsGone(string id) => _gone.Contains(id);
    /// <summary>It was read, or found deleted, and not so long ago that it is read again.</summary>
    public bool IsFresh(string id) => IsGone(id)
        || _channels.TryGetValue(id, out var known) && known.Round == _round && time.GetUtcNow() - known.ReadAt < AdminTvCollectionKept<object>.Fresh;

    public void Take(IEnumerable<AdminTvListChannel> channels)
    {
        var now = time.GetUtcNow();
        foreach (var channel in channels)
        {
            _channels[channel.Id] = (channel, now, _round);
            _supplied.Remove(channel.Id);
            _gone.Remove(channel.Id);
        }
        Updated?.Invoke();
    }

    /// <summary>The answer to a read by id: one that is not in it no longer exists.</summary>
    public void Answered(IReadOnlyList<string> asked, IReadOnlyList<AdminTvListChannel> channels)
    {
        foreach (var id in asked.Except(channels.Select(channel => channel.Id), StringComparer.Ordinal))
        {
            _channels.Remove(id);
            _supplied.Remove(id);
            _gone.Add(id);
        }
        Take(channels);
    }

    /// <summary>Everything read is read again when it is shown. It goes on being named meanwhile.</summary>
    public void MarkStale()
    {
        _supplied.Clear();
        _round++;
    }

    public void Clear()
    {
        _channels.Clear();
        _supplied.Clear();
        _gone.Clear();
    }
}

/// <summary>One channel of a list the page holds by id.</summary>
/// <param name="Channel">What was read of it; null while it is read, and for one that no longer exists.</param>
/// <param name="IsMissing">The server no longer has it.</param>
/// <param name="Name">Its name, or what stands for it.</param>
/// <param name="Number">Its number, or a dash.</param>
public sealed record AdminTvCollectionRow(string Id, AdminTvListChannel? Channel, bool IsMissing, string Name, string Number)
{
    /// <summary>The group of its source, for a live channel in one.</summary>
    public AdminTvCollectionGroupKey? Group => Channel?.Live is { SourceGroup: { } group } live ? new(live.Source.Id, group) : null;
    /// <summary>For one that was left out: the group it is from, and its number. Null while it is not named.</summary>
    public string? From => Channel == null ? null : Group is { } key ? Text.T("collections.contents.fromGroup", ("group", key.Group), ("number", Number)) : Number;
}

/// <summary>
/// The channels of a list of ids, fifty at a time (WebUI <c>CollectionChannelList</c>, <c>LeftOutList</c>). The list itself is the ids, which the page
/// holds whole; only the rows of the page shown are read, and only those not read yet: a move within the page reads nothing.
/// </summary>
public sealed class AdminTvCollectionRows
{
    public const int PageSize = 50;
    private readonly AdminTvCollectionsModel _page;
    private readonly AdminTvCollectionKnown _known;
    private readonly Func<IReadOnlyList<string>> _ids;
    private readonly AdminTvCollectionRead _read = new();
    private IReadOnlyList<string> _asked = [];
    private Exception? _error;

    internal AdminTvCollectionRows(AdminTvCollectionsModel page, AdminTvCollectionKnown known, Func<IReadOnlyList<string>> ids)
    {
        _page = page;
        _known = known;
        _ids = ids;
    }

    /// <summary>The page shown, from 0.</summary>
    public int Page { get; private set; }
    public int Pages => Math.Max(1, (_ids().Count + PageSize - 1) / PageSize);
    public bool HasPager => Pages > 1;
    /// <summary>The place in the whole list of the first row shown.</summary>
    public int Start => Page * PageSize;
    private IEnumerable<string> PageIds => _ids().Skip(Start).Take(PageSize);

    public IReadOnlyList<AdminTvCollectionRow> Rows => [.. PageIds.Select(id =>
    {
        var channel = _known.Find(id);
        var missing = channel == null && _known.IsGone(id);
        return new AdminTvCollectionRow(id, channel, missing,
            channel?.Name ?? Text.T(missing ? "collections.channels.missing" : "channels.loadingOne", ("id", id)),
            string.IsNullOrEmpty(channel?.Number) ? Text.None : channel.Number);
    })];

    /// <summary>Why the page could not be read, or null. Retry reads it again.</summary>
    public string? Error => _error == null ? null : ErrorText(_error);
    /// <summary>The page could not be read and nothing stands for some of it: it is shown as failed, not as loading.</summary>
    public bool Failed => _error != null && PageIds.Any(id => _known.Find(id) == null && !_known.IsGone(id));
    /// <summary>Every row shown is what the server has.</summary>
    public bool Settled => !_read.IsRunning;

    public void Next() => GoTo(Page + 1);
    public void Previous() => GoTo(Page - 1);

    public void GoTo(int page)
    {
        page = Math.Clamp(page, 0, Pages - 1);
        if (page == Page) return;
        Page = page;
        Follow();
        _page.Raise();
    }

    /// <summary>
    /// Brings the page in line with the ids. A list that shrank under it shows its last page, which is then the page asked for: one that grows again
    /// does not turn it.
    /// </summary>
    internal void Follow(bool again = false)
    {
        Page = Math.Min(Page, Pages - 1);
        var needed = PageIds.Where(id => !_known.IsFresh(id)).Order(StringComparer.Ordinal).ToArray();
        if (needed.Length == 0)
        {
            _read.Stop();
            _error = null;
            return;
        }
        // On its way already, or refused just now: the same channels are not asked for again by another edit.
        if (!again && (_read.IsRunning || _error != null) && needed.All(id => _asked.Contains(id, StringComparer.Ordinal))) return;
        _ = ReadAsync(needed);
    }

    public Task RetryAsync()
    {
        Follow(again: true);
        _page.Raise();
        return Task.CompletedTask;
    }

    private async Task ReadAsync(string[] ids)
    {
        _asked = ids;
        _error = null;
        if (await _read.RunAsync(_page.Owner, ct => _page.Api.ChannelsByIdAsync(_page.Owner!, ids, ct: ct), channels => _known.Answered(ids, channels), error => _error = error))
            _page.Raise();
    }

    internal static string ErrorText(Exception error) => error is ApiException { ProblemType: not null } ? Presentation.ErrorText(error) : Text.T("channels.loadFailed");

    internal void Clear()
    {
        _read.Stop();
        _asked = [];
        _error = null;
        Page = 0;
    }
}
