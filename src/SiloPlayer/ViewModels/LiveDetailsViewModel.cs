using SiloPlayer.Core.Models.Tv;
using SiloPlayer.Core.Services.Tv;

namespace SiloPlayer.ViewModels;

/// <summary>
/// The details that are open over On Now. They follow the channel, so they show what it plays after a reload: a card names one
/// program after the one on air, and while the details are open the channel's own read lists the ones after it, kept right by the
/// clock. Before it answers, when it fails and when it names nothing on air, they are of what the lists hold, or of the card that
/// opened them. A program the library has no overview for is read by itself, for its guide's description and who is in it.
/// <para>Used from the view's thread; <c>post</c> queues news to it and never runs it in place.</para>
/// </summary>
public sealed class LiveDetailsViewModel : IDisposable
{
    /// <summary>How long the details must rest on a program before its own read is asked for. Those that have just opened ask at once.</summary>
    private static readonly TimeSpan Rest = TimeSpan.FromMilliseconds(200);

    private readonly TvReadCoordinator _reads;
    private readonly Action<Action> _post;
    private readonly Func<string, TvOnNowItem?> _held;
    private readonly ITimer _rest;
    private ChannelPlayingFollower? _follower;
    private ChannelPlaying? _from;
    private TvOnNowItem? _opened, _shown, _read;
    private TvRead<TvProgram>.TvWatch? _own;
    private string? _wanted;
    private bool _disposed;

    /// <param name="held">What a list on the page says of a channel now, if one holds it.</param>
    public LiveDetailsViewModel(TvReadCoordinator reads, Action<Action> post, Func<string, TvOnNowItem?> held)
    {
        _reads = reads;
        _post = post;
        _held = held;
        _rest = reads.Time.CreateTimer(_ => _post(ReadProgram), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    public event Action? Changed;

    /// <summary>What to show; null while the details are closed.</summary>
    public LiveProgramPanel? Panel { get; private set; }

    /// <summary>The program's own read: its guide's description and credits. Null where the library has an overview, and before it answers.</summary>
    public TvProgram? Own => _own?.Read.State.Data is { } program && program.Id == Panel?.Program?.Id ? program : null;

    public string About => LiveProgramText.Overview(Panel?.Summary?.Overview) is { Length: > 0 } overview ? overview : (Own?.Description ?? "").Trim();

    public void Open(TvOnNowItem item)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Close(silently: true);
        _opened = item;
        _follower = new(_reads, item.Channel.Id, _post);
        _follower.Changed += Refresh;
        Draw();
        ReadProgram();
    }

    public void Close() => Close(silently: false);

    /// <summary>The lists on the page changed: what they say of the channel may have.</summary>
    public void Refresh()
    {
        if (_opened == null || _disposed) return;
        Draw();
    }

    private void Draw()
    {
        if (_follower!.Current is { Now: not null } playing)
        {
            if (!ReferenceEquals(playing, _from)) (_read, _from) = (playing.AsItem(), playing);
        }
        else _read = null;
        var item = _read ?? OnAir(_held(_opened!.Channel.Id)) ?? _opened!;
        if (ReferenceEquals(item, _shown)) return;
        _shown = item;
        var before = Panel?.Program?.Id;
        Panel = LiveProgramPanel.Of(item);
        var wanted = Panel?.Program is { } program && LiveProgramText.Overview(Panel.Summary?.Overview).Length == 0 ? program.Id : null;
        if (wanted != _wanted)
        {
            _wanted = wanted;
            _own?.Dispose();
            _own = null;
            if (before != null) _rest.Change(wanted == null ? Timeout.InfiniteTimeSpan : Rest, Timeout.InfiniteTimeSpan);
        }
        Changed?.Invoke();
    }

    private void ReadProgram()
    {
        if (_disposed || _wanted == null || _own != null) return;
        _own = _reads.Program(_wanted).Watch(() => _post(() => { if (!_disposed && _own != null) Changed?.Invoke(); }));
        if (_own.Read.State.Data != null) Changed?.Invoke();
    }

    // Details can be made of a row with a program on air only.
    private static TvOnNowItem? OnAir(TvOnNowItem? item) => item?.Now == null ? null : item;

    private void Close(bool silently)
    {
        if (_opened == null) return;
        _follower?.Dispose();
        _own?.Dispose();
        _rest.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        (_follower, _from, _opened, _shown, _read, _own, _wanted, Panel) = (null, null, null, null, null, null, null, null);
        if (!silently) Changed?.Invoke();
    }

    public void Dispose()
    {
        if (_disposed) return;
        Close(silently: true);
        _disposed = true;
        _rest.Dispose();
    }
}
