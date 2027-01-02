using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using Presentation = SiloPlayer.Core.Services.Admin.AdminTvChannelsPresentation;
using Text = SiloPlayer.Core.Services.Admin.AdminTvCollectionsText;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>One row of the list of collections, in the words it shows.</summary>
/// <param name="IsSynced">It keeps a source group in sync: the row has a link mark.</param>
/// <param name="Sync">The small label after the name, or null.</param>
/// <param name="SyncIsMissing">The label warns: a group or a source is gone.</param>
/// <param name="Granted">How many profiles hold it, or null for none.</param>
public sealed record AdminTvCollectionListRow(string Id, string Name, bool IsSynced, string? Sync, bool SyncIsMissing, string Channels, string Visibility, string? Granted, string Order)
{
    public string Href => AdminTvCollectionLinks.Collection(Id);

    public static AdminTvCollectionListRow Of(AdminTvCollectionRecord record)
    {
        var missing = record.Groups.FirstOrDefault(group => group.IsMissing);
        var sync = missing != null ? Text.T(missing.IsSourceMissing ? "collections.card.sourceMissing" : "collections.card.groupMissing") : record.Groups.Count switch
        {
            0 => null,
            1 => Text.T("collections.card.syncedGroup", ("group", record.Groups[0].Group)),
            var count => Text.Counted("collections.card.syncedGroups", count),
        };
        return new(record.Id, record.Name, record.Groups.Count > 0, sync, missing != null, Text.Counted("collections.card.channels", record.ChannelCount),
            Text.T(record.DefaultVisible ? "collections.filter.show" : "collections.card.grantedOnly"),
            Text.Counted("collections.card.granted", record.GrantedProfileCount),
            Text.T("collections.order." + (AdminTvCollectionDetails.Orders.Contains(record.ChannelOrder) ? record.ChannelOrder : "manual")));
    }
}

/// <summary>Live › Channel collections (WebUI <c>AdminTvCollections</c>): the list, and making a collection.</summary>
public sealed class AdminTvCollectionsController(AdminTvCollectionsStore store) : AdminTvCollectionsModel(store)
{
    private IReadOnlyList<AdminTvCollectionRecord>? _listed;
    private IReadOnlyList<AdminTvCollectionListRow>? _rows;
    private IReadOnlyList<AdminTvCollectionListRow>? _moving;
    public bool SavingOrder => _moving != null;
    public bool WritingOrder { get; private set; }
    private IReadOnlyList<AdminTvCollectionListRow>? _pickedUp;

    public bool BeginMove(IReadOnlyList<AdminTvCollectionListRow> rows)
    {
        if (_pickedUp != null || SavingOrder || Creating != null || Owner is not { IsCurrent: true } ||
            !ReferenceEquals(Rows, rows) || rows.Count < 2) return false;
        _pickedUp = rows;
        HoldsNews = true;
        return true;
    }

    public void CancelMove()
    {
        _pickedUp = null;
        HoldsNews = false;
        Raise();
    }

    /// <summary>A collection was made: open its page.</summary>
    public event Action<string>? Created;

    /// <summary>Every collection; null before the list is read. The same list while nothing was read again.</summary>
    public IReadOnlyList<AdminTvCollectionListRow>? Rows
    {
        get
        {
            if (_moving != null && Owner is { IsCurrent: true }) return _moving;
            if (_pickedUp != null && Owner is { IsCurrent: true }) return _pickedUp;
            var listed = CollectionsRead.Value;
            if (ReferenceEquals(listed, _listed)) return _rows;
            _listed = listed;
            return _rows = listed == null ? null : [.. listed.Select(AdminTvCollectionListRow.Of)];
        }
    }

    public bool IsLoading => Rows == null && !Failed;
    /// <summary>The list could not be read, and there is none from before.</summary>
    public bool Failed => CollectionsRead.Error != null;

    /// <summary>What a new collection is asked for. The dialog is open exactly while it is set.</summary>
    public AdminTvNewCollection? Creating { get; private set; }

    public void Open()
    {
        OpenOwner();
        // Channels can write collections while this page is away and not receiving news.
        _ = CollectionsRead.ReadAgainAsync();
        _ = SourcesRead.EnsureAsync();
        Raise();
    }

    public Task RetryAsync() => CollectionsRead.ReadAgainAsync();

    public async Task MoveAsync(IReadOnlyList<AdminTvCollectionListRow> shown, int from, int to)
    {
        if (Owner is not { IsCurrent: true } owner || Creating != null || SavingOrder || !ReferenceEquals(Rows, shown) ||
            (uint)from >= shown.Count || (uint)to >= shown.Count || from == to)
        {
            if (ReferenceEquals(_pickedUp, shown)) CancelMove();
            return;
        }
        var next = shown.ToList();
        next.RemoveAt(from);
        next.Insert(to, shown[from]);
        _moving = next;
        WritingOrder = true;
        _pickedUp = null;
        HoldsNews = false;
        Raise();
        bool saved;
        try
        {
            saved = await Api.ReorderAsync(owner, shown.Select(row => row.Id).ToArray(), next.Select(row => row.Id).ToArray());
            if (saved && owner.IsCurrent && ReferenceEquals(Owner, owner))
                Store.Collections.Change(current =>
                {
                    var byId = current.ToDictionary(item => item.Id);
                    return current.Count == next.Count && next.All(row => byId.ContainsKey(row.Id))
                        ? next.Select(row => byId[row.Id]).ToArray() : current;
                });
        }
        catch (Exception error)
        {
            if (owner.IsCurrent && ReferenceEquals(Owner, owner))
                Say(AdminTvToastKind.Error, Text.T(error is ApiException { StatusCode: 412 }
                    ? "collections.reorder.orderChanged" : "collections.reorder.orderFailed"));
            return;
        }
        finally
        {
            if (owner.IsCurrent && ReferenceEquals(Owner, owner))
            {
                WritingOrder = false;
                Store.Collections.MarkStale();
                await CollectionsRead.ReadAgainAsync();
                if (ReferenceEquals(_moving, next))
                {
                    _moving = null;
                    Raise();
                    ReadNews();
                }
            }
        }
        if (!saved && owner.IsCurrent && ReferenceEquals(Owner, owner))
            Say(AdminTvToastKind.Error, Text.T("collections.reorder.orderChanged"));
    }

    public void StartCreating()
    {
        if (Creating != null || SavingOrder || Owner is not { IsCurrent: true }) return;
        Creating = new(this);
        _ = SourcesRead.EnsureAsync();
        Raise();
    }

    /// <summary>Closes the dialog. It stays while the collection is being made.</summary>
    public void CloseCreating()
    {
        if (Creating is not { IsWorking: false } creating) return;
        creating.Dispose();
        Creating = null;
        Raise();
        ReadNews();
    }

    internal void Made(AdminTvCollectionRecord record)
    {
        Store.Wrote(record);
        Creating?.Dispose();
        Creating = null;
        Raise();
        Created?.Invoke(record.Id);
    }

    private protected override bool IsAtRest => Creating == null && !SavingOrder;

    private protected override void SharedAnswered()
    {
        Creating?.SourcesAnswered();
        base.SharedAnswered();
    }

    private protected override void ReadAgain(bool news)
    {
        _ = CollectionsRead.ReadAgainAsync();
        _ = SourcesRead.ReadAgainAsync();
    }

    private protected override void ClearPage()
    {
        _moving = null;
        WritingOrder = false;
        _pickedUp = null;
        HoldsNews = false;
        Creating?.Dispose();
        Creating = null;
    }
}

public enum AdminTvNewCollectionStep
{
    /// <summary>"Choose channels" or "Link or copy a source group".</summary>
    Choose,
    /// <summary>An empty one: its name and who sees it.</summary>
    Manual,
    /// <summary>Which group of which source.</summary>
    PickGroup,
    /// <summary>One of that group: its name, and whether it stays in sync.</summary>
    FromGroup,
}

/// <summary>A new collection (WebUI <c>CollectionChoices</c>, <c>useNewCollection</c>, <c>GroupCollectionDialog</c>).</summary>
public sealed class AdminTvNewCollection : IDisposable
{
    /// <summary>How many sources the picker shows at a time.</summary>
    private const int SourcesShown = 50;
    private readonly AdminTvCollectionsController _page;
    private readonly AdminTvCollectionRead _making = new();
    private int _sourcesShown = SourcesShown;

    internal AdminTvNewCollection(AdminTvCollectionsController page)
    {
        _page = page;
        Groups = new(page, page.Raise);
    }

    public AdminTvNewCollectionStep Step { get; private set; }
    /// <summary>A source group can be chosen: the server has live channels, and a source. Null until that is known.</summary>
    public bool? OffersGroup => _page.Sources is { } sources ? sources.Count > 0 : _page.SourcesRead.Error != null ? false : null;
    public string Title => Step switch
    {
        AdminTvNewCollectionStep.Manual => Text.T("collections.create.title"),
        AdminTvNewCollectionStep.PickGroup => Text.T("setup.fromGroupTitle"),
        AdminTvNewCollectionStep.FromGroup => Text.T("live.groupCollection.title", ("group", Group!.Name)),
        _ => Text.T("collections.new"),
    };
    /// <summary>The line under the title, or null.</summary>
    public string? Description => Step switch
    {
        AdminTvNewCollectionStep.Manual => Text.T("collections.create.description"),
        AdminTvNewCollectionStep.FromGroup => Text.T("live.groupCollection.newChannels"),
        _ => null,
    };

    public string Name { get; private set; } = "";
    /// <summary>Everyone sees it, or only the profiles it is granted to. Everyone is the server's own default; it is asked so that it is a choice.</summary>
    public bool Everyone { get; private set; } = true;
    /// <summary>It stays in sync with the group, or starts with the channels the group has now.</summary>
    public bool KeepsInSync { get; private set; } = true;
    public string Error { get; private set; } = "";
    public bool IsWorking => _making.IsRunning;
    public string SubmitLabel => Text.T(IsWorking ? "web.ui.saving" : Step == AdminTvNewCollectionStep.FromGroup ? "live.groupCollection.submit" : "collections.create.submit");
    /// <summary>The name is missing: put the keyboard on it.</summary>
    public event Action? NameAsked;

    public void ChooseManual() => Go(AdminTvNewCollectionStep.Manual);
    public void ChooseGroup()
    {
        if (OffersGroup == true) Go(AdminTvNewCollectionStep.PickGroup);
    }

    private void Go(AdminTvNewCollectionStep step)
    {
        if (IsWorking) return;
        Step = step;
        Error = "";
        _page.Raise();
    }

    public void SetName(string name)
    {
        if (IsWorking || name == Name) return;
        Name = name.Length > AdminTvCollectionsApi.NameLength ? name[..AdminTvCollectionsApi.NameLength] : name;
        Error = "";
        _page.Raise();
    }

    public void SetEveryone(bool everyone) => Set(() => Everyone = everyone);
    public void SetKeepsInSync(bool sync) => Set(() => KeepsInSync = sync);

    private void Set(Action change)
    {
        if (IsWorking) return;
        change();
        _page.Raise();
    }

    // --- Which source, which group ---------------------------------------------------

    public string SourceTyped { get; private set; } = "";
    private IEnumerable<AdminTvListSource> FoundSources => (_page.Sources ?? []).Where(source => source.Name.Contains(SourceTyped.Trim(), StringComparison.CurrentCultureIgnoreCase));
    /// <summary>The sources whose name holds what is typed, fifty at a time.</summary>
    public IReadOnlyList<AdminTvListSource> SourceOptions => [.. FoundSources.Take(_sourcesShown)];
    public bool HasMoreSources => FoundSources.Skip(_sourcesShown).Any();
    public AdminTvListSource? Source { get; private set; }
    /// <summary>The groups of the source chosen.</summary>
    public AdminTvCollectionGroupSearch Groups { get; }
    public AdminTvCollectionOffer? Group { get; private set; }

    public void SetSourceTyped(string text)
    {
        SourceTyped = text;
        _sourcesShown = SourcesShown;
        _page.Raise();
    }

    public void ShowMoreSources() => Set(() => _sourcesShown += SourcesShown);

    public bool PickSource(AdminTvListSource source)
    {
        if (Step != AdminTvNewCollectionStep.PickGroup || SourceOptions.FirstOrDefault(row => row.Id == source.Id) is not { } current)
        {
            _page.Raise();
            return false;
        }
        if (Source?.Id != current.Id) Group = null;
        Source = current;
        Groups.SetSource(current.Id);
        _page.Raise();
        return true;
    }

    public bool PickGroup(AdminTvCollectionOffer group)
    {
        if (Step != AdminTvNewCollectionStep.PickGroup || Groups.Rows?.FirstOrDefault(row => row.Key == group.Key) is not { } current)
        {
            _page.Raise();
            return false;
        }
        Set(() => Group = current);
        return true;
    }

    /// <summary>Goes on with the group chosen: the collection is named after it.</summary>
    public void ContinueWithGroup()
    {
        if (Group == null) return;
        var name = Group.Name.Trim();
        Name = name.Length > AdminTvCollectionsApi.NameLength ? name[..AdminTvCollectionsApi.NameLength] : name;
        Go(AdminTvNewCollectionStep.FromGroup);
    }

    internal void SourcesAnswered()
    {
        if (Step != AdminTvNewCollectionStep.PickGroup) return;
        if (Source is { } chosen && _page.Sources is { } sources && sources.All(row => row.Id != chosen.Id))
        {
            Source = null;
            Group = null;
            Groups.SetSource(null);
        }
        if (OffersGroup == false) Step = AdminTvNewCollectionStep.Choose;
    }

    // ------------------------------------------------------------------------------------

    public async Task SubmitAsync()
    {
        if (IsWorking || Step is not (AdminTvNewCollectionStep.Manual or AdminTvNewCollectionStep.FromGroup)) return;
        var name = Name.Trim();
        if (name.Length == 0)
        {
            Error = Text.T("collections.nameRequired");
            _page.Raise();
            NameAsked?.Invoke();
            return;
        }
        Error = "";
        var group = Step == AdminTvNewCollectionStep.FromGroup ? Group : null;
        AdminTvCollectionRecord? made = null;
        var making = _making.RunAsync(_page.Owner, ct => group == null
            ? _page.Api.CreateAsync(_page.Owner!, name, Everyone, ct)
            : _page.Api.CreateFromGroupAsync(_page.Owner!, name, group.Key, KeepsInSync, ct), record => made = record, error => Error = ErrorText(error));
        _page.Raise();
        if (!await making) return;
        if (made != null) _page.Made(made);
        else _page.Raise();
    }

    /// <summary>Why it was not made: the field's refusal, the limit of 200 in plain words, else what the server said.</summary>
    internal static string ErrorText(Exception error) =>
        AdminTvCollectionsModel.Refusals(error).GetValueOrDefault("name")
        ?? (error is ApiException { StatusCode: 409 } ? Text.T("collections.limitReached") : Presentation.ErrorText(error));

    public void Dispose()
    {
        _making.Stop();
        Groups.Dispose();
    }
}
