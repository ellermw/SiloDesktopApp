using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Admin;
using Presentation = SiloPlayer.Core.Services.Admin.AdminTvChannelsPresentation;
using Text = SiloPlayer.Core.Services.Admin.AdminTvCollectionsText;

namespace SiloPlayer.Core.Services.Admin;

public enum AdminTvCollectionState { Loading, NotFound, Failed, Ready }

/// <summary>Where the keyboard goes after something that took what it was on away.</summary>
public enum AdminTvCollectionFocus { Name, Details, Contents }

/// <summary>What a reload after a conflict did, in words.</summary>
/// <param name="Updated">Which fields show the other administrator's values, or that none does.</param>
/// <param name="Kept">Which fields still hold unsaved edits, or null.</param>
/// <param name="Overwrites">Which of those the other administrator changed too; a warning, or null.</param>
public sealed record AdminTvCollectionReloaded(string Updated, string? Kept, string? Overwrites);

/// <summary>A failed write in words.</summary>
/// <param name="Others">Each refusal the form has no field for: the member the server names, and why.</param>
public sealed record AdminTvCollectionWriteError(string Text, IReadOnlyList<(string Member, string Detail)> Others);

/// <summary>
/// The page of one channel collection (WebUI <c>AdminTvCollectionDetail</c>): its details, what it holds, who it is granted to, and the one save that
/// writes them. <c>.Save.cs</c> has the writes and <c>.Grants.cs</c> who it is granted to and who has access.
/// </summary>
public sealed partial class AdminTvCollectionEditorController : AdminTvCollectionsModel
{
    private static readonly IReadOnlySet<string> None = new HashSet<string>();
    private readonly AdminTvCollectionRead _loading = new();
    private readonly List<AdminTvCollectionGroupRow> _groups = [];
    private CancellationTokenSource _draft = new();
    private string _id = "";
    private IReadOnlySet<string> _own = None;
    private IReadOnlySet<string> _leftOut = None;

    public AdminTvCollectionEditorController(AdminTvCollectionsStore store) : base(store)
    {
        Known = new(Time);
        Known.Updated += RefreshCounts;
        Own = new(this, Known, () => Contents.ChannelIds);
        LeftOut = new(this, Known, () => Contents.LeftOut);
        Preview = new(this);
    }

    public event Action<AdminTvCollectionFocus>? FocusAsked;
    /// <summary>Something to say to a screen reader.</summary>
    public event Action<string>? Announced;

    // --- Opening ------------------------------------------------------------------------

    public AdminTvCollectionState State { get; private set; }
    public string LoadError { get; private set; } = "";
    /// <summary>The collection as it was last read or written; null before it is read.</summary>
    public AdminTvCollectionRecord? Record { get; private set; }

    /// <summary>Starts, or starts again after a departure.</summary>
    public void Open(string id)
    {
        OpenOwner();
        _id = id;
        // The names of the sources, for its groups and for the dialog that adds more.
        _ = SourcesRead.EnsureAsync();
        _ = ReadGrantsAsync();
        _ = LoadAsync();
        Raise();
    }

    public Task RetryLoadAsync() => State == AdminTvCollectionState.Failed ? LoadAsync() : Task.CompletedTask;

    private async Task LoadAsync()
    {
        State = AdminTvCollectionState.Loading;
        var loading = _loading.RunAsync(Owner, ct => Api.GetAsync(Owner!, _id, ct), record =>
        {
            Record = record;
            Details = AdminTvCollectionDetails.Of(record);
            State = AdminTvCollectionState.Ready;
            ReplaceContents(AdminTvCollectionContents.Of(record));
        }, error =>
        {
            State = error is ApiException { StatusCode: 404 } ? AdminTvCollectionState.NotFound : AdminTvCollectionState.Failed;
            LoadError = Presentation.ErrorText(error);
        });
        Raise();
        if (await loading) Raise();
        ReadNews();
    }

    // --- Details --------------------------------------------------------------------------

    public AdminTvCollectionDetails Details { get; private set; } = new("", true, "manual");
    /// <summary>The inputs are on. They are off while a save runs: its answer replaces them, and must not take an edit made meanwhile with it.</summary>
    public bool CanEdit => State == AdminTvCollectionState.Ready && !IsBusy && !IsDeleted;
    /// <summary>What is wrong with the name: that it is missing, or why the server refused it.</summary>
    public string NameError => _nameError.Length > 0 ? _nameError : FieldErrors.GetValueOrDefault("name", "");
    public string OrderError => FieldErrors.GetValueOrDefault("channel_order", "");
    private string _nameError = "";

    public void SetName(string name)
    {
        if (name.Length > AdminTvCollectionsApi.NameLength) name = name[..AdminTvCollectionsApi.NameLength];
        if (!CanEdit || name == Details.Name) return;
        _nameError = "";
        ClearFieldError("name");
        SetDetails(Details with { Name = name });
    }

    public void SetOrder(string order)
    {
        if (!CanEdit || order == Details.Order) return;
        ClearFieldError("channel_order");
        SetDetails(Details with { Order = order });
    }

    public void SetDefaultVisible(bool visible)
    {
        if (CanEdit && visible != Details.DefaultVisible) SetDetails(Details with { DefaultVisible = visible });
    }

    private void SetDetails(AdminTvCollectionDetails details)
    {
        Details = details;
        Edited();
    }

    /// <summary>What an order is called. The channels of its groups have no order of their own to keep.</summary>
    public string OrderText(string order) => Text.T(order == "manual" && Contents.Groups.Count > 0 ? "collections.order.yoursFirst" : "collections.order." + order);

    // --- What it holds ----------------------------------------------------------------------

    public AdminTvCollectionContents Contents { get; private set; } = new([], [], []);
    /// <summary>The last addition would have made its own channels more than it can hold: nothing was added.</summary>
    public bool Overflow { get; private set; }
    /// <summary>What <see cref="Overflow"/> says.</summary>
    public static string OverflowText => AdminTvCollectionChannelPicker.LimitText;
    /// <summary>Ends when other contents take the place of these, or a save begins: what was asked for before is for contents no longer there.</summary>
    internal CancellationToken DraftToken => _draft.Token;
    internal AdminTvCollectionKnown Known { get; }

    /// <summary>Its own channels.</summary>
    public AdminTvCollectionRows Own { get; }
    /// <summary>The channels left out of its groups.</summary>
    public AdminTvCollectionRows LeftOut { get; }
    /// <summary>The groups it keeps in sync. A group keeps its row while it is kept.</summary>
    public IReadOnlyList<AdminTvCollectionGroupRow> Groups => _groups;
    private bool EditingContents => Add?.IsAdding == true || _groups.Any(row => row.IsEnding);
    public AdminTvCollectionPreview Preview { get; }

    private bool IsManual => Details.Order == "manual";
    public string OwnFacts => Text.Number(Contents.ChannelIds.Count) + (IsManual ? "" : Text.Separator + Text.T("collections.contents.ownSorted"));
    public string SyncedFacts => Text.Number(Contents.Groups.Count) + Text.Separator + Text.T("collections.contents.syncedHelp");
    public string LeftOutFacts => Text.Number(Contents.LeftOut.Count);
    /// <summary>The line beside "Preview": how many channels it has, or that it shows unsaved changes, where that number is not known.</summary>
    public string PreviewFacts => ContentsDirty ? Text.T("collections.preview.edited")
        : Text.Counted("collections.card.channels", Record?.ChannelCount ?? 0) + Text.Separator + Text.T("collections.preview.asSeen");

    internal bool Holds(string channelId) => _own.Contains(channelId);
    internal bool LeavesOut(string channelId) => _leftOut.Contains(channelId);

    /// <summary>Its own channels that no longer exist, as far as the pages shown found them. The server refuses a list that names one.</summary>
    private HashSet<string> Missing => Contents.ChannelIds.Where(Known.IsGone).ToHashSet(StringComparer.Ordinal);
    /// <summary>How many there are, with what to do about them, or null.</summary>
    public string? MissingNotice => Missing is { Count: > 0 } missing ? Text.Counted("collections.channels.missingNotice", missing.Count) : null;

    public void RemoveMissing()
    {
        var missing = Missing;
        Edit(now => now.WithoutOwn(missing));
        AskFocus(AdminTvCollectionFocus.Contents);
    }

    /// <summary>Changes the contents from what they are at this moment, which matters to an answer that comes late.</summary>
    internal void Edit(Func<AdminTvCollectionContents, AdminTvCollectionContents> change)
    {
        if (!CanEdit) return;
        var next = change(Contents);
        Overflow = next.ChannelIds.Count > AdminTvCollectionsApi.ChannelLimit;
        if (!Overflow) SetContents(next);
        Edited();
    }

    /// <summary>Puts other contents in the place of these: a save, a discard, a reload.</summary>
    private void ReplaceContents(AdminTvCollectionContents contents)
    {
        EndDraft();
        Overflow = false;
        SetContents(contents);
        Follow();
    }

    private void EndDraft()
    {
        var ended = _draft;
        _draft = new();
        ended.Cancel();
        ended.Dispose();
    }

    private void SetContents(AdminTvCollectionContents contents)
    {
        ContentsDirty = Record != null && !contents.SameAs(AdminTvCollectionContents.Of(Record));
        if (Record != null) contents = ContentsDirty ? contents.Counted(Record, Known) : AdminTvCollectionContents.Of(Record);
        Contents = contents;
        _own = contents.ChannelIds.ToHashSet(StringComparer.Ordinal);
        _leftOut = contents.LeftOut.ToHashSet(StringComparer.Ordinal);
        var before = _groups.ToDictionary(row => row.Group.Key);
        _groups.Clear();
        foreach (var group in contents.Groups)
        {
            if (before.Remove(group.Key, out var row)) row.Group = group;
            else row = new(this, group);
            _groups.Add(row);
        }
        foreach (var row in before.Values) row.Dispose();
    }

    private void RefreshCounts()
    {
        if (!ContentsDirty || _groups.Count == 0 || Record == null) return;
        Contents = Contents.Counted(Record, Known);
        for (var at = 0; at < _groups.Count; at++) _groups[at].Group = Contents.Groups[at];
    }

    /// <summary>Reads what the contents, the order and the pages now need and that is not there yet.</summary>
    private void Follow(bool again = false)
    {
        if (Record is not { } record) return;
        Own.Follow(again);
        LeftOut.Follow(again);
        Preview.Follow(record.Id, Contents, Details.Order, !ContentsDirty && !HasConflict, again);
    }

    /// <summary>After an edit of any part.</summary>
    private void Edited()
    {
        // The failure of a save is about the edits, so it goes with the last of them.
        if (SaveFailed && !IsDirty) ClearError();
        Follow();
        Raise();
    }

    /// <summary>Moves a channel to another place in the whole list and follows it to its page.</summary>
    /// <param name="turns">False for a drop, which stays on the page it was dragged on.</param>
    public void MoveChannel(int from, int to, bool turns = true)
    {
        var count = Contents.ChannelIds.Count;
        if (!CanEdit || from == to || from < 0 || to < 0 || from >= count || to >= count) return;
        var name = NameOf(Contents.ChannelIds[from]);
        Edit(now => now.WithMoved(from, to));
        if (turns) Own.GoTo(to / AdminTvCollectionRows.PageSize);
        Announce(Text.T("collections.channels.moved", ("name", name), ("position", Text.Number(to + 1)), ("total", Text.Number(count))));
    }

    public void RemoveChannel(string id)
    {
        if (!CanEdit || !Holds(id)) return;
        var name = NameOf(id);
        Edit(now => now.WithoutOwn(new HashSet<string> { id }));
        Announce(Text.T("collections.channels.removed", ("name", name)));
    }

    /// <summary>Puts a channel that was left out back.</summary>
    public void PutBack(AdminTvCollectionRow row) => Edit(now => now.WithLeftOut(row.Id, row.Group, false));

    private string NameOf(string id) => Known.Find(id)?.Name ?? (Known.IsGone(id) ? Text.T("collections.channels.missing", ("id", id)) : id);

    internal void Announce(string text) => Announced?.Invoke(text);
    internal void AskFocus(AdminTvCollectionFocus where) => FocusAsked?.Invoke(where);

    // --- The dialog that adds ------------------------------------------------------------------

    /// <summary>"Add channels or groups". The dialog is open exactly while it is set.</summary>
    public AdminTvCollectionAdd? Add { get; private set; }

    public void OpenAdd()
    {
        if (!CanEdit || Add != null) return;
        Overflow = false;
        _ = SourcesRead.EnsureAsync();
        _ = CollectionsRead.EnsureAsync();
        Add = new(this);
        Raise();
    }

    public void CloseAdd()
    {
        if (Add is not { IsAdding: false } add) return;
        Add = null;
        add.Dispose();
        AskFocus(AdminTvCollectionFocus.Contents);
        Raise();
        ReadNews();
    }

    // --------------------------------------------------------------------------------------------

    private protected override bool IsAtRest => CanEdit && !AskingDelete && Add == null;

    private protected override void SharedAnswered()
    {
        Add?.SharedAnswered();
        base.SharedAnswered();
    }

    private protected override void ReadAgain(bool news)
    {
        if (Record == null) return;
        // A save or explicit reload already supplied the record unless news also arrived.
        if (news) _ = RefreshRecordAsync();
        else RefreshChannels();
        // The list counts what this page may just have changed: it is read again when it is shown.
        Store.Collections.MarkStale();
        _ = SourcesRead.ReadAgainAsync();
        _ = ReadGrantsAsync();
        if (Reach != null) _ = Reach.ReadAgainAsync();
    }

    private async Task RefreshRecordAsync()
    {
        AdminTvCollectionRecord? latest = null;
        Exception? failure = null;
        if (!await _loading.RunAsync(Owner, ct => Api.GetAsync(Owner!, _id, ct), answer => latest = answer, error => failure = error)) return;
        if (!IsAtRest || HoldsNews) { LineupChanged(); return; }
        if (failure is ApiException { StatusCode: 404 })
        {
            Store.Deleted(_id);
            if (RequiresLeaveConfirmation || EditingContents)
            {
                HasConflict = true;
                Error = Text.T("collections.notFoundDescription");
            }
            else State = AdminTvCollectionState.NotFound;
        }
        else if (latest != null && Record is { } previous)
        {
            if (!RequiresLeaveConfirmation && !HasConflict && !EditingContents)
            {
                Record = latest;
                Store.Wrote(latest);
                Details = AdminTvCollectionDetails.Of(latest);
                SetContents(AdminTvCollectionContents.Of(latest));
            }
            else if (latest.Etag != previous.Etag) HasConflict = true;
            else if (!EditingContents)
            {
                // A source refresh can change counts and group states without a new version.
                Record = latest;
                SetContents(Contents);
            }
        }
        if (State == AdminTvCollectionState.Ready) RefreshChannels();
        Raise();
    }

    private void RefreshChannels()
    {
        Known.MarkStale();
        RefreshCounts();
        Follow(again: true);
        foreach (var row in _groups) row.ReadAgain();
    }

    private protected override void ClearPage()
    {
        EndDraft();
        _loading.Stop();
        Add?.Dispose();
        Add = null;
        ClearGrants();
        ClearSave();
        Own.Clear();
        LeftOut.Clear();
        Preview.Clear();
        Known.Clear();
        Record = null;
        SetContents(new([], [], []));
        Details = new("", true, "manual");
        Overflow = false;
        State = AdminTvCollectionState.Loading;
        LoadError = _nameError = _id = "";
    }
}
