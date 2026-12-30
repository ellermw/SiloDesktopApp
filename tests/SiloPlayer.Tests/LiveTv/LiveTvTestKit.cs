using System.Collections.Concurrent;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.LiveTv;
using SiloPlayer.Core.Services.LiveTv;

namespace SiloPlayer.Tests.LiveTv;

/// <summary>Time that moves only when the test says so, on the test's own thread: every run is the same.</summary>
internal sealed class FakeLiveClock : ILiveClock
{
    public static readonly long T0 = DateTimeOffset.Parse("2026-01-02T09:00:00Z", System.Globalization.CultureInfo.InvariantCulture).ToUnixTimeMilliseconds();
    private sealed class Entry(double at, long id, Action run) : IDisposable
    {
        public double At { get; } = at;
        public long Id { get; } = id;
        public Action Run { get; } = run;
        public bool Over { get; set; }
        public void Dispose() => Over = true;
    }
    private readonly List<Entry> _timers = [];
    private readonly ConcurrentQueue<Action> _posts = new();
    private double _now = T0;
    private long _ids;

    // The test framework's context would send the continuations of a held answer to another thread.
    public FakeLiveClock() => SynchronizationContext.SetSynchronizationContext(null);

    public long NowMs => (long)_now;
    public void Post(Action run) => _posts.Enqueue(run);

    public IDisposable After(double delayMs, Action run)
    {
        var entry = new Entry(_now + Math.Max(0, delayMs), ++_ids, run);
        _timers.Add(entry);
        return entry;
    }

    public void Flush() => Advance(0);

    public void Advance(double ms)
    {
        var until = _now + ms;
        Drain();
        while (Next(until) is { } due)
        {
            _timers.Remove(due);
            _now = Math.Max(_now, due.At);
            due.Run();
            Drain();
        }
        _now = until;
    }

    /// <summary>The device slept: the clock moved on, and no timer ran.</summary>
    public void Sleep(double ms) => _now += ms;

    private Entry? Next(double until)
    {
        _timers.RemoveAll(timer => timer.Over);
        return _timers.Where(timer => timer.At <= until).OrderBy(timer => timer.At).ThenBy(timer => timer.Id).FirstOrDefault();
    }

    private void Drain() { while (_posts.TryDequeue(out var run)) run(); }
}

internal static class Problems
{
    public static ApiException Of(int status, string type, string? code = null, double? retryAfter = null)
        => new(type, "for logs only", status, null, retryAfter) { ProblemType = type, FieldErrors = code == null ? [] : [new("body", code, null)] };

    public static ApiException Limit(string? code) => Of(409, "tv_stream_limit_reached", code);

    /// <summary>The request came to nothing on its way.</summary>
    public static Exception Dropped() => new HttpRequestException("no connection");
}

/// <summary>A controller over a fake server, with every call recorded.</summary>
internal sealed class LiveKit
{
    public FakeLiveClock Clock { get; } = new();
    public List<(string ChannelId, TvPlaySessionStart Body)> Starts { get; } = [];
    public List<string> Reads { get; } = [];
    public List<(int? Wait, CancellationToken Token)> ReadOptions { get; } = [];
    public List<string> Stops { get; } = [];
    public List<string> Releases { get; } = [];
    public List<(string Id, bool Paused, TvPlayStalls Stalls, CancellationToken Token)> Beats { get; } = [];
    public List<string> Unsupported { get; } = [];
    public int LineupChanges { get; private set; }
    public int InstallationReads { get; private set; }
    public List<LiveState> Seen { get; } = [];
    public LiveSessionController Controller { get; }

    /// <summary>What the next starts answer; by default a session ready at once, named by its number.</summary>
    public Func<string, TvPlaySessionStart, CancellationToken, Task<TvPlaySession>> OnStart { get; set; }
    public Func<string, Task<TvPlaySession>> OnRead { get; set; } = id => Task.FromResult(Session(id));
    public Func<Task> OnStop { get; set; } = () => Task.CompletedTask;
    public Func<string, Task<TvPlaySession>> OnBeat { get; set; } = id => Task.FromResult(Session(id));
    public Func<Task<string>> OnInstallation { get; set; } = () => Task.FromResult("install-1");
    public bool Hidden { get; set; }
    public bool Offline { get; set; }

    public LiveKit(ILiveCapabilityProvider? capabilities = null, int? maxTimeshift = null)
    {
        var ids = 0;
        OnStart = (channelId, _, _) => Task.FromResult(Session($"session-{Starts.Count}", channel: channelId));
        Controller = new(new()
        {
            Start = (channelId, body, ct) =>
            {
                Starts.Add((channelId, body));
                return OnStart(channelId, body, ct);
            },
            Read = (id, wait, ct) =>
            {
                Reads.Add(id);
                ReadOptions.Add((wait, ct));
                return OnRead(id);
            },
            Heartbeat = (id, paused, stalls, ct) =>
            {
                Beats.Add((id, paused, stalls, ct));
                return OnBeat(id);
            },
            Stop = (id, release) =>
            {
                Stops.Add(id);
                if (release) Releases.Add(id);
                return OnStop();
            },
            InstallationId = () =>
            {
                InstallationReads++;
                return OnInstallation();
            },
            NewId = () => $"id-{++ids}",
            Random = () => 0.5,
            Hidden = () => Hidden,
            Offline = () => Offline,
            MaxTimeshiftSeconds = maxTimeshift,
            Capabilities = capabilities ?? H264LiveCapabilities.Instance,
            OnUnsupported = Unsupported.Add,
            OnLineupChanged = () => LineupChanges++,
        }, Clock);
        Controller.Changed += Seen.Add;
    }

    public static TvPlaySession Session(string id, string state = "ready", string? endReason = null, string channel = "ch-a", TvPlaySessionRefusal? refusal = null) => new()
    {
        Id = id, ChannelId = channel, State = state, EndReason = endReason, Refusal = refusal,
        MasterUrl = state == "ended" ? null : $"/api/v2/tv/live/s/grant-{id}/master.m3u8",
        HeartbeatIntervalSeconds = 15, TimeshiftWindowSeconds = 1800,
    };

    public static Task<TvPlaySession> Over(string id, string reason = "replaced") => Task.FromResult(Session(id, "ended", reason));

    public static TvPlaySession Direct(string id, string channel = "ch-a") => Session(id, channel: channel) with
    {
        MasterUrl = "", Delivery = "direct", StreamUrl = $"/api/v2/tv/live/s/grant-{id}/stream.ts",
    };

    /// <summary>On this channel with a picture.</summary>
    public LiveKit On(string channelId)
    {
        Controller.Watch(channelId);
        Clock.Flush();
        Assert.Equal(channelId, Assert.IsType<LivePlaying>(Controller.State).ChannelId);
        return this;
    }

    public LivePlaying Playing => Assert.IsType<LivePlaying>(Controller.State);
    public LiveRefused Refused => Assert.IsType<LiveRefused>(Controller.State);
    public int BeatsOf(string id) => Beats.Count(beat => beat.Id == id);
    public string[] StartedChannels => [.. Starts.Select(start => start.ChannelId)];
}

internal sealed class DirectCapabilities : ILiveCapabilityProvider
{
    public bool SupportsDirect { get; init; } = true;
    public bool HoldsReads { get; init; }
    public int Invalidations { get; private set; }
    public int HevcFailures { get; private set; }
    public void Invalidate() => Invalidations++;
    public void HevcFailed(string channelId) => HevcFailures++;
    public Task<IReadOnlyDictionary<string, object?>> ForStartAsync(string channelId, bool allowDirect = true)
    {
        var says = new Dictionary<string, object?> { ["video_codecs"] = new[] { "hevc" } };
        if (SupportsDirect && allowDirect) says["direct"] = new Dictionary<string, object?>();
        return Task.FromResult<IReadOnlyDictionary<string, object?>>(says);
    }
    public LiveRefusal AfterRefusal(string channelId, LiveRefusal refusal, bool hevc) => refusal;
}
