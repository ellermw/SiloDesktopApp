using System.Text.Json.Nodes;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Models.Collections;
using SiloPlayer.Core.Services.Tv;
using Draft = SiloPlayer.Core.Services.Admin.AdminTvScheduleDraft;
using Text = SiloPlayer.Core.Services.Admin.AdminTvScheduleText;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>
/// The schedule section of a virtual channel's page, without its drawing (WebUI <c>ChannelPlaysPanel</c> and its fields, with the rule's part of
/// <c>AdminTvChannelEditor</c>): the draft of what the channel plays and how, what it is made from, and its live preview. The page saves; this owns the
/// draft, and says what a save would send.
/// <para>It belongs to one page and one thread: call it from the page's, and its answers come back there. It lives as long as the page's lease.</para>
/// </summary>
public sealed partial class AdminTvScheduleController : IAdminTvScheduleDraft
{
    private readonly AdminTvScheduleApi _api;
    private readonly MonitorAuthorityLease _owner;
    private readonly TimeProvider _time;
    private readonly CancellationTokenSource _life;
    // The shuffle order of a first rule, drawn here so that the preview shows the order the save stores.
    private readonly long _firstSeed;
    private readonly AdminTvSchedulePreset _start;
    private AdminTvStoredRule? _stored;
    private IReadOnlyDictionary<string, string> _refusals = new Dictionary<string, string>();
    private string? _channelId;
    private bool _airing;
    private int _guideMin;
    private bool _changes;
    private string _dateOrder;
    private bool _started;
    private bool _firstPreview = true;
    private bool _refreshAfterLibraryRead;
    private bool _disposed;

    /// <param name="channelId">The channel, once it exists: the preview goes on from what it airs.</param>
    /// <param name="airing">The stored channel is on, with files found for it, and past its start: its shows have begun.</param>
    /// <param name="preset">Where a new channel starts. It says nothing of one that exists.</param>
    /// <param name="times">The viewer's zone and way of writing times, for the preview's row.</param>
    public AdminTvScheduleController(AdminTvScheduleApi api, MonitorAuthorityLease owner, string? channelId, JsonObject? storedRule, bool airing, string? preset,
        LiveTimeText times, TimeProvider? time = null, long? firstSeed = null)
    {
        (_api, _owner, _channelId, _airing, _time) = (api, owner, channelId, airing, time ?? TimeProvider.System);
        _life = CancellationTokenSource.CreateLinkedTokenSource(owner.Token);
        _firstSeed = firstSeed ?? Draft.RandomSeed();
        _start = AdminTvSchedulePreset.Of(channelId == null ? preset : null);
        _stored = AdminTvStoredRule.From(storedRule);
        Rule = channelId == null && _stored == null ? _start.Rule : Draft.Of(_stored);
        _changes = Rule.Changes(_stored);
        _dateOrder = Draft.IsByDate(Rule.Ordering) ? Rule.Ordering : Draft.OldestFirst;
        Preview = new((body, ct) => _api.PreviewAsync(_owner, body, ct), times, _time);
    }

    /// <summary>
    /// Something a save, the save bar or the page's leave question depends on may have changed. Raised for every edit, and when an answer says more of
    /// what is picked.
    /// </summary>
    public event Action? Changed;

    /// <summary>Something the section draws changed, the preview aside: it has an event of its own. Raised before <see cref="Changed"/>.</summary>
    public event Action? Drawn;

    public AdminTvSchedulePreviewer Preview { get; }

    /// <summary>What is chosen now.</summary>
    public AdminTvScheduleDraft Rule { get; private set; }

    /// <summary>Goes up when the filter was replaced by anything but <see cref="SetFilter"/>: the rule editor then loads a copy of it again.</summary>
    public int FilterRevision { get; private set; }

    /// <summary>A save runs: its answer replaces the inputs, so they are off.</summary>
    public bool IsBusy { get; private set; }

    /// <summary>Where focus goes on a new channel, and whether the picker opens with synced lists first.</summary>
    public AdminTvPresetFocus StartsAt => _start.Focus;
    public bool ListsFirst => _start.ListsFirst;

    /// <summary>
    /// Reads the libraries, the collections and the names of the shows, and asks for the preview. What another page read a moment ago is there at once.
    /// Call <see cref="SetGuideMin"/> before it: nothing is asked for until then.
    /// </summary>
    public void Start()
    {
        if (_started || _disposed) return;
        _ = ReadLibrariesAsync(again: Rule.Filter.LibraryIds.Count > 0);
        _ = ReadCollectionsAsync(again: false);
        // Collections that were there at once have their say in the first preview, which waits for nothing.
        _started = true;
        ReadTitles();
        AskPreview();
    }

    // --- What the page saves ----------------------------------------------------------------------------------------------

    /// <summary>A save would change the stored rule. A rule in the earlier shape that plays nothing until it is saved again is offered for that at once.</summary>
    public bool Dirty => _changes || NeedsResave;
    /// <summary>For a channel not created yet: the draft differs from what its preset started with.</summary>
    public bool Touched => !Rule.SameAs(_start.Rule);
    public bool SelectsNothing => Rule.SelectsNothing;
    /// <summary>"Collection order" is chosen and the picks are known not to allow it.</summary>
    public bool OrderUnavailable => Rule.Ordering == Draft.CollectionOrder && Rule.AllowsCollectionOrder(Collections) == false;
    /// <summary>The channel plays nothing until its rule is stored again (<c>builder.plays.needsResave</c>).</summary>
    public bool NeedsResave => _stored?.PlaysNothingUntilSaved(Collections) == true;

    /// <summary>The body of the rule to store, or null while checking libraries or when nothing can play.</summary>
    public JsonObject? WriteBody() => Rule.SelectsNothing || PendingLibraries != null || AllLibrariesGone ? null : WithoutGoneLibraries(Rule).WriteBody(_stored, _firstSeed);

    /// <summary>The channel was read or written: its rule is the baseline now and nothing is unsaved.</summary>
    public void Adopt(string channelId, JsonObject? storedRule, bool airing)
    {
        (_channelId, _airing, _stored) = (channelId, airing, AdminTvStoredRule.From(storedRule));
        Take(Draft.Of(_stored), saved: true);
    }

    /// <summary>Back to what is stored; for a channel not created yet, to what it started with.</summary>
    public void Discard() => Take(_channelId == null && _stored == null ? _start.Rule : Draft.Of(_stored));

    /// <summary>After a conflict: the latest rule, with the administrator's own edits kept.</summary>
    public AdminTvScheduleCarried Rebase(JsonObject? latestRule, bool airing)
    {
        var latest = AdminTvStoredRule.From(latestRule);
        var carried = Rule.CarryOver(_stored, latest);
        (_stored, _airing) = (latest, airing);
        Take(carried.Draft, saved: true, refreshLibraries: true);
        return carried;
    }

    AdminTvScheduleRebased IAdminTvScheduleDraft.Rebase(JsonObject? latestRule, bool airing)
    {
        var carried = Rebase(latestRule, airing);
        return new(carried.Updated, carried.Kept, carried.Overwrites);
    }

    /// <summary>The channel's minimum guide duration as it is typed: short programs merge in the preview as its guide merges them.</summary>
    public void SetGuideMin(int seconds)
    {
        if (_guideMin == seconds) return;
        _guideMin = seconds;
        AskPreview();
    }

    /// <summary>Refusals of the last save by rule member, without the <c>body.</c> or <c>schedule_rule.</c> prefix. The page takes them back once the rule is another.</summary>
    public void ShowRefusals(IReadOnlyDictionary<string, string> refusals)
    {
        _refusals = refusals;
        Drawn?.Invoke();
    }

    public void SetBusy(bool busy)
    {
        if (IsBusy == busy) return;
        IsBusy = busy;
        Drawn?.Invoke();
    }

    // --- The edits. They are ignored while a save runs --------------------------------------------------------------------------

    private void Edit(AdminTvScheduleDraft rule)
    {
        if (IsBusy || _disposed) return;
        Rule = rule;
        Settle();
    }

    /// <summary>A rule that came from elsewhere than the controls: the editor of the filter has to follow it.</summary>
    private void Take(AdminTvScheduleDraft rule, bool saved = false, bool refreshLibraries = false)
    {
        if (_disposed) return;
        if (!Rule.SameFilter(rule)) FilterRevision++;
        // A readback or discard can introduce libraries created after our last list.
        refreshLibraries |= !Rule.Filter.LibraryIds.SequenceEqual(rule.Filter.LibraryIds);
        Rule = rule;
        if (_started && refreshLibraries && Rule.Filter.LibraryIds.Count > 0)
        {
            _libraryRead++;
            _confirmedLibraries = null;
            _ = ReadLibrariesAsync(again: true);
        }
        Settle(saved);
    }

    private void Settle(bool saved = false)
    {
        _changes = Rule.Changes(_stored);
        if (Draft.IsByDate(Rule.Ordering)) _dateOrder = Rule.Ordering;
        ReadTitles();
        AskPreview(saved);
        Raise();
    }

    /// <summary>The rules as the editor holds them now. It keeps changing its own copy; this takes another.</summary>
    public void SetFilter(QueryDefinition filter)
    {
        var draft = Rule with { Filter = Draft.Copy(filter) };
        var next = Rule.Filter.LibraryIds.SequenceEqual(filter.LibraryIds) ? draft : WithoutGoneLibraries(draft);
        if (!ReferenceEquals(next, draft) && !IsBusy && !_disposed) FilterRevision++;
        Edit(next);
    }

    private AdminTvScheduleDraft WithoutGoneLibraries(AdminTvScheduleDraft draft)
    {
        if (_confirmedLibraries is not { } confirmed || draft.Filter.LibraryIds.Count == 0) return draft;
        var left = draft.Filter.LibraryIds.Where(confirmed.Contains).ToList();
        // An empty filter means every library, so never get there by dropping stale IDs.
        if (left.Count == 0 || left.Count == draft.Filter.LibraryIds.Count) return draft;
        var filter = Draft.Copy(draft.Filter);
        filter.LibraryIds = left;
        return draft with { Filter = filter };
    }

    /// <summary>A copy of the rules for the editor, which changes what it is given.</summary>
    public QueryDefinition CopyFilter() => Draft.Copy(Rule.Filter);

    public void SetVersions(string versions) => Edit(Rule with { Versions = versions });
    public void SetMatchesAll(bool all) => Edit(Rule with { MatchesAll = all });
    public void SetSpecials(bool include) => Edit(Rule with { SkipsSpecials = !include });
    public void SetMentions(string typed)
    {
        if (typed != Rule.Mentions) Edit(Rule with { Mentions = typed });
    }
    public void SetByLength(bool byLength) => Edit(Rule with { ByLength = byLength });
    public void SetEpisodesPerTurn(int count) => Edit(Rule with { EpisodesPerTurn = Math.Clamp(count, 1, Draft.MaxEpisodesPerTurn) });
    public void SetStartsRandom(bool random) => Edit(Rule with { StartsRandom = random });
    /// <summary>Coming back to the dates from another order runs them the way they ran before.</summary>
    public void Choose(AdminTvOrderChoice choice) => Edit(Rule with { Ordering = choice switch
    {
        AdminTvOrderChoice.ShuffleShows => Draft.ShuffleShows,
        AdminTvOrderChoice.Shuffle => Draft.Shuffle,
        AdminTvOrderChoice.Date => _dateOrder,
        AdminTvOrderChoice.Added => Draft.RecentlyAdded,
        _ => Draft.CollectionOrder,
    } });
    public void SetNewestFirst(bool newest) => Edit(Rule with { Ordering = newest ? Draft.NewestFirst : Draft.OldestFirst });
    /// <summary>Draws a new order, or another start of a show that begins at any episode.</summary>
    public void Reshuffle() => Edit(Rule with { Seed = Draft.RandomSeed() });

    private void AskPreview(bool saved = false)
    {
        if (_disposed || !_started) return;
        if (PendingLibraries != null)
        {
            _refreshAfterLibraryRead |= saved;
            Preview.WaitForLibraries();
            return;
        }
        saved |= _refreshAfterLibraryRead;
        _refreshAfterLibraryRead = false;
        if (Rule.SelectsNothing || AllLibrariesGone) Preview.Show(null, null);
        else
        {
            // Only an edit to the actual draft ends a legacy fixed shuffle, not filtering out deleted IDs.
            var preview = Rule.PreviewBody(_stored, _firstSeed, _guideMin, NeedsResave, _channelId);
            var rule = WithoutGoneLibraries(Rule);
            var count = rule.CountBody();
            if (!ReferenceEquals(rule, Rule)) preview["filter"] = count["filter"]!.DeepClone();
            Preview.Show(preview, count, saved, _firstPreview);
        }
        _firstPreview = false;
    }

    private void Raise()
    {
        Drawn?.Invoke();
        Changed?.Invoke();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _life.Cancel();
        _life.Dispose();
        Preview.Dispose();
    }
}
