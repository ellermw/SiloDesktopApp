using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using Presentation = SiloPlayer.Core.Services.Admin.AdminTvSourceChannelsPresentation;
using Text = SiloPlayer.Core.Services.Admin.AdminTvSourceChannelsText;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>The question before channels of a source are turned off.</summary>
/// <param name="Ids">The channels by id, or null for everything the filter keeps.</param>
/// <param name="Clears">They were picked, not switched in their row: they are let go of once it is done.</param>
/// <param name="Error">Why the last try switched nothing.</param>
public sealed record AdminTvSourceOffQuestion(IReadOnlyList<string>? Ids, bool Clears, string? Error = null);

/// <summary>What is chosen, enabling and disabling it, the line about guides, and the dialogs (WebUI <c>SourceChannelsPanel</c>, <c>turnOff.ts</c>).</summary>
public sealed partial class AdminTvSourceChannelsController
{
    /// <summary>Up to this many channels picked by hand are turned off without a question, while nobody watches one.</summary>
    private const int PickedFreely = 10;
    /// <summary>A server slow to say who is watching is not waited for: the question says that it is still checking.</summary>
    private static readonly TimeSpan AskAfter = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan WatchingAgain = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan WatchingAfterFailure = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan SettingsAgain = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan CollectionsFresh = TimeSpan.FromSeconds(30);
    /// <summary>A toast that offers something to do stays long enough to look at the list.</summary>
    private const int LongToastMs = 15_000;

    // One switch at a time: a second press while one runs does nothing, also in the same moment.
    private bool _acting;
    private bool _deciding;
    private (string Id, bool On)? _turning;
    private AdminTvListSettings? _settings;
    private DateTimeOffset _settingsReadAt;
    private CancellationTokenSource? _watching;
    private CancellationTokenSource? _following;
    private bool? _guideDue;
    private long _guideGeneration;
    private bool _matchWanted;
    private IReadOnlyList<AdminTvListCollection>? _collections;
    private DateTimeOffset? _collectionsReadAt;

    // --- Choosing -------------------------------------------------------------------------

    /// <summary>What is chosen. It can be changed while a switch runs: what is ticked meanwhile stays ticked after it.</summary>
    public AdminTvSourceChannelChoice Choice { get; } = new();

    /// <summary>A switch runs, or is being decided: no other starts.</summary>
    public bool Working => _acting || _deciding;
    public bool IsChosen(AdminTvSourceChannel channel) => Choice.Contains(channel.ChannelId);
    /// <summary>How many channels are chosen in all.</summary>
    public long ChosenCount => Choice.IsWhole ? Total ?? 0 : Choice.Count;
    public int ChosenOnPage => Choice.CountOn(Rows);
    /// <summary>Picked channels on another page or outside the filter: the actions still take them.</summary>
    public int ChosenElsewhere => Choice.IsWhole ? 0 : Choice.Count - ChosenOnPage;
    /// <summary>Rows can be ticked: the ones shown are the ones asked for.</summary>
    public bool CanChoose => !IsPending;
    /// <summary>More channels match than the page shows, so all of them can be chosen as one.</summary>
    public bool OffersWhole => !Choice.IsWhole && Settled && Rows.Count > 0 && Total > Rows.Count;
    /// <summary>Something is chosen, and the list on screen is the one that was asked for.</summary>
    public bool OffersActions => ChosenCount > 0 && (Choice.IsWhole ? Settled && !CountFailed : !IsPending);
    /// <summary>A whole choice is not a list of ids, so it cannot be added to a collection.</summary>
    public bool OffersCollect => OffersActions && !Choice.IsWhole;
    /// <summary>What a whole choice covers, by what narrows the list: the group, the state and the search. Empty for any other choice.</summary>
    public IReadOnlyList<string> WholeParts
    {
        get
        {
            if (!Choice.IsWhole) return [];
            var parts = new List<string> { Group ?? Text.T("live.channels.allGroups") };
            if (State != AdminTvSourceChannelState.All) parts.Add(Presentation.StateText(State));
            if (_filter.Search.Length > 0) parts.Add(_filter.Search);
            return parts;
        }
    }

    /// <summary>What the bar says of the choice, or of what the page shows; null while the list is on its way.</summary>
    public string? CountText => ChosenCount > 0 ? Text.Counted("channels.bulk.selected", ChosenCount)
        : CountFailed ? "" : Settled ? AdminTvChannelsPresentation.ShownText(RowsBefore, Rows.Count, Total ?? 0) : null;

    /// <summary>One row, or with <paramref name="extend"/> every row from the last one ticked.</summary>
    public void ChooseRow(AdminTvSourceChannel channel, bool on, bool extend)
    {
        if (!CanChoose) return;
        Choice.ChooseRow(Rows, channel.ChannelId, on, extend);
        Raise();
    }

    /// <summary>"Select all shown": ticks the page, or lets go of it. A whole choice is let go of altogether.</summary>
    public void ChoosePage(bool on)
    {
        if (!Settled) return;
        if (Choice.IsWhole) Choice.Clear();
        else Choice.Choose(Rows, Rows, on);
        Raise();
    }

    public void ChooseWhole()
    {
        if (!OffersWhole) return;
        Choice.ChooseWhole(_filter);
        Raise();
    }

    public void ClearChosen()
    {
        Choice.Clear();
        if (AskingOff is { Ids: null }) CloseOff();
        Raise();
    }

    // --- Enable and disable ----------------------------------------------------------------

    /// <summary>What a row's switch shows: where the administrator put it while that is being done, else what the server says.</summary>
    public bool IsOn(AdminTvSourceChannel channel) => _turning is { } turning && turning.Id == channel.ChannelId ? turning.On : channel.Enabled;

    /// <summary>One channel by its own switch.</summary>
    public Task SetOnAsync(AdminTvSourceChannel channel, bool on)
    {
        // As it is now: the row pressed can be one draw behind the switch that just ended.
        channel = Rows.FirstOrDefault(row => row.ChannelId == channel.ChannelId) ?? channel;
        if (Working || IsPending || on == channel.Enabled)
        {
            // The switch goes back to what is so.
            Raise();
            return Task.CompletedTask;
        }
        _turning = (channel.ChannelId, on);
        return on ? SwitchAsync([channel.ChannelId], true, clears: false) : TurnOffAsync([channel.ChannelId], everything: false, clears: false);
    }

    /// <summary>Turns on what is chosen.</summary>
    public Task EnableAsync() => OffersActions ? SwitchAsync(Choice.IsWhole ? null : Choice.Ids, true, clears: true) : Task.CompletedTask;

    /// <summary>Turns off what is chosen, or asks first.</summary>
    public Task DisableAsync()
    {
        if (Working || !OffersActions) return Task.CompletedTask;
        // The count belongs to the filter, not to the displayed cursor. Even one remaining match needs the server's count guard.
        if (Choice.IsWhole)
        {
            Ask(new(null, Clears: true));
            return Task.CompletedTask;
        }
        // Every row there is, picked by hand, is the whole list all the same.
        var everything = ChosenOnPage == Rows.Count && _cursors.Count == 0 && Page?.NextCursor == null;
        return TurnOffAsync(Choice.Ids, everything, clears: true);
    }

    /// <summary>
    /// Turns channels off by id, or asks first. It goes by what is turned off, however it was chosen: everything a list keeps, more than a handful,
    /// or a channel someone is watching.
    /// </summary>
    private async Task TurnOffAsync(IReadOnlyList<string> ids, bool everything, bool clears)
    {
        if (Working || !_owner.IsCurrent) return;
        _deciding = true;
        Raise();
        bool asks;
        AdminTvListStreams? streams = null;
        try { (asks, streams) = ids.Count > PickedFreely || (everything && ids.Count > 1) ? (true, null) : await SomeoneWatchesAsync(ids); }
        finally { _deciding = false; }
        if (_disposed || !_owner.IsCurrent) return;
        if (!asks) await SwitchAsync(ids, false, clears);
        else
        {
            // Nothing is switched yet: a row's switch goes back.
            _turning = null;
            Ask(new(ids, clears), streams);
        }
    }

    /// <summary>Whether someone watches one of these channels now, read at this moment. When it cannot be, the question is asked, and says so.</summary>
    private async Task<(bool Asks, AdminTvListStreams? Streams)> SomeoneWatchesAsync(IReadOnlyList<string> ids)
    {
        using var reading = new CancellationTokenSource();
        var read = ReadStreamsAsync(reading.Token);
        try
        {
            if (await Task.WhenAny(read, Task.Delay(AskAfter, _time, reading.Token)) != read)
            {
                _ = LetGoAsync(read);
                return (true, null);
            }
            var streams = await read;
            return (Watched(streams).Intersect(ids, StringComparer.Ordinal).Any(), streams);
        }
        catch (Exception) { return (true, null); }
        finally { reading.Cancel(); }
    }

    private static async Task LetGoAsync(Task read)
    {
        try { await read; } catch (Exception) { }
    }

    /// <summary>Who is watching what. Nobody is while live channels are off, or on a server that has none: it is not asked then.</summary>
    private async Task<AdminTvListStreams> ReadStreamsAsync(CancellationToken ct)
    {
        if (_settings is not { Enabled: true, LiveEnabled: true } && _time.GetUtcNow() - _settingsReadAt >= SettingsAgain) await ReadSettingsAsync(ct);
        if (_settings is { } settings && !(settings.Enabled && settings.LiveEnabled) && _time.GetUtcNow() - _settingsReadAt < SettingsAgain) return new();
        try { return await _api.Lineup.StreamsAsync(_owner, ct); }
        catch (Exception error) when (AdminTvChannelsPresentation.IsNotInBuild(error)) { return new(); }
    }

    private async Task ReadSettingsAsync(CancellationToken ct = default)
    {
        try
        {
            _settings = await _api.Lineup.SettingsAsync(_owner, ct);
            _settingsReadAt = _time.GetUtcNow();
        }
        // Not known whether live channels are on: who is watching is asked all the same.
        catch (Exception) { }
    }

    private static IEnumerable<string> Watched(AdminTvListStreams streams) => streams.Viewers.Where(viewer => viewer.State != "ended").Select(viewer => viewer.ChannelId);

    public AdminTvSourceOffQuestion? AskingOff { get; private set; }
    /// <summary>How many channels the question is about.</summary>
    public long AskingOffCount => AskingOff?.Ids?.Count ?? Total ?? 0;
    public string AskingOffTitle => Text.Counted("live.switch.channelsOffTitle", AskingOffCount);
    public string AskingOffDescription => AdminTvChannelsPresentation.OffDescription(AskingOffCount, WatchingState, Watching);
    /// <summary>Drawn as destructive unless it is known that nobody is watching.</summary>
    public bool IsOffDestructive => WatchingState != AdminTvWatchingState.Known || Watching > 0;
    public AdminTvWatchingState WatchingState { get; private set; }
    /// <summary>How many viewers turning the channels off would disconnect, once known.</summary>
    public int Watching { get; private set; }
    /// <summary>The write the question is about runs: it stays until that is answered.</summary>
    public bool IsSwitching => _acting;
    /// <summary>The count of a whole list is the promise: none is made while it is read again.</summary>
    public bool CanConfirmOff => AskingOff != null && !Working && (AskingOff.Ids != null || (Choice.Whole == _filter && Total > 0 && !_reading.ContainsKey(_asked with { Cursor = null })));

    public Task ConfirmOffAsync() => CanConfirmOff ? SwitchAsync(AskingOff!.Ids, false, AskingOff.Clears) : Task.CompletedTask;

    public void CloseOff()
    {
        if (_acting || AskingOff == null) return;
        EndOff();
        Raise();
    }

    private void EndOff()
    {
        AskingOff = null;
        Cancel(ref _watching);
    }

    private void Ask(AdminTvSourceOffQuestion question, AdminTvListStreams? streams = null)
    {
        AskingOff = question;
        Cancel(ref _watching);
        WatchingState = AdminTvWatchingState.Checking;
        Watching = 0;
        // What was just read answers at once.
        if (question.Ids is { } ids && streams != null) Know(streams, ids);
        Raise();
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
        using var loop = new CancellationTokenSource();
        _watching = loop;
        try
        {
            while (_owner.IsCurrent)
            {
                var wait = WatchingAgain;
                if (!known)
                {
                    try
                    {
                        var streams = await ReadStreamsAsync(loop.Token);
                        var among = ids ?? await WatchedOfListAsync(streams, loop.Token);
                        if (!ReferenceEquals(_watching, loop)) return;
                        Know(streams, among);
                    }
                    catch (Exception) when (!loop.IsCancellationRequested)
                    {
                        wait = WatchingAfterFailure;
                        WatchingState = AdminTvWatchingState.Unknown;
                    }
                    Raise();
                }
                known = false;
                await Task.Delay(wait, _time, loop.Token);
                await WhenShownAsync(loop.Token);
            }
        }
        catch (Exception) when (loop.IsCancellationRequested) { }
        finally { if (ReferenceEquals(_watching, loop)) _watching = null; }
    }

    /// <summary>Which of the channels being watched now the filter keeps. A source plays few channels at once, so each is looked up.</summary>
    private async Task<IReadOnlyList<string>> WatchedOfListAsync(AdminTvListStreams streams, CancellationToken ct)
    {
        var filter = _filter;
        var pages = await Task.WhenAll(Watched(streams).Distinct(StringComparer.Ordinal).Select(id => _api.PageAsync(_owner, SourceId, filter, 1, channelId: id, ct: ct)));
        return [.. pages.SelectMany(page => page.Items).Select(row => row.ChannelId)];
    }

    /// <summary>
    /// Turns channels on or off through the source's switch: some by id, or (null) everything the filter keeps, as that, in as few writes as it
    /// takes.
    /// </summary>
    private async Task SwitchAsync(IReadOnlyList<string>? ids, bool enabled, bool clears)
    {
        var (filter, total) = (_filter, Total);
        if (_disposed || Working || (ids == null && total == null)) return;
        using var write = CaptureWrite(_owner);
        if (write == null) return;
        _acting = true;
        Raise();
        var asking = false;
        var changed = 0L;
        var confirmed = 0;
        string Result() => Text.Counted(enabled ? "live.channels.turnedOn" : "live.channels.turnedOff", changed);
        try
        {
            if (ids == null)
            {
                changed = (await _api.SwitchWholeAsync(write, SourceId, enabled, filter, total!.Value)).Changed;
                if (!write.IsCurrent) return;
                WriteEnabled((query, _) => query.Filter == filter && !_pages[query].Stale && !_reading.ContainsKey(query), enabled);
                if (clears) Choice.LetGoOfWhole(filter);
                if (enabled && changed > 0) GuideDue();
            }
            else foreach (var part in ids.Chunk(AdminTvSourceChannelsApi.SwitchLimit))
            {
                // A successful request is committed even if the next one never answers.
                var reply = await _api.SwitchAsync(write, SourceId, enabled, part);
                if (!write.IsCurrent) return;
                confirmed += part.Length;
                changed += reply.Changed;
                var sent = part.ToHashSet(StringComparer.Ordinal);
                WriteEnabled((_, row) => sent.Contains(row.ChannelId), enabled);
                if (clears) Choice.LetGo(part);
                if (enabled && reply.Changed > 0) GuideDue();
                if (confirmed < ids.Count) Raise();
            }
            if (_disposed || clears || changed == 0) Say(AdminTvToastKind.Success, Result());
        }
        catch (Exception error)
        {
            if (!write.IsCurrent) return;
            // A whole choice the server refuses is not switched at all: it stays chosen with its count as it is now, and turning it off is asked
            // about again.
            if (ids != null || WholeRefusal(error) is not { } refusal)
            {
                if (ids == null) Choice.LetGoOfWhole(filter);
                var reason = error is OperationCanceledException or TimeoutException ? Text.T("channels.writeTimeout") : AdminTvChannelsPresentation.ErrorText(error);
                if (ids != null && confirmed > 0)
                {
                    var refused = error is ApiException { StatusCode: >= 400 and < 500 and not 408 };
                    reason = Text.T(refused ? "live.channels.partialRefusal" : "live.channels.partialUnknown",
                        ("result", Result()), ("confirmed", Text.Number(confirmed)), ("total", Text.Number(ids.Count)), ("reason", reason));
                }
                Say(AdminTvToastKind.Error, reason);
            }
            else
            {
                var left = _disposed ? null : (await RecountAsync(filter))?.Matching;
                if (!write.IsCurrent) return;
                if (left == 0)
                {
                    Choice.LetGoOfWhole(filter);
                    Say(AdminTvToastKind.Success, Text.T("live.switch.nothingLeft"));
                }
                else if (!_disposed && !enabled && Choice.Whole == filter)
                {
                    asking = true;
                    Ask(new(null, Clears: true, refusal));
                }
                // Nothing is asked about a choice that could not be counted again, or is no longer made.
                else Say(AdminTvToastKind.Error, refusal);
            }
        }
        finally
        {
            _acting = false;
            _turning = null;
            if (!asking) EndOff();
        }
        if (!_disposed && enabled && changed > 0) _ = WarnSharedAsync(ids is { Count: <= AdminTvChannelSelection.Limit } ? ids : null);
        ReadAgain();
        Raise();
    }

    /// <summary>Counts the list again, on the server.</summary>
    private async Task<AdminTvSourceChannelPage?> RecountAsync(AdminTvSourceChannelFilter filter)
    {
        if (!_disposed && _filter == filter) return await FetchAsync(new(filter, null));
        try { return await _api.PageAsync(_owner, SourceId, filter, 1); }
        catch (Exception) { return null; }
    }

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

    /// <summary>Says, after channels were enabled, how many of them share a number with another that is enabled. A read that fails says nothing.</summary>
    private async Task WarnSharedAsync(IReadOnlyList<string>? ids)
    {
        try
        {
            var found = (await _api.Lineup.ChannelsAsync(_owner, new() { SourceId = SourceId, SharesNumber = true }, null, 1, ids: ids)).Counts.Matching;
            if (found == 0 || !_owner.IsCurrent) return;
            Toast?.Invoke(new(AdminTvToastKind.Warning, Text.Counted("channels.shared.warning", found))
            {
                DurationMs = LongToastMs, ActionLabel = Text.T("channels.shared.show"), ShowsShared = true,
            });
        }
        catch (Exception) { }
    }

    private void Say(AdminTvToastKind kind, string message) => Toast?.Invoke(new(kind, message));

    // A dialog normally shows its own error, but navigation has closed it.
    private void ReportIfLeft(string message)
    {
        if (_disposed) Say(AdminTvToastKind.Error, message);
    }

    // --- The line about guides ------------------------------------------------------------------

    /// <summary>The guide sources a refresh can read: on, and with an address.</summary>
    private IReadOnlyList<AdminTvSourceChannelsGuide> Refreshable => [.. Guides.Where(guide => guide.Enabled && guide.ConfigPresent)];

    /// <summary>What is said of the channels no guide covers; null when there are none, or no guide that could cover them.</summary>
    public AdminTvGuideAdvice? Advice => !IsEmpty && Source.UnmappedCount > 0 && Refreshable is { Count: > 0 } guides
        ? AdminTvGuideAdvice.For(guides, _guideDue ?? AdminTvGuideAdvice.IsUnseen(Source, guides)) : null;

    public string? AdviceText => Advice switch
    {
        null => null,
        { Trouble: { } guide } => Text.Counted("live.channels.guideTrouble", Source.UnmappedCount, ("guide", guide.Name)),
        { Kind: AdminTvGuideAdviceKind.Behind } => Text.Counted("live.channels.guideBehind", Source.UnmappedCount),
        _ => Text.Counted("live.channels.guideRead", Source.UnmappedCount),
    };

    public bool OffersUnmatched => State != AdminTvSourceChannelState.NoGuide;
    /// <summary>The guides are being read.</summary>
    public bool IsRefreshingGuides => _following != null;

    /// <summary>A refresh started on the page ended and added channels: they wait for a guide read.</summary>
    public void ChannelsAdded()
    {
        GuideDue();
        Raise();
    }

    private void GuideDue()
    {
        ++_guideGeneration;
        _guideDue = true;
    }

    /// <summary>The source was just added: its guides are read once, without being asked, as soon as there is something to match.</summary>
    public void MatchNow()
    {
        _matchWanted = true;
        MatchOnce();
    }

    private void MatchOnce()
    {
        if (!_matchWanted || Source.UnmappedCount == 0 || Refreshable.Count == 0) return;
        _matchWanted = false;
        _ = RefreshGuidesAsync();
    }

    /// <summary>Reads every guide source that is on, waits until that is done, and reads the channels again.</summary>
    public async Task RefreshGuidesAsync()
    {
        if (_disposed || _following != null || !_owner.IsCurrent || Refreshable is not { Count: > 0 } guides) return;
        using var following = new CancellationTokenSource();
        var generation = _guideGeneration;
        _following = following;
        Raise();
        try
        {
            var jobs = await Task.WhenAll(guides.Select(guide => AdminTvGuideRefresh.RunAsync(_api, _owner, guide.Id, _time, following.Token)));
            if (following.IsCancellationRequested || !_owner.IsCurrent) return;
            // A held refresh succeeds and publishes nothing: the guide is as it was.
            var held = jobs.Select(job => job?.Held).OfType<AdminTvGuideRefreshHeld>().ToArray();
            if (jobs.Any(job => job is not { Succeeded: true })) Say(AdminTvToastKind.Error, Text.T("live.channels.guideRefreshFailed"));
            else if (held.Length == 0)
            {
                _guideDue = generation != _guideGeneration || !guides.Select(g => g.Id).ToHashSet().SetEquals(Refreshable.Select(g => g.Id));
                Say(AdminTvToastKind.Success, Text.T("live.channels.guideRefreshed"));
            }
            foreach (var read in held) Say(AdminTvToastKind.Warning, Presentation.HeldText(read));
        }
        catch (Exception) when (following.IsCancellationRequested) { return; }
        finally { if (ReferenceEquals(_following, following)) _following = null; }
        ReadAgain();
        Raise();
    }

    // --- Matching and editing one channel -----------------------------------------------------------

    /// <summary>The open guide picker, or null.</summary>
    public AdminTvGuidePickerModel? Picker { get; private set; }
    private int _pickerRow;

    /// <summary>Opens the guide picker of a channel. The one open before is closed.</summary>
    public AdminTvGuidePickerModel? OpenPicker(AdminTvSourceChannel channel)
    {
        if (_disposed || !CanMatch || IsPending) return null;
        Picker?.Dispose();
        _pickerRow = Rows.TakeWhile(row => row.ChannelId != channel.ChannelId).Count();
        var picker = Picker = new(_offers, AdminTvGuideTarget.Of(channel), Guides);
        picker.Toast += toast => Toast?.Invoke(toast);
        picker.Written += written =>
        {
            // A pick that lands after its picker was closed and opened again leaves the newer opening open.
            if (written != null && ReferenceEquals(Picker, picker)) ClosePicker();
            Mapped(written);
        };
        picker.Open();
        Raise();
        return picker;
    }

    public void ClosePicker()
    {
        if (Picker is not { } picker) return;
        Picker = null;
        picker.Dispose();
        Raise();
    }

    /// <summary>An open picker goes on with the channel as it was read now, so that the next pick carries its new validator.</summary>
    private void FollowPicker()
    {
        if (Picker is not { } picker) return;
        // The flyout belongs to this row view. Never leave it on a recycled anchor.
        if (Rows.ElementAtOrDefault(_pickerRow) is { } row && row.ChannelId == picker.Target.ChannelId)
        {
            if (!IsPending && !_reading.ContainsKey(_asked)) picker.Follow(AdminTvGuideTarget.Of(row), Guides);
        }
        else
        {
            ClosePicker();
            Say(AdminTvToastKind.Warning, picker.Error ?? Text.T("live.suggest.changed"));
        }
    }

    /// <summary>After a match was chosen by hand: its programs come with the next guide read.</summary>
    private void Mapped(AdminTvSourceChannel? written)
    {
        if (_disposed) return;
        if (written != null) Write(written);
        GuideDue();
        ReadAgain();
        Raise();
    }

    /// <summary>The channel being edited, or null.</summary>
    public AdminTvSourceChannelEditor? Editing { get; private set; }

    public void Edit(AdminTvSourceChannel channel)
    {
        if (_disposed || IsPending || Editing != null) return;
        var editor = Editing = new(_offers, SourceId, channel, Guides, Source.NumberMode);
        editor.Failed += ReportIfLeft;
        editor.Saved += () =>
        {
            Say(AdminTvToastKind.Success, Text.T("live.channel.saved"));
            EndEdit(editor);
            Mapped(null);
        };
        editor.Open();
        Raise();
    }

    public void CloseEdit()
    {
        if (Editing is not { IsSaving: false } editor) return;
        EndEdit(editor);
        if (editor.HasWritten) Mapped(null);
        else
        {
            // A conflict can change filtered membership even when none of our edits landed.
            if (editor.IsGone || editor.ChangedElsewhere != null) ReadAgain();
            Raise();
        }
    }

    private void EndEdit(AdminTvSourceChannelEditor editor)
    {
        if (ReferenceEquals(Editing, editor)) Editing = null;
        editor.Dispose();
    }

    // --- Collections ------------------------------------------------------------------------------------

    /// <summary>The dialog that makes a collection of the chosen group, or null.</summary>
    public AdminTvGroupCollection? Making { get; private set; }
    /// <summary>The dialog that adds what is chosen to a collection, or null.</summary>
    public AdminTvSourceCollect? Collecting { get; private set; }

    public void AskGroupCollection()
    {
        if (_disposed || Making != null || Group is not { } group) return;
        var making = Making = new(_api, _owner, SourceId, group);
        making.Failed += ReportIfLeft;
        making.Made += collection =>
        {
            Making = null;
            Say(AdminTvToastKind.Success, Text.T("live.groupCollection.made", ("name", collection.Name)));
            ReadAgain();
            Raise();
        };
        Raise();
    }

    public void CloseGroupCollection()
    {
        if (Making is not { IsSaving: false }) return;
        Making = null;
        Raise();
    }

    public void AskCollect()
    {
        if (_disposed || Working || Collecting != null || !OffersCollect) return;
        if (Choice.Count > AdminTvChannelsApi.IdsLimit)
        {
            Say(AdminTvToastKind.Error, Text.T("collections.channelLimit", ("limit", Text.Number(AdminTvChannelsApi.IdsLimit))));
            return;
        }
        var fresh = _collectionsReadAt is { } at && _time.GetUtcNow() - at < CollectionsFresh;
        var collecting = Collecting = new(_api.Lineup, _owner, Choice.Ids, _collections, read =>
        {
            _collections = read;
            _collectionsReadAt = _time.GetUtcNow();
        });
        collecting.Failed += ReportIfLeft;
        collecting.Added += (collection, added) =>
        {
            Collecting = null;
            Choice.Clear();
            Say(AdminTvToastKind.Success, Text.Counted("live.collect.added", added, ("name", collection.Name)));
            ReadAgain();
            Raise();
        };
        if (!fresh) _ = collecting.ReadAsync();
        Raise();
    }

    public void CloseCollect()
    {
        if (Collecting is not { IsSaving: false }) return;
        Collecting.Close();
        Collecting = null;
        Raise();
    }

    // --- Whether the window shows the page ------------------------------------------------------------------

    private TaskCompletionSource? _shownAgain;

    /// <summary>Whether the window shows the page. What is read again by itself waits while it does not.</summary>
    public bool Shown
    {
        get => _shownAgain == null;
        set
        {
            if (value == Shown) return;
            var waiting = _shownAgain;
            _shownAgain = value ? null : new(TaskCreationOptions.RunContinuationsAsynchronously);
            waiting?.TrySetResult();
        }
    }

    private Task WhenShownAsync(CancellationToken ct) => _shownAgain?.Task.WaitAsync(ct) ?? Task.CompletedTask;
}
