namespace SiloPlayer.Core.Services.Tv;

/// <summary>
/// The server's clock as far as TV answers have shown it (WebUI <c>lib/tv/serverClock.ts</c>). The guide and On Now
/// carry <c>server_time</c>; its difference to this PC's clock when the answer arrived places the now-line and the
/// ends of programs, so a PC whose clock is minutes off still shows what is on air. <see cref="Changed"/> is raised
/// on the noting thread; handlers marshal.
/// </summary>
public sealed class TvServerClock(TimeProvider? time = null)
{
    /// <summary>A smaller difference is how long the answer took, not the clocks being apart.</summary>
    private static readonly TimeSpan Jitter = TimeSpan.FromMilliseconds(250);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private long _offsetTicks;

    public event Action? Changed;

    /// <summary>Server time minus this PC's.</summary>
    public TimeSpan Offset => new(Interlocked.Read(ref _offsetTicks));

    /// <summary>The server's time now.</summary>
    public DateTimeOffset Now => _time.GetUtcNow() + Offset;

    /// <summary>The offset an answer that just arrived shows.</summary>
    public TimeSpan Measure(DateTimeOffset serverTime) => serverTime - _time.GetUtcNow();

    public void Note(TimeSpan offset)
    {
        if ((offset - Offset).Duration() < Jitter) return;
        Interlocked.Exchange(ref _offsetTicks, offset.Ticks);
        Changed?.Invoke();
    }
}
