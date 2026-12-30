using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using SiloPlayer.Player;

/// <summary>
/// The same local channel, from asking for playback to the first non-black rendered frame.
/// Include the time to close a piece. A source already running sends eight seconds at once,
/// a newly opened one its first picture at once and the rest in real time.
/// </summary>
internal static class LiveTvFirstPictureNativeFixture
{
    internal static async Task RunAsync()
    {
        var encoder = new LiveTvTransportStream(480, 272, 210);
        var pieces = Enumerable.Range(0, 20).Select(i => encoder.Segment(126_000 + i * 90_000, 25)).ToArray();
        foreach (var burst in new[] { 8, 0 })
        {
            var stream = new List<long>();
            var playlist = new List<long>();
            for (var trial = 0; trial < 3; trial++)
            {
                foreach (var closed in new[] { trial % 2 == 0, trial % 2 != 0 })
                    (closed ? playlist : stream).Add(await MeasureAsync(pieces, burst, closed));
            }
            Program.Log($"PASS: {burst}s burst, 1s pieces, first picture in ms. Plain TS [{string.Join(", ", stream)}], " +
                $"closed playlist [{string.Join(", ", playlist)}], median difference {playlist.Order().ElementAt(1) - stream.Order().ElementAt(1)} ms.");
        }
    }

    private static async Task<long> MeasureAsync(byte[][] pieces, int burst, bool closed)
    {
        using var reserve = new TcpListener(IPAddress.Loopback, 0);
        reserve.Start();
        var origin = $"http://127.0.0.1:{((IPEndPoint)reserve.LocalEndpoint).Port}/";
        reserve.Stop();
        using var listener = new HttpListener();
        listener.Prefixes.Add(origin);
        listener.Start();
        using var stop = new CancellationTokenSource();
        using var mpv = new MpvPlayer();
        mpv.Initialize(240, 136);
        mpv.SetProperty("ao", "null");
        mpv.SetProperty("demuxer-lavf-analyzeduration", "0.25");
        var picture = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var clock = new Stopwatch();
        mpv.FrameReady += (pixels, width, height, stride) =>
        {
            if (clock.IsRunning && pixels[height / 4 * stride + width * 2] > 50)
                picture.TrySetResult(clock.ElapsedMilliseconds);
        };
        var serving = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    var context = await listener.GetContextAsync().WaitAsync(stop.Token);
                    using var reply = context.Response;
                    var name = context.Request.Url!.AbsolutePath[1..];
                    if (name == "stream.ts")
                    {
                        reply.ContentType = "video/mp2t";
                        reply.SendChunked = true;
                        for (var i = 0; i < pieces.Length; i++)
                        {
                            var bytes = pieces[i];
                            var from = 0;
                            var frame = 0;
                            for (var at = 0; at <= bytes.Length; at += 188)
                            {
                                // Start of a video PES on PID 256. Keep tables with the first picture.
                                if (at < bytes.Length && ((bytes[at + 1] & 0x5F) != 0x41 || bytes[at + 2] != 0)) continue;
                                if (frame++ == 0) continue;
                                await PaceAsync((i - burst) * 1000 + (frame - 2) * 40);
                                await reply.OutputStream.WriteAsync(bytes.AsMemory(from, at - from), stop.Token);
                                from = at;
                            }
                        }
                        return;
                    }
                    byte[] body;
                    if (name == "index.m3u8")
                    {
                        await PaceAsync((1 - burst) * 1000);
                        reply.ContentType = "application/vnd.apple.mpegurl";
                        var count = Math.Clamp(burst + (int)clock.Elapsed.TotalSeconds, 1, pieces.Length);
                        var list = new StringBuilder("#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-TARGETDURATION:1\n#EXT-X-MEDIA-SEQUENCE:0\n#EXT-X-START:TIME-OFFSET=0\n");
                        for (var i = 0; i < count; i++) list.Append($"#EXTINF:1.000,\n{i}.ts\n");
                        body = Encoding.UTF8.GetBytes(list.ToString());
                    }
                    else
                    {
                        reply.ContentType = "video/mp2t";
                        body = pieces[int.Parse(Path.GetFileNameWithoutExtension(name))];
                    }
                    reply.ContentLength64 = body.Length;
                    await reply.OutputStream.WriteAsync(body, stop.Token);
                }
            }
            catch (Exception error) when (stop.IsCancellationRequested && error is OperationCanceledException or IOException or HttpListenerException or ObjectDisposedException) { }
        });
        try
        {
            clock.Start();
            mpv.LoadLive(origin + (closed ? "index.m3u8" : "stream.ts"), 1);
            return await picture.Task.WaitAsync(TimeSpan.FromSeconds(15));
        }
        finally
        {
            stop.Cancel();
            listener.Close();
            await serving;
        }

        async Task PaceAsync(int due)
        {
            var remaining = due - (int)clock.ElapsedMilliseconds;
            if (remaining > 0) await Task.Delay(remaining, stop.Token);
        }
    }
}
