using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Admin;
using Presentation = SiloPlayer.Core.Services.Admin.AdminTvChannelsPresentation;
using Text = SiloPlayer.Core.Services.Admin.AdminTvCollectionsText;

namespace SiloPlayer.Core.Services.Admin;

// The writes (WebUI AdminTvCollectionDetail save/reloadLatest/remove, useGuardedEditor.ts). One at a time, each at the version the one before it
// answered. A write that answers 412 is a conflict: the edits stay, and nothing else is written until the latest version was read.
public sealed partial class AdminTvCollectionEditorController
{
    private static readonly IReadOnlyDictionary<string, string> NoErrors = new Dictionary<string, string>();
    private static readonly string[] Placed = ["name", "channel_order"];
    private readonly AdminTvCollectionRead _deleting = new();
    private AdminTvCollectionContents? _shelved;

    /// <summary>A save or a reload runs.</summary>
    public bool IsBusy { get; private set; }
    /// <summary>Another administrator changed the collection: nothing can be written until <see cref="ReloadAsync"/>.</summary>
    public bool HasConflict { get; private set; }
    /// <summary>What the last reload did, until the next save.</summary>
    public AdminTvCollectionReloaded? Reloaded { get; private set; }
    private string Error { get; set; } = "";
    private IReadOnlyDictionary<string, string> FieldErrors { get; set; } = NoErrors;
    private bool SaveFailed { get; set; }

    /// <summary>What the last write failed with, or null. A refusal that is shown at its field is not said here too.</summary>
    public AdminTvCollectionWriteError? WriteError
    {
        get
        {
            if (Error.Length == 0) return null;
            var others = FieldErrors.Where(pair => !Placed.Contains(pair.Key)).Select(pair => (pair.Key, pair.Value)).ToArray();
            return others.Length == 0 && FieldErrors.Count > 0 ? null : new(Error, others);
        }
    }

    private bool DetailsDirty => Record != null && Details.Differs(Record);
    /// <summary>It holds other channels or groups than what is saved.</summary>
    public bool ContentsDirty { get; private set; }
    public bool IsDirty => !IsDeleted && (DetailsDirty || ContentsDirty || GrantsDirty);
    /// <summary>Leaving would lose something: an edit, or the list a reload set aside.</summary>
    public bool RequiresLeaveConfirmation => IsDirty || _shelved != null && !IsDeleted;

    public string SaveLabel => Text.T(IsBusy ? "web.ui.saving" : Error.Length > 0 ? "common.tryAgain" : "common.save");
    public bool CanSave => IsDirty && CanEdit && !HasConflict && !EditingContents && !TooManyProfiles && Missing.Count == 0;
    /// <summary>What is unsaved, or what keeps it from being saved.</summary>
    public string SaveMessage => HasConflict ? Text.T("builder.save.afterReload")
        : TooManyProfiles ? Text.T("collections.profileLimit", ("limit", Text.Number(AdminTvCollectionsApi.ProfileLimit)))
        : Missing.Count > 0 ? Text.T("builder.collection.saveBlocked")
        : Text.T("builder.save.unsaved", ("parts", AppStrings.JoinList([.. new[]
        {
            DetailsDirty ? Text.T("collections.details") : null, ContentsDirty ? Text.T("collections.contents.part") : null, GrantsDirty ? Text.T("builder.grants.part") : null,
        }.OfType<string>()])));

    /// <summary>
    /// One save: the grants taken away, the details, then what it holds, each at the version the write before it answered, then the grants given. What
    /// landed stays saved when a later write is refused.
    /// </summary>
    public async Task SaveAsync()
    {
        if (!CanSave || Record is not { } start || Owner is not { } owner) return;
        if (Details.Name.Trim().Length == 0)
        {
            _nameError = Text.T("collections.nameRequired");
            Raise();
            AskFocus(AdminTvCollectionFocus.Name);
            return;
        }
        var (details, contents, grants) = (Details, Contents, _grants);
        var (detailsDirty, contentsDirty) = (DetailsDirty, ContentsDirty);
        var needsFewer = false;

        T Mine<T>(T answer)
        {
            owner.ThrowIfRetired();
            return answer;
        }

        // The write of the grants has no validator. Only this administrator's changes are applied, to the latest grants, and their number is checked
        // before anything is written.
        async Task<IReadOnlyList<AdminTvCollectionProfile>?> MergedAsync()
        {
            if (grants is not { IsDirty: true }) return null;
            var now = Mine(await Api.ProfilesAsync(owner, start.Id));
            _storedGrants = now;
            var merged = new AdminTvCollectionGrants(now, grants.Merge(now));
            if (!merged.IsDirty)
            {
                _grants = null;
                return null;
            }
            if (merged.Draft.Count <= AdminTvCollectionsApi.ProfileLimit) return merged.Draft;
            _grants = merged;
            needsFewer = true;
            return null;
        }

        var saved = await WriteAsync(async () =>
        {
            var profiles = await MergedAsync();
            if (needsFewer) return;
            var current = start;
            try
            {
                // Who loses the collection loses it before it holds anything new.
                if (contentsDirty && grants != null)
                {
                    var now = Mine(await Api.ProfilesAsync(owner, start.Id));
                    var wanted = grants.Merge(now).Select(profile => profile.Key).ToHashSet();
                    var kept = now.Where(profile => wanted.Contains(profile.Key)).ToArray();
                    if (kept.Length < now.Count)
                    {
                        var stored = Mine(await Api.ReplaceProfilesAsync(owner, start.Id, kept));
                        _storedGrants = stored;
                        var remaining = new AdminTvCollectionGrants(stored, grants.Merge(stored));
                        grants = _grants = remaining.IsDirty ? remaining : null;
                    }
                }
                if (detailsDirty)
                {
                    current = Mine(await Api.UpdateAsync(owner, current, details));
                    Details = AdminTvCollectionDetails.Of(current);
                }
                if (contentsDirty)
                {
                    current = Mine(await Api.ReplaceContentsAsync(owner, current, contents));
                    Record = current;
                    SetContents(AdminTvCollectionContents.Of(current));
                }
                // Other grants may have landed during the writes before this one.
                if (profiles != null && !ReferenceEquals(current, start)) profiles = await MergedAsync();
                if (profiles != null)
                {
                    _storedGrants = Mine(await Api.ReplaceProfilesAsync(owner, start.Id, profiles));
                    _grants = null;
                    current = current with { GrantedProfileCount = _storedGrants.Count };
                }
            }
            finally
            {
                // The writes before a refused one are saved: their version is the page's.
                if (owner.IsCurrent && !ReferenceEquals(current, start)) Adopt(current);
            }
        });
        if (!owner.IsCurrent) return;
        if (saved && !needsFewer)
        {
            Reloaded = null;
            Say(AdminTvToastKind.Success, Text.T("collections.saved"));
        }
        // Either way it is read again: a refused channel list may name a channel deleted since this page listed it, and its row is then marked.
        ReadEverythingAgain();
        Raise();
        if (saved && !needsFewer) AskFocus(AdminTvCollectionFocus.Details);
    }

    private void Adopt(AdminTvCollectionRecord record)
    {
        Record = record;
        Store.Wrote(record);
        // Nothing of it is unsaved: what its groups count is taken from the answer too.
        var stored = AdminTvCollectionContents.Of(record);
        SetContents(Contents.SameAs(stored) ? stored : Contents);
    }

    /// <summary>Runs a write of the edits. True when all of it landed.</summary>
    private async Task<bool> WriteAsync(Func<Task> write)
    {
        var owner = Owner;
        IsBusy = true;
        _loading.Stop();
        _readingGrants.Stop();
        EndDraft();
        ClearError();
        Raise();
        try
        {
            await write();
            return true;
        }
        catch (Exception) when (owner is not { IsCurrent: true }) { return false; }
        catch (ApiException error) when (error.StatusCode == 412) { HasConflict = true; }
        catch (Exception error)
        {
            Error = Presentation.ErrorText(error);
            FieldErrors = Refusals(error);
            SaveFailed = true;
        }
        finally { if (owner is { IsCurrent: true }) IsBusy = false; }
        return false;
    }

    private void ClearError()
    {
        Error = "";
        FieldErrors = NoErrors;
        SaveFailed = false;
    }

    /// <summary>
    /// Forgets the refusal of a field once it is edited. The summary goes with the last of them: it was only ever shown through its fields. A failure that
    /// named no field stays.
    /// </summary>
    private void ClearFieldError(string member)
    {
        if (!FieldErrors.ContainsKey(member)) return;
        FieldErrors = FieldErrors.Where(pair => pair.Key != member).ToDictionary(StringComparer.Ordinal);
        if (FieldErrors.Count == 0) Error = "";
    }

    /// <summary>Puts everything back to what is saved.</summary>
    public void Discard()
    {
        if (!CanEdit || Record is not { } record) return;
        _nameError = "";
        ClearError();
        Details = AdminTvCollectionDetails.Of(record);
        _grants = null;
        ReplaceContents(AdminTvCollectionContents.Of(record));
        Raise();
        AskFocus(AdminTvCollectionFocus.Details);
    }

    // --- After a conflict --------------------------------------------------------------------

    // A second conflict must not replace an earlier list that is still awaiting a decision.
    public bool CanReload => CanEdit && !EditingContents && !(HasShelved && ContentsDirty);

    /// <summary>
    /// Reads the latest version. The details are carried over field by field. What it holds is one value, so two edits to it are not merged: when both sides
    /// changed it, the other administrator's is shown and this one's is set aside, to put back on purpose.
    /// </summary>
    public async Task ReloadAsync()
    {
        if (!CanReload || Record is not { } previous || Owner is not { } owner) return;
        AdminTvCollectionRecord? latest = null;
        Exception? failure = null;
        IsBusy = true;
        _loading.Stop();
        EndDraft();
        Raise();
        try { latest = await Api.GetAsync(owner, _id); }
        catch (Exception error) { failure = error; }
        if (!owner.IsCurrent) return;
        IsBusy = false;
        ClearError();
        if (latest == null)
        {
            Error = Presentation.ErrorText(failure!);
            Raise();
            return;
        }
        HasConflict = false;
        List<string> updated = [], kept = [], overwrites = [];
        var (was, draft, now) = (AdminTvCollectionDetails.Of(previous), Details, AdminTvCollectionDetails.Of(latest));

        T Rebased<T>(string label, Func<AdminTvCollectionDetails, T> get)
        {
            var moved = !Equals(get(was), get(now));
            if (Equals(get(draft), get(was)))
            {
                if (moved) updated.Add(Text.T(label));
                return get(now);
            }
            if (Equals(get(draft), get(now))) return get(draft);
            kept.Add(Text.T(label));
            if (moved) overwrites.Add(Text.T(label));
            return get(draft);
        }

        Details = new(Rebased("collections.field.name", form => form.Name.Trim()), Rebased("collections.field.defaultVisible", form => form.DefaultVisible),
            Rebased("collections.field.order", form => form.Order));
        var (mine, before, theirs) = (Contents, AdminTvCollectionContents.Of(previous), AdminTvCollectionContents.Of(latest));
        var list = Text.T("collections.contents.title");
        Adopt(latest);
        if (mine.SameAs(before))
        {
            ReplaceContents(theirs);
            if (!before.SameAs(theirs)) updated.Add(list);
        }
        else if (before.SameAs(theirs)) kept.Add(list);
        else if (!mine.SameAs(theirs))
        {
            _shelved = mine.ForShelf(previous, Known);
            ReplaceContents(theirs);
        }
        Reloaded = new(
            updated.Count > 0 ? Text.T("conflict.reloaded.updated", ("fields", AppStrings.JoinList([.. updated]))) : Text.T("conflict.reloaded.nothingUpdated"),
            kept.Count > 0 ? Text.T("conflict.reloaded.kept", ("fields", AppStrings.JoinList([.. kept]))) : null,
            overwrites.Count > 0 ? Text.T("conflict.reloaded.overwrites", ("fields", AppStrings.JoinList([.. overwrites]))) : null);
        // The other administrator may have deleted a channel this list still names: the rows shown are read again.
        ReadEverythingAgain();
        Raise();
    }

    /// <summary>The contents of this administrator were set aside by a reload that showed someone else's.</summary>
    public bool HasShelved => _shelved != null;

    public void UseShelved()
    {
        if (!CanEdit || _shelved is not { } shelved) return;
        _shelved = null;
        ReplaceContents(shelved);
        Raise();
        AskFocus(AdminTvCollectionFocus.Contents);
    }

    public void DiscardShelved()
    {
        if (!CanEdit || _shelved == null) return;
        _shelved = null;
        Raise();
        AskFocus(AdminTvCollectionFocus.Contents);
    }

    // --- Delete ----------------------------------------------------------------------------------

    public bool AskingDelete { get; private set; }
    public string DeleteTitle => Text.T("collections.deleteTitle", ("name", Record?.Name ?? ""));
    public string DeleteError { get; private set; } = "";
    public bool IsDeleting => _deleting.IsRunning;
    /// <summary>It is gone, and its edits with it: leave for the list without asking.</summary>
    public bool IsDeleted { get; private set; }

    public void AskDelete()
    {
        if (!CanEdit) return;
        AskingDelete = true;
        Raise();
    }

    /// <summary>Closes the question. It stays while the collection is being deleted.</summary>
    public void CloseDelete()
    {
        if (!AskingDelete || IsDeleting) return;
        AskingDelete = false;
        DeleteError = "";
        Raise();
        ReadNews();
    }

    public async Task ConfirmDeleteAsync()
    {
        if (!AskingDelete || IsDeleting || Record is not { } record) return;
        DeleteError = "";
        var deleting = _deleting.RunAsync(Owner, async ct => { await Api.DeleteAsync(Owner!, record, ct); return true; }, _ =>
        {
            AskingDelete = false;
            IsDeleted = true;
            Store.Deleted(record.Id);
            Say(AdminTvToastKind.Success, Text.T("collections.deleted", ("name", record.Name)));
        }, error =>
        {
            if (error is ApiException { StatusCode: 412 })
            {
                // Out of date like any other write: the page's conflict notice offers the reload, after which Delete carries the current version.
                AskingDelete = false;
                HasConflict = true;
            }
            else DeleteError = Presentation.ErrorText(error);
        });
        Raise();
        if (await deleting) Raise();
    }

    private void ClearSave()
    {
        _deleting.Stop();
        IsBusy = HasConflict = AskingDelete = IsDeleted = ContentsDirty = false;
        Reloaded = null;
        _shelved = null;
        DeleteError = "";
        ClearError();
    }
}
