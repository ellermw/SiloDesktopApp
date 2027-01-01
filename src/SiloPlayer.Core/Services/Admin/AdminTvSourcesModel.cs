using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using Text = SiloPlayer.Core.Services.Admin.AdminTvSourcesText;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>The addresses these pages link to. A link is drawn only when its page exists.</summary>
public static class AdminTvSourcesLinks
{
    public const string Sources = "/admin/live/sources";
    public const string Guides = Sources + "?tab=guides";
    public const string Settings = "/admin/settings/live-tv";
    public const string Channels = "/admin/live/channels";
    /// <summary>The channel list on the channels that share a number.</summary>
    public const string SharedChannels = Channels + "?show=shared";
    public static string Source(string id) => Sources + "/" + Uri.EscapeDataString(id);
    public static string Guide(string id) => "/admin/live/guide-sources/" + Uri.EscapeDataString(id);
    public static string Channel(string id) => Channels + "/" + Uri.EscapeDataString(id);
    public static string ChannelsOf(string sourceId) => Channels + "?source=" + Uri.EscapeDataString(sourceId) + "&show=all";
}

public enum AdminTvSourcesToastKind { Success, Warning, Error }

/// <summary>A toast of these pages.</summary>
public sealed record AdminTvSourcesToast(AdminTvSourcesToastKind Kind, string Message)
{
    /// <summary>How long it stays when it is not the usual time.</summary>
    public int? DurationMs { get; init; }
    /// <summary>Its button, which opens <see cref="ActionHref"/>. It has none when that page does not exist.</summary>
    public string? ActionLabel { get; init; }
    public string? ActionHref { get; init; }
}

/// <summary>
/// What the Sources page and the pages of one source have in common: the administrator they belong to, the shared lists they follow, and how they
/// say that something changed.
/// <para>
/// A model belongs to one page and one thread: open it and call it from the page's, and its answers come back there. It draws nothing.
/// <see cref="Changed"/> is raised often, also when nothing visible changed: compare with what is on screen, and never rebuild a list for it.
/// </para>
/// </summary>
public abstract class AdminTvSourcesModel : IDisposable
{
    private readonly AdminAuthorityLifetime _lifetime;
    private readonly List<AdminTvSourcesFollow> _follows = [];
    private SynchronizationContext? _context;
    private bool _listening;
    private bool _shown = true;
    private bool _disposed;

    private protected AdminTvSourcesModel(AdminTvSourcesApi api, AdminTvSourcesStore store, AdminMonitorAuthority authority, TimeProvider? time)
    {
        Api = api;
        Store = store;
        Time = time ?? TimeProvider.System;
        _lifetime = new(authority);
        _lifetime.Retired += OnRetired;
    }

    internal AdminTvSourcesApi Api { get; }
    internal AdminTvSourcesStore Store { get; }
    internal TimeProvider Time { get; }

    public event Action? Changed;
    public event Action<AdminTvSourcesToast>? Toast;
    /// <summary>The administrator's authority ended: everything read is gone. Open again if it is available.</summary>
    public event Action? Retired;

    public MonitorAuthorityLease? Owner => _lifetime.Owner;
    /// <summary>The server's folder for playlist and guide files, once the settings are read.</summary>
    public string? ImportDir => Store.Settings.Value?.ImportDir;
    /// <summary>What the address field says of that folder depends on whether the settings were read at all.</summary>
    public AdminTvSourcesSettings? Settings => Store.Settings.Value;

    /// <summary>Whether the window shows the page. Nothing is read again by itself while it does not; what is due then is read when it is back.</summary>
    public bool Shown
    {
        get => _shown;
        set
        {
            if (value == _shown) return;
            _shown = value;
            foreach (var follow in _follows) follow.Paused = !value;
            ShownChanged();
        }
    }

    private protected virtual void ShownChanged() { }

    /// <summary>A write is on its way. A page that is left meanwhile lets it be answered before it suspends its model: ending the request would not undo it.</summary>
    public virtual bool IsWriting => false;

    /// <summary>Takes the authority of the administrator, and starts following the lists every one of these pages needs.</summary>
    private protected MonitorAuthorityLease OpenOwner()
    {
        _context = SynchronizationContext.Current;
        _lifetime.Resume();
        var owner = _lifetime.Open();
        Clear();
        if (!_listening)
        {
            _listening = true;
            Store.Settings.Changed += OnShared;
            Store.Sources.Changed += OnShared;
            Store.Guides.Changed += OnShared;
        }
        Follow(Store.FollowSettings(!_shown));
        Follow(Store.Sources.Follow(Again, !_shown));
        Follow(Store.Guides.Follow(Again, !_shown));
        return owner;

        static TimeSpan? Again<T>(AdminTvSourcesRead<T> read) where T : class => read.IsMissing ? null : AdminTvSourcesStore.ListEvery;
    }

    private void Follow(AdminTvSourcesFollow follow) => _follows.Add(follow);

    /// <summary>Runs on the page's thread. Shared reads and the authority answer on any.</summary>
    internal void Post(Action run)
    {
        if (_context == null || ReferenceEquals(_context, SynchronizationContext.Current)) run();
        else _context.Post(_ => run(), null);
    }

    /// <summary>A shared list was read. Comes on any thread.</summary>
    internal void OnShared() => Post(() =>
    {
        if (_disposed || Owner is not { IsCurrent: true }) return;
        SharedChanged();
        Raise();
    });

    /// <summary>What follows from a new answer of a shared list, before it is said.</summary>
    private protected virtual void SharedChanged() { }

    internal void Raise()
    {
        if (!_disposed) Changed?.Invoke();
    }

    internal void Say(AdminTvSourcesToastKind kind, string message) => Say(new AdminTvSourcesToast(kind, message));
    internal void Say(AdminTvSourcesToast toast)
    {
        if (!_disposed) Toast?.Invoke(toast);
    }

    /// <summary>
    /// Says, after a source was enabled, how many of its channels share a number with another that is enabled. Nothing was refused: a read that fails
    /// says nothing.
    /// </summary>
    internal async Task WarnSharedNumbersAsync(MonitorAuthorityLease owner, string sourceId)
    {
        long shared;
        try { shared = await Api.SharedNumbersAsync(owner, sourceId, owner.Token); }
        catch (Exception) { return; }
        if (shared > 0)
            Say(new(AdminTvSourcesToastKind.Warning, Text.Counted("channels.shared.warning", shared))
            {
                DurationMs = 15_000, ActionLabel = Text.T("channels.shared.show"), ActionHref = AdminTvSourcesLinks.SharedChannels,
            });
    }

    // --- Said on every one of these pages ------------------------------------------

    /// <summary>
    /// That nobody can see live channels whatever is set up here, because the feature or its live part is off; null while both are on, or not known.
    /// The tag <c>link</c> marks the words that open the settings.
    /// </summary>
    public IReadOnlyList<(string Text, string? Tag)>? OffNotice => Settings is not { IsLiveOn: false } settings ? null
        : settings.Enabled ? Text.Rich("live.off.live") : Text.Rich("live.off.tv", ("label", Text.Label));

    // --- Leaving --------------------------------------------------------------------

    /// <summary>Leaves the page: every request, wait and question ends, and what was read is dropped. A refresh the server has started goes on.</summary>
    public void Suspend()
    {
        _lifetime.Retire();
        StopListening();
        Clear();
    }

    private void StopListening()
    {
        if (_listening)
        {
            _listening = false;
            Store.Settings.Changed -= OnShared;
            Store.Sources.Changed -= OnShared;
            Store.Guides.Changed -= OnShared;
        }
        foreach (var follow in _follows) follow.Dispose();
        _follows.Clear();
    }

    private void OnRetired() => Post(() =>
    {
        if (_disposed || Owner != null) return;
        StopListening();
        Clear();
        Raise();
        Retired?.Invoke();
    });

    /// <summary>Drops everything the page holds.</summary>
    private protected abstract void Clear();

    public void Dispose()
    {
        if (_disposed) return;
        _lifetime.Retired -= OnRetired;
        _lifetime.Dispose();
        StopListening();
        Clear();
        _disposed = true;
        Changed = null;
        Toast = null;
        Retired = null;
    }
}

/// <summary>The newest of a kind of read: beginning one ends the one before it.</summary>
internal sealed class AdminTvSourcesTurn : IDisposable
{
    private CancellationTokenSource? _running;

    public bool IsRunning => _running != null;

    public CancellationTokenSource Begin(MonitorAuthorityLease owner)
    {
        Dispose();
        return _running = CancellationTokenSource.CreateLinkedTokenSource(owner.Token);
    }

    /// <summary>Ends a read. False when another began since, or it was stopped: its answer is dropped.</summary>
    public bool End(CancellationTokenSource turn)
    {
        var mine = ReferenceEquals(_running, turn) && !turn.IsCancellationRequested;
        if (ReferenceEquals(_running, turn)) _running = null;
        turn.Dispose();
        return mine;
    }

    public void Dispose()
    {
        var running = _running;
        _running = null;
        try { running?.Cancel(); } catch (ObjectDisposedException) { }
    }
}

/// <summary>
/// What is being watched live now, for as long as something shows it (WebUI <c>useAdminTvStreams</c>). While live channels are off nothing is read
/// and nobody is watching, whatever an earlier answer said.
/// </summary>
public sealed class AdminTvSourcesWatching : IDisposable
{
    private static readonly AdminTvSourcesStreams Nothing = new();
    private readonly AdminTvSourcesStore _store;
    private readonly Action _changed;
    private readonly AdminTvSourcesFollow _settings;
    private readonly long _before;
    private readonly object _gate = new();
    private AdminTvSourcesFollow? _streams;
    private bool _paused;
    private bool _disposed;

    /// <param name="changed">Comes on any thread.</param>
    internal AdminTvSourcesWatching(AdminTvSourcesStore store, Action changed, bool paused)
    {
        _store = store;
        _changed = changed;
        _paused = paused;
        _before = store.Streams.Answers;
        _settings = store.FollowSettings(paused);
        store.Settings.Changed += OnSettings;
        store.Streams.Changed += changed;
        Sync();
    }

    public AdminTvSourcesStreams? Data => _store.LiveOn == false ? Nothing : _store.Streams.Value;
    public bool IsError => _store.LiveOn switch { false => false, true => _store.Streams.Error != null, null => _store.Settings.Error != null };
    /// <summary>It was read since this began to show it, one way or the other.</summary>
    public bool IsAnswered => _store.LiveOn == false || _store.Streams.Answers > _before;
    public IReadOnlyList<AdminTvSourcesIngest> Ingests => [.. (Data?.Ingests ?? []).Where(ingest => ingest.State != "ended")];
    public IReadOnlyList<AdminTvSourcesViewer> Viewers => [.. (Data?.Viewers ?? []).Where(viewer => viewer.State != "ended")];

    internal bool Paused
    {
        set
        {
            lock (_gate)
            {
                _paused = value;
                _settings.Paused = value;
                if (_streams != null) _streams.Paused = value;
            }
        }
    }

    /// <summary>Reads it again from the start. Before the settings are known, those: the streams follow by themselves.</summary>
    public Task ReadAgainAsync() => _store.LiveOn switch
    {
        true => _store.Streams.ReadAgainAsync(),
        null => _store.Settings.ReadAgainAsync(),
        _ => Task.CompletedTask,
    };

    private void OnSettings()
    {
        Sync();
        _changed();
    }

    private void Sync()
    {
        lock (_gate)
        {
            if (_disposed) return;
            if (_store.LiveOn == true)
                // After a failure it asks less often.
                _streams ??= _store.Streams.Follow(read => read.IsMissing ? null : read.Error != null ? AdminTvSourcesStore.RetryEvery : AdminTvSourcesStore.ListEvery, _paused);
            else
            {
                _streams?.Dispose();
                _streams = null;
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _streams?.Dispose();
            _streams = null;
        }
        _store.Settings.Changed -= OnSettings;
        _store.Streams.Changed -= _changed;
        _settings.Dispose();
    }
}

/// <summary>
/// The question before a channel source is turned on or off. On puts every enabled channel of it into the lineup, so it says how many that is; off
/// ends its streams at once, so it says how many people are watching.
/// </summary>
public sealed class AdminTvSourceSwitch : IDisposable
{
    private readonly AdminTvSourcesStore _store;
    private readonly AdminTvSourcesWatching? _watching;

    internal AdminTvSourceSwitch(AdminTvSourcesStore store, AdminTvSourceRecord source, bool enable, Action changed, bool paused)
    {
        _store = store;
        Source = source;
        Enable = enable;
        if (!enable) _watching = new(store, changed, paused);
    }

    public AdminTvSourceRecord Source { get; }
    /// <summary>What the source would be turned to.</summary>
    public bool Enable { get; }
    /// <summary>The write is on its way: the question stays open until it is answered.</summary>
    public bool Working { get; internal set; }

    internal bool Paused { set { if (_watching != null) _watching.Paused = value; } }

    /// <summary>The question as it reads now: the count comes in while it is open.</summary>
    public AdminTvSourceQuestion Question => Enable ? On() : Off();

    private AdminTvSourceQuestion On()
    {
        var current = _store.Sources.Value?.FirstOrDefault(row => row.Id == Source.Id) ?? Source;
        // An enabled channel that is missing from the source does not return until a later refresh lists it.
        var text = _store.Sources.Error != null ? Text.T("live.switch.onUnknown")
            : current.PresentEnabledCount > 0 ? Text.Counted("live.switch.onBody", current.PresentEnabledCount)
            : Text.T(current.EnabledCount > 0 ? "live.switch.onNoListed" : "live.switch.onNone");
        if (current.RemovalDueCount > 0) text += " " + Text.Counted("live.switch.onDue", current.RemovalDueCount);
        return new(Text.T("live.switch.onTitle", ("name", Source.Name)), text, Text.T("live.switch.onConfirm"), false);
    }

    private AdminTvSourceQuestion Off()
    {
        var ingests = _watching!.Ingests;
        var unknown = _watching.IsError;
        var viewers = 0;
        foreach (var viewer in _watching.Viewers)
        {
            var owner = (string.IsNullOrEmpty(viewer.IngestId) ? ingests.LastOrDefault(ingest => ingest.ChannelId == viewer.ChannelId)
                : ingests.FirstOrDefault(ingest => ingest.Id == viewer.IngestId))?.SourceId;
            // A session can appear before its stream. Its source is unknown until then.
            if (string.IsNullOrEmpty(owner)) unknown = true;
            else if (owner == Source.Id) viewers++;
        }
        var nobody = !unknown && _watching.IsAnswered && viewers == 0;
        var text = unknown ? Text.T("live.switch.offUnknown") : !_watching.IsAnswered ? Text.T("live.switch.offPending")
            : nobody ? Text.T("live.switch.offNone") : Text.Counted("live.switch.offBody", viewers);
        // Drawn as destructive unless it is known that nobody is watching.
        return new(Text.T("live.switch.offTitle", ("name", Source.Name)), text, Text.T("live.switch.offConfirm"), !nobody);
    }

    public void Dispose() => _watching?.Dispose();
}
