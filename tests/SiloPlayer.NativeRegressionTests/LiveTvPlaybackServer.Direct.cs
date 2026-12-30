using System.Net;

internal sealed partial class LiveTvPlaybackServer
{
    internal bool GivesDirect { get; init; }
    internal bool HoldsReads { get; init; }
    internal enum DirectSource { None, Broadcast, Avc, MissingRoute }

    internal sealed partial class Session
    {
        internal bool Direct { get; init; }
        internal int StreamReads;
        internal int SecondsSent;
        internal int Gone;
        internal volatile bool EndBody, Changed;

        internal Task WaitForReadyAsync(CancellationToken ct)
        {
            var left = Math.Clamp(_readyAt - _now(), 0, 10);
            return Task.Delay(TimeSpan.FromMilliseconds(Math.Ceiling(left * 1000)), ct);
        }
    }

    private async Task DirectAsync(HttpListenerContext context, Session session)
    {
        var channel = this[session.ChannelId];
        var run = Interlocked.Increment(ref session.StreamReads);
        if (!session.Direct || channel.Source == DirectSource.MissingRoute)
        {
            await ProblemAsync(context, 404, "not_found");
            return;
        }
        if (session.Changed)
        {
            session.End("source_changed");
            Interlocked.Increment(ref session.Gone);
            await ProblemAsync(context, 410, "tv_session_ended");
            return;
        }
        var stream = new LiveTvTransportStream(480, 272, channel.Hue) { Captions = channel.Captions?.Invoke() };
        var response = context.Response;
        response.ContentType = "video/mp2t";
        response.SendChunked = true;
        try
        {
            // The first eight seconds arrive together. Every new answer starts its own clock.
            for (var i = 0; session.EndReason == null && Volatile.Read(ref session.StreamReads) == run; i++)
            {
                if (session.EndBody)
                {
                    session.EndBody = false;
                    return;
                }
                var ticks = ClockStart + i * 90_000L;
                var bytes = channel.Source == DirectSource.Broadcast ? stream.Broadcast(ticks) : stream.Segment(ticks, 25);
                await response.OutputStream.WriteAsync(bytes, _stop.Token);
                await response.OutputStream.FlushAsync(_stop.Token);
                Interlocked.Increment(ref session.SecondsSent);
                if (i >= 7) await Task.Delay(TimeSpan.FromSeconds(1), _stop.Token);
            }
        }
        finally { response.Close(); }
    }
}
