using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Admin;
using Text = SiloPlayer.Core.Services.Admin.AdminTvSourcesText;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>Someone who may watch a source.</summary>
/// <param name="Extent">"Full" or "Partial"; null when the source has no enabled channel.</param>
/// <param name="Via">The permissions behind it.</param>
public sealed record AdminTvReachRow(string Subject, string? Extent, string Via);

/// <summary>
/// Who may watch a source, before profile and rating rules are applied (WebUI <c>TvWhoCanWatch</c>). Read only; a page at a time.
/// </summary>
public sealed class AdminTvSourceReach : IDisposable
{
    private readonly AdminTvSourceEditor _page;
    private readonly MonitorAuthorityLease _owner;
    private readonly AdminTvSourcesTurn _turn = new();
    private readonly List<AdminTvSourcesReach> _pages = [];
    private IReadOnlyDictionary<string, string>? _collections;
    private bool _collectionsAnswered;
    private bool _askedCollections;
    private bool _disposed;

    internal AdminTvSourceReach(AdminTvSourceEditor page, MonitorAuthorityLease owner)
    {
        _page = page;
        _owner = owner;
        _ = ReadAgainAsync();
    }

    private AdminTvSourcesReach? First => _pages.FirstOrDefault();
    private IEnumerable<AdminTvSourcesReachItem> Items => _pages.SelectMany(page => page.Items);
    private string? NextCursor => _pages.LastOrDefault()?.Page is { HasMore: true, NextCursor: { Length: > 0 } next } ? next : null;

    /// <summary>Nothing was answered yet, or the names behind the permissions are still being read.</summary>
    public bool IsLoading => !Failed && (First == null || !NamesReady);
    public bool Failed { get; private set; }
    /// <summary>The next page could not be read; what is shown stays.</summary>
    public bool MoreFailed { get; private set; }
    public bool IsLoadingMore { get; private set; }
    public bool HasMore => NextCursor != null;
    public string MoreLabel => Text.T(MoreFailed ? "common.tryAgain" : "access.reach.more");

    /// <summary>What is said beside the title while the section is closed.</summary>
    public string? Summary => Failed ? Text.T("access.reach.loadFailed") + Text.Separator + Text.T("common.tryAgain")
        : First is not { } first ? null : string.Join(Text.Separator, new[]
    {
        Text.T(first.Mode == "everyone" ? "access.reach.summary.everyone" : Items.Any() ? "access.reach.summary.selected" : "access.reach.summary.admins"),
        ChannelsText,
    }.OfType<string>());

    /// <summary>That it is open to everyone; the tag <c>settings</c> marks the words that open the access mode.</summary>
    public IReadOnlyList<(string Text, string? Tag)>? EveryoneNotice => First is { Mode: "everyone" } ? Text.Rich("access.everyone.reach", ("label", Text.Label)) : null;
    public string? EmptyText => First is not { } first ? null : first.Channels == 0 ? Text.T("access.reach.empty") : Items.Any() ? null : Text.T("access.reach.none", ("label", Text.Label));
    public string? ChannelsText => First is { Channels: > 0 } first ? Text.Counted("access.reach.channels", first.Channels) : null;

    public IReadOnlyList<AdminTvReachRow> Rows => [.. Items.Select(item => new AdminTvReachRow(SubjectText(item.Subject),
        First!.Channels > 0 ? Text.T(item.Whole ? "access.reach.whole" : "access.reach.part") : null, AppStrings.JoinList([.. item.Via.Select(TargetText)])))];

    private static string SubjectText(AdminTvSourcesReachSubject subject) => subject.Kind switch
    {
        "group" => Text.T("access.subject.group", ("name", subject.Name)),
        "user" => Text.T("access.subject.user", ("name", subject.Name)),
        _ => Text.T(subject.Child ? "access.subject.childProfile" : "access.subject.profile", ("name", subject.Name), ("user", subject.UserName ?? "")),
    };

    // A name that is not known is said by its id.
    private string TargetText(AdminTvSourcesReachTarget target)
    {
        var source = _page.Store.Sources.Value?.FirstOrDefault(row => row.Id == target.SourceId)?.Name is { Length: > 0 } name ? name : target.SourceId ?? "";
        return target.Kind switch
        {
            "source" => Text.T("access.target.source", ("source", source)),
            "source_group" => Text.T("access.target.group", ("group", target.Group ?? ""), ("source", source)),
            "collection" => Text.T("access.target.collection", ("collection", _collections?.GetValueOrDefault(target.CollectionId ?? "") is { Length: > 0 } collection ? collection : target.CollectionId ?? "")),
            _ => Text.T("access.target.all"),
        };
    }

    private bool NamesReady => _page.Store.Sources.Answered && (_collectionsAnswered || !Items.Any(item => item.Via.Any(via => !string.IsNullOrEmpty(via.CollectionId))));

    /// <summary>Reads as many pages as are shown, again. They stay until all of them are in.</summary>
    public async Task ReadAgainAsync()
    {
        if (_disposed || !_owner.IsCurrent) return;
        var turn = _turn.Begin(_owner);
        IsLoadingMore = false;
        var read = new List<AdminTvSourcesReach>();
        var failed = false;
        try
        {
            string? cursor = null;
            do
            {
                var page = await _page.Api.ReachAsync(_owner, _page.Id, cursor, turn.Token);
                read.Add(page);
                cursor = page.Page is { HasMore: true, NextCursor: { Length: > 0 } next } && next != cursor ? next : null;
            }
            while (cursor != null && read.Count < _pages.Count);
        }
        catch (Exception) { failed = true; }
        if (!_turn.End(turn) || _disposed) return;
        Failed = failed;
        if (!failed)
        {
            MoreFailed = false;
            _pages.Clear();
            _pages.AddRange(read);
            ReadCollections();
        }
        _page.Raise();
    }

    public async Task ReadMoreAsync()
    {
        if (_turn.IsRunning || NextCursor is not { } cursor || _disposed || !_owner.IsCurrent) return;
        var turn = _turn.Begin(_owner);
        IsLoadingMore = true;
        _page.Raise();
        AdminTvSourcesReach? page = null;
        try { page = await _page.Api.ReachAsync(_owner, _page.Id, cursor, turn.Token); }
        catch (Exception) { }
        if (!_turn.End(turn) || _disposed) return;
        IsLoadingMore = false;
        MoreFailed = page == null;
        if (page != null) _pages.Add(page);
        ReadCollections();
        _page.Raise();
    }

    /// <summary>Only a permission on a collection needs the names of the collections.</summary>
    private void ReadCollections()
    {
        if (!_askedCollections && Items.Any(item => item.Via.Any(via => !string.IsNullOrEmpty(via.CollectionId)))) _ = ReadCollectionsAsync();
    }

    private async Task ReadCollectionsAsync()
    {
        _askedCollections = true;
        try { _collections = await _page.Api.CollectionNamesAsync(_owner, _owner.Token); }
        catch (Exception) { }
        _collectionsAnswered = true;
        if (!_disposed) _page.Raise();
    }

    public void Dispose()
    {
        _disposed = true;
        _turn.Dispose();
    }
}
