using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using Presentation = SiloPlayer.Core.Services.Admin.AdminTvChannelsPresentation;
using Text = SiloPlayer.Core.Services.Admin.AdminTvCollectionsText;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>One channel a synced group has now.</summary>
/// <param name="IsOwn">It is also the collection's own: it stays whatever the group does.</param>
public sealed record AdminTvCollectionGroupChannel(string Id, string Name, string Number, bool IsOwn, bool IsLeftOut);

/// <summary>
/// One source group the collection keeps in sync (WebUI <c>GroupRow</c>, <c>SyncedGroupChannels</c>): where it comes from, how much it gives, its
/// channels a page at a time, and the end of the sync.
/// </summary>
public sealed class AdminTvCollectionGroupRow
{
    private readonly AdminTvCollectionEditorController _page;
    private readonly AdminTvCollectionRead _ending = new();
    private readonly AdminTvCollectionRead _reading = new();
    private readonly List<string> _cursors = [];
    private AdminTvCollectionPage<AdminTvCollectionSourceChannel>? _shown;

    internal AdminTvCollectionGroupRow(AdminTvCollectionEditorController page, AdminTvCollectionGroup group)
    {
        _page = page;
        Group = group;
    }

    /// <summary>The group with its counts as the page has them now.</summary>
    public AdminTvCollectionGroup Group { get; internal set; }
    public string Name => Group.Group;
    /// <summary>The source's name. One that is deleted has none; one not read yet is not deleted.</summary>
    public string Source => _page.Sources?.FirstOrDefault(row => row.Id == Group.SourceId)?.Name
        ?? Text.T(Group.IsSourceMissing ? "collections.contents.sourceDeleted" : "common.loading");
    /// <summary>How many channels it gives, and how many are left out.</summary>
    public string Facts => _page.Contents.CountsPending && !Group.IsMissing ? Text.T("collections.contents.pendingCounts")
        : Text.Counted("collections.card.channels", Group.ChannelCount)
        + (Group.LeftOutCount > 0 ? Text.Separator + Text.Counted("collections.contents.leftOutCount", Group.LeftOutCount) : "");
    /// <summary>Why it gives nothing, or null.</summary>
    public string? Missing => !Group.IsMissing ? null : Text.T(Group.IsSourceMissing ? "collections.contents.sourceMissing" : "collections.contents.groupMissing");
    /// <summary>Why the sync could not be ended.</summary>
    public string Error { get; private set; } = "";
    /// <summary>Its buttons are on.</summary>
    public bool CanChange => _page.CanEdit && !IsEnding;
    internal bool IsEnding => _ending.IsRunning;
    /// <summary>Its channels can be shown, and kept when the sync ends.</summary>
    public bool HasChannels => !Group.IsMissing;
    /// <summary>The source's page; null when the source is deleted, where the menu offers "Remove group" in its place.</summary>
    public string? SourceHref => Group.IsSourceMissing ? null : AdminTvCollectionLinks.Source(Group.SourceId);

    // --- Its channels -----------------------------------------------------------------

    public bool IsOpen { get; private set; }
    public string ToggleLabel => Text.T(IsOpen ? "collections.contents.hideChannels" : "collections.contents.showChannels");
    /// <summary>The page shown; the one before stays while the next is read. Null before the first.</summary>
    public IReadOnlyList<AdminTvCollectionGroupChannel>? Channels => _shown == null ? null : [.. _shown.Items.Select(channel => new AdminTvCollectionGroupChannel(
        channel.ChannelId, channel.Name, string.IsNullOrEmpty(channel.Number) ? Text.None : channel.Number, _page.Holds(channel.ChannelId), _page.LeavesOut(channel.ChannelId)))];
    public bool ChannelsFailed { get; private set; }
    public bool ChannelsSettled => !_reading.IsRunning;
    public int ChannelsPage => _cursors.Count + 1;
    public bool HasPager => _cursors.Count > 0 || _shown?.NextCursor != null;
    public bool CanGoBack => _cursors.Count > 0;
    // A page shown while the next is read has the cursor of its own query.
    public bool CanGoNext => _shown?.NextCursor != null && ChannelsSettled;

    public void Toggle()
    {
        if (!HasChannels) return;
        IsOpen = !IsOpen;
        if (IsOpen) _ = ReadAsync();
        else
        {
            _reading.Stop();
            _cursors.Clear();
            _shown = null;
            ChannelsFailed = false;
        }
        _page.Raise();
    }

    public void NextChannels()
    {
        if (!CanGoNext) return;
        _cursors.Add(_shown!.NextCursor!);
        _ = ReadAsync();
    }

    public void PreviousChannels()
    {
        if (!CanGoBack) return;
        _cursors.RemoveAt(_cursors.Count - 1);
        _ = ReadAsync();
    }

    public Task RetryChannelsAsync() => ReadAsync();

    internal void ReadAgain()
    {
        if (!IsOpen) return;
        if (HasChannels) _ = ReadAsync();
        else
        {
            _reading.Stop();
            IsOpen = false;
            _cursors.Clear();
            _shown = null;
        }
    }

    private async Task ReadAsync()
    {
        ChannelsFailed = false;
        var reading = _reading.RunAsync(_page.Owner, ct => _page.Api.GroupChannelsAsync(_page.Owner!, Group.Key, _cursors.LastOrDefault(), ct),
            page =>
            {
                _shown = page;
                _page.Known.Supplied(Group.Key, page.Items.Select(channel => channel.ChannelId));
                // A later page that has emptied is not a place to be left: back to the first.
                if (page.Items.Count == 0 && _cursors.Count > 0) { _cursors.Clear(); _ = ReadAsync(); }
            },
            _ => { ChannelsFailed = true; _shown = null; });
        _page.Raise();
        if (await reading) _page.Raise();
    }

    /// <summary>Leaves one of its channels out of the collection, or puts it back.</summary>
    public void LeaveOut(string channelId, bool leftOut)
    {
        if (CanChange) _page.Edit(now => now.WithLeftOut(channelId, Group.Key, leftOut));
    }

    // --- The end of the sync ------------------------------------------------------------

    /// <summary>Ends the sync and keeps the channels it has today as the collection's own.</summary>
    public Task StopSyncingAsync() => HasChannels ? EndAsync(keep: true) : Task.CompletedTask;
    /// <summary>Takes the group and its channels out of the collection.</summary>
    public Task RemoveAsync() => EndAsync(keep: false);

    private async Task EndAsync(bool keep)
    {
        if (!CanChange) return;
        Error = "";
        IReadOnlyList<string> ids = [];
        var exclusions = new HashSet<string>(StringComparer.Ordinal);
        if (keep || _page.Contents is { Groups.Count: > 1, LeftOut.Count: > 0 })
        {
            AdminTvListIds? found = null;
            var query = new AdminTvCollectionQuery(new() { SourceId = Group.SourceId, SourceGroup = Group.Group, Enabled = keep ? true : null }, Listed: keep);
            var asking = _ending.RunAsync(_page.Owner, async ct =>
            {
                var owner = _page.Owner!;
                var members = Group.IsMissing ? new AdminTvListIds() : await _page.Api.IdsAsync(owner, query, ct);
                if (keep && members.Matching > members.Ids.Count) return members;
                // The copy omits disabled/unlisted channels. A removal may also have a truncated
                // membership list. Resolve outstanding exclusions directly, without either filter.
                if (_page.Contents.Groups.Count > 1)
                {
                    foreach (var batch in _page.Contents.LeftOut.Except(members.Ids, StringComparer.Ordinal).Chunk(AdminTvCollectionsApi.IdsPerRead))
                        foreach (var channel in await _page.Api.ChannelsByIdAsync(owner, batch, ct: ct))
                            if (channel.Live is { } live && live.Source.Id == Group.SourceId && live.SourceGroup == Group.Group) exclusions.Add(channel.Id);
                }
                return members;
            }, answer => found = answer,
                error => Error = Presentation.ErrorText(error), _page.DraftToken);
            _page.Raise();
            var answered = await asking;
            if (!answered || found == null)
            {
                _page.Raise();
                return;
            }
            // Refused before the edit, which would change nothing and not say so.
            if (keep && (found.Matching > found.Ids.Count || _page.Contents.WithoutGroup(Group.Key, [.. found.Ids], keep: true).ChannelIds.Count > AdminTvCollectionsApi.ChannelLimit))
            {
                Error = Text.Counted("collections.contents.stopTooMany", found.Matching);
                _page.Raise();
                return;
            }
            ids = found.Ids;
        }
        _page.Edit(now => now.WithoutGroup(Group.Key, [.. ids], keep, exclusions));
        _page.Announce(Text.T(keep ? "collections.contents.stopped" : "collections.contents.groupRemoved", ("group", Name)));
        _page.AskFocus(AdminTvCollectionFocus.Contents);
    }

    internal void Dispose()
    {
        _ending.Stop();
        _reading.Stop();
    }
}
