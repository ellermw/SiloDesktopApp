using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>One person watching a live channel, with what the server does for them (WebUI <c>LiveEntry</c>).</summary>
/// <param name="Channel">"{number} {name}".</param>
/// <param name="Method">The library's method bucket: a copy is <c>direct</c>.</param>
/// <param name="ReadAt">When the server said so; the watched time counts on from it.</param>
public sealed record AdminLiveEntry(AdminLiveViewer Viewer, AdminLivePlayback? Playback, string Channel, string UserName, string Method, DateTimeOffset ReadAt)
{
    public string SessionId => Viewer.SessionId;
    public CancellationToken LogoToken { get; internal init; }
}

/// <param name="On">Live channels are turned on. While they are not, nobody is watching and no page changes.</param>
/// <param name="Pending">Asked for and not answered yet.</param>
/// <param name="Failed">The last read failed; <paramref name="Entries"/> are those of the last one that did not.</param>
public sealed record AdminLiveViewersSnapshot(long Epoch, bool On, bool Pending, bool Failed, IReadOnlyList<AdminLiveEntry> Entries)
{
    public static AdminLiveViewersSnapshot Empty { get; } = new(0, false, false, false, []);
    /// <summary>The entries are everybody who watches a live channel now.</summary>
    public bool Complete => !Pending && !Failed;
}

/// <summary>
/// Who is watching live channels, for Activity, the Dashboard and the sidebar count together (WebUI <c>useAdminTvStreams</c> and
/// <c>useLiveTvEntries</c>): one read, shared, for as long as somebody asks for it.
/// <para>The settings gate it. A server without them (404, 405, 501) is asked for nothing more. While live channels are off they are read
/// again every 60 seconds and the streams never. While they are on the streams are read every 30 seconds, 60 after a failure; a failure
/// keeps what was read before.</para>
/// <para>Every read runs under one <see cref="MonitorAuthorityLease"/>; a change of authority clears everything.</para>
/// </summary>
public sealed class AdminLiveViewersStore : IDisposable
{
    public static readonly TimeSpan ListEvery = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan RetryEvery = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan SettingsStaleAfter = TimeSpan.FromSeconds(15);
    /// <summary>Names are read again for an account they do not have, and once they are this old.</summary>
    private static readonly TimeSpan NamesStaleAfter = TimeSpan.FromMinutes(5), NamesRetryAfter = TimeSpan.FromSeconds(60);
    /// <summary>How long new viewers wait for their names, so a card is not first drawn without one.</summary>
    private static readonly TimeSpan NamesWait = TimeSpan.FromSeconds(2);

    private enum Mode { Unknown, Failed, Unsupported, Off, On }
    private enum Reading { None, Read, Failed, NotInBuild }

    private readonly AdminLiveViewersApi _api;
    private readonly AdminMonitorAuthority _authority;
    private readonly AdminTvAvailability? _availability;
    private readonly IAdminScheduler _scheduler;
    private readonly object _gate = new();
    private MonitorAuthorityLease? _lease;
    // The cache belongs to _lease. Only this shorter lease can make reads or publish their results.
    private MonitorAuthorityLease? _reads;
    private int _demand;
    private bool _disposed;
    private Mode _mode;
    private DateTimeOffset _settingsAt;
    private bool _settingsDue;
    private Reading _reading;
    private AdminLiveViewersStreams? _streams;
    private DateTimeOffset _streamsAt;
    private IReadOnlyDictionary<string, string> _names = new Dictionary<string, string>();
    private DateTimeOffset? _namesAt;
    private IReadOnlyList<AdminLiveEntry> _entries = [];
    private Task? _running;
    private Task? _namesRead;
    private IDisposable? _timer;

    /// <param name="availability">The shell's own question to the same route. Its answer is waited for, so an older server is asked once.</param>
    public AdminLiveViewersStore(AdminLiveViewersApi api, AdminMonitorAuthority authority, AdminTvAvailability? availability = null, IAdminScheduler? scheduler = null)
    {
        _api = api;
        _authority = authority;
        _availability = availability;
        _scheduler = scheduler ?? new SystemAdminScheduler();
        _authority.AvailabilityChanged += Synchronize;
        if (_availability != null) _availability.Changed += OnAvailabilityKnown;
        Synchronize();
    }

    /// <summary>Raised after every change, on any thread. A page marshals to its dispatcher and reads <see cref="Current"/>.</summary>
    public event Action? Changed;

    public AdminLiveViewersSnapshot Current
    {
        get
        {
            lock (_gate)
            {
                if (_lease?.IsCurrent != true) return AdminLiveViewersSnapshot.Empty;
                var pending = _demand > 0 && (_mode == Mode.Unknown || _mode == Mode.On && _reading == Reading.None);
                return new(_lease.Epoch, _mode == Mode.On, pending, _mode == Mode.Failed || _mode == Mode.On && _reading == Reading.Failed, _entries);
            }
        }
    }

    /// <summary>Somebody shows it: reads now and then again by itself. Dispose to stop.</summary>
    public IDisposable AcquireReads()
    {
        bool first;
        lock (_gate)
        {
            if (_disposed) return new Release(null);
            first = ++_demand == 1;
        }
        if (first) _ = EnsureAsync();
        return new Release(this);
    }

    private sealed class Release(AdminLiveViewersStore? owner) : IDisposable
    {
        private AdminLiveViewersStore? _owner = owner;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _owner, null) is not { } store) return;
            MonitorAuthorityLease? reads;
            lock (store._gate)
            {
                if (store._demand > 0 && --store._demand > 0) return;
                reads = store.StopReadsNoLock();
            }
            reads?.Dispose();
        }
    }

    private MonitorAuthorityLease? StopReadsNoLock()
    {
        var reads = _reads;
        _reads = null;
        _timer?.Dispose();
        _timer = null;
        if (_running != null) _settingsDue = true;
        _running = null;
        if (_namesRead is { IsCompleted: false }) _namesAt = null;
        _namesRead = null;
        return reads;
    }

    private bool CurrentReadNoLock(MonitorAuthorityLease lease) => ReferenceEquals(_reads, lease) && lease.IsCurrent;

    /// <summary>A page that shows the viewers opened: reads them again, and the settings when those are not fresh.</summary>
    public Task EnsureAsync()
    {
        lock (_gate)
        {
            var stale = _scheduler.UtcNow - _settingsAt >= SettingsStaleAfter;
            // Off, and said so just now: its own timer asks again.
            if (_mode == Mode.Off && !stale && !_settingsDue && _timer != null) return Task.CompletedTask;
            if (_mode is Mode.On or Mode.Off && stale) _settingsDue = true;
        }
        return StartRead();
    }

    /// <summary>The settings page was left: live channels may have been turned on or off there.</summary>
    public Task SettingsChangedAsync()
    {
        lock (_gate) if (_mode != Mode.Unsupported) _settingsDue = true;
        return StartRead();
    }

    /// <summary>A save or reconciliation supersedes even an outstanding settings or streams response.</summary>
    internal void SettingsAdopted(MonitorAuthorityLease owner, bool on)
    {
        MonitorAuthorityLease? reads;
        lock (_gate)
        {
            if (!ReferenceEquals(owner.Owner, _authority) || !owner.IsCurrent || _lease?.Epoch != owner.Epoch || _mode == Mode.Unsupported) return;
            reads = StopReadsNoLock();
            _settingsDue = false;
            _settingsAt = _scheduler.UtcNow;
            _mode = on ? Mode.On : Mode.Off;
            if (!on)
            {
                ForgetStreamsNoLock();
                if (_demand > 0) _timer = _scheduler.Schedule(RetryEvery, () => _ = StartRead());
            }
        }
        reads?.Dispose();
        Publish();
        if (on) _ = StartRead();
    }

    /// <summary>Reads again now (Refresh, Retry).</summary>
    public Task RefreshAsync() => StartRead();

    private void OnAvailabilityKnown() => _ = StartRead();

    private void Synchronize()
    {
        MonitorAuthorityLease? old, reads;
        lock (_gate)
        {
            if (_disposed) return;
            old = _lease;
            _lease = null;
            reads = StopReadsNoLock();
            _mode = Mode.Unknown;
            _settingsDue = false;
            _names = new Dictionary<string, string>();
            _namesAt = null;
            ForgetStreamsNoLock();
        }
        reads?.Dispose();
        old?.Dispose();
        if (_authority.IsAvailable)
        {
            MonitorAuthorityLease? lease = null;
            try { lease = _authority.Capture(); }
            catch (MonitorAuthorityRetiredException) { }
            catch (ObjectDisposedException) { }
            if (lease != null)
            {
                bool keep;
                lock (_gate)
                {
                    // A retirement during Capture may already have taken a new one.
                    keep = !_disposed && _lease == null && lease.IsCurrent;
                    if (keep) _lease = lease;
                }
                if (!keep) lease.Dispose();
            }
        }
        Publish();
        _ = StartRead();
    }

    private void ForgetStreamsNoLock()
    {
        _reading = Reading.None;
        _streams = null;
        _entries = [];
    }

    private Task StartRead(MonitorAuthorityLease? expected = null)
    {
        bool unsupported;
        lock (_gate)
        {
            if (_disposed || _demand == 0 || _lease is not { IsCurrent: true } lease || _mode == Mode.Unsupported) return Task.CompletedTask;
            if (expected != null && !CurrentReadNoLock(expected)) return Task.CompletedTask;
            if (_running is { IsCompleted: false } running) return running;
            var known = _availability == null ? true : _availability.Current;
            if (known == null) return Task.CompletedTask; // The shell is asking; its answer starts this.
            unsupported = known == false;
            if (unsupported)
            {
                _mode = Mode.Unsupported;
                ForgetStreamsNoLock();
            }
            else
            {
                if (_reads == null)
                {
                    MonitorAuthorityLease reads;
                    try { reads = _authority.Capture(lease.Token); }
                    catch (OperationCanceledException) { return Task.CompletedTask; }
                    catch (ObjectDisposedException) { return Task.CompletedTask; }
                    // Capture can synchronously retire the authority and start a replacement read.
                    if (!ReferenceEquals(lease, _lease) || !reads.IsCurrent)
                    {
                        reads.Dispose();
                        return Task.CompletedTask;
                    }
                    _reads = reads;
                    if (_entries.Count > 0) _entries = _entries.Select(entry => entry with { LogoToken = reads.Token }).ToArray();
                }
                _timer?.Dispose();
                _timer = null;
                return _running = ReadAsync(_reads);
            }
        }
        Publish();
        return Task.CompletedTask;
    }

    private async Task ReadAsync(MonitorAuthorityLease lease)
    {
        await Task.Yield();
        try
        {
            bool settings;
            lock (_gate)
            {
                if (!CurrentReadNoLock(lease)) return;
                settings = _mode != Mode.On || _settingsDue;
                _settingsDue = false;
            }
            if (settings) await ReadSettingsAsync(lease).ConfigureAwait(false);
            bool streams;
            lock (_gate) streams = CurrentReadNoLock(lease) && _mode == Mode.On && _reading != Reading.NotInBuild;
            if (streams) await ReadStreamsAsync(lease).ConfigureAwait(false);
        }
        catch (Exception) when (!lease.IsCurrent) { } // Read for an authority that is gone.
        finally { Finish(lease); }
    }

    private async Task ReadSettingsAsync(MonitorAuthorityLease lease)
    {
        try
        {
            var settings = await _api.SettingsAsync(lease).ConfigureAwait(false);
            Apply(lease, () =>
            {
                _settingsAt = _scheduler.UtcNow;
                _mode = settings.Enabled && settings.LiveEnabled ? Mode.On : Mode.Off;
                if (_mode == Mode.Off) ForgetStreamsNoLock();
            });
        }
        catch (ApiException error) when (error.StatusCode is 404 or 405 or 501)
        {
            Apply(lease, () => { _mode = Mode.Unsupported; ForgetStreamsNoLock(); });
        }
        catch (Exception error) when (lease.IsCurrent)
        {
            // Read before, and on: the streams say how it goes from here.
            Apply(lease, () => { if (_mode != Mode.On) { _mode = Mode.Failed; ForgetStreamsNoLock(); } });
            Log("settings", error);
        }
    }

    private async Task ReadStreamsAsync(MonitorAuthorityLease lease)
    {
        try
        {
            var streams = await _api.StreamsAsync(lease).ConfigureAwait(false);
            await NameAsync(lease, streams).ConfigureAwait(false);
            Apply(lease, () =>
            {
                _reading = Reading.Read;
                _streams = streams;
                _streamsAt = _scheduler.UtcNow;
                _entries = EntriesNoLock();
            });
        }
        catch (ApiException error) when (error.StatusCode is 404 or 405 or 501)
        {
            // A server built without live channels: nobody watches one, and it is not an error.
            Apply(lease, () => { ForgetStreamsNoLock(); _reading = Reading.NotInBuild; });
        }
        catch (Exception error) when (lease.IsCurrent)
        {
            // Live channels may have been turned off since: the next read asks for the settings first.
            Apply(lease, () => { _reading = Reading.Failed; _settingsDue = true; });
            Log("streams", error);
        }
    }

    /// <summary>Reads the accounts' names when a viewer has none yet, and waits for them a moment.</summary>
    private async Task NameAsync(MonitorAuthorityLease lease, AdminLiveViewersStreams streams)
    {
        Task lookup;
        lock (_gate)
        {
            if (!CurrentReadNoLock(lease) || _namesRead is { IsCompleted: false }) return;
            var viewers = Watching(streams);
            if (viewers.Count == 0) return;
            var age = _scheduler.UtcNow - _namesAt;
            if (age < (viewers.All(viewer => _names.ContainsKey(viewer.UserId)) ? NamesStaleAfter : NamesRetryAfter)) return;
            _namesAt = _scheduler.UtcNow;
            lookup = _namesRead = ReadNamesAsync(lease);
        }
        // Only the card's wait expires. Later polls must not start a competing account drain.
        await Task.WhenAny(lookup, Task.Delay(NamesWait, lease.Token)).ConfigureAwait(false);
        lease.ThrowIfRetired();
    }

    private async Task ReadNamesAsync(MonitorAuthorityLease lease)
    {
        await Task.Yield();
        try
        {
            lock (_gate) if (!CurrentReadNoLock(lease)) return;
            var names = await _api.NamesAsync(lease).ConfigureAwait(false);
            Apply(lease, () => { _names = names; _entries = EntriesNoLock(); });
        }
        catch (Exception) when (!lease.IsCurrent) { }
        catch (Exception error) { Log("names", error); }
    }

    private static List<AdminLiveViewer> Watching(AdminLiveViewersStreams? streams) =>
        (streams?.Viewers ?? []).Where(viewer => viewer.State != AdminLiveViewer.Ended && viewer.SessionId.Length > 0).DistinctBy(viewer => viewer.SessionId).ToList();

    private IReadOnlyList<AdminLiveEntry> EntriesNoLock()
    {
        var ingests = new Dictionary<string, AdminLiveIngest>(StringComparer.Ordinal);
        foreach (var ingest in _streams?.Ingests ?? []) ingests[ingest.Id] = ingest;
        return Watching(_streams).Select(viewer =>
        {
            var playback = viewer.Playback;
            if (playback == null && viewer.State != "starting" && viewer.IngestId is { } id && ingests.TryGetValue(id, out var ingest))
                playback = ingest.Playback;
            return new AdminLiveEntry(viewer, playback, AdminLiveActivityPresentation.Channel(viewer),
                _names.GetValueOrDefault(viewer.UserId) is { Length: > 0 } name ? name : AdminLiveActivityText.T("streams.unknownUser"),
                AdminLiveActivityPresentation.Method(playback?.Method), _streamsAt) { LogoToken = _reads!.Token };
        }).ToArray();
    }

    private void Finish(MonitorAuthorityLease lease)
    {
        var again = false;
        lock (_gate)
        {
            if (!CurrentReadNoLock(lease)) return;
            _running = null;
            TimeSpan? next = _mode switch
            {
                Mode.On => _reading switch { Reading.NotInBuild => null, Reading.Failed => RetryEvery, _ => ListEvery },
                Mode.Unsupported => null,
                _ => RetryEvery,
            };
            // Asked for while this ran. A failed read set it too, and waits its minute.
            again = _settingsDue && _mode is Mode.On or Mode.Off && _reading != Reading.Failed;
            if (!again && next is { } delay)
            {
                _timer?.Dispose();
                _timer = _scheduler.Schedule(delay, () => _ = StartRead(lease));
            }
        }
        if (again) _ = StartRead(lease);
    }

    private void Apply(MonitorAuthorityLease lease, Action apply)
    {
        lock (_gate)
        {
            if (!CurrentReadNoLock(lease)) return;
            apply();
        }
        Publish();
    }

    private void Publish()
    {
        foreach (var handler in Changed?.GetInvocationList() ?? [])
        {
            try { ((Action)handler)(); }
            catch (Exception error) { Log("subscriber", error); }
        }
    }

    private static void Log(string what, Exception error) => LocalLog.AppendLine("admin_monitor.txt", $"live viewers {what} failed: {error.GetType().Name}");

    public void Dispose()
    {
        MonitorAuthorityLease? lease, reads;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            lease = _lease;
            _lease = null;
            reads = StopReadsNoLock();
        }
        _authority.AvailabilityChanged -= Synchronize;
        if (_availability != null) _availability.Changed -= OnAvailabilityKnown;
        reads?.Dispose();
        lease?.Dispose();
        Changed = null;
    }
}
