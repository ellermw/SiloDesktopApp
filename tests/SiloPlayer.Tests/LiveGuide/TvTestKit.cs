using System.Globalization;
using System.Net;
using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Services.Tv;

namespace SiloPlayer.Tests.LiveGuide;

/// <summary>A clock tests move by hand. Its timers ring in the order of their times, on the test's thread.</summary>
internal sealed class TvTestClock : TimeProvider
{
    public static readonly DateTimeOffset Start = new(2026, 1, 2, 18, 0, 0, TimeSpan.Zero);

    private readonly object _gate = new();
    private readonly List<Timer> _timers = [];
    private DateTimeOffset _now = Start;

    public override DateTimeOffset GetUtcNow() { lock (_gate) return _now; }
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => GetUtcNow().UtcTicks;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new Timer(this, () => callback(state));
        timer.Change(dueTime, period);
        return timer;
    }

    /// <summary>Moves on, ringing each timer at its own time; <paramref name="after"/> runs after each ring.</summary>
    public void Advance(TimeSpan by, Action after)
    {
        var end = GetUtcNow() + by;
        for (var rings = 0; ; rings++)
        {
            Assert.True(rings < 100_000, "A timer keeps ringing without time passing.");
            Timer? next;
            lock (_gate)
            {
                next = _timers.Where(timer => timer.Due <= end).MinBy(timer => timer.Due);
                _now = next == null ? end : next.Due > _now ? next.Due!.Value : _now;
                if (next != null) next.Due = null;
            }
            if (next == null) return;
            next.Ring();
            after();
        }
    }

    private sealed class Timer(TvTestClock clock, Action ring) : ITimer
    {
        public DateTimeOffset? Due { get; set; }
        public void Ring() => ring();

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            Assert.Equal(Timeout.InfiniteTimeSpan, period);
            lock (clock._gate)
            {
                Due = dueTime == Timeout.InfiniteTimeSpan ? null : clock._now + dueTime;
                if (!clock._timers.Contains(this)) clock._timers.Add(this);
            }
            return true;
        }

        public void Dispose() { lock (clock._gate) clock._timers.Remove(this); }
        public ValueTask DisposeAsync() { Dispose(); return default; }
    }
}

/// <summary>One TV request as the server sees it.</summary>
internal sealed record TvRequest(HttpMethod Method, string Path, IReadOnlyDictionary<string, string> Query, string? Profile)
{
    public int Offset => Query.TryGetValue("offset", out var offset) ? int.Parse(offset, CultureInfo.InvariantCulture) : 0;
}

/// <summary>
/// A TV server, a client of it and the read coordinator, on a clock the test moves. Requests that are answered at once are
/// answered in place, so what follows from one is there when the call returns. News for a view is queued as on a real
/// dispatcher; <see cref="Pump"/> runs it.
/// </summary>
internal sealed class TvHarness : IDisposable
{
    private readonly Queue<Action> _posted = new();
    private readonly IssueHarness _http = new("profile-1");

    public TvHarness()
    {
        _http.Wire.RespondAsync = async request =>
        {
            var uri = request.RequestUri!;
            var query = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries).Select(pair => pair.Split('=', 2))
                // The settings read names several keys under one name.
                .GroupBy(pair => pair[0]).ToDictionary(pair => pair.Key, pair => Uri.UnescapeDataString(pair.Last()[1]));
            var call = new TvRequest(request.Method, uri.AbsolutePath, query, request.Headers.GetValues("X-Profile-Id").SingleOrDefault());
            lock (_requests) _requests.Add(call);
            return await Respond(call);
        };
        Api = new TvApi(Client);
        Capability = new LiveTvCapabilityStore(Api, Client, time: Time);
        Clock = new TvServerClock(Time);
        Reads = new TvReadCoordinator(Api, Client, Capability, Clock, time: Time);
    }

    private readonly List<TvRequest> _requests = [];
    public TvTestClock Time { get; } = new();
    public SiloApiClient Client => _http.Client;
    public TvApi Api { get; }
    public LiveTvCapabilityStore Capability { get; }
    public TvServerClock Clock { get; }
    public TvReadCoordinator Reads { get; }

    /// <summary>The lineup the server has now. Its default answers carry it.</summary>
    public string Revision { get; set; } = "rev-1";
    public Func<TvRequest, Task<HttpResponseMessage>> Respond { get; set; } = _ => Task.FromResult(Problem(404, "not_found"));

    public IReadOnlyList<TvRequest> Requests { get { lock (_requests) return [.. _requests]; } }
    public int Count(string path) => Requests.Count(request => request.Method == HttpMethod.Get && request.Path == "/api/v2/tv/" + path);

    public void Post(Action action) { lock (_posted) _posted.Enqueue(action); }

    public void Pump()
    {
        while (true)
        {
            Action? next;
            lock (_posted) if (!_posted.TryDequeue(out next)) return;
            next();
        }
    }

    public void Advance(TimeSpan by)
    {
        Pump();
        Time.Advance(by, Pump);
        Pump();
    }

    public void Advance(double seconds) => Advance(TimeSpan.FromSeconds(seconds));

    /// <summary>For what ends on another thread: a pass that waited for reads, a retry after its delay.</summary>
    public async Task Until(Func<bool> condition)
    {
        for (var waited = 0; waited < 2_000; waited++)
        {
            Pump();
            if (condition()) return;
            await Task.Delay(5);
        }
        Assert.Fail("What was waited for did not come.");
    }

    /// <summary>Gives what might still follow on another thread the time to.</summary>
    public async Task Rest()
    {
        for (var turn = 0; turn < 8; turn++)
        {
            Pump();
            await Task.Delay(5);
        }
        Pump();
    }

    public void Snapshot(string? revision = "rev-1") => Reads.Apply(TvFrameKind.Snapshot, null, revision);
    public void Event(string name, string? revision) => Reads.Apply(TvFrameKind.Event, name, revision);

    public static HttpResponseMessage Json(string json) => IssueWire.Json(json);
    public static Task<HttpResponseMessage> Answer(string json) => Task.FromResult(IssueWire.Json(json));
    public static HttpResponseMessage Problem(int status, string type) => IssueWire.Problem((HttpStatusCode)status, type, "Detail.");

    public void Dispose()
    {
        Reads.Dispose();
        Capability.Dispose();
        _http.Dispose();
    }
}

/// <summary>TV answers as the server writes them.</summary>
internal static class TvJson
{
    public static readonly AppLocale English = new LocaleService().Create(AppLocaleResolution.Resolve("en", [], "en-US"));

    public static string At(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
    public static string Text(string text) => JsonSerializer.Serialize(text);

    public static string Channel(string id, bool favorite = false, string extra = "")
        => $$"""{"id":{{Text(id)}},"name":{{Text("Channel " + id)}},"mode":"scheduled","tags":[],"favorite":{{(favorite ? "true" : "false")}},"listed":true{{extra}}}""";

    public static string Slot(string id, DateTimeOffset start, DateTimeOffset end, string extra = "", string channel = "ch-1")
        => $$$"""{"program":{"id":{{{Text(id)}}},"channel_id":{{{Text(channel)}}},"title":{{{Text("Title " + id)}}},"start_at":"{{{At(start)}}}","end_at":"{{{At(end)}}}","categories":[],"is_live":false,"is_new":false{{{extra}}}}}""";

    /// <summary>A channel with nothing on, or with what <paramref name="slots"/> says.</summary>
    public static string Item(string channelId, string? slots = null, bool favorite = false)
        => $$"""{"channel":{{Channel(channelId, favorite)}},{{slots ?? "\"reason\":\"no_program\""}}}""";

    public static string OnNow(string revision, DateTimeOffset serverTime, IEnumerable<string> items, int offset = 0, int? total = null, string? next = null,
        string? search = null, bool partial = false)
    {
        var list = items.ToList();
        return $$"""
            {"items":[{{string.Join(',', list)}}],"page":{{Page(next)}},"position":{"offset":{{offset}},"total":{{total ?? offset + list.Count}}},
             "lineup_revision":{{Text(revision)}},"server_time":"{{At(serverTime)}}","timezone":"UTC","utc_offsets":[]
             {{(search == null ? "" : ",\"search_revision\":" + Text(search))}}{{(partial ? ",\"search_partial\":true" : "")}}}
            """;
    }

    public static string Channels(string revision, int total)
        => $$"""{"items":[{{(total > 0 ? Channel("ch-1") : "")}}],"page":{"has_more":false},"position":{"offset":0,"total":{{total}}},"lineup_revision":{{Text(revision)}}}""";

    public static string Page(string? next) => next == null ? """{"has_more":false}""" : $$"""{"has_more":true,"next_cursor":{{Text(next)}}}""";
}
