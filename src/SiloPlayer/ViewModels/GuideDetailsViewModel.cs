using SiloPlayer.Core.Models.Tv;
using SiloPlayer.Core.Services.Tv;

namespace SiloPlayer.ViewModels;

/// <summary>
/// The details of one cell of the guide, for the panel beside the grid, the sheet and the card at the mouse. They are made of
/// what the grid holds. Two things are asked for beside it, and only while the details are shown somewhere: what is playing in a
/// run of short programs that is on air, which the guide does not say, and a program of which the library has no overview.
/// <para>Used from the view's thread; <c>post</c> queues news to it and never runs it in place.</para>
/// </summary>
public sealed class GuideDetailsViewModel : IDisposable
{
    /// <summary>How long the details must rest on a program before it is read: an arrow key held down asks for none it passes.</summary>
    public static readonly TimeSpan Rest = TimeSpan.FromMilliseconds(200);

    private readonly TvReadCoordinator _reads;
    private readonly Action<Action> _post;
    private readonly ITimer _rest;
    private GuideRow? _row;
    private GuideCell? _cell;
    private (GuideRow Row, GuideCell Cell, bool OnNow, TvOnNowProgram? Playing)? _drawn;
    private ChannelPlayingFollower? _follower;
    private TvRead<TvProgram>.TvWatch? _own;
    private string? _wanted;
    private bool _shown, _disposed;

    public GuideDetailsViewModel(TvReadCoordinator reads, Action<Action> post)
    {
        _reads = reads;
        _post = post;
        _rest = reads.Time.CreateTimer(_ => _post(ReadProgram), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    /// <summary>An answer changed what the details say. Not raised for <see cref="Show"/> or <see cref="Tick"/>.</summary>
    public event Action? Changed;

    public LiveProgramPanel? Panel { get; private set; }

    /// <summary>The program's own read: its guide's description and credits. Null where the library has an overview, and before it answers.</summary>
    public TvProgram? Own => _own?.Read.State.Data is { } program && program.Id == Panel?.Program?.Id ? program : null;

    public string About => LiveProgramText.Overview(Panel?.Summary?.Overview) is { Length: > 0 } overview ? overview : (Own?.Description ?? "").Trim();

    /// <summary>Somebody can see the details. While nobody does nothing is asked for them.</summary>
    public bool IsShown
    {
        get => _shown;
        set
        {
            if (_shown == value || _disposed) return;
            _shown = value;
            Draw();
            // Details that have just opened ask at once.
            ReadProgram();
        }
    }

    /// <summary>The cell to tell of; null for none.</summary>
    public void Show(GuideRow? row, GuideCell? cell)
    {
        if (_disposed) return;
        (_row, _cell) = (row, cell);
        Draw();
    }

    /// <summary>The clock moved on.</summary>
    public void Tick() { if (!_disposed) Draw(); }

    private void Draw()
    {
        var now = _reads.Clock.Now;
        if (_row is not { } row || _cell is not { } cell)
        {
            (Panel, _drawn) = (null, null);
            Follow(null);
            Want(null);
            return;
        }
        var onNow = cell.Contains(now.ToUnixTimeMilliseconds());
        Follow(_shown && onNow && cell.Kind == GuideCellKind.Block ? row.Channel.Id : null);
        var next = (row, cell, onNow, Playing: LiveProgramPanel.PlayingIn(cell, _follower?.Current.Now, now));
        if (_drawn is not { } drawn || !ReferenceEquals(drawn.Row, row) || !ReferenceEquals(drawn.Cell, cell) || drawn.OnNow != onNow || !ReferenceEquals(drawn.Playing, next.Playing))
        {
            _drawn = next;
            Panel = LiveProgramPanel.Of(row, cell, now) with { Playing = next.Playing };
        }
        Want(_shown && Panel!.Program is { } program && LiveProgramText.Overview(Panel.Summary?.Overview).Length == 0 ? program.Id : null);
    }

    private void Follow(string? channelId)
    {
        if (_follower?.ChannelId == channelId) return;
        _follower?.Dispose();
        _follower = null;
        if (channelId == null) return;
        _follower = new(_reads, channelId, _post);
        _follower.Changed += () =>
        {
            if (_disposed) return;
            Draw();
            Changed?.Invoke();
        };
    }

    private void Want(string? programId)
    {
        if (_wanted == programId) return;
        _wanted = programId;
        _own?.Dispose();
        _own = null;
        _rest.Change(programId == null ? Timeout.InfiniteTimeSpan : Rest, Timeout.InfiniteTimeSpan);
    }

    private void ReadProgram()
    {
        if (_disposed || _wanted == null || _own != null) return;
        _rest.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _own = _reads.Program(_wanted).Watch(() => _post(() => { if (!_disposed && _own != null) Changed?.Invoke(); }));
        if (_own.Read.State.Data != null) Changed?.Invoke();
    }

    public void Dispose()
    {
        if (_disposed) return;
        Follow(null);
        Want(null);
        _disposed = true;
        _rest.Dispose();
    }
}
