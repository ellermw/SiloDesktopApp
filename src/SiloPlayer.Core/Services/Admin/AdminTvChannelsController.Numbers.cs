using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using Text = SiloPlayer.Core.Services.Admin.AdminTvChannelsText;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>What putting channels somewhere changes, asked about before it is saved (WebUI <c>ChannelNumbersDialog</c>).</summary>
public sealed record AdminTvNumberingQuestion(AdminTvNumberingRequest Request, AdminTvNumberPlace Place)
{
    /// <summary>The changes to look at and to save; null while they are worked out.</summary>
    public AdminTvNumbering? Plan { get; init; }
    /// <summary>The changes as runs of alike lines.</summary>
    public IReadOnlyList<AdminTvNumberRun> Runs { get; init; } = [];
    /// <summary>Why they could not be worked out.</summary>
    public string? PlanError { get; init; }
    public bool Saving { get; init; }
    /// <summary>Why the save failed.</summary>
    public string? SaveError { get; init; }
    /// <summary>The numbers changed under what was shown.</summary>
    public bool NumbersChanged { get; init; }

    public bool Working => Plan == null && PlanError == null;
    public bool NothingToDo => Plan is { Changes.Count: 0 };
    public bool CanSave => !Saving && Plan is { Changes.Count: > 0 };
    /// <summary>How many channels make room, and how many live ones stop following their source.</summary>
    public int Others => Plan?.Changes.Count(change => !change.Placed) ?? 0;
    public int Unfollowing => Plan?.Changes.Count(change => change.FollowedSource && !change.FollowsSource) ?? 0;
    /// <summary>What the dialog says went wrong. That the numbers changed is said while there are new ones to save.</summary>
    public string? Error => PlanError ?? SaveError ?? (NumbersChanged && Plan is { Changes.Count: > 0 } ? Text.T("channels.arrange.changed") : null);

    public string Title => Request.Name != null ? Text.T("channels.arrange.titleOne", ("name", Request.Name)) : Text.Counted("channels.arrange.title", Request.Ids.Count);
}

/// <summary>Moving and numbering channels (WebUI <c>useMoveChannels.ts</c>, <c>ArrangeList.tsx</c>, <c>ChannelNumbersDialog.tsx</c>).</summary>
public sealed partial class AdminTvChannelsController
{
    /// <summary>The list as it was left to pick a place.</summary>
    private sealed record ListBefore(string Typed, AdminTvChannelChoice Choice, AdminTvChannelSort Sort, AdminTvChannelFilter? Whole);

    private ListBefore? _before;
    private CancellationTokenSource? _planning;
    private HashSet<string> _moving = [];

    /// <summary>The channels a place is being picked for on the list, or null.</summary>
    public AdminTvNumberingRequest? Placing { get; private set; }
    /// <summary>What is asked about: the place picked, or the source's own numbers.</summary>
    public AdminTvNumberingQuestion? Numbering { get; private set; }

    public bool IsMoving(AdminTvListChannel channel) => Placing != null && _moving.Contains(channel.Id);
    /// <summary>Whether channels can be placed after this one: it stays, and it has a number to go by.</summary>
    public bool CanPlaceAfter(AdminTvListChannel channel) => Placing != null && !string.IsNullOrEmpty(channel.Number) && !_moving.Contains(channel.Id);

    public string PlacingTitle => Placing switch
    {
        null => "",
        { Name: { } name } => Text.T("channels.arrange.movingOne", ("name", name)),
        { } placing => Text.Counted("channels.arrange.moving", placing.Ids.Count),
    };

    /// <summary>Picks a place for one channel of the list.</summary>
    public void StartMoving(AdminTvListChannel channel)
    {
        if (!Working) StartPlacing(RequestOf(channel));
    }

    /// <summary>Picks a place for all that is chosen.</summary>
    public Task StartMovingChosenAsync() => WithChosenAsync(StartPlacing);

    /// <summary>Asks about giving a live channel its source's number back.</summary>
    public void AskSourceNumber(AdminTvListChannel channel)
    {
        if (!Working) AskNumbers(RequestOf(channel), new AdminTvNumberPlace.AtSource());
    }

    public Task AskSourceNumbersOfChosenAsync() => WithChosenAsync(request => AskNumbers(request, new AdminTvNumberPlace.AtSource()));

    public void PlaceAt(long number)
    {
        if (Placing != null && number is > 0 and <= AdminTvChannelNumbers.MaxNumber) AskNumbers(Placing, new AdminTvNumberPlace.At(number));
    }

    public void PlaceAfter(AdminTvListChannel channel)
    {
        if (CanPlaceAfter(channel)) AskNumbers(Placing!, new AdminTvNumberPlace.Beside(AdminTvNumberAnchor.Of(channel), true));
    }

    /// <summary>
    /// Whether all that is ticked is dragged with a row: when it is one of several.
    /// </summary>
    public bool DragsTogether(AdminTvListChannel channel) => Selection.Contains(channel) && ChosenCount > 1;

    /// <summary>
    /// Asks about putting dragged channels where they were let go. With no channel there that stays and has a number, a place is picked for them.
    /// </summary>
    public Task DropAsync(int from, int to)
    {
        var rows = Rows;
        if (Working || !Settled || from == to || from < 0 || from >= rows.Count || to < 0 || to >= rows.Count) return Task.CompletedTask;
        var channel = rows[from];
        var together = DragsTogether(channel);
        var place = AdminTvChannelNumbers.DropPlace(rows, from, to, row => together ? Selection.Contains(row) : row.Id == channel.Id);
        void Next(AdminTvNumberingRequest request)
        {
            if (place != null) AskNumbers(request, place);
            else StartPlacing(request);
        }
        if (together) return WithChosenAsync(Next);
        Next(RequestOf(channel));
        return Task.CompletedTask;
    }

    /// <summary>Goes back to the list as it was: its search, its filters, its order, and all of it chosen when it was.</summary>
    public void StopPlacing()
    {
        if (Placing == null || Numbering is { Saving: true }) return;
        EndPlacing();
    }

    private static AdminTvNumberingRequest RequestOf(AdminTvListChannel channel) => new([channel.Id], channel.Name);

    /// <summary>Takes all that is chosen, in the order it has now, to <paramref name="next"/>.</summary>
    private async Task WithChosenAsync(Action<AdminTvNumberingRequest> next)
    {
        if (Working || ChosenCount == 0) return;
        AdminTvNumberingRequest? request = null;
        await RunAsync(async lease =>
        {
            StartSaying();
            if (!Selection.IsWhole)
            {
                var channels = AdminTvChannelNumbers.InOrder(Selection.Chosen);
                request = new([.. channels.Select(channel => channel.Id)], channels.Count == 1 ? channels[0].Name : null);
                return;
            }
            try
            {
                var found = await _api.IdsAsync(lease, _filter);
                if (found.Matching > found.Ids.Count)
                    Say(error: Text.T("builder.collection.addAllTooMany", ("count_text", Text.Number(found.Matching)), ("limit_text", Text.Number(found.Ids.Count))));
                else if (found.Ids.Count == 0) Say(notice: Text.T("live.switch.nothingLeft"));
                else request = new(found.Ids);
            }
            catch (Exception error) when (lease.IsCurrent) { Say(error: ActionError(error)); }
        });
        if (request != null && Owner is { IsCurrent: true }) next(request);
    }

    /// <summary>Shows the whole lineup in its order, to pick a place in it. Which channels are moved stays as it was, whatever the list shows meanwhile.</summary>
    private void StartPlacing(AdminTvNumberingRequest request)
    {
        _before ??= new(Typed, _choice, Sort, Selection.Whole);
        Placing = request;
        _moving = request.Ids.ToHashSet(StringComparer.Ordinal);
        Show("", new(), AdminTvChannelSort.Number);
        Raise(AdminTvListChange.All);
    }

    private void EndPlacing()
    {
        var before = _before;
        Placing = null;
        _before = null;
        _moving = [];
        if (before != null) Show(before.Typed, before.Choice with { Search = before.Typed.Trim() }, before.Sort, before.Whole);
        Raise(AdminTvListChange.All);
    }

    private void Show(string typed, AdminTvChannelChoice choice, AdminTvChannelSort sort, AdminTvChannelFilter? whole = null)
    {
        Cancel(ref _typing);
        Typed = typed;
        _choice = choice;
        Sort = sort;
        if (whole != null) Selection.RestoreWhole(whole);
        Sync(AdminTvListChange.Filters);
    }

    private void AskNumbers(AdminTvNumberingRequest request, AdminTvNumberPlace place)
    {
        Numbering = new(request, place);
        _ = PlanAsync();
    }

    /// <summary>Puts them on the other side of the channel they go beside.</summary>
    public void SetNumberingSide(bool after)
    {
        if (Numbering is not { Saving: false, Place: AdminTvNumberPlace.Beside beside } question || beside.After == after) return;
        Numbering = new(question.Request, beside with { After = after });
        _ = PlanAsync();
    }

    public void CloseNumbering()
    {
        if (Numbering is not { Saving: false }) return;
        ClearNumberingQuestion();
        Raise(AdminTvListChange.Dialogs);
    }

    private void ClearNumberingQuestion()
    {
        Cancel(ref _planning);
        Numbering = null;
    }

    private void ClearNumbering()
    {
        ClearNumberingQuestion();
        Placing = null;
        _before = null;
        _moving = [];
    }

    /// <summary>Works out the changes. What is shown is what is written, so it is never from an earlier look.</summary>
    private async Task PlanAsync()
    {
        Cancel(ref _planning);
        if (Numbering is not { } question || Owner is not { IsCurrent: true } owner) return;
        Numbering = question = question with { Plan = null, Runs = [], PlanError = null };
        Raise(AdminTvListChange.Dialogs);
        using var planning = CancellationTokenSource.CreateLinkedTokenSource(owner.Token);
        _planning = planning;
        try
        {
            var plan = await _api.NumberAsync(owner, question.Request.Ids, question.Place, ct: planning.Token);
            if (!ReferenceEquals(_planning, planning) || Numbering is not { } now) return;
            Numbering = plan.Plan == null && plan.Changes.Count > 0
                ? now with { PlanError = Text.T("common.actionFailed") }
                : now with { Plan = plan, Runs = AdminTvChannelNumbers.Runs(plan.Changes, now.Place) };
        }
        catch (OperationCanceledException) when (planning.IsCancellationRequested) { return; }
        catch (Exception error)
        {
            if (!ReferenceEquals(_planning, planning) || Numbering is not { } now) return;
            Numbering = now with { PlanError = ActionError(error) };
        }
        finally { if (ReferenceEquals(_planning, planning)) _planning = null; }
        Raise(AdminTvListChange.Dialogs);
    }

    /// <summary>Saves exactly the changes shown, or nothing.</summary>
    public Task SaveNumbersAsync() => Numbering is not { CanSave: true } question ? Task.CompletedTask : RunAsync(async lease =>
    {
        Numbering = question with { Saving = true, SaveError = null, NumbersChanged = false };
        Raise(AdminTvListChange.Dialogs);
        try
        {
            var written = (await _api.NumberAsync(lease, question.Request.Ids, question.Place, question.Plan!.Plan)).Changes;
            ClearNumberingQuestion();
            if (Placing != null) EndPlacing();
            Selection.Clear();
            var epoch = lease.Epoch;
            Toast?.Invoke(new(AdminTvToastKind.Success, Text.Counted("channels.arrange.saved", written.Count))
            {
                DurationMs = LongToastMs, ActionLabel = Text.T("channels.arrange.undo"), Action = () => UndoAsync(written, epoch),
            });
            Invalidate();
        }
        catch (Exception error) when (lease.IsCurrent)
        {
            if (Numbering is not { } now) return;
            if (IsNumbersChanged(error))
            {
                Numbering = now with { NumbersChanged = true };
                await PlanAsync();
                if (Numbering is { } planned) Numbering = planned with { Saving = false };
            }
            else Numbering = now with { Saving = false, SaveError = ActionError(error) };
        }
    });

    private static bool IsNumbersChanged(Exception error) => error is ApiException { StatusCode: 409, FieldErrors: [{ Code: "numbers_changed" }, ..] };

    /// <summary>
    /// Gives every channel its number back, from the toast. The page may be gone by then: it only needs the same administrator.
    /// </summary>
    private async Task UndoAsync(IReadOnlyList<AdminTvNumberChange> written, long epoch)
    {
        try
        {
            using var lease = _authority.Capture();
            if (lease.Epoch != epoch) return;
            try
            {
                await _api.RestoreNumbersAsync(lease, written);
                Toast?.Invoke(new(AdminTvToastKind.Success, Text.T("channels.arrange.undone")));
            }
            catch (Exception error) when (lease.IsCurrent)
            {
                Toast?.Invoke(new(AdminTvToastKind.Error, IsNumbersChanged(error) ? Text.T("channels.arrange.undoChanged") : ActionError(error)));
            }
        }
        catch (OperationCanceledException) { return; }
        Invalidate();
    }
}
