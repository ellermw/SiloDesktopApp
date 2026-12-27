using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>One field of a form, for <see cref="AdminTvRebase"/>.</summary>
public sealed record AdminTvFormField<TForm>(string Label, Func<TForm, object?> Get, Func<TForm, TForm, TForm> Take);

/// <summary>What a reload did to a form: its inputs afterwards, and the labels of the fields that moved or stayed.</summary>
/// <param name="Updated">Fields the administrator left alone that now show a different, reloaded value.</param>
/// <param name="Kept">Fields that still hold the administrator's unsaved edit.</param>
/// <param name="Overwrites">The kept fields the other writer changed too: saving replaces their value.</param>
public sealed record AdminTvRebase<TForm>(TForm Next, IReadOnlyList<string> Updated, IReadOnlyList<string> Kept, IReadOnlyList<string> Overwrites);

public static class AdminTvRebase
{
    /// <summary>
    /// A form's inputs after a reload, field by field (WebUI <c>rebase</c>): every field that was changed keeps what was entered, and every field left
    /// alone takes the reloaded value, so that saving does not undo the other administrator's edit to it.
    /// </summary>
    /// <param name="previous">The form of the record the inputs were based on.</param>
    public static AdminTvRebase<TForm> Of<TForm>(TForm draft, TForm previous, TForm latest, IEnumerable<AdminTvFormField<TForm>> fields)
    {
        var next = draft;
        List<string> updated = [], kept = [], overwrites = [];
        foreach (var field in fields)
        {
            var moved = !Equals(field.Get(previous), field.Get(latest));
            if (Equals(field.Get(draft), field.Get(previous)))
            {
                next = field.Take(next, latest);
                if (moved) updated.Add(field.Label);
            }
            else if (!Equals(field.Get(draft), field.Get(latest)))
            {
                kept.Add(field.Label);
                if (moved) overwrites.Add(field.Label);
            }
        }
        return new(next, updated, kept, overwrites);
    }
}

/// <summary>
/// One record being edited under its validator (WebUI <c>useGuardedEditor.ts</c>). A write that answers 412 marks a conflict in place of failing: the
/// inputs live with the caller and stay, and only <see cref="ReloadAsync"/> takes the latest record and its validator. Nothing else may be written
/// until then. A refusal that names fields hands them back in <see cref="FieldErrors"/>. Used from one thread, the page's.
/// </summary>
/// <param name="record">The record, or null: the first write creates it.</param>
/// <param name="isCurrent">Whether the administrator's authority still stands. What fails after it ended is not a failure to show.</param>
public sealed class AdminTvGuardedRecord<T>(T? record, Func<bool> isCurrent, Action changed) where T : class
{
    private static readonly IReadOnlyDictionary<string, string> NoErrors = new Dictionary<string, string>();

    public T? Record { get; private set; } = record;
    public bool HasConflict { get; private set; }
    public string Error { get; private set; } = "";
    /// <summary>The refusals of the last save by the member the server names, without <c>body.</c>.</summary>
    public IReadOnlyDictionary<string, string> FieldErrors { get; private set; } = NoErrors;
    /// <summary>The failure shown is a save's. It is about the edits, so it goes once none is left; any other failure stays.</summary>
    public bool SaveFailed { get; private set; }
    /// <summary>A write or a reload runs. One at a time: a second call while one runs does nothing.</summary>
    public bool IsBusy { get; private set; }

    /// <summary>Takes the record a write answered before a later write of the same save.</summary>
    public void Adopt(T next) => Record = next;
    /// <summary>The conflict a write outside <see cref="SaveAsync"/> met, such as a delete that answered 412.</summary>
    public void MarkConflict() => HasConflict = true;

    public void ClearError()
    {
        Error = "";
        FieldErrors = NoErrors;
        SaveFailed = false;
    }

    /// <summary>
    /// Forgets the refusal of the members a control answers for, once it is edited. The summary goes with the last of them: it was only ever shown
    /// through its fields. A failure that named no field stays.
    /// </summary>
    public void ClearFieldErrors(Func<string, bool> member)
    {
        if (!FieldErrors.Keys.Any(member)) return;
        FieldErrors = FieldErrors.Where(pair => !member(pair.Key)).ToDictionary(StringComparer.Ordinal);
        if (FieldErrors.Count == 0) Error = "";
    }

    /// <summary>Runs the write of the form's edits. False when it did not land, or was not started.</summary>
    /// <param name="write">The write, from the record held to the one it leaves; null leaves the record as <see cref="Adopt"/> put it.</param>
    /// <param name="words">Puts a refusal in words.</param>
    public async Task<bool> SaveAsync(Func<T?, Task<T?>> write, Func<Exception, string>? words = null)
    {
        if (HasConflict || IsBusy) return false;
        return await RunAsync(async () =>
        {
            ClearError();
            try
            {
                if (await write(Record) is { } next) Record = next;
                return true;
            }
            catch (Exception error) when (isCurrent())
            {
                if (error is ApiException { StatusCode: 412 }) HasConflict = true;
                else
                {
                    Error = (words ?? AdminTvChannelsPresentation.ErrorText)(error);
                    FieldErrors = Refusals(error);
                    SaveFailed = true;
                }
                return false;
            }
            catch (Exception) { return false; }
        });
    }

    /// <summary>
    /// Takes the latest record. Answers it with the one the inputs were based on, for the caller to carry its inputs over, or null when the read failed
    /// and nothing changed. It is busy like a write: the inputs stay off until the answer is in.
    /// </summary>
    public async Task<(T Previous, T Latest)?> ReloadAsync(Func<T, Task<T>> read)
    {
        if (Record is not { } previous || IsBusy) return null;
        (T, T)? moved = null;
        await RunAsync(async () =>
        {
            try
            {
                var latest = await read(previous);
                Record = latest;
                HasConflict = false;
                ClearError();
                moved = (previous, latest);
            }
            catch (Exception error) when (isCurrent())
            {
                Error = AdminTvChannelsPresentation.ErrorText(error);
                FieldErrors = NoErrors;
                SaveFailed = false;
            }
            catch (Exception) { }
            return true;
        });
        return moved;
    }

    private async Task<bool> RunAsync(Func<Task<bool>> action)
    {
        IsBusy = true;
        changed();
        try { return await action(); }
        finally { IsBusy = false; }
    }

    /// <summary>A refused write's field errors by member, each with its text for display. The first of a member counts.</summary>
    public static IReadOnlyDictionary<string, string> Refusals(Exception error)
    {
        var refusals = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var field in (error as ApiException)?.FieldErrors ?? [])
            if (field.Location is { } location && location.StartsWith("body.", StringComparison.Ordinal) && location.Length > 5)
                refusals.TryAdd(location[5..], ApiProblemText.FieldDetail(field));
        return refusals;
    }
}
