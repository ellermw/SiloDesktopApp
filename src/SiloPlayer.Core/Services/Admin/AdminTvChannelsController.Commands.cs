using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using Presentation = SiloPlayer.Core.Services.Admin.AdminTvChannelsPresentation;
using Text = SiloPlayer.Core.Services.Admin.AdminTvChannelsText;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>The question before channels are turned off.</summary>
/// <param name="Ids">The channels picked, or null for everything the filter keeps.</param>
/// <param name="Error">Why the last try switched nothing.</param>
public sealed record AdminTvOffQuestion(IReadOnlyList<string>? Ids, string? Error = null);

/// <summary>Enabling, disabling, deleting and duplicating what is chosen (WebUI <c>AdminTvChannels</c>, <c>turnOff.ts</c>, <c>useDeleteChannels.ts</c>).</summary>
public sealed partial class AdminTvChannelsController
{
    /// <summary>Up to this many channels picked by hand are turned off without a question, while nobody watches one.</summary>
    private const int PickedFreely = 10;
    /// <summary>A server slow to say who is watching is not waited for: the question says that it is still checking.</summary>
    private static readonly TimeSpan AskAfter = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan WatchingAgain = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan WatchingAfterFailure = TimeSpan.FromSeconds(60);
    /// <summary>A toast that offers something to do stays long enough to look at the list.</summary>
    private const int LongToastMs = 15_000;

    // One action at a time: a second press while one runs does nothing, also in the same moment.
    private object? _action;
    private object? _deciding;
    private CancellationTokenSource? _watchingLoop;

    public AdminTvChannelSelection Selection { get; } = new();

    /// <summary>An action runs: nothing can be chosen, and no other starts.</summary>
    public bool Working => _action != null || _deciding != null;
    /// <summary>A write runs: a dialog that asked for it stays.</summary>
    public bool Acting => _action != null;

    /// <summary>What went wrong with the last action. Lines are separated by line breaks.</summary>
    public string? Error { get; private set; }
    public string? Notice { get; private set; }
    /// <summary>What the last write found about schedules.</summary>
    public IReadOnlyList<string> Warnings { get; private set; } = [];

    public AdminTvOffQuestion? AskingOff { get; private set; }
    /// <summary>How many channels the question before turning off is about.</summary>
    public long AskingOffCount => AskingOff?.Ids?.Count ?? Matching;
    public AdminTvWatchingState WatchingState { get; private set; }
    /// <summary>How many viewers turning the channels off would disconnect, once known.</summary>
    public int Watching { get; private set; }
    /// <summary>Its count is the promise: none is made while it is read again.</summary>
    public bool CanConfirmOff => AskingOff != null && !Working && (AskingOff.Ids is { } ids
        ? ids.SequenceEqual(Selection.Ids) : Selection.IsWhole && Settled);

    public bool AskingDelete { get; private set; }
    /// <summary>Why the last try to delete was refused, said in the question.</summary>
    public string? DeleteRefusal { get; private set; }
    public bool CanConfirmDelete => AskingDelete && !Working && (!Selection.IsWhole || Settled);

    /// <summary>How many channels are chosen in all.</summary>
    public long ChosenCount => Selection.IsWhole ? Matching : Selection.Count;
    public int ChosenOnPage => Selection.CountOn(Rows);
    /// <summary>Chosen channels on another page or outside the filter: the actions still take them.</summary>
    public int ChosenElsewhere => Selection.IsWhole ? 0 : Selection.Count - ChosenOnPage;
    /// <summary>More channels match than the page shows, so all of them can be chosen as one.</summary>
    public bool OffersWhole => !Selection.IsWhole && Settled && Rows.Count > 0 && Matching > Rows.Count;
    /// <summary>Something is chosen, and the list on screen is the one that was asked for.</summary>
    public bool OffersActions => ChosenCount > 0 && Settled;
    public bool CanToggle(AdminTvListChannel channel) => !Working && Selection.CanToggle(channel);

    private bool HasQuestion => AskingOff != null || AskingDelete || Numbering != null || Placing != null || IsCollecting;

    // --- Choosing ----------------------------------------------------------------

    /// <summary>One row, or with <paramref name="extend"/> every row from the last one ticked.</summary>
    public void ChooseRow(AdminTvListChannel channel, bool on, bool extend)
    {
        if (Working) return;
        Selection.ChooseRow(Rows, channel, on, extend);
        AfterChoosing();
    }

    /// <summary>"Select all shown": ticks the page, or lets go of it. A whole choice is let go of altogether.</summary>
    public void ChoosePage(bool on)
    {
        if (Working || !Settled) return;
        if (Selection.IsWhole) Selection.Clear();
        else Selection.Choose(Rows, Rows, on);
        AfterChoosing();
    }

    public void ChooseWhole()
    {
        if (Working || !OffersWhole) return;
        Selection.ChooseWhole(_filter);
        AfterChoosing();
    }

    public void ClearChosen()
    {
        if (Working) return;
        Selection.Clear();
        AfterChoosing();
    }

    private void AfterChoosing()
    {
        CloseAnsweredQuestions();
        Raise(AdminTvListChange.Selection | AdminTvListChange.Dialogs);
    }

    /// <summary>A question about all goes with that choice, and one about nothing has no answer.</summary>
    private void CloseAnsweredQuestions()
    {
        if (AskingOff is { Ids: null } && !Acting && !(Selection.IsWhole && (Matching > 0 || !Settled))) CloseOff();
        if (AskingOff?.Ids is { } ids && !Acting && !ids.SequenceEqual(Selection.Ids)) CloseOff();
        if (AskingDelete && !Acting && Selection.IsEmpty) AskingDelete = false;
    }

    private void ClearWork()
    {
        _action = _deciding = null;
        Cancel(ref _watchingLoop);
        Selection.Clear();
        Error = Notice = DeleteRefusal = null;
        Warnings = [];
        AskingOff = null;
        AskingDelete = false;
        ClearNumbering();
        IsCollecting = false;
    }

    /// <summary>Runs one action under its own lease. Nothing happens while another runs, or once the administrator's authority ended.</summary>
    private async Task RunAsync(Func<MonitorAuthorityLease, Task> action)
    {
        if (Working || Owner is not { IsCurrent: true }) return;
        var running = _action = new object();
        Raise(AdminTvListChange.Selection | AdminTvListChange.Rows | AdminTvListChange.Dialogs);
        MonitorAuthorityLease? lease = null;
        try
        {
            lease = _lifetime.CaptureAction();
            await action(lease);
        }
        catch (OperationCanceledException) when (lease is not { IsCurrent: true }) { } // The page was cleared with its authority.
        finally
        {
            lease?.Dispose();
            if (ReferenceEquals(_action, running))
            {
                _action = null;
                CloseAnsweredQuestions();
                Raise(AdminTvListChange.All);
            }
        }
    }

    /// <summary>Clears what the page said of the action before.</summary>
    private void StartSaying()
    {
        Error = Notice = null;
        Raise(AdminTvListChange.Notices);
    }

    private void Say(string? error = null, string? notice = null)
    {
        Error = error;
        Notice = notice;
        Raise(AdminTvListChange.Notices);
    }

    private static string ActionError(Exception error) => Presentation.ErrorText(error);

    /// <summary>
    /// Why the server refused to act on a whole selection, with nothing done: it holds another number of channels than was shown, or another switch
    /// is still running. Null for any other failure.
    /// </summary>
    private static string? WholeRefusal(Exception error) => error is ApiException { StatusCode: 409, FieldErrors: [{ Code: var code }, ..] } ? code switch
    {
        "count_changed" => Text.T("live.switch.countChanged"),
        "switch_running" => Text.T("live.switch.running"),
        _ => null,
    } : null;

    private static bool IsEditConflict(Exception error) => error is ApiException { StatusCode: 412 };

    /// <summary>Whether a creation was refused because the server already holds as many as it allows.</summary>
    private static bool IsLimitReached(Exception error) => error is ApiException { StatusCode: 409 };

    // --- Enable and disable --------------------------------------------------------

    public Task EnableAsync() => SetEnabledAsync(true, Selection.IsWhole ? null : Selection.Ids);
    /// <summary>The answer to the question before turning off.</summary>
    public Task ConfirmOffAsync() => CanConfirmOff ? SetEnabledAsync(false, AskingOff!.Ids) : Task.CompletedTask;

    /// <summary>
    /// Turns off what is chosen, or asks first: about everything a list keeps, about more than a handful, or when someone is watching one of them now.
    /// </summary>
    public async Task DisableAsync()
    {
        if (Working || ChosenCount == 0 || Owner is not { IsCurrent: true } owner) return;
        if (Selection.IsWhole)
        {
            AskOff(new(null), null);
            return;
        }
        var ids = Selection.Ids;
        var deciding = _deciding = new object();
        Raise(AdminTvListChange.Selection | AdminTvListChange.Rows);
        // Every row there is, picked by hand, is the whole list all the same.
        var everything = ids.Count > 1 && ChosenOnPage == Rows.Count && _cursors.Count == 0 && Page?.NextCursor == null;
        bool asks;
        AdminTvListStreams? streams = null;
        try
        {
            (asks, streams) = ids.Count > PickedFreely || everything ? (true, null) : await SomeoneWatchesAsync(owner, ids);
            if (!owner.IsCurrent || !ReferenceEquals(_deciding, deciding) || !ids.SequenceEqual(Selection.Ids)) return;
            // Transfer the guard directly to the question or write without publishing an idle state.
            if (asks) AskOff(new(ids), streams);
            else
            {
                _deciding = null;
                await SetEnabledAsync(false, ids);
            }
        }
        catch (OperationCanceledException) { return; }
        finally
        {
            if (ReferenceEquals(_deciding, deciding))
            {
                _deciding = null;
                Raise(AdminTvListChange.Selection | AdminTvListChange.Rows);
            }
        }
    }

    private async Task<(bool Asks, AdminTvListStreams? Streams)> SomeoneWatchesAsync(MonitorAuthorityLease owner, IReadOnlyList<string> ids)
    {
        if (LiveOn == false) return (false, null);
        using var reading = CancellationTokenSource.CreateLinkedTokenSource(owner.Token);
        var read = _api.StreamsAsync(owner, reading.Token);
        try
        {
            if (await Task.WhenAny(read, Task.Delay(AskAfter, _time, reading.Token)) != read)
            {
                owner.ThrowIfRetired();
                _ = LetGoAsync(read);
                return (true, null);
            }
            var streams = await read;
            return (Watched(streams).Intersect(ids, StringComparer.Ordinal).Any(), streams);
        }
        // A server without the read has no live channel anyone could watch. When it cannot say, the question is asked, and says so.
        catch (Exception error) when (owner.IsCurrent) { return (!Presentation.IsNotInBuild(error), null); }
        finally { reading.Cancel(); }
    }

    private static async Task LetGoAsync(Task read)
    {
        try { await read; } catch (Exception) { }
    }

    private static IEnumerable<string> Watched(AdminTvListStreams streams) =>
        streams.Viewers.Where(viewer => viewer.State != "ended").Select(viewer => viewer.ChannelId);

    private void AskOff(AdminTvOffQuestion question, AdminTvListStreams? streams)
    {
        AskingOff = question;
        Cancel(ref _watchingLoop);
        WatchingState = AdminTvWatchingState.Checking;
        Watching = 0;
        // What was just read answers at once.
        if (question.Ids is { } ids && streams != null) Know(streams, ids);
        Raise(AdminTvListChange.Dialogs);
        _ = FollowWatchingAsync(question.Ids, WatchingState == AdminTvWatchingState.Known);
    }

    private void Know(AdminTvListStreams streams, IEnumerable<string> among)
    {
        var chosen = among.ToHashSet(StringComparer.Ordinal);
        Watching = Watched(streams).Count(chosen.Contains);
        WatchingState = AdminTvWatchingState.Known;
    }

    /// <summary>Who is watching what would be turned off, twice a minute while it is asked.</summary>
    private async Task FollowWatchingAsync(IReadOnlyList<string>? ids, bool known)
    {
        if (Owner is not { IsCurrent: true } owner) return;
        using var loop = CancellationTokenSource.CreateLinkedTokenSource(owner.Token);
        _watchingLoop = loop;
        try
        {
            while (true)
            {
                var wait = WatchingAgain;
                if (!known)
                {
                    // While live channels are off nobody is watching, whatever an earlier answer said.
                    if (LiveOn == false) Know(new(), []);
                    else
                    {
                        try
                        {
                            var streams = await _api.StreamsAsync(owner, loop.Token);
                            var among = ids ?? await WatchedOfFilterAsync(owner, streams, loop.Token);
                            if (!ReferenceEquals(_watchingLoop, loop)) return;
                            Know(streams, among);
                        }
                        catch (Exception error) when (!loop.IsCancellationRequested)
                        {
                            wait = WatchingAfterFailure;
                            if (Presentation.IsNotInBuild(error)) Know(new(), []);
                            else WatchingState = AdminTvWatchingState.Unknown;
                        }
                    }
                    Raise(AdminTvListChange.Dialogs);
                }
                known = false;
                await Task.Delay(wait, _time, loop.Token);
                await WhenShownAsync(loop.Token);
            }
        }
        catch (Exception) when (loop.IsCancellationRequested) { }
        finally { if (ReferenceEquals(_watchingLoop, loop)) _watchingLoop = null; }
    }

    /// <summary>Which of the channels being watched now the filter keeps.</summary>
    private async Task<IReadOnlyList<string>> WatchedOfFilterAsync(MonitorAuthorityLease owner, AdminTvListStreams streams, CancellationToken ct)
    {
        var kept = new List<string>();
        foreach (var part in Watched(streams).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Chunk(AdminTvChannelSelection.Limit))
            kept.AddRange((await _api.ChannelsAsync(owner, _filter, null, part.Length, ids: part, ct: ct)).Items.Select(row => row.Id));
        return kept;
    }

    public void CloseOff()
    {
        if (Acting || AskingOff == null) return;
        EndOff();
    }

    private void EndOff()
    {
        AskingOff = null;
        Cancel(ref _watchingLoop);
        Raise(AdminTvListChange.Dialogs);
    }

    private Task SetEnabledAsync(bool enabled, IReadOnlyList<string>? ids) => ChosenCount == 0 || Working ? Task.CompletedTask : RunAsync(async lease =>
    {
        Warnings = [];
        StartSaying();
        var whole = ids == null;
        var filter = _filter;
        var sent = false;
        var asking = false;
        var pageIsCurrent = false;
        string Done(long changed) => Text.Counted(enabled ? "channels.bulk.turnedOn" : "channels.bulk.turnedOff", changed);
        try
        {
            long changed;
            if (ids == null)
            {
                // The whole of a filter: the server finds the channels. No id leaves the page.
                sent = true;
                var switched = await _api.SwitchAsync(lease, enabled, filter, Matching);
                Warnings = Presentation.Warnings(switched.Warnings);
                changed = switched.Changed;
                if (switched.Failed > 0)
                {
                    // Part of it was not done. That is said as it is, a line a reason, never as a success; what is left stays chosen.
                    var lines = (switched.Failures ?? []).Select(failure => Presentation.SwitchFailure(failure, Sources));
                    Say(error: string.Join('\n', changed > 0 ? lines.Prepend(Done(changed)) : lines));
                    return;
                }
            }
            else
            {
                var channels = (await ChosenNowAsync(lease, ids)).Where(channel => channel.Enabled != enabled).ToArray();
                if (channels.Length > 0)
                {
                    sent = true;
                    Warnings = Presentation.Warnings((await _api.SetEnabledAsync(lease, channels, enabled)).SelectMany(row => row.Warnings ?? []));
                }
                changed = channels.Length;
            }
            // Nothing would change, or changed: say so instead of doing nothing.
            if (changed == 0)
            {
                Say(notice: Text.T(enabled ? "channels.bulk.alreadyOn" : "channels.bulk.alreadyOff"));
                return;
            }
            if (enabled) _ = WarnSharedAsync(whole ? filter.SharingWhenOn() : new() { SharesNumber = true }, whole ? null : ids);
            Selection.Clear();
            Toast?.Invoke(new(AdminTvToastKind.Success, Done(changed)));
        }
        catch (Exception error) when (lease.IsCurrent)
        {
            if (sent && error is (OperationCanceledException or TimeoutException))
            {
                Say(error: Text.T("channels.writeTimeout"));
                return;
            }
            // The edit of chosen channels is all or nothing: one stale row means nothing changed, and the selection stays for another try, each
            // channel read again first. A whole list the server refuses is not switched at all: it stays chosen with its count as it is now, and
            // turning it off is asked about again.
            if (whole && WholeRefusal(error) is { } refusal)
            {
                var page = await FetchAsync();
                lease.ThrowIfRetired();
                pageIsCurrent = page != null;
                if (page is { Counts.Matching: 0 })
                {
                    Selection.LetGoOfWhole();
                    Say(notice: Text.T("live.switch.nothingLeft"));
                }
                else if (enabled) Say(error: refusal);
                else
                {
                    asking = true;
                    AskingOff = new(null, refusal);
                    Raise(AdminTvListChange.Dialogs);
                }
                return;
            }
            if (whole) Selection.LetGoOfWhole();
            Say(error: IsEditConflict(error) ? Text.T("channels.bulk.conflict") : ActionError(error));
        }
        finally
        {
            if (lease.IsCurrent)
            {
                if (!asking && AskingOff != null) EndOff();
                Invalidate(pageIsCurrent);
            }
        }
    });

    /// <summary>
    /// The channels chosen one by one as they are now. A switch needs each one's current state, so the rows that are not on the page are read again
    /// together, and one that is gone is let go. Those kept keep the version they were chosen at, for Delete.
    /// </summary>
    private async Task<IReadOnlyList<AdminTvListChannel>> ChosenNowAsync(MonitorAuthorityLease lease, IReadOnlyList<string> ids)
    {
        var current = Rows.ToDictionary(row => row.Id, StringComparer.Ordinal);
        var away = ids.Where(id => !current.ContainsKey(id)).ToArray();
        if (away.Length > 0)
        {
            var page = await _api.ChannelsAsync(lease, new(), null, AdminTvChannelSelection.Limit, ids: away);
            foreach (var row in page.Items) current[row.Id] = row;
            if (page.Items.Count != away.Length) Selection.Keep(Selection.Chosen.Where(row => current.ContainsKey(row.Id)));
        }
        return [.. ids.Where(current.ContainsKey).Select(id => current[id])];
    }

    /// <summary>
    /// Says, after channels were enabled, how many of them share a number with another that is enabled. Nothing was refused: a read that fails says nothing.
    /// </summary>
    private async Task WarnSharedAsync(AdminTvChannelFilter filter, IReadOnlyList<string>? ids)
    {
        if (Owner is not { IsCurrent: true } owner) return;
        try
        {
            var found = (await _api.ChannelsAsync(owner, filter, null, 1, ids: ids)).Counts.Matching;
            if (found == 0) return;
            Toast?.Invoke(new(AdminTvToastKind.Warning, Text.Counted("channels.shared.warning", found))
            {
                DurationMs = LongToastMs, ActionLabel = Text.T("channels.shared.show"), ShowsShared = true,
            });
        }
        catch (Exception) { }
    }

    // --- Delete --------------------------------------------------------------------

    public void AskDelete()
    {
        if (Working || !OffersActions || !Selection.CanDelete) return;
        DeleteRefusal = null;
        AskingDelete = true;
        Raise(AdminTvListChange.Dialogs);
    }

    public void CloseDelete()
    {
        if (Acting || !AskingDelete) return;
        AskingDelete = false;
        Raise(AdminTvListChange.Dialogs);
    }

    public Task ConfirmDeleteAsync() => !CanConfirmDelete ? Task.CompletedTask : Selection.IsWhole ? DeleteWholeAsync() : DeleteChosenAsync();

    /// <summary>Deletes all the filter keeps, on the server, only while that is the number shown.</summary>
    private Task DeleteWholeAsync() => RunAsync(async lease =>
    {
        StartSaying();
        DeleteRefusal = null;
        var pageIsCurrent = false;
        try
        {
            var result = await _api.DeleteWholeAsync(lease, _filter, Matching);
            AskingDelete = false;
            if (result.Failed > 0)
            {
                Say(error: Stopped(result.Deleted, result.Matched, Text.T("common.actionFailed")) + " " + Text.T("channels.bulk.deleteLeft"));
                return;
            }
            Selection.Clear();
            Toast?.Invoke(new(AdminTvToastKind.Success, Text.Counted("channels.bulk.deleted", result.Deleted)));
        }
        catch (Exception error) when (lease.IsCurrent)
        {
            // Refused, nothing was deleted: the question stays, with the count as it is now.
            var refusal = WholeRefusal(error);
            var page = refusal == null ? null : await FetchAsync();
            lease.ThrowIfRetired();
            pageIsCurrent = page != null;
            if (refusal != null && page is not { Counts.Matching: 0 })
            {
                DeleteRefusal = refusal;
                return;
            }
            AskingDelete = false;
            Selection.LetGoOfWhole();
            if (refusal != null) Say(notice: Text.T("live.switch.nothingLeft"));
            else Say(error: ActionError(error));
        }
        finally { if (lease.IsCurrent) Invalidate(pageIsCurrent); }
    });

    /// <summary>
    /// Deletes the channels chosen one by one, each at the version that was chosen: a newer one may hold a schedule the administrator has never seen.
    /// It stops at the first refusal and says how far it got; the rest stay chosen.
    /// </summary>
    private Task DeleteChosenAsync() => RunAsync(async lease =>
    {
        StartSaying();
        DeleteRefusal = null;
        var targets = Selection.Chosen;
        var removed = 0;
        try
        {
            foreach (var channel in targets)
            {
                await _api.DeleteAsync(lease, channel);
                removed++;
            }
            Selection.Clear();
            AskingDelete = false;
            Toast?.Invoke(new(AdminTvToastKind.Success, Text.Counted("channels.bulk.deleted", removed)));
        }
        catch (Exception error) when (lease.IsCurrent)
        {
            // The version chosen is no longer the channel's: the same try would be refused again, so that channel is let go, to be looked at first.
            var stale = IsEditConflict(error) ? targets[removed] : null;
            var reason = stale != null ? Text.T("channels.bulk.deleteChanged", ("name", stale.Name)) : ActionError(error);
            var stopped = removed == 0 ? Text.T("channels.bulk.deleteNone", ("reason", reason)) : Stopped(removed, targets.Count, reason);
            var left = targets.Skip(removed + (stale != null ? 1 : 0)).ToArray();
            Selection.Keep(left);
            // Nothing deleted: the dialog still describes what Delete would do, so the refusal is said there. After a partial delete its count is
            // wrong, so it closes and the page says what happened.
            if (removed == 0 && left.Length > 0) DeleteRefusal = stopped;
            else
            {
                AskingDelete = false;
                Say(error: left.Length > 0 ? stopped + " " + Text.T("channels.bulk.deleteLeft") : stopped);
            }
        }
        finally { if (lease.IsCurrent) Invalidate(); }
    });

    private static string Stopped(long done, long total, string reason) =>
        Text.T("channels.bulk.deleteStopped", ("done_text", Text.Number(done)), ("total_text", Text.Number(total)), ("reason", reason));

    public async Task<bool> CreateGenreChannelAsync(string name, string genre)
    {
        if (Working || string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(genre)) return false;
        var created = false;
        await RunAsync(async lease =>
        {
            StartSaying();
            try
            {
                var channel = await _api.CreateGenreChannelAsync(lease, name, genre);
                created = true;
                ChannelsMade(channel.Warnings ?? []);
                Toast?.Invoke(new(AdminTvToastKind.Success, Text.T("setup.created", ("name", channel.Name))));
            }
            catch (Exception error) when (lease.IsCurrent)
            {
                if (error is OperationCanceledException or TimeoutException)
                {
                    Say(error: Text.T("channels.writeTimeout"));
                    Invalidate();
                }
                else Say(error: IsLimitReached(error) ? Text.T("channels.limitReached") : ActionError(error));
            }
        });
        return created;
    }

    // --- Duplicate -----------------------------------------------------------------

    /// <summary>A copy, off and under the next free number. Its id, for its page to be opened; null when none was made.</summary>
    public async Task<string?> DuplicateAsync(AdminTvListChannel channel)
    {
        if (Working || channel.Live != null) return null;
        string? made = null;
        await RunAsync(async lease =>
        {
            StartSaying();
            try
            {
                var copy = await _api.DuplicateAsync(lease, channel.Id);
                made = copy.Id;
                Invalidate();
                Toast?.Invoke(new(AdminTvToastKind.Success, Text.T("builder.list.duplicated", ("name", copy.Name))));
            }
            catch (Exception error) when (lease.IsCurrent)
            {
                Say(error: IsLimitReached(error) ? Text.T("channels.limitReached") : ActionError(error));
            }
        });
        return made;
    }
}
