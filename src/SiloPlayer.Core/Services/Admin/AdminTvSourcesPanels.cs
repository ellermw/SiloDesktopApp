using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Admin;
using Text = SiloPlayer.Core.Services.Admin.AdminTvSourcesText;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>One stream the server holds open.</summary>
/// <param name="Format">What it is as the source sends it: "1080i MPEG-2, AC-3".</param>
/// <param name="Standing">How its viewers hold it; null when nobody watches or the server does not say.</param>
public sealed record AdminTvSourcesStreamRow(string Id, string Channel, string State, bool IsPlaying, bool WouldStop, bool Transcoding, string? Source, string SourceHref,
    string Format, string Watching, string? Standing, int Viewers, bool Stopping, bool CanStop)
{
    public string StopLabel => Text.T("live.streams.stopLabel", ("channel", Channel));
}

/// <summary>A stop asked of a stream that more than one person watches.</summary>
public sealed record AdminTvSourcesStopQuestion(string Id, string Channel, int Viewers, bool Working)
{
    public AdminTvSourceQuestion Question => new(Text.T("live.streams.stopConfirm.title"),
        Text.T("live.streams.stopConfirm.body", ("count", Viewers), ("channel", Channel)), Text.T("live.streams.stopConfirm.action"), true);
}

/// <summary>
/// Who is watching what, now (WebUI <c>StreamsPanel</c>). One row a stream: every viewer of a channel shares one, and it is streams that a source's
/// limit counts.
/// </summary>
public sealed class AdminTvSourcesStreamsPanel : IDisposable
{
    private static readonly Dictionary<string, string> Codecs = new(StringComparer.Ordinal)
    {
        ["h264"] = "H.264", ["mpeg2video"] = "MPEG-2", ["mpeg1video"] = "MPEG-1", ["hevc"] = "HEVC", ["aac"] = "AAC", ["aac_latm"] = "AAC (LATM)",
        ["ac3"] = "AC-3", ["eac3"] = "E-AC-3", ["mp2"] = "MP2", ["mp3"] = "MP3", ["opus"] = "Opus", ["dts"] = "DTS",
    };

    private readonly AdminTvSourcesController _page;
    private readonly MonitorAuthorityLease _owner;
    private readonly AdminTvSourcesWatching _watching;
    private readonly HashSet<string> _stopping = new(StringComparer.Ordinal);
    private readonly HashSet<string> _failedStops = new(StringComparer.Ordinal);
    /// <summary>Names read one by one. Null for one that is being read, or could not be; empty for a channel that is gone.</summary>
    private readonly Dictionary<string, string?> _names = new(StringComparer.Ordinal);
    private int _naming;
    private IReadOnlyDictionary<string, string>? _users;
    private bool _usersAnswered;
    private bool _ready;
    private bool _disposed;
    private (string Id, string Channel, (string Session, string User)[] Audience)? _asked;

    internal AdminTvSourcesStreamsPanel(AdminTvSourcesController page, MonitorAuthorityLease owner, AdminTvSourcesWatching watching)
    {
        _page = page;
        _owner = owner;
        _watching = watching;
        _ = ReadUsersAsync();
        Follow();
    }

    /// <summary>
    /// The streams, the sources' names and the viewers' names were answered: the rows are drawn once, whole. It stays true from then on.
    /// </summary>
    public bool IsReady => _ready;
    /// <summary>The streams could not be read. The rows of the read before stay, and nothing can be stopped.</summary>
    public bool Failed => _watching.IsError;
    public Task RetryAsync() => _watching.ReadAgainAsync();
    // A failed verification read leaves the outcome unknown until a successful poll.
    public bool StopFailed => !Failed && _failedStops.Count > 0;
    /// <summary>A stop is on its way.</summary>
    public bool IsStopping => _stopping.Count > 0;
    public AdminTvSourcesStopQuestion? Asking => _asked is { } asked ? new(asked.Id, asked.Channel, asked.Audience.Length, _stopping.Contains(asked.Id)) : null;

    /// <summary>The line under the title, once there is something to count.</summary>
    public string? Summary => _watching.Data == null ? null
        : Text.T("live.streams.summary", ("streams", Text.Number(_watching.Ingests.Count)), ("viewers", Text.Number(_watching.Viewers.Count)));

    /// <summary>Nothing is open and nobody waits for it.</summary>
    public bool IsEmpty => !Failed && _watching.Data != null && _watching.Ingests.Count == 0 && _watching.Viewers.Count == 0;

    public IReadOnlyList<AdminTvSourcesStreamRow> Rows
    {
        get
        {
            var viewers = _watching.Viewers;
            return [.. _watching.Ingests.Select(ingest => Row(ingest, [.. viewers.Where(viewer => Watches(viewer, ingest))]))];
        }
    }

    private static bool Watches(AdminTvSourcesViewer viewer, AdminTvSourcesIngest ingest) =>
        string.IsNullOrEmpty(viewer.IngestId) ? viewer.ChannelId == ingest.ChannelId : viewer.IngestId == ingest.Id;

    private AdminTvSourcesStreamRow Row(AdminTvSourcesIngest ingest, IReadOnlyList<AdminTvSourcesViewer> viewers)
    {
        var standing = string.Join(Text.Separator, viewers.Select(Standing).OfType<string>().Distinct(StringComparer.Ordinal));
        return new(ingest.Id, NameOf(ingest.ChannelId),
            Text.T("live.streams.state." + ingest.State switch { "ready" => "ready", "reconnecting" => "reconnecting", "grace" => "grace", _ => "starting" }),
            ingest.State == "ready", ingest.StopsFirst, ingest.Transcoding,
            _page.Store.Sources.Value?.FirstOrDefault(source => source.Id == ingest.SourceId)?.Name, AdminTvSourcesLinks.Source(ingest.SourceId),
            Format(ingest),
            viewers.Count == 0 ? Text.T("live.streams.noViewers") : Text.T("live.streams.watchedBy", ("count", viewers.Count),
                ("names", AppStrings.JoinList([.. viewers.Select(viewer => UserOf(viewer.UserId)).Distinct(StringComparer.Ordinal)]))),
            standing.Length > 0 ? standing : null, viewers.Count, _stopping.Contains(ingest.Id), !Failed && !_stopping.Contains(ingest.Id));
    }

    private static string? Standing(AdminTvSourcesViewer viewer) => viewer is { StreamKind: { Length: > 0 } kind, StreamPriority: { } priority }
        ? Text.T(kind == "reserved" ? "live.streams.reserved" : "live.streams.conditional", ("priority", Text.Digits(priority))) : null;

    private static string Format(AdminTvSourcesIngest ingest)
    {
        var picture = ingest.Height is > 0 and var height ? Text.Digits(height) + (ingest.Interlaced ? "i" : "p") : "";
        var video = string.Join(' ', new[] { picture, Codec(ingest.VideoCodec) }.Where(part => part.Length > 0));
        return AppStrings.JoinList([.. new[] { video, Codec(ingest.AudioCodec) }.Where(part => part.Length > 0)]);
    }

    /// <summary>A codec as people write it.</summary>
    private static string Codec(string? codec) => string.IsNullOrEmpty(codec) ? "" : Codecs.GetValueOrDefault(codec) ?? codec.ToUpperInvariant();

    private string UserOf(string id) => _users?.GetValueOrDefault(id) is { Length: > 0 } name ? name : Text.T("live.streams.unknownUser");

    private string? WatchedName(string id) => _watching.Data?.Viewers.FirstOrDefault(viewer => viewer.ChannelId == id && !string.IsNullOrEmpty(viewer.ChannelName))?.ChannelName;

    private string NameOf(string id) => WatchedName(id) ?? _names.GetValueOrDefault(id) switch
    {
        // Only the server's word that there is no such channel makes it a deleted one.
        "" => Text.T("live.streams.unknownChannel"),
        { } name => name,
        null => Text.T("channels.column.channel"),
    };

    /// <summary>Channels at rest after a failure. One output of two can rest while the other plays.</summary>
    public IReadOnlyList<string> Resting => [.. (_watching.Data?.Resting ?? []).Select(channel => Text.T("live.streams.resting." + channel.Reason switch
    {
        "repeating_clip" => "repeatingClip",
        "too_slow" => string.IsNullOrEmpty(channel.Output) ? "tooSlowOnly" : "tooSlow",
        _ => "failed",
    }, ("channel", NameOf(channel.ChannelId)), ("time", Text.TimeOfDay(channel.Until))))];

    /// <summary>How much of the disk the live buffer holds; null on a server that has none.</summary>
    public string? Scratch => _watching.Data is { ScratchBudgetBytes: > 0 } data ? Text.T("live.streams.scratch",
        ("used", DashboardFormat.FileSize(data.ScratchBytes, "0", iec: true)), ("budget", DashboardFormat.FileSize(data.ScratchBudgetBytes, iec: true))) : null;

    // --- Names ------------------------------------------------------------------------

    private async Task ReadUsersAsync()
    {
        try { _users = await _page.Api.UserNamesAsync(_owner, _owner.Token); }
        catch (Exception) { } // A viewer whose name is not known is said to be that.
        _usersAnswered = true;
        Changed();
    }

    /// <summary>
    /// A viewer comes with the name of the channel watched. The other channels with a stream open, or resting, are read, each by its id.
    /// </summary>
    internal void Follow()
    {
        if (_disposed) return;
        ReconcileStops();
        foreach (var id in _watching.Ingests.Select(ingest => ingest.ChannelId).Concat((_watching.Data?.Resting ?? []).Select(channel => channel.ChannelId)).ToArray())
            if (id.Length > 0 && WatchedName(id) == null && _names.TryAdd(id, null)) _ = ReadNameAsync(id);
        Settle();
    }

    private async Task ReadNameAsync(string id)
    {
        _naming++;
        try { _names[id] = await _page.Api.ChannelNameAsync(_owner, id, _owner.Token); }
        catch (ApiException error) when (error.StatusCode == 404) { _names[id] = ""; }
        catch (Exception) { }
        _naming--;
        Changed();
    }

    private void Settle() => _ready |= _usersAnswered && _naming == 0 && (_watching.IsAnswered || _watching.IsError) && _page.Store.Sources.Answered;

    private void Changed()
    {
        if (_disposed) return;
        Settle();
        _page.Raise();
    }

    // --- Stopping -----------------------------------------------------------------------

    private (string Session, string User)[] Audience(AdminTvSourcesIngest ingest) =>
        [.. _watching.Viewers.Where(viewer => Watches(viewer, ingest)).Select(viewer => (viewer.SessionId, viewer.UserId)).Order()];

    private void ReconcileStops()
    {
        var active = _watching.Ingests;
        if (!Failed && _failedStops.Count > 0) _failedStops.IntersectWith(active.Select(ingest => ingest.Id));
        if (_asked is not { } asked || _stopping.Contains(asked.Id)) return;
        if (Failed || active.FirstOrDefault(ingest => ingest.Id == asked.Id) is not { } current
            || NameOf(current.ChannelId) != asked.Channel || !asked.Audience.SequenceEqual(Audience(current))) _asked = null;
    }

    /// <summary>Stops a stream at once when at most one person watches it; asks first otherwise.</summary>
    public Task StopAsync(string id)
    {
        if (_disposed || Failed || !_watching.IsAnswered || _stopping.Contains(id) || _watching.Ingests.FirstOrDefault(row => row.Id == id) is not { } ingest) return Task.CompletedTask;
        var audience = Audience(ingest);
        if (audience.Length <= 1) return RunStopAsync(id);
        _asked = (id, NameOf(ingest.ChannelId), audience);
        Changed();
        return Task.CompletedTask;
    }

    public Task ConfirmStopAsync()
    {
        if (_disposed || _asked == null) return Task.CompletedTask;
        ReconcileStops();
        if (_asked is { } asked) return RunStopAsync(asked.Id);
        Changed();
        return Task.CompletedTask;
    }

    /// <summary>The question is not closed while its stop is on its way.</summary>
    public void CloseStop()
    {
        if (_asked is not { } asked || _stopping.Contains(asked.Id)) return;
        _asked = null;
        Changed();
    }

    // Each stream's stop is its own. The list is read again whatever the answer: a stream that had already ended goes, and its stop failed at nothing.
    private async Task RunStopAsync(string id)
    {
        if (!_stopping.Add(id)) return;
        _failedStops.Remove(id);
        Changed();
        var failed = false;
        try { await _page.Api.StopStreamAsync(_owner, id, _owner.Token); }
        catch (Exception) { failed = true; }
        if (_disposed) return;
        await _watching.ReadAgainAsync();
        _stopping.Remove(id);
        if (failed) _failedStops.Add(id);
        if (_asked?.Id == id) _asked = null;
        ReconcileStops();
        Changed();
    }

    public void Dispose() => _disposed = true;
}

/// <summary>How one live channel has played in the last days.</summary>
/// <param name="Delay">How far behind live its viewers start, in seconds; null leaves it to the server.</param>
public sealed record AdminTvSourcesPlayedRow(string ChannelId, string Channel, string ChannelHref, string Source, string Stalls, string Gap, long? Delay,
    IReadOnlyList<(long? Seconds, string Text)> Delays, string DelayLabel, bool Saving);

/// <summary>
/// How live channels have played lately, the worst first, and how far behind live each one's viewers start (WebUI <c>PerformancePanel</c>). It is
/// read each time its tab is opened.
/// </summary>
public sealed class AdminTvSourcesPlaybackPanel : IDisposable
{
    /// <summary>What the list offers. The server takes any second from 6 to 30.</summary>
    private static readonly long[] Choices = [6, 10, 15, 20, 30];

    private readonly AdminTvSourcesController _page;
    private readonly MonitorAuthorityLease _owner;
    private readonly AdminTvSourcesTurn _read = new();
    private int _saving;
    private AdminTvSourcesPerformance? _performance;
    private bool _disposed;

    internal AdminTvSourcesPlaybackPanel(AdminTvSourcesController page, MonitorAuthorityLease owner)
    {
        _page = page;
        _owner = owner;
        page.Store.DelayChanged += OnDelayChanged;
        _ = ReadAsync();
    }

    /// <summary>Null before the first answer.</summary>
    public IReadOnlyList<AdminTvSourcesPlayedRow>? Rows => _performance?.Channels.Select(Row).ToArray();
    /// <summary>The last read failed. Any rows still shown may be stale.</summary>
    public bool Failed { get; private set; }
    /// <summary>A delay is being saved.</summary>
    public bool IsSaving => _saving > 0;
    public string Help => Text.T("live.performance.help") + " " + Text.T("live.performance.hint");

    public async Task ReadAsync()
    {
        if (_disposed || !_owner.IsCurrent) return;
        var turn = _read.Begin(_owner);
        AdminTvSourcesPerformance? performance = null;
        try { performance = await _page.Api.PerformanceAsync(_owner, turn.Token); }
        catch (Exception) { }
        if (!_read.End(turn) || _disposed) return;
        Failed = performance == null;
        _performance = performance ?? _performance;
        _page.Raise();
    }

    private AdminTvSourcesPlayedRow Row(AdminTvSourcesPlayed channel)
    {
        var stalls = channel.CountedSessions == 0 ? Text.T("live.performance.notReported")
            : channel.StallCount == 0 ? Text.T("live.performance.noStalls")
            : Text.T("live.performance.stallsValue", ("count", channel.StallCount), ("seconds", DashboardFormat.Decimal(channel.StalledMs / 1000d, 0)),
                ("hours", DashboardFormat.Decimal(Math.Max(0.1, channel.CountedWatchedSeconds / 3600), 1)));
        var delays = new List<(long?, string)> { (null, Text.T("live.performance.automatic", ("seconds", Text.Digits(channel.AutomaticDelaySeconds)))) };
        // A stored value that the list does not offer stays on offer.
        var seconds = channel.FixedDelaySeconds is { } stored ? Choices.Append(stored).Distinct().Order() : Choices.AsEnumerable();
        delays.AddRange(seconds.Select(value => ((long?)value, Text.T("live.performance.fixed", ("seconds", value)))));
        return new(channel.ChannelId, string.Join(' ', new[] { channel.ChannelNumber, channel.ChannelName }.Where(part => !string.IsNullOrEmpty(part))),
            AdminTvSourcesLinks.Channel(channel.ChannelId), channel.SourceName, stalls,
            channel.GapSeconds is > 0 and var gap ? Seconds(DashboardFormat.Decimal(gap, 1, 0)) : Text.T("live.performance.noGap"),
            channel.FixedDelaySeconds, delays, Text.T("live.performance.delayOf", ("channel", channel.ChannelName)), _page.Store.SavingDelay(_owner, channel.ChannelId));
    }

    private static string Seconds(string seconds) => AppStrings.Get("web.tv.live.info.seconds", new Dictionary<string, object?> { ["seconds"] = seconds }, seconds + " s");

    /// <summary>Saves a channel's delay at once. A failed reread must not undo an acknowledged change.</summary>
    public async Task SetDelayAsync(string channelId, long? seconds)
    {
        if (_disposed || !_owner.IsCurrent || _performance?.Channels.FirstOrDefault(row => row.ChannelId == channelId) is not { } channel
            || channel.FixedDelaySeconds == seconds || !_page.Store.TryBeginDelay(_owner, channelId)) return;
        _saving++;
        try
        {
            _page.Raise();
            await _page.Api.SetDelayAsync(_owner, channelId, seconds, _owner.Token);
            ApplyDelay(channel, seconds);
            _page.Store.AcknowledgeDelay(_owner);
            _page.Say(AdminTvSourcesToastKind.Success, Text.T("live.performance.saved", ("channel", channel.ChannelName)));
            await ReadAsync();
        }
        catch (Exception error)
        {
            if (_owner.IsCurrent) _page.Say(AdminTvSourcesToastKind.Error, Text.Failure(error));
        }
        finally
        {
            _saving--;
            _page.Store.EndDelay(_owner, channelId);
            if (!_disposed) _page.DelaySettled();
        }
    }

    private void ApplyDelay(AdminTvSourcesPlayed original, long? seconds)
    {
        if (_performance?.Channels is not { } channels) return;
        // Keep a changed delay seen by another read, but not an unchanged value read before the PUT committed.
        var index = channels.FindIndex(row => row.ChannelId == original.ChannelId && row.FixedDelaySeconds == original.FixedDelaySeconds);
        if (index >= 0) channels[index] = channels[index] with { FixedDelaySeconds = seconds };
    }

    private void OnDelayChanged(MonitorAuthorityLease writer, bool reread)
    {
        if (ReferenceEquals(writer, _owner) || writer.Epoch != _owner.Epoch) return;
        _page.Post(() =>
        {
            if (_disposed || !_owner.IsCurrent) return;
            // This panel may already have read a later change. Only a successful read can replace that snapshot.
            if (reread) _ = ReadAsync();
            _page.Raise();
        });
    }

    public void Dispose()
    {
        _disposed = true;
        _page.Store.DelayChanged -= OnDelayChanged;
        _read.Dispose();
    }
}
