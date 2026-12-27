using SiloPlayer.Core.Models.Admin;
using Presentation = SiloPlayer.Core.Services.Admin.AdminTvChannelsPresentation;
using Text = SiloPlayer.Core.Services.Admin.AdminTvChannelPageText;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>What stands under a field of a live channel: what the source says of it, and how to give the value back when there is something to give back.</summary>
/// <param name="Value">What the button puts in the field.</param>
public sealed record AdminTvSourceNote(string Note, string? Action = null, string? Value = null);

/// <summary>A live channel: the values set over its source's, its guide match, and the question before it is turned off while someone watches it.</summary>
public sealed partial class AdminTvChannelPageController
{
    /// <summary>A server slow to say who is watching is not waited for: the question says that it is still checking.</summary>
    private static readonly TimeSpan AskAfter = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan WatchingAgain = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan WatchingAfterFailure = TimeSpan.FromSeconds(60);

    private object? _deciding;
    private CancellationTokenSource? _watchingLoop;

    // --- What the source says ---------------------------------------------------------------

    private AdminTvChannelLive? Live => Channel?.Live;
    public string? SourceId => Live?.Source.Id;
    public string SourceName => Live?.Source.Name ?? "";

    /// <summary>What keeps the channel out of lineups beside its own switch: its source no longer lists it, or is off.</summary>
    public IReadOnlyList<string> LiveStates => Live is { } live ? StatesOf(live.Present, live.Source.Enabled) : [];

    public static IReadOnlyList<string> StatesOf(bool listed, bool sourceEnabled)
    {
        var states = new List<string>();
        if (!listed) states.Add(Text.T("channels.live.gone"));
        if (!sourceEnabled) states.Add(Text.T("channels.live.sourceOff"));
        return states;
    }

    public void UseSourceName()
    {
        if (!CanEdit || NameNote?.Value is not { } source) return;
        _nameError = "";
        Edit(Details with { Name = source, ResetName = Live!.NameOverridden == true }, "name");
    }

    public void UseSourceNumber()
    {
        if (!CanEdit || NumberNote?.Value is not { } source) return;
        Edit(Details with { Number = source, ResetNumber = Live!.NumberOverridden == true }, "number");
    }

    public AdminTvSourceNote? NameNote => !Details.ResetName && Live is { SourceName: { Length: > 0 } source } live
        && Overrides(Details.Name.Trim(), Channel!.Name, source, live.NameOverridden == true)
            ? new(Text.T("channels.live.sourceName", ("name", source)), Text.T("channels.live.useSourceName"), source) : null;

    /// <summary>
    /// How to give the number back: to the source's own number; in list order by clearing it, which the next refresh numbers; and not at all where the
    /// source's numbers are ignored. Null when the number is the source's already.
    /// </summary>
    public AdminTvSourceNote? NumberNote
    {
        get
        {
            if (Details.ResetNumber || Live is not { } live) return null;
            var (typed, saved) = (Details.Number.Trim(), Channel!.Number ?? "");
            return live.Source.NumberMode switch
            {
                // Any number typed in list order is set by hand; an empty one is list order.
                "list_order" => typed.Length > 0 && (typed != saved || live.NumberOverridden == true)
                    ? new(Text.T("channels.live.listOrder"), Text.T("channels.live.useListOrder"), "") : null,
                "ignore" => new(Text.T("channels.live.ignoredNumbers")),
                _ => live.SourceNumber is { Length: > 0 } source && Overrides(typed, saved, source, live.NumberOverridden == true)
                    ? new(Text.T("channels.live.sourceNumber", ("number", source)), Text.T("channels.live.useSourceNumber"), source) : null,
            };
        }
    }

    private static string? SourceNumberForReset(AdminTvChannelLive live) => live.Source.NumberMode switch
    {
        "list_order" => "",
        "ignore" => null,
        _ => string.IsNullOrWhiteSpace(live.SourceNumber) ? null : live.SourceNumber,
    };

    // Never turn an outstanding reset into a manual override when its source value disappears.
    private bool MissingSourceName => Details.ResetName && string.IsNullOrWhiteSpace(Live?.SourceName);
    private bool MissingSourceNumber => Details.ResetNumber && (Live == null || SourceNumberForReset(Live) == null);

    public AdminTvSourceNote CallsignNote => new(Text.T("channels.live.noCallsign"), Details.Callsign.Trim().Length > 0 ? Text.T("channels.live.clearCallsign") : null, "");
    public AdminTvSourceNote ColorNote => new(Text.T("channels.live.noColor"), Details.Color.Length > 0 ? Text.T("channels.live.clearColor") : null, "");

    /// <summary>
    /// Whether a value will stand in for the source's once saved, as the server decides it: an edited value does when it differs from the source's, and
    /// an untouched one keeps the flag it was saved with.
    /// </summary>
    public static bool Overrides(string typed, string saved, string source, bool overridden) => typed == saved ? overridden : typed != source;

    /// <summary>How the channel was matched with a guide channel, or null while that is not known.</summary>
    public string? GuideMatch => _station.Value?.Guide is not { } guide ? null : guide.Match switch
    {
        "override" => Text.T("live.match.override"),
        "guide_id" => Text.T("live.match.guideId"),
        "name" => Text.T("live.match.name"),
        "shared_guide_id" => Text.T("live.match.sharedGuideId"),
        "off" => Text.T("live.match.off"),
        _ => Text.T("setup.noGuide"),
    };

    // --- Turning it off -------------------------------------------------------------------------

    /// <summary>The window shows the page. Who is watching is not read again while it does not.</summary>
    public bool Shown { get; set; } = true;
    /// <summary>The channel would be turned off, and someone may be watching it: nothing was written yet.</summary>
    public bool AskingOff { get; private set; }
    public AdminTvWatchingState WatchingState { get; private set; }
    /// <summary>How many viewers turning the channel off would disconnect, once known.</summary>
    public int Watching { get; private set; }
    public string OffTitle => AdminTvChannelsText.Counted("live.switch.channelsOffTitle", 1);
    public string OffText => Presentation.OffDescription(1, WatchingState, Watching);
    public string OffConfirm => AdminTvChannelsText.T("live.switch.offConfirm");
    /// <summary>The button is drawn as one that ends something, unless nobody is watching.</summary>
    public bool OffEndsStreams => WatchingState != AdminTvWatchingState.Known || Watching > 0;

    /// <summary>As the lists do: turning off a channel someone is watching ends their stream, so it is asked about first.</summary>
    private async Task SaveLiveAsync()
    {
        if (Channel is not { Enabled: true } channel || Details.Enabled)
        {
            await WriteAsync();
            return;
        }
        if (_deciding != null || Owner is not { IsCurrent: true } owner) return;
        var deciding = _deciding = new object();
        Raise();
        AdminTvListStreams? streams = null;
        bool asks;
        try { (asks, streams) = await SomeoneWatchesAsync(owner, channel.Id); }
        catch (Exception) when (!owner.IsCurrent) { return; }
        finally { if (ReferenceEquals(_deciding, deciding)) _deciding = null; }
        // The page was cleared with its authority, or shows another channel by now.
        if (!owner.IsCurrent || Channel?.Id != channel.Id) return;
        if (!asks)
        {
            await WriteAsync();
            return;
        }
        AskingOff = true;
        WatchingState = AdminTvWatchingState.Checking;
        Watching = 0;
        // What was just read answers at once.
        if (streams != null) Know(streams, channel.Id);
        Raise();
        _ = FollowWatchingAsync(owner, channel.Id, streams != null);
    }

    private async Task<(bool Asks, AdminTvListStreams? Streams)> SomeoneWatchesAsync(MonitorAuthorityLease owner, string id)
    {
        using var reading = CancellationTokenSource.CreateLinkedTokenSource(owner.Token);
        var read = WatchedNowAsync(owner, reading.Token);
        try
        {
            if (await Task.WhenAny(read, Task.Delay(AskAfter, _time, reading.Token)) != read)
            {
                owner.ThrowIfRetired();
                _ = LetGoAsync(read);
                return (true, null);
            }
            var streams = await read;
            return (Viewers(streams, id) > 0, streams);
        }
        // When the server cannot say, the question is asked, and says so.
        catch (Exception) when (owner.IsCurrent) { return (true, null); }
        finally { reading.Cancel(); }
    }

    /// <summary>What is being watched now. While live channels are off, and on a server that has none, nobody is watching.</summary>
    private async Task<AdminTvListStreams> WatchedNowAsync(MonitorAuthorityLease owner, CancellationToken ct)
    {
        // A cached off result cannot authorize disconnecting viewers. A failed refresh retains its old value.
        if (LiveOn == false)
        {
            await _settings.ReadAsync();
            ct.ThrowIfCancellationRequested();
            if (_settings.Error == null && LiveOn == false) return new();
        }
        try { return await _api.StreamsAsync(owner, ct); }
        catch (Exception error) when (Presentation.IsNotInBuild(error)) { return new(); }
    }

    internal bool? LiveOn => _settings.Value is { } settings ? settings.Enabled && settings.LiveEnabled : null;

    private static async Task LetGoAsync(Task read)
    {
        try { await read; } catch (Exception) { }
    }

    private static int Viewers(AdminTvListStreams streams, string id) => streams.Viewers.Count(viewer => viewer.State != "ended" && viewer.ChannelId == id);

    private void Know(AdminTvListStreams streams, string id)
    {
        Watching = Viewers(streams, id);
        WatchingState = AdminTvWatchingState.Known;
    }

    /// <summary>Who is watching, twice a minute while it is asked.</summary>
    private async Task FollowWatchingAsync(MonitorAuthorityLease owner, string id, bool known)
    {
        Cancel(ref _watchingLoop);
        using var loop = CancellationTokenSource.CreateLinkedTokenSource(owner.Token);
        _watchingLoop = loop;
        try
        {
            while (true)
            {
                var wait = WatchingAgain;
                if (!known && Shown)
                {
                    try
                    {
                        var streams = await WatchedNowAsync(owner, loop.Token);
                        if (!ReferenceEquals(_watchingLoop, loop)) return;
                        Know(streams, id);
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
            }
        }
        catch (Exception) when (loop.IsCancellationRequested) { }
        finally { if (ReferenceEquals(_watchingLoop, loop)) _watchingLoop = null; }
    }

    public void CloseOff()
    {
        if (!AskingOff) return;
        ClearOff();
        Raise();
    }

    /// <summary>The answer to the question: the save goes on with everything it holds.</summary>
    public async Task ConfirmOffAsync()
    {
        if (!AskingOff || IsBusy) return;
        ClearOff();
        await WriteAsync();
    }

    private void ClearOff()
    {
        Cancel(ref _watchingLoop);
        _deciding = null;
        AskingOff = false;
        WatchingState = AdminTvWatchingState.Checking;
        Watching = 0;
    }
}
