using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Admin;
using Presentation = SiloPlayer.Core.Services.Admin.AdminTvChannelsPresentation;
using Text = SiloPlayer.Core.Services.Admin.AdminTvChannelPageText;

namespace SiloPlayer.Core.Services.Admin;

public enum AdminTvChannelPageState { Loading, NotFound, Failed, Ready }

/// <summary>Where the page puts the keyboard focus.</summary>
public enum AdminTvChannelFocus { Title, Name, Number, GuideMin, Logo, ScreenLogo, Sources, Libraries }

/// <summary>
/// The page of one channel (WebUI <c>AdminTvChannelEditor</c>, <c>LiveChannelEditor</c>): a new or an existing virtual channel, or a live one with
/// what an administrator set over its source's values.
/// <para>
/// It belongs to one page and one thread: call it from the page's, and its answers come back there. It draws nothing. <see cref="Changed"/> is raised
/// often, also when nothing visible changed: collect it, and draw by comparing with what the views show. Every property is worked out when it is read.
/// </para>
/// </summary>
public sealed partial class AdminTvChannelPageController : IDisposable
{
    private static readonly TimeSpan NumberWait = TimeSpan.FromMilliseconds(300);

    private readonly AdminTvChannelPageApi _api;
    private readonly TimeProvider _time;
    private readonly AdminAuthorityLifetime _lifetime;
    private readonly Shared<IReadOnlyList<AdminTvOfferedCollection>> _collections;
    private readonly Shared<IReadOnlyList<string>> _ratings;
    private readonly Shared<AdminTvStation> _station;
    private readonly Shared<AdminTvListSettings> _settings;
    private SynchronizationContext? _context;
    private AdminTvGuardedRecord<AdminTvHeldChannel>? _record;
    private CancellationTokenSource? _loading;
    private CancellationTokenSource? _numbering;
    private string? _id;
    private DateTimeOffset _openedAt;
    private bool _disposed;

    public AdminTvChannelPageController(AdminTvChannelPageApi api, AdminMonitorAuthority authority, TimeProvider? time = null)
    {
        _api = api;
        _time = time ?? TimeProvider.System;
        _lifetime = new(authority);
        _lifetime.Retired += OnRetired;
        _collections = new(this, async (lease, ct) => await _api.CollectionsAsync(lease, ct));
        _ratings = new(this, async (lease, ct) => await _api.RatingsAsync(lease, ct));
        _station = new(this, (lease, ct) => _api.StationAsync(lease, Channel!.Live!.Source.Id, Channel.Id, ct));
        _settings = new(this, async (lease, ct) => await _api.SettingsAsync(lease, ct));
    }

    public event Action? Changed;
    public event Action<AdminTvListToast>? Toast;
    public event Action<AdminTvChannelFocus>? FocusAsked;
    /// <summary>The channel created on this page has an address of its own: move there without opening the page anew.</summary>
    public event Action<string>? Moved;
    /// <summary>The administrator's authority ended: everything read and typed is gone. Open again if it is available.</summary>
    public event Action? Retired;

    /// <summary>Makes the schedule section of a virtual channel once the channel is there. Without it, or when it answers null, the page has none.</summary>
    public Func<AdminTvScheduleStart, IAdminTvScheduleDraft?>? CreateSchedule { get; set; }

    public MonitorAuthorityLease? Owner => _lifetime.Owner;
    public AdminTvChannelPageState State { get; private set; }
    /// <summary>Why the channel could not be read.</summary>
    public string LoadError { get; private set; } = "";
    /// <summary>The channel as the server last answered it; null until a new one is created.</summary>
    public AdminTvChannelRecord? Channel => _record?.Record?.Value;
    /// <summary>A virtual channel that is not created yet.</summary>
    public bool IsNew => State == AdminTvChannelPageState.Ready && Channel == null;
    public bool IsLive => Channel?.Live != null;
    /// <summary>
    /// What stands beside the channel was answered too, one way or the other: the collections' names, and the next free number of a virtual channel or
    /// the guide match of a live one. The page may keep its placeholders for it a moment, so that nothing is put in later.
    /// </summary>
    public bool IsSettled => State == AdminTvChannelPageState.Ready && _collections.Answered && (IsLive ? _station.Answered : NumbersAnswered);

    // --- Opening and leaving ----------------------------------------------------

    /// <summary>Opens the page of a channel, or with null of a new one, from the start.</summary>
    public void Open(string? id)
    {
        _context = SynchronizationContext.Current;
        _lifetime.Resume();
        _lifetime.Open();
        Clear();
        _id = id;
        _openedAt = _time.GetUtcNow();
        _ = _collections.ReadAsync();
        if (id == null) Begin(null);
        else _ = LoadAsync(id);
        Raise();
    }

    public Task RetryLoadAsync() => State == AdminTvChannelPageState.Failed && _id is { } id ? LoadAsync(id) : Task.CompletedTask;

    private async Task LoadAsync(string id)
    {
        if (Owner is not { IsCurrent: true } owner) return;
        Cancel(ref _loading);
        using var loading = CancellationTokenSource.CreateLinkedTokenSource(owner.Token);
        _loading = loading;
        State = AdminTvChannelPageState.Loading;
        LoadError = "";
        Raise();
        try
        {
            var held = await _api.ReadAsync(owner, id, loading.Token);
            if (ReferenceEquals(_loading, loading)) Begin(held);
        }
        catch (Exception) when (loading.IsCancellationRequested) { return; }
        catch (Exception error)
        {
            if (!ReferenceEquals(_loading, loading)) return;
            State = error is ApiException { StatusCode: 404 } ? AdminTvChannelPageState.NotFound : AdminTvChannelPageState.Failed;
            LoadError = Presentation.ErrorText(error);
        }
        finally { if (ReferenceEquals(_loading, loading)) _loading = null; }
        Raise();
    }

    private void Begin(AdminTvHeldChannel? held)
    {
        _record = new(held, () => Owner is { IsCurrent: true }, Raise);
        State = AdminTvChannelPageState.Ready;
        Details = held == null ? AdminTvChannelDraft.New() : AdminTvChannelDraft.Of(held.Value);
        Follow(held?.Value.CollectionIds ?? [], saved: true);
        if (IsLive)
        {
            _ = _station.ReadAsync();
            _ = _settings.ReadAsync();
            return;
        }
        if (Owner is { } owner) Schedule = CreateSchedule?.Invoke(new(owner, held?.Value.Id, held?.Value.ScheduleRule, IsAiring));
        if (Schedule != null) Schedule.Changed += OnSchedule;
        _ = _ratings.ReadAsync();
        AskNumbers(TimeSpan.Zero);
    }

    /// <summary>Leaves the page: every read, wait and question ends, and what was read and typed is dropped.</summary>
    public void Suspend()
    {
        _lifetime.Retire();
        Clear();
    }

    private void OnRetired()
    {
        void Run()
        {
            if (_disposed || Owner != null) return;
            Clear();
            Raise();
            Retired?.Invoke();
        }
        if (_context == null || ReferenceEquals(_context, SynchronizationContext.Current)) Run();
        else _context.Post(_ => Run(), null);
    }

    private void Clear()
    {
        Cancel(ref _loading);
        Cancel(ref _numbering);
        Cancel(ref _onAirLookup);
        _collections.Stop();
        _ratings.Stop();
        _station.Stop();
        _settings.Stop();
        _record = null;
        State = AdminTvChannelPageState.Loading;
        LoadError = "";
        ClearForm();
        ClearOff();
        OnAir = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _lifetime.Retired -= OnRetired;
        _lifetime.Dispose();
        Clear();
        Changed = null;
        Toast = null;
        FocusAsked = null;
        Moved = null;
        Retired = null;
    }

    private bool _raising, _raiseAgain;

    /// <summary>Brings what follows from the form in line, and tells the page.</summary>
    private void Raise()
    {
        if (_disposed) return;
        // The schedule section may answer what it is told with a change of its own.
        if (_raising) { _raiseAgain = true; return; }
        _raising = true;
        try
        {
            do
            {
                _raiseAgain = false;
                AfterChange();
            }
            while (_raiseAgain);
        }
        finally { _raising = false; }
        Changed?.Invoke();
        MoveWhenSaved();
    }

    private static void Cancel(ref CancellationTokenSource? source)
    {
        var running = source;
        source = null;
        try { running?.Cancel(); } catch (ObjectDisposedException) { }
    }

    // --- The channel's number ------------------------------------------------------

    private AdminTvChannelNumberUse? _numbers;
    private string _numberAsked = "";
    // The number a new channel starts at is filled in once, unless one was typed before it was known.
    private bool _numberTouched;
    private string _suggested = "";

    private bool NumbersAnswered { get; set; }
    /// <summary>A number was typed, or saved, and the server has not said yet who has it.</summary>
    internal bool IsAskingNumber => _numbering != null;

    /// <summary>The next free number, or null when none is known.</summary>
    public string? FreeNumber => string.IsNullOrEmpty(_numbers?.NextNumber) ? null : _numbers.NextNumber;

    /// <summary>
    /// The channel that already has the number shown, if any. The answer is of the number as it was a moment ago: it counts only once it is of the
    /// number shown, and never for the channel itself.
    /// </summary>
    public string? NumberClash => _numbers is { Number: { Length: > 0 } number } use && number == Details.Number.Trim()
        ? use.UsedBy?.FirstOrDefault(other => other.Id != Channel?.Id)?.Name : null;

    private void AskNumbers(TimeSpan wait) => _ = AskNumbersAsync(wait);

    private async Task AskNumbersAsync(TimeSpan wait)
    {
        if (Owner is not { IsCurrent: true } owner) return;
        Cancel(ref _numbering);
        using var numbering = CancellationTokenSource.CreateLinkedTokenSource(owner.Token);
        _numbering = numbering;
        var asked = _numberAsked = Details.Number.Trim();
        try
        {
            if (wait > TimeSpan.Zero) await Task.Delay(wait, _time, numbering.Token);
            var numbers = await _api.NumbersAsync(owner, asked, numbering.Token);
            if (!ReferenceEquals(_numbering, numbering)) return;
            _numbers = numbers;
            if (!_numberTouched && Channel == null && Details.Number.Length == 0)
            {
                _numberTouched = true;
                // The server gives none when no next whole number is left: the field stays empty.
                if (FreeNumber is { } free) Details = Details with { Number = _suggested = free };
            }
        }
        catch (Exception) when (numbering.IsCancellationRequested) { return; }
        catch (Exception) { } // Nothing is said of a number the server says nothing of.
        finally { if (ReferenceEquals(_numbering, numbering)) _numbering = null; }
        NumbersAnswered = true;
        Raise();
    }

    // --- What stands beside the channel ---------------------------------------------

    /// <summary>After a save: the collections' counts, who has the number and the guide match are read again. What is shown stays until then.</summary>
    private void ReadAgain()
    {
        if (Owner is not { IsCurrent: true } || Channel == null) return;
        _ = _collections.ReadAsync();
        if (IsLive) _ = _station.ReadAsync();
        else AskNumbers(TimeSpan.Zero);
    }

    /// <summary>One read of the page: its last answer. A read that fails keeps the one before it.</summary>
    private sealed class Shared<T>(AdminTvChannelPageController page, Func<MonitorAuthorityLease, CancellationToken, Task<T?>> read) where T : class
    {
        private CancellationTokenSource? _running;

        public T? Value { get; private set; }
        public Exception? Error { get; private set; }
        /// <summary>A read has ended, one way or the other.</summary>
        public bool Answered { get; private set; }

        public async Task ReadAsync()
        {
            Cancel(ref _running);
            if (page.Owner is not { IsCurrent: true } owner) return;
            using var running = CancellationTokenSource.CreateLinkedTokenSource(owner.Token);
            _running = running;
            try
            {
                var value = await read(owner, running.Token);
                if (!ReferenceEquals(_running, running)) return;
                Value = value;
                Error = null;
                if (ReferenceEquals(this, page._collections) && page.Channel is { Live: not null } channel)
                    page.Follow(channel.CollectionIds, saved: false);
            }
            catch (Exception) when (running.IsCancellationRequested) { return; }
            catch (Exception error)
            {
                if (!ReferenceEquals(_running, running)) return;
                Error = error;
            }
            finally { if (ReferenceEquals(_running, running)) _running = null; }
            Answered = true;
            page.Raise();
        }

        public void Stop()
        {
            Cancel(ref _running);
            Value = null;
            Error = null;
            Answered = false;
        }
    }

    // --- The head of the page ----------------------------------------------------------

    /// <summary>What the page is called: its document title.</summary>
    public string Title => Channel?.Name ?? Text.T("builder.newTitle");
    /// <summary>The name in the head. A virtual channel is named as it is typed, a live one as it is stored.</summary>
    public string ShownName => IsLive ? Channel!.Name : Details.Name.Trim() is { Length: > 0 } name ? name : Text.T("builder.newTitle");
    /// <summary>The number beside the name of a virtual channel, or null.</summary>
    public string? ShownNumber => !IsLive && Details.Number.Trim() is { Length: > 0 } number ? number : null;

    /// <summary>What stands under the name: how far the schedule is built, or what the page is for.</summary>
    public string Subtitle => IsLive ? Text.T("channels.live.help")
        : Channel is { } channel ? string.Join(Text.Separator, ScheduleFacts(channel)) : Text.T("builder.draftSubtitle");

    /// <summary>A channel's stored schedule as short facts: when it was built, how many files it holds, how far ahead it reaches.</summary>
    public static IReadOnlyList<string> ScheduleFacts(AdminTvChannelRecord channel) =>
        ScheduleFacts(channel.ScheduleRule != null, channel.Schedule?.BuiltAt, channel.Schedule?.CandidateCount, channel.Schedule?.HorizonAt);

    public static IReadOnlyList<string> ScheduleFacts(bool hasRule, DateTimeOffset? builtAt, long? candidates, DateTimeOffset? horizonAt)
    {
        if (!hasRule) return [Text.T("channels.status.noRule")];
        if (builtAt is not { } built) return [Text.T("channels.status.notBuilt")];
        var facts = new List<string> { Text.T("channels.status.built", ("when", Text.DateAndTime(built))) };
        if (candidates is { } files) facts.Add(Text.Counted("channels.status.matched", files));
        facts.Add(horizonAt is { } horizon ? Text.T("channels.status.horizon", ("when", Text.DateAndTime(horizon))) : Text.T("channels.status.nothingScheduled"));
        return facts;
    }

    /// <summary>The channel is on, with files found for it, and past its start.</summary>
    private bool IsAiring => Channel is { Enabled: true, Schedule.CandidateCount: > 0 } channel
        && channel.ScheduleRule?["anchor_at"] is System.Text.Json.Nodes.JsonValue anchor && anchor.TryGetValue<DateTimeOffset>(out var start) && start <= _openedAt;

    // --- Channel collections -------------------------------------------------------------

    /// <summary>The names of the collections could not be read, and there are none from before.</summary>
    public bool CollectionsFailed => _collections is { Value: null, Error: not null };
    public bool CollectionsLoading => !_collections.Answered;

    /// <summary>
    /// The collections to tick, by the server's order, then unknown memberships. Keep an unconfirmed removal visible too, so it can be undone.
    /// </summary>
    public IReadOnlyList<AdminTvMembershipRow> Memberships
    {
        get
        {
            var offered = _collections.Value ?? [];
            var rows = offered.Select(collection => new AdminTvMembershipRow(collection.Id, collection.Name, _chosen.Contains(collection.Id))
            {
                Channels = Text.Counted("collections.card.channels", collection.ChannelCount),
                Everyone = collection.DefaultVisible,
                Visibility = Text.T(collection.DefaultVisible ? "collections.card.visible" : "collections.card.grantedOnly"),
                Synced = SyncedGroup(collection),
            }).ToList();
            rows.AddRange(_chosen.Union(_chosenFrom).Where(id => offered.All(collection => collection.Id != id))
                .Select(id => new AdminTvMembershipRow(id, Text.T("builder.memberships.unknown", ("id", id)), _chosen.Contains(id))));
            return rows;
        }
    }

    /// <summary>What the closed section says: the collections the channel is in.</summary>
    public string MembershipsSummary => _chosen.Count == 0 ? Text.T("builder.memberships.inNone") : AppStrings.JoinList([.. _chosen.Select(id =>
        _collections.Value?.FirstOrDefault(collection => collection.Id == id)?.Name ?? Text.T("builder.memberships.unknown", ("id", id)))]);

    /// <summary>
    /// The source's group that puts a live channel in a collection, while the collection keeps it in sync: then it is not this page's to take out. A
    /// channel left out on the collection's page can be added from here.
    /// </summary>
    private string? SyncedGroup(AdminTvOfferedCollection collection) =>
        Channel is { Live: { SourceGroup: { } group } live } channel && channel.CollectionIds?.Contains(collection.Id) == true
        && collection.Groups?.Any(held => held.SourceId == live.Source.Id && held.Group == group) == true
            ? Text.T("collections.card.syncedGroup", ("group", group)) : null;

    // --- The menu of ratings -------------------------------------------------------------

    public AdminTvRatingGroups Ratings => AdminTvChannelDraft.GroupRatings(_ratings.Value, Details.Rating);
}

/// <summary>One channel collection the channel can be put in.</summary>
public sealed record AdminTvMembershipRow(string Id, string Name, bool Ticked)
{
    /// <summary>How many channels it holds; null for a collection the list does not know.</summary>
    public string? Channels { get; init; }
    public bool Everyone { get; init; }
    public string? Visibility { get; init; }
    /// <summary>The badge of a collection that has the channel through a synced group: it cannot be unticked here.</summary>
    public string? Synced { get; init; }
}
