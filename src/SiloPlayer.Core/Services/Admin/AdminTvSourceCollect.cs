using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using Presentation = SiloPlayer.Core.Services.Admin.AdminTvSourceChannelsPresentation;
using Text = SiloPlayer.Core.Services.Admin.AdminTvSourceChannelsText;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>
/// The dialog that makes a collection of one group of a source (WebUI <c>GroupCollectionDialog</c>): one that keeps the group in sync, or one that
/// starts with its channels as channels of its own.
/// </summary>
public sealed class AdminTvGroupCollection
{
    public const int MaxNameLength = 200;

    private readonly AdminTvSourceChannelsApi _api;
    private readonly MonitorAuthorityLease _owner;
    private readonly string _sourceId;

    internal AdminTvGroupCollection(AdminTvSourceChannelsApi api, MonitorAuthorityLease owner, string sourceId, string group)
    {
        _api = api;
        _owner = owner;
        _sourceId = sourceId;
        Group = group;
        var name = group.Trim();
        // Never half a character.
        Name = name.Length <= MaxNameLength ? name : name[..(char.IsHighSurrogate(name[MaxNameLength - 1]) ? MaxNameLength - 1 : MaxNameLength)];
    }

    public event Action? Changed;
    internal event Action<AdminTvListCollection>? Made;
    internal event Action<string>? Failed;
    /// <summary>The name is missing: it needs the keyboard.</summary>
    public event Action? NameAsked;

    /// <summary>The group, as the source names it.</summary>
    public string Group { get; }
    public string Title => Text.T("live.groupCollection.title", ("group", Group));
    public string Name { get; private set; }
    /// <summary>The collection keeps the group in sync.</summary>
    public bool Follows { get; private set; } = true;
    public string? Error { get; private set; }
    public bool IsSaving { get; private set; }

    public void SetName(string name)
    {
        if (IsSaving || name == Name) return;
        Name = name;
        Error = null;
        Changed?.Invoke();
    }

    public void SetFollows(bool follows)
    {
        if (IsSaving || follows == Follows) return;
        Follows = follows;
        Changed?.Invoke();
    }

    public async Task SubmitAsync()
    {
        if (IsSaving || !_owner.IsCurrent) return;
        var name = Name.Trim();
        if (name.Length == 0)
        {
            Error = Text.T("collections.nameRequired");
            Changed?.Invoke();
            NameAsked?.Invoke();
            return;
        }
        using var write = AdminTvSourceChannelsController.CaptureWrite(_owner);
        if (write == null) return;
        IsSaving = true;
        Error = null;
        Changed?.Invoke();
        AdminTvListCollection? made = null;
        try { made = await _api.CreateCollectionAsync(write, name, _sourceId, Group, Follows); }
        catch (Exception error)
        {
            if (!write.IsCurrent) return;
            Error = Presentation.CollectionRefusal(error);
        }
        finally { IsSaving = false; }
        if (!write.IsCurrent) return;
        if (made != null) Made?.Invoke(made);
        else
        {
            Failed?.Invoke(Error ?? Text.T("common.actionFailed"));
            if (_owner.IsCurrent) Changed?.Invoke();
        }
    }
}

/// <summary>
/// The dialog that adds the chosen channels to one collection, or to a new one made in it (WebUI <c>AddToCollectionDialog</c>), so that what is
/// chosen is not lost to go and make it.
/// </summary>
public sealed class AdminTvSourceCollect
{
    private readonly AdminTvChannelsApi _api;
    private readonly MonitorAuthorityLease _owner;
    private readonly Action<IReadOnlyList<AdminTvListCollection>> _learned;
    private IReadOnlyList<AdminTvListCollection>? _listed;
    // Made here, but the channels could not be added: it is chosen for another try, so that a second press does not make a second collection.
    private AdminTvListCollection? _made;
    private bool _wantsNew, _closed;
    private CancellationTokenSource? _reading;

    /// <param name="listed">The collections as they were last read, or null.</param>
    /// <param name="learned">Hears the collections once they are read.</param>
    internal AdminTvSourceCollect(AdminTvChannelsApi api, MonitorAuthorityLease owner, IReadOnlyList<string> channelIds,
        IReadOnlyList<AdminTvListCollection>? listed, Action<IReadOnlyList<AdminTvListCollection>> learned)
    {
        _api = api;
        _owner = owner;
        _listed = listed;
        _learned = learned;
        ChannelIds = [.. channelIds.Distinct(StringComparer.Ordinal)];
    }

    public event Action? Changed;
    /// <summary>The channels are in: the collection, and how many it did not hold before.</summary>
    internal event Action<AdminTvListCollection, int>? Added;
    internal event Action<string>? Failed;
    /// <summary>The new collection's name is missing or refused: it needs the keyboard.</summary>
    public event Action? NameAsked;

    /// <summary>The channels to add, in the order they were chosen.</summary>
    public IReadOnlyList<string> ChannelIds { get; }
    public string Title => Text.Counted("live.collect.title", ChannelIds.Count);
    /// <summary>The collections to choose from, with the one made here; null until they are read.</summary>
    public IReadOnlyList<AdminTvListCollection>? Offered =>
        _made is { } made && _listed?.Any(row => row.Id == made.Id) != true ? [.. _listed ?? [], made] : _listed;
    public bool ReadFailed { get; private set; }
    /// <summary>With none to choose from, a new one is all there is to ask for.</summary>
    public bool HasNoneToChoose => Offered is { Count: 0 };
    public bool IsCreating => _wantsNew || HasNoneToChoose;
    public string? CollectionId { get; private set; }
    public string Name { get; private set; } = "";
    /// <summary>Every profile sees the new collection; else only those it is granted to.</summary>
    public bool Everyone { get; private set; } = true;
    public string? NameError { get; private set; }
    public string? Error { get; private set; }
    public bool IsSaving { get; private set; }
    public bool CanSubmit => !_closed && !IsSaving && (IsCreating || CollectionId != null);

    /// <summary>Reads the collections, at first and for another try.</summary>
    public async Task ReadAsync()
    {
        if (_closed || !_owner.IsCurrent || IsSaving) return;
        CancelRead();
        using var reading = _reading = new CancellationTokenSource();
        ReadFailed = false;
        Changed?.Invoke();
        try
        {
            var listed = await _api.CollectionsAsync(_owner, reading.Token);
            if (!ReferenceEquals(_reading, reading) || !_owner.IsCurrent) return;
            _listed = listed;
            _learned(_listed);
        }
        catch (Exception)
        {
            if (!ReferenceEquals(_reading, reading) || !_owner.IsCurrent) return;
            // The list from before can still be chosen from.
            ReadFailed = _listed == null;
        }
        finally { if (ReferenceEquals(_reading, reading)) _reading = null; }
        Changed?.Invoke();
    }

    internal void Close()
    {
        _closed = true;
        CancelRead();
    }

    private void CancelRead()
    {
        var reading = _reading;
        _reading = null;
        reading?.Cancel();
    }

    public void Pick(string id) => Edit(() => { CollectionId = id; Error = null; });
    /// <summary>Goes to the new collection's fields, or back to the list.</summary>
    public void ToggleNew() => Edit(() => { _wantsNew = !IsCreating; Error = NameError = null; });
    public void SetName(string name) => Edit(() => { Name = name; NameError = null; });
    public void SetEveryone(bool everyone) => Edit(() => Everyone = everyone);

    private void Edit(Action edit)
    {
        if (IsSaving) return;
        edit();
        Changed?.Invoke();
    }

    public async Task SubmitAsync()
    {
        if (!CanSubmit || !_owner.IsCurrent) return;
        if (ChannelIds.Count > AdminTvChannelsApi.IdsLimit)
        {
            Error = Text.T("collections.channelLimit", ("limit", Text.Number(AdminTvChannelsApi.IdsLimit)));
            Changed?.Invoke();
            return;
        }
        using var write = AdminTvSourceChannelsController.CaptureWrite(_owner);
        if (write == null) return;
        CancelRead();
        IsSaving = true;
        Error = NameError = null;
        Changed?.Invoke();
        (AdminTvListCollection Collection, int Count)? added = null;
        try
        {
            if (IsCreating && !await CreateAsync(write)) return;
            added = await AddAsync(write, CollectionId!);
            if (added == null) Error = Text.T("collections.channelLimit", ("limit", Text.Number(AdminTvChannelsApi.IdsLimit)));
        }
        catch (Exception error)
        {
            if (write.IsCurrent) Error = AdminTvChannelsPresentation.ErrorText(error);
        }
        finally
        {
            IsSaving = false;
            if (write.IsCurrent)
            {
                if (added is { } done) Added?.Invoke(done.Collection, done.Count);
                else if (_closed) Failed?.Invoke(NameError ?? Error ?? Text.T("common.actionFailed"));
                else
                {
                    // Submit cancelled the initial list read. Back must still offer existing collections or Retry.
                    if (_listed == null) _ = ReadAsync();
                    else Changed?.Invoke();
                    if (NameError != null) NameAsked?.Invoke();
                }
            }
        }
    }

    /// <summary>Makes the new collection; false when it was not made, and the name's line says why.</summary>
    private async Task<bool> CreateAsync(MonitorAuthorityLease write)
    {
        var name = Name.Trim();
        if (name.Length == 0)
        {
            NameError = Text.T("collections.nameRequired");
            return false;
        }
        try { _made = await _api.CreateCollectionAsync(write, name, Everyone); }
        catch (Exception error) when (write.IsCurrent)
        {
            NameError = Presentation.CollectionRefusal(error);
            return false;
        }
        CollectionId = _made.Id;
        _wantsNew = false;
        if (_listed != null) _learned(_listed = [.. _listed, _made]);
        if (!_closed) Changed?.Invoke();
        return true;
    }

    /// <summary>
    /// A collection's list is written whole, so it is read again first and the channels are added to what it holds then, at its end; a write that
    /// finds it changed meanwhile is done once more. Null when it would hold more than it can.
    /// </summary>
    private async Task<(AdminTvListCollection Collection, int Count)?> AddAsync(MonitorAuthorityLease write, string id)
    {
        for (var attempt = 0; ; attempt++)
        {
            var now = await _api.CollectionAsync(write, id);
            if (now.Id != id || now.ChannelIds is not { } held) throw new InvalidDataException("Incomplete collection membership.");
            var next = held.Union(ChannelIds, StringComparer.Ordinal).ToArray();
            if (next.Length > AdminTvChannelsApi.IdsLimit) return null;
            var added = next.Length - held.Count;
            if (added == 0) return (now, 0);
            try { return (await _api.ReplaceCollectionChannelsAsync(write, now, next), added); }
            catch (Exception error) when (Presentation.IsConflict(error) && attempt == 0) { }
        }
    }
}
