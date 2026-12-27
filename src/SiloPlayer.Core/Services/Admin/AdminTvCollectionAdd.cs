using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using Presentation = SiloPlayer.Core.Services.Admin.AdminTvChannelsPresentation;
using Text = SiloPlayer.Core.Services.Admin.AdminTvCollectionsText;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>
/// Adds to a collection from one place (WebUI <c>CollectionAddDialog</c>): channels, found and ticked, or whole source groups. It stays open for more,
/// and what it adds is part of the page's unsaved edits.
/// </summary>
public sealed class AdminTvCollectionAdd : IDisposable
{
    private readonly AdminTvCollectionEditorController _page;
    private string _added = "";

    internal AdminTvCollectionAdd(AdminTvCollectionEditorController page)
    {
        _page = page;
        Channels = new(page, this);
        Groups = new(page, this);
    }

    public string Title => Text.T("collections.contents.addTo", ("name", _page.Record?.Name ?? ""));
    public AdminTvCollectionChannelPicker Channels { get; }
    /// <summary>Not shown when <see cref="HasGroups"/> is false.</summary>
    public AdminTvCollectionGroupPicker Groups { get; }
    public bool IsAdding => Channels.IsAdding || Groups.IsAdding;
    /// <summary>The tab "Source groups" is there: this server has live channels.</summary>
    public bool HasGroups => _page.HasLivePart;
    /// <summary>What the last addition came to, beside "Done".</summary>
    public string Added => _page.Overflow ? "" : _added;

    internal void AddOwn(IReadOnlyList<string> ids)
    {
        var held = _page.Contents.ChannelIds.Count;
        _page.Edit(now => now.WithOwn(ids));
        _added = Text.Counted("collections.contents.addedChannels", Math.Max(0, _page.Contents.ChannelIds.Count - held));
        _page.Raise();
    }

    internal void AddGroups(IReadOnlyList<AdminTvCollectionGroup> groups)
    {
        _page.Edit(now => now.WithGroups(groups));
        _added = Text.Counted("collections.contents.addedGroups", groups.Count);
        _page.Raise();
    }

    internal void SharedAnswered()
    {
        Channels.SharedAnswered();
        Groups.SharedAnswered();
    }

    public void Dispose()
    {
        Channels.Dispose();
        Groups.Dispose();
    }
}

/// <summary>One group in "Source groups".</summary>
/// <param name="IsHeld">The collection keeps it in sync already: ticked, and it cannot be unticked here.</param>
/// <param name="Fact">How many of its channels are on, or that it is synced already.</param>
public sealed record AdminTvCollectionGroupChoice(AdminTvCollectionOffer Offer, bool IsHeld, bool IsTicked, string Fact);

/// <summary>
/// Source groups to add, several at once and from any source (WebUI <c>CollectionGroupPicker</c>): kept in sync, so that the source's later channels join
/// by themselves, or added once as channels of the collection's own.
/// </summary>
public sealed class AdminTvCollectionGroupPicker : IDisposable
{
    private readonly AdminTvCollectionEditorController _page;
    private readonly AdminTvCollectionAdd _add;
    private readonly AdminTvCollectionRead _adding = new();
    private readonly List<AdminTvCollectionOffer> _ticked = [];

    internal AdminTvCollectionGroupPicker(AdminTvCollectionEditorController page, AdminTvCollectionAdd add)
    {
        _page = page;
        _add = add;
        Search = new(page, page.Raise);
        SharedAnswered();
    }

    /// <summary>The search and the pages of groups of the source shown.</summary>
    public AdminTvCollectionGroupSearch Search { get; }
    public IReadOnlyList<AdminTvListSource>? Sources => _page.Sources;
    /// <summary>There is no live source yet.</summary>
    public bool HasNoSources => Sources is { Count: 0 };
    /// <summary>The sources or the groups could not be read.</summary>
    public bool Failed => Sources == null && _page.SourcesRead.Error != null || Search.Failed;
    public IReadOnlyList<AdminTvCollectionGroupChoice>? Rows
    {
        get
        {
            if (Search.Rows is not { } found) return null;
            var held = _page.Contents.Groups.Select(group => group.Key).ToHashSet();
            var ticked = _ticked.Select(offer => offer.Key).ToHashSet();
            return [.. found.Select(offer => new AdminTvCollectionGroupChoice(offer, held.Contains(offer.Key), held.Contains(offer.Key) || ticked.Contains(offer.Key),
                held.Contains(offer.Key) ? Text.T("collections.contents.alreadySynced") : Text.Counted("collections.contents.groupOn", offer.EnabledCount)))];
        }
    }

    /// <summary>What is ticked and not kept in sync already.</summary>
    private IReadOnlyList<AdminTvCollectionOffer> Chosen
    {
        get
        {
            var held = _page.Contents.Groups.Select(group => group.Key).ToHashSet();
            return [.. _ticked.Where(offer => !held.Contains(offer.Key))];
        }
    }

    /// <summary>They stay in sync, or are added once.</summary>
    public bool KeepsInSync { get; private set; } = true;
    public string OnceHint => Chosen is { Count: > 0 } chosen ? Text.Counted("collections.contents.onceCount", chosen.Sum(offer => offer.EnabledCount)) : Text.T("collections.contents.onceHelp");
    /// <summary>Who else gets what joins later, or null.</summary>
    public string? Warning => !KeepsInSync ? null
        : _page.GrantsUnread ? Text.T("builder.grants.loadFailed")
        : _page.ChildProfiles > 0 ? Text.Counted("collections.contents.childWarning", _page.ChildProfiles) : null;
    public string Error { get; private set; } = "";
    public bool IsAdding => _adding.IsRunning;
    public string AddLabel => Text.Counted("collections.contents.addGroups", Chosen.Count);
    public bool CanAdd => _page.CanEdit && !IsAdding && Chosen.Count > 0
        && !(KeepsInSync && _page.GrantsLoading && _page.Record is { GrantedProfileCount: > 0 });

    public void SetSource(string sourceId) => Search.SetSource(sourceId);

    public Task RetryAsync() => Search.Failed ? Search.RetryAsync() : _page.SourcesRead.ReadAgainAsync();

    public void Tick(AdminTvCollectionOffer offer, bool on)
    {
        if (!_page.CanEdit || IsAdding || _ticked.Any(held => held.Key == offer.Key) == on) return;
        Error = "";
        if (on) _ticked.Add(offer);
        else _ticked.RemoveAll(held => held.Key == offer.Key);
        _page.Raise();
    }

    public void SetKeepsInSync(bool sync)
    {
        KeepsInSync = sync;
        _page.Raise();
    }

    public async Task AddAsync()
    {
        if (!CanAdd) return;
        Error = "";
        var chosen = Chosen;
        if (KeepsInSync)
        {
            _ticked.Clear();
            _add.AddGroups([.. chosen.Select(offer => new AdminTvCollectionGroup { SourceId = offer.Key.SourceId, Group = offer.Key.Group, ChannelCount = offer.EnabledCount })]);
            return;
        }
        List<string>? ids = null;
        var adding = _adding.RunAsync(_page.Owner, async ct =>
        {
            var all = new List<string>();
            foreach (var offer in chosen)
            {
                var found = await _page.Api.IdsAsync(_page.Owner!, new(new() { SourceId = offer.Key.SourceId, SourceGroup = offer.Key.Group, Enabled = true }, Listed: true), ct);
                if (found.Matching > found.Ids.Count) return (Ids: all, Refused: Text.Counted("collections.contents.onceTooMany", found.Matching, ("group", offer.Name)));
                all.AddRange(found.Ids);
            }
            return (Ids: all, Refused: "");
        }, answer => { Error = answer.Refused; if (Error.Length == 0) ids = answer.Ids; }, error => Error = Presentation.ErrorText(error), _page.DraftToken);
        _page.Raise();
        await adding;
        // Refused before the edit, so that what is ticked stays for another try.
        if (ids != null && _page.Contents.WithOwn(ids).ChannelIds.Count > AdminTvCollectionsApi.ChannelLimit) Error = AdminTvCollectionChannelPicker.LimitText;
        else if (ids != null)
        {
            _ticked.Clear();
            _add.AddOwn(ids);
        }
        _page.Raise();
    }

    /// <summary>The first source is shown until another is chosen; one that is gone gives way to it.</summary>
    internal void SharedAnswered()
    {
        if (Sources is { } sources && (Search.SourceId == null || sources.All(source => source.Id != Search.SourceId))) Search.SetSource(sources.FirstOrDefault()?.Id);
    }

    public void Dispose()
    {
        _adding.Stop();
        Search.Dispose();
    }
}
