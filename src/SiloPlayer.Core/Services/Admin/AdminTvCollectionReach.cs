using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Admin;
using Text = SiloPlayer.Core.Services.Admin.AdminTvCollectionsText;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>Someone who may watch the collection.</summary>
/// <param name="Extent">"Full" or "Partial"; null when it has no enabled channel.</param>
/// <param name="Via">The permissions behind it.</param>
public sealed record AdminTvCollectionReachRow(string Subject, string? Extent, string Via);

/// <summary>Who may watch the collection, before profile and rating rules are applied (WebUI <c>TvWhoCanWatch</c>). Read only; a page at a time.</summary>
public sealed class AdminTvCollectionReach
{
    private readonly AdminTvCollectionsModel _page;
    private readonly string _id;
    private readonly AdminTvCollectionRead _read = new();
    private readonly AdminTvCollectionRead _more = new();
    private readonly List<AdminTvCollectionReachPage> _pages = [];

    internal AdminTvCollectionReach(AdminTvCollectionsModel page, string id)
    {
        _page = page;
        _id = id;
        _ = ReadAgainAsync();
    }

    private AdminTvCollectionReachPage? First => _pages.FirstOrDefault();
    private IEnumerable<AdminTvCollectionReachItem> Items => _pages.SelectMany(page => page.Items);
    private string? NextCursor => _pages.LastOrDefault()?.NextCursor;

    /// <summary>Nothing was answered yet, or the names behind the permissions are still being read.</summary>
    public bool IsLoading => !Failed && (First == null || !NamesReady);
    public bool Failed { get; private set; }
    /// <summary>The next page could not be read; what is shown stays.</summary>
    public bool MoreFailed { get; private set; }
    public bool IsReadingMore => _more.IsRunning;
    public bool HasMore => NextCursor != null;
    public string MoreLabel => Text.T(MoreFailed ? "common.tryAgain" : "access.reach.more");

    /// <summary>What is said beside the title while the section is closed; null before the first answer.</summary>
    public string? Summary => First is not { } first ? null : string.Join(Text.Separator, new[]
    {
        Text.T(first.Mode == "everyone" ? "access.reach.summary.everyone" : Items.Any() ? "access.reach.summary.selected" : "access.reach.summary.admins"),
        ChannelsText,
    }.OfType<string>());

    /// <summary>That it is open to everyone; the tag <c>settings</c> marks the words that open the access mode.</summary>
    public IReadOnlyList<(string Text, string? Tag)>? EveryoneNotice => First is { Mode: "everyone" } ? Text.Rich("access.everyone.reach", ("label", Text.Label)) : null;
    public string? EmptyText => First is not { } first ? null : first.Channels == 0 ? Text.T("access.reach.empty") : Items.Any() ? null : Text.T("access.reach.none", ("label", Text.Label));
    public string? ChannelsText => First is { Channels: > 0 } first ? Text.Counted("access.reach.channels", first.Channels) : null;

    public IReadOnlyList<AdminTvCollectionReachRow> Rows => [.. Items.Select(item => new AdminTvCollectionReachRow(SubjectText(item.Subject),
        First!.Channels > 0 ? Text.T(item.Whole ? "access.reach.whole" : "access.reach.part") : null, AppStrings.JoinList([.. item.Via.Select(TargetText)])))];

    private static string SubjectText(AdminTvCollectionReachSubject subject) => subject.Kind switch
    {
        "group" => Text.T("access.subject.group", ("name", subject.Name)),
        "user" => Text.T("access.subject.user", ("name", subject.Name)),
        _ => Text.T(subject.Child ? "access.subject.childProfile" : "access.subject.profile", ("name", subject.Name), ("user", subject.UserName ?? "")),
    };

    // A name that is not known is said by its id.
    private string TargetText(AdminTvCollectionReachTarget target)
    {
        var source = _page.Sources?.FirstOrDefault(row => row.Id == target.SourceId)?.Name is { Length: > 0 } name ? name : target.SourceId ?? "";
        return target.Kind switch
        {
            "source" => Text.T("access.target.source", ("source", source)),
            "source_group" => Text.T("access.target.group", ("group", target.Group ?? ""), ("source", source)),
            "collection" => Text.T("access.target.collection", ("collection",
                _page.CollectionsRead.Value?.FirstOrDefault(row => row.Id == target.CollectionId)?.Name is { Length: > 0 } collection ? collection : target.CollectionId ?? "")),
            _ => Text.T("access.target.all"),
        };
    }

    private bool NamesReady => (_page.SourcesRead.Answered || !Items.Any(item => item.Via.Any(via => via.SourceId != null)))
        && (_page.CollectionsRead.Answered || !Items.Any(item => item.Via.Any(via => via.CollectionId != null)));

    /// <summary>Reads as many pages as are shown, again. They stay until all of them are in.</summary>
    public async Task ReadAgainAsync()
    {
        _more.Stop();
        var shown = _pages.Count;
        var reading = _read.RunAsync(_page.Owner, async ct =>
        {
            var pages = new List<AdminTvCollectionReachPage>();
            string? cursor = null;
            do
            {
                var page = await _page.Api.ReachAsync(_page.Owner!, _id, cursor, ct);
                pages.Add(page);
                cursor = page.NextCursor == cursor ? null : page.NextCursor;
            }
            while (cursor != null && pages.Count < shown);
            return pages;
        }, pages =>
        {
            Failed = MoreFailed = false;
            _pages.Clear();
            _pages.AddRange(pages);
            ReadNames();
        }, _ => Failed = true);
        if (Failed)
        {
            Failed = false;
            _pages.Clear();
            _page.Raise();
        }
        if (await reading) _page.Raise();
    }

    public async Task ReadMoreAsync()
    {
        if (_read.IsRunning || _more.IsRunning || NextCursor is not { } cursor) return;
        MoreFailed = false;
        var reading = _more.RunAsync(_page.Owner, ct => _page.Api.ReachAsync(_page.Owner!, _id, cursor, ct), page => { _pages.Add(page); ReadNames(); }, _ => MoreFailed = true);
        _page.Raise();
        if (await reading) _page.Raise();
    }

    /// <summary>Only a permission on a source or a collection needs their names.</summary>
    private void ReadNames()
    {
        if (Items.Any(item => item.Via.Any(via => via.SourceId != null))) _ = _page.SourcesRead.EnsureAsync();
        if (Items.Any(item => item.Via.Any(via => via.CollectionId != null))) _ = _page.CollectionsRead.EnsureAsync();
    }

    internal void Stop()
    {
        _read.Stop();
        _more.Stop();
    }
}
