using System.Net.WebSockets;
using System.Text.Json;
using SiloPlayer.Core.Api;

namespace SiloPlayer.Core.Services.Tv;

public enum TvFrameKind
{
    /// <summary>The events socket opened and said where things stand: events may have been missed.</summary>
    Snapshot,
    /// <summary>The same socket said it again because the set of channels it carries changed: nothing was missed.</summary>
    Resubscribed,
    Event,
}

/// <summary>
/// Every TV answer the app holds for the acting profile, and the rules that keep them right (WebUI
/// <c>hooks/queries/tv.ts</c>): one read for everyone who asks the same thing, the lineup revision rule, what each
/// <c>tv</c> event reloads, the reload after the profile's own write, and no reading while the window is out of
/// sight. The typed reads are in <c>TvReadCoordinator.Reads.cs</c>.
/// <list type="bullet">
/// <item>A reload never cuts a read short. One asked for while reads are out becomes one more pass after them, so a
/// stream of events cannot keep a list from ever finishing.</item>
/// <item>While the window is hidden or minimized a reload is owed, and paid once when it is back.</item>
/// <item>An event that arrives while this profile's own favorite or hidden collection is reloading waits for that
/// reload: it brings the revision the event has to be compared with.</item>
/// </list>
/// Another account, profile or server starts with nothing: what was held is dropped and <see cref="ViewerChanged"/> says so.
/// Safe from any thread. Events are raised outside the lock on the thread the news arrives on; handlers marshal.
/// </summary>
public sealed partial class TvReadCoordinator : IDisposable
{
    /// <summary>Retries of a read whose answer was older news, or whose pages the lineup changed between.</summary>
    private const int Restarts = 2;

    private readonly TvApi _api;
    private readonly SiloApiClient _client;
    private readonly LiveTvCapabilityStore _capability;
    private readonly AuthService? _auth;
    private readonly EventChannelClient? _events;
    private readonly Dictionary<string, TvRead> _reads = new(StringComparer.Ordinal);
    private Viewer _viewer;
    private long _accessGeneration;
    private bool _windowShown = true;
    private bool _socketReopened = true;
    private bool _eventsLive = true;
    private bool _disposed;

    internal object Gate { get; } = new();
    internal TimeProvider Time { get; }

    /// <summary>What one viewer's answers were read under, and the reloads in progress.</summary>
    private sealed class Viewer(ApiIdentityContext identity)
    {
        public ApiIdentityContext Identity { get; } = identity;
        public TvLineupRevision Lineup { get; } = new();
        public Dictionary<string, FavoriteWrites> Favorites { get; } = new(StringComparer.Ordinal);
        public bool SawSnapshot { get; set; }
        /// <summary>The reload after this profile's own write, while it runs.</summary>
        public Task? OwnReload { get; set; }
        public bool Reloading { get; set; }
        public bool ReloadAgain { get; set; }
        public bool ReloadOwed { get; set; }
        /// <summary>A reload asked for covers the blocks kept by lineup (a schedule change), not only the rest.</summary>
        public bool ReloadBlocks { get; set; }
        public bool LineupOwed { get; set; }
    }

    public TvReadCoordinator(TvApi api, SiloApiClient client, LiveTvCapabilityStore capability, TvServerClock clock,
        AuthService? auth = null, EventChannelClient? events = null, TimeProvider? time = null)
    {
        _api = api;
        _client = client;
        _capability = capability;
        Clock = clock;
        _auth = auth;
        _events = events;
        Time = time ?? TimeProvider.System;
        _viewer = NewViewer(client.CaptureIdentityContext());
        _accessGeneration = client.CaptureContext().AccessGeneration;
        _client.ContextInvalidated += OnContextInvalidated;
        if (_auth != null)
        {
            _auth.UserChanged += OnViewerMayHaveChanged;
            _auth.ProfileChanged += OnViewerMayHaveChanged;
            _auth.LoggedOut += OnViewerMayHaveChanged;
        }
        if (_events != null)
        {
            _events.StateChanged += OnSocketState;
            _events.SnapshotReceived += OnSnapshot;
            _events.EventReceived += OnEvent;
            // Made after the socket's first snapshot: that one is heard now, so the next is known for a reconnect.
            if (_events.TryGetLatestSnapshot("tv", out var snapshot)) OnSnapshot("tv", snapshot);
            _eventsLive = _events.CurrentState == WebSocketState.Open;
        }
    }

    public TvServerClock Clock { get; }

    /// <summary>The account, profile or server changed: every answer held is gone, and watches on them stay silent.</summary>
    public event Action? ViewerChanged;

    /// <summary>The lineup changed: what is kept by lineup is read under the new <see cref="LineupKey"/>.</summary>
    public event Action? LineupChanged;

    // Home may have been unmounted while the app-wide TV subscription was receiving frames.
    private long _frameRevision;
    internal long FrameRevision => Interlocked.Read(ref _frameRevision);
    internal event Action<ApiIdentityContext>? ListsWritten;

    /// <summary>Raised when <see cref="WindowShown"/> changes.</summary>
    public event Action? WindowShownChanged;

    /// <summary>What answers of the present lineup are kept under (see <see cref="TvLineupRevision.Key"/>).</summary>
    public string LineupKey => Current().Lineup.Key;

    public string? LineupRevision => Current().Lineup.Current;

    /// <summary>
    /// Whether the events socket is up. While it is down no event says that the schedule changed. One that keeps trying to
    /// connect is down all along.
    /// </summary>
    public bool EventsLive
    {
        get { lock (Gate) return _eventsLive; }
        internal set
        {
            lock (Gate)
            {
                if (_eventsLive == value) return;
                _eventsLive = value;
            }
            EventsLiveChanged?.Invoke();
        }
    }

    /// <summary>Raised when <see cref="EventsLive"/> changes.</summary>
    public event Action? EventsLiveChanged;

    /// <summary>Raised when anything about a kept block of the guide changed: its answer, its failure, or that it is being read.</summary>
    internal event Action? GuideBlocksChanged;
    internal void RaiseGuideBlocks() => GuideBlocksChanged?.Invoke();

    /// <summary>
    /// Whether anybody can see the app's window. While it is hidden or minimized nothing is read for events or by the
    /// clock; what was owed is read once when it is back.
    /// </summary>
    public bool WindowShown
    {
        get { lock (Gate) return _windowShown; }
        set
        {
            lock (Gate)
            {
                if (_windowShown == value) return;
                _windowShown = value;
            }
            if (value)
            {
                var viewer = Current();
                bool lineup, guides;
                lock (Gate) { lineup = viewer.LineupOwed; guides = viewer.ReloadOwed; }
                if (lineup) _ = ReloadLineupAsync(viewer);
                // The blocks owed, if any, are marked in ReloadBlocks already.
                if (guides) ReloadSchedule(viewer, blocks: false);
                _ = InvalidateAsync(viewer, static read => read.Group == TvReadGroup.Programs && read.InvalidatedLocked);
            }
            WindowShownChanged?.Invoke();
        }
    }

    /// <summary>
    /// The kept answer of <paramref name="key"/>, made when there is none. <paramref name="read"/> is kept with the first
    /// asking, so one key always means one question. <paramref name="merge"/> gets what is held and what came, and returns
    /// what to hold: the same objects for the parts that did not change.
    /// </summary>
    public TvRead<T> Read<T>(TvReadGroup group, string key, TvReadOptions options, Func<CancellationToken, Task<T>> read, Func<T, T, T>? merge = null)
        where T : class
    {
        Current();
        lock (Gate)
        {
            var now = Time.GetUtcNow();
            var name = (int)group + "\n" + key;
            if (_reads.TryGetValue(name, out var kept))
            {
                // Asked for again: it is not let go between this and the watch that follows.
                kept.LeftAt = now;
                return (TvRead<T>)kept;
            }
            foreach (var (old, entry) in _reads.ToArray())
                if (entry.Watchers == 0 && entry.InFlightLocked == null && now - entry.LeftAt >= entry.Options.KeepFor) _reads.Remove(old);
            var made = new TvRead<T>(this, group, options, read, merge) { LeftAt = now };
            _reads.Add(name, made);
            return made;
        }
    }

    /// <summary>Makes room for an answer about to be held, so its group's bound holds at every moment.</summary>
    internal void MakeRoomLocked(TvRead arriving)
    {
        if (arriving.Options.KeepAtMost <= 0) return;
        var held = _reads.Where(read => read.Value.Group == arriving.Group && read.Value.HasDataLocked && !ReferenceEquals(read.Value, arriving)).ToList();
        var over = held.Count + 1 - arriving.Options.KeepAtMost;
        if (over <= 0) return;
        foreach (var (name, _) in held.Where(read => read.Value.Watchers == 0 && read.Value.InFlightLocked == null)
            .OrderBy(read => read.Value.LastUseLocked).Take(over).ToList()) _reads.Remove(name);
    }

    // ---- the revision rule -------------------------------------------------------------------------------------

    /// <summary>
    /// A TV read under the revision rule: its ticket taken as it starts, its answer judged as it comes. An answer of an
    /// older lineup than the one held is not given: the read is made again, at most twice, and then fails. So is one whose
    /// cursor expired or whose pages were of two lineups. <paramref name="beforeJudging"/> gets each answer before its
    /// revision is announced, with the key it is kept under (null for older news).
    /// </summary>
    public async Task<T> OfLineupAsync<T>(Func<Task<T>> read, Func<T, string?> revisionOf, Action<T, string?>? beforeJudging = null,
        CancellationToken sourceFlight = default)
    {
        var viewer = Current();
        for (var attempt = 0; ; attempt++)
        {
            var ticket = viewer.Lineup.TakeTicket();
            T answer;
            try { answer = await NoteFailures(read).ConfigureAwait(false); }
            catch (Exception error) when (attempt < Restarts && (error is TvLineupMovedException || TvProblems.IsInvalidCursor(error))) { continue; }
            EnsureCurrent(viewer);
            var revision = revisionOf(answer);
            if (string.IsNullOrEmpty(revision)) return answer;
            beforeJudging?.Invoke(answer, viewer.Lineup.KeyAfter(ticket, revision));
            var verdict = viewer.Lineup.Judge(ticket, revision);
            // The answer that brought the news is fresh as it is; everything else is read again.
            if (verdict == TvRevisionVerdict.Newer) _ = ReloadAllAsync(viewer, sourceFlight);
            if (verdict != TvRevisionVerdict.Older) return answer;
            if (attempt >= Restarts) throw new TvLineupStaleException();
        }
    }

    /// <summary>
    /// A read that answers "TV channels are off" is the news that they were turned off: the capability is asked again, and
    /// every screen that depends on it follows. The event that says so does not arrive while the socket is down.
    /// </summary>
    private async Task<T> NoteFailures<T>(Func<Task<T>> read)
    {
        try { return await read().ConfigureAwait(false); }
        catch (Exception error) when (TvProblems.IsDisabled(error))
        {
            _capability.Refresh();
            throw;
        }
    }

    // ---- reloads ----------------------------------------------------------------------------------------------

    /// <summary>Invalidate the current viewer's lists after a settings write, never a subsequent viewer's.</summary>
    public Action CaptureLineupInvalidation()
    {
        var viewer = Current();
        return () => _ = ReloadLineupAsync(viewer);
    }

    /// <summary>Marks the lists stale and reads the ones on screen again. Ends when they have answered.</summary>
    private Task ReloadLineupAsync(Viewer viewer, CancellationToken sourceFlight = default)
    {
        lock (Gate)
        {
            if (!ReferenceEquals(viewer, _viewer)) return Task.CompletedTask;
            viewer.LineupOwed = !_windowShown;
        }
        return InvalidateAsync(viewer, read => read.Group == TvReadGroup.Lineup &&
            (!sourceFlight.CanBeCanceled || read.FlightTokenLocked != sourceFlight));
    }

    /// <summary>The lists, and what follows the schedule but is not kept by lineup: that is read under the new key where it is shown.</summary>
    private Task ReloadAllAsync(Viewer viewer, CancellationToken sourceFlight = default)
    {
        var lists = ReloadLineupAsync(viewer, sourceFlight);
        ReloadSchedule(viewer, blocks: false);
        return lists;
    }

    /// <summary>Reads On Now and the guide on screen again, one pass at a time.</summary>
    private void ReloadSchedule(Viewer viewer, bool blocks)
    {
        List<Task> inFlight;
        bool withBlocks, shown;
        lock (Gate)
        {
            if (!ReferenceEquals(viewer, _viewer)) return;
            shown = _windowShown;
            // A reload asked for while another waits covers the blocks if either does.
            viewer.ReloadBlocks |= blocks;
            withBlocks = viewer.ReloadBlocks;
            if (!shown) viewer.ReloadOwed = true;
            else
            {
                viewer.ReloadOwed = false;
                if (viewer.Reloading)
                {
                    viewer.ReloadAgain = true;
                    return;
                }
                viewer.Reloading = true;
                viewer.ReloadBlocks = false;
            }
            // A read already on its way started before the change that asked for this: it is left to finish and one more
            // pass follows it.
            inFlight = shown ? _reads.Values.Where(Follows).Select(read => read.InFlightLocked).OfType<Task>().ToList() : [];
        }
        var pass = InvalidateAsync(viewer, Follows);
        if (shown) _ = Finish();

        bool Follows(TvRead read) => !read.RefusedLocked && (read.Group == TvReadGroup.OnNowChannel ||
            withBlocks && read.Group is TvReadGroup.OnNowBlocks or TvReadGroup.GuideBlocks);

        async Task Finish()
        {
            await pass.ConfigureAwait(false);
            await Task.WhenAll(inFlight).ConfigureAwait(false);
            bool again;
            lock (Gate)
            {
                viewer.Reloading = false;
                again = inFlight.Count > 0 || viewer.ReloadAgain;
                viewer.ReloadAgain = false;
            }
            if (again) ReloadSchedule(viewer, withBlocks);
        }
    }

    /// <summary>Marks answers stale and, while the window is shown, reads the watched ones again. Ends when those have answered.</summary>
    private Task InvalidateAsync(Viewer viewer, Func<TvRead, bool> which)
    {
        List<TvRead> marked;
        List<TvRead> watched;
        lock (Gate)
        {
            if (!ReferenceEquals(viewer, _viewer)) return Task.CompletedTask;
            marked = _reads.Values.Where(which).ToList();
            foreach (var read in marked) read.InvalidateLocked();
            watched = _windowShown ? marked.Where(read => read.Watchers > 0).ToList() : [];
        }
        return watched.Count == 0 ? Task.CompletedTask : Task.WhenAll(watched.Select(read => read.RefreshAsync()));
    }

    /// <summary>
    /// After this profile's own write: a favorite or a hidden collection moves the revision and ends the guide's cursors, so
    /// everything is read again, once. The event the server sends about the write finds it already done.
    /// </summary>
    private async Task ReloadAfterOwnWriteAsync(Viewer viewer)
    {
        var reload = ReloadAllAsync(viewer);
        lock (Gate) viewer.OwnReload = reload;
        await reload.ConfigureAwait(false);
        lock (Gate) { if (ReferenceEquals(viewer.OwnReload, reload)) viewer.OwnReload = null; }
    }

    // ---- events -----------------------------------------------------------------------------------------------

    /// <summary>
    /// Applies one frame of the <c>tv</c> channel. The first snapshot of a session changes nothing by itself: what it would
    /// reload was read moments ago. A later one, and <c>tv.guide_changed</c>, reload what follows the schedule whatever the
    /// revision (a schedule change does not move it), and ask for the capability again: the on/off switch arrives so. The
    /// lists are read again only when the revision differs or the frame does not say one.
    /// </summary>
    public void Apply(TvFrameKind kind, string? eventName, string? revision)
    {
        var viewer = Current();
        // Home may hold an older lineup than Live, and may reopen before an own-write reload finishes.
        if (kind == TvFrameKind.Event && eventName is "tv.guide_changed" or "tv.collections_changed")
            Interlocked.Increment(ref _frameRevision);
        Task? own;
        lock (Gate) own = viewer.OwnReload;
        if (own is { IsCompleted: false })
        {
            own.ContinueWith(_ => ApplyTo(viewer, kind, eventName, revision), CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return;
        }
        ApplyTo(viewer, kind, eventName, revision);
    }

    private void ApplyTo(Viewer viewer, TvFrameKind kind, string? eventName, string? revision)
    {
        // About one live session, which is the player's.
        if (kind == TvFrameKind.Event && eventName is not ("tv.guide_changed" or "tv.collections_changed")) return;
        if (string.IsNullOrEmpty(revision)) revision = null;
        bool firstSnapshot;
        lock (Gate)
        {
            if (!ReferenceEquals(viewer, _viewer)) return;
            firstSnapshot = kind != TvFrameKind.Event && !viewer.SawSnapshot;
            if (kind != TvFrameKind.Event) viewer.SawSnapshot = true;
        }
        var held = viewer.Lineup.Current;
        var lineupChanged = revision == null
            ? !firstSnapshot && kind != TvFrameKind.Resubscribed
            : held != null && revision != held;
        var scheduleMayHaveChanged = kind == TvFrameKind.Snapshot && !firstSnapshot || kind == TvFrameKind.Event && eventName == "tv.guide_changed";
        if (kind != TvFrameKind.Event && (scheduleMayHaveChanged || lineupChanged))
            Interlocked.Increment(ref _frameRevision);
        // The blocks shown move to the new lineup as it is pushed, and are read there. Those kept under any lineup are
        // marked first: one the server came back to was read before this change of the schedule.
        var rekeyed = lineupChanged && revision != null;
        if (rekeyed && scheduleMayHaveChanged) MarkBlocksStale(viewer);
        if (revision != null) viewer.Lineup.Push(revision);
        if (lineupChanged) _ = ReloadLineupAsync(viewer);
        // A frame that moves no key (the same revision, or none said) has the blocks read again where they are.
        if (scheduleMayHaveChanged || lineupChanged) ReloadSchedule(viewer, blocks: !rekeyed);
        if (!scheduleMayHaveChanged) return;
        _capability.Refresh();
        _ = InvalidateAsync(viewer, static read => read.Group == TvReadGroup.Programs);
    }

    private void MarkBlocksStale(Viewer viewer)
    {
        lock (Gate)
        {
            if (!ReferenceEquals(viewer, _viewer)) return;
            foreach (var read in _reads.Values)
                if (read.Group is TvReadGroup.OnNowBlocks or TvReadGroup.GuideBlocks) read.InvalidateLocked();
        }
    }

    private void OnSocketState(WebSocketState state)
    {
        EventsLive = state == WebSocketState.Open;
        if (state != WebSocketState.Connecting) return;
        lock (Gate) _socketReopened = true;
    }

    private void OnSnapshot(string channel, JsonElement data)
    {
        if (channel != "tv") return;
        bool reopened;
        lock (Gate) { reopened = _socketReopened; _socketReopened = false; }
        Apply(reopened ? TvFrameKind.Snapshot : TvFrameKind.Resubscribed, null, RevisionOf(data));
    }

    private void OnEvent(string channel, string name, JsonElement data)
    {
        if (channel == "tv") Apply(TvFrameKind.Event, name, RevisionOf(data));
    }

    internal static string? RevisionOf(JsonElement data)
        => data.ValueKind == JsonValueKind.Object && data.TryGetProperty("lineup_revision", out var revision) && revision.ValueKind == JsonValueKind.String
            ? revision.GetString() : null;

    // ---- the viewer -------------------------------------------------------------------------------------------

    private Viewer NewViewer(ApiIdentityContext identity)
    {
        var viewer = new Viewer(identity);
        viewer.Lineup.Changed += () => { if (IsCurrent(viewer)) LineupChanged?.Invoke(); };
        return viewer;
    }

    private bool IsCurrent(Viewer viewer) { lock (Gate) return ReferenceEquals(viewer, _viewer); }

    private void EnsureCurrent(Viewer viewer)
    {
        if (!ReferenceEquals(Current(), viewer)) throw new OperationCanceledException("Live viewer changed.");
    }

    /// <summary>The acting viewer. A profile can change without an event, so every way in looks.</summary>
    private Viewer Current()
    {
        var cancelled = new List<CancellationTokenSource>();
        lock (Gate)
        {
            var identity = _client.CaptureIdentityContext();
            if (_viewer.Identity == identity) return _viewer;
            foreach (var read in _reads.Values)
            {
                read.Retired = true;
                read.CancelLocked(cancelled);
            }
            _reads.Clear();
            _viewer = NewViewer(identity);
            _socketReopened = true;
        }
        Cancel(cancelled);
        ViewerChanged?.Invoke();
        lock (Gate) return _viewer;
    }

    private void OnViewerMayHaveChanged() => Current();

    /// <summary>What the profile may see changed: everything is read again. A transport catch-up alone is the snapshot's to answer.</summary>
    private void OnContextInvalidated()
    {
        var access = _client.CaptureContext().AccessGeneration;
        var viewer = Current();
        lock (Gate)
        {
            if (_accessGeneration == access) return;
            _accessGeneration = access;
        }
        ReloadSchedule(viewer, blocks: true);
        _ = ReloadLineupAsync(viewer);
        _ = InvalidateAsync(viewer, static read => read.Group == TvReadGroup.Programs);
    }

    internal static void Cancel(List<CancellationTokenSource> sources)
    {
        foreach (var source in sources) source.Cancel();
    }

    public void Dispose()
    {
        var cancelled = new List<CancellationTokenSource>();
        lock (Gate)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var read in _reads.Values)
            {
                read.Retired = true;
                read.CancelLocked(cancelled);
            }
            _reads.Clear();
        }
        Cancel(cancelled);
        _client.ContextInvalidated -= OnContextInvalidated;
        if (_auth != null)
        {
            _auth.UserChanged -= OnViewerMayHaveChanged;
            _auth.ProfileChanged -= OnViewerMayHaveChanged;
            _auth.LoggedOut -= OnViewerMayHaveChanged;
        }
        if (_events != null)
        {
            _events.StateChanged -= OnSocketState;
            _events.SnapshotReceived -= OnSnapshot;
            _events.EventReceived -= OnEvent;
        }
    }
}
