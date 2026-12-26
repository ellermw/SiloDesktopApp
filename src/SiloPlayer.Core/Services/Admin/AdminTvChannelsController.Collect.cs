using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using Text = SiloPlayer.Core.Services.Admin.AdminTvChannelsText;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>
/// The dialog that adds the chosen channels to one collection, or to a new one made in it (WebUI <c>AddToCollectionDialog</c>). It holds what the
/// dialog's controls say; <see cref="AdminTvChannelsController.SubmitCollectAsync"/> does the work.
/// </summary>
public sealed class AdminTvCollectDraft
{
    internal AdminTvCollectDraft(IReadOnlyList<string> ids) => Ids = ids;

    /// <summary>The channels to add, in the order they were chosen.</summary>
    public IReadOnlyList<string> Ids { get; }
    public string? CollectionId { get; internal set; }
    /// <summary>
    /// Made here, but the channels could not be added: it is chosen for another try, so that a second press does not make a second collection.
    /// </summary>
    public AdminTvListCollection? Made { get; internal set; }
    internal bool WantsNew { get; set; }
    public string Name { get; internal set; } = "";
    public bool Everyone { get; internal set; } = true;
    /// <summary>What is wrong with the new collection's name.</summary>
    public string? NameError { get; internal set; }
    public string? Error { get; internal set; }
    public bool Busy { get; internal set; }
}

public sealed partial class AdminTvChannelsController
{
    /// <summary>The open dialog, or null.</summary>
    public AdminTvCollectDraft? Collecting { get; private set; }
    private bool IsCollecting { get => Collecting != null; set { if (!value) Collecting = null; } }

    /// <summary>The collections to choose from, with the one made here; null until they are read.</summary>
    public IReadOnlyList<AdminTvListCollection>? OfferedCollections =>
        Collecting?.Made is { } made && Collections?.Any(row => row.Id == made.Id) != true ? [.. Collections ?? [], made] : Collections;

    /// <summary>With none to choose from, a new one is all there is to ask for.</summary>
    public bool HasNoneToChoose => OfferedCollections is { Count: 0 };
    public bool IsCreatingCollection => Collecting is { } draft && (draft.WantsNew || HasNoneToChoose);
    public bool CanSubmitCollect => Collecting is { Busy: false } draft && (IsCreatingCollection || draft.CollectionId != null);

    public void AskCollect()
    {
        if (Working || !OffersActions || Selection.IsWhole) return;
        Collecting = new(Selection.Ids);
        // One read that failed is tried again with the dialog.
        if (Collections == null) _ = _collections.ReadAsync();
        Raise(AdminTvListChange.Dialogs);
    }

    public void CloseCollect()
    {
        if (Collecting is not { Busy: false }) return;
        Collecting = null;
        Raise(AdminTvListChange.Dialogs);
    }

    public void PickCollection(string id) => EditCollect(draft => { draft.CollectionId = id; draft.Error = null; });
    /// <summary>Goes to the new collection's fields, or back to the list.</summary>
    public void ToggleNewCollection() => EditCollect(draft => { draft.WantsNew = !IsCreatingCollection; draft.Error = draft.NameError = null; });
    public void SetNewCollectionName(string name) => EditCollect(draft => { draft.Name = name; draft.NameError = null; });
    public void SetNewCollectionVisibility(bool everyone) => EditCollect(draft => draft.Everyone = everyone);

    private void EditCollect(Action<AdminTvCollectDraft> edit)
    {
        if (Collecting is not { Busy: false } draft) return;
        edit(draft);
        Raise(AdminTvListChange.Dialogs);
    }

    public Task SubmitCollectAsync() => Collecting is not { Busy: false } draft || !CanSubmitCollect ? Task.CompletedTask : RunAsync(async lease =>
    {
        draft.Busy = true;
        draft.Error = draft.NameError = null;
        Raise(AdminTvListChange.Dialogs);
        try
        {
            if (IsCreatingCollection)
            {
                if (await CreateCollectionAsync(lease, draft) is not { } made) return;
                draft.Made = made;
                draft.CollectionId = made.Id;
                draft.WantsNew = false;
                _ = _collections.ReadAsync();
                Raise(AdminTvListChange.Dialogs);
            }
            var (collection, added) = await AddToCollectionAsync(lease, draft.CollectionId!, draft.Ids);
            if (collection == null)
            {
                draft.Error = Text.T("collections.channelLimit", ("limit", Text.Number(AdminTvChannelsApi.IdsLimit)));
                return;
            }
            Collecting = null;
            Selection.Clear();
            Toast?.Invoke(new(AdminTvToastKind.Success, Text.Counted("live.collect.added", added, ("name", collection.Name))));
            Invalidate();
        }
        catch (Exception error) when (lease.IsCurrent) { draft.Error = ActionError(error); }
        finally { draft.Busy = false; }
    });

    /// <summary>The collection made, or null when it was not: the draft then says why.</summary>
    private async Task<AdminTvListCollection?> CreateCollectionAsync(MonitorAuthorityLease lease, AdminTvCollectDraft draft)
    {
        var name = draft.Name.Trim();
        if (name.Length == 0)
        {
            draft.NameError = Text.T("collections.nameRequired");
            return null;
        }
        try { return await _api.CreateCollectionAsync(lease, name, draft.Everyone); }
        catch (Exception error) when (lease.IsCurrent)
        {
            var refused = (error as ApiException)?.FieldErrors.FirstOrDefault(field => field.Location == "body.name");
            draft.NameError = refused != null && Localization.ApiProblemText.FieldDetail(refused) is { Length: > 0 } detail ? detail
                : IsLimitReached(error) ? Text.T("collections.limitReached") : ActionError(error);
            return null;
        }
    }

    /// <summary>
    /// A collection's list is written whole, so it is read again first and the channels are added to what it holds then; a write that finds it
    /// changed meanwhile is done once more. The collection is null when it would hold more than it can.
    /// </summary>
    private async Task<(AdminTvListCollection? Collection, int Added)> AddToCollectionAsync(MonitorAuthorityLease lease, string id, IReadOnlyList<string> add)
    {
        for (var attempt = 0; ; attempt++)
        {
            var now = await _api.CollectionAsync(lease, id);
            var held = now.ChannelIds ?? [];
            var next = held.Union(add, StringComparer.Ordinal).ToArray();
            if (next.Length > AdminTvChannelsApi.IdsLimit) return (null, 0);
            var added = next.Length - held.Count;
            if (added == 0) return (now, 0);
            try { return (await _api.ReplaceCollectionChannelsAsync(lease, now, next), added); }
            catch (Exception error) when (IsEditConflict(error) && attempt == 0) { }
        }
    }
}
