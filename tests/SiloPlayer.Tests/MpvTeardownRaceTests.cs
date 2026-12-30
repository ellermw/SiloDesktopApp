using SiloPlayer.Player;

namespace SiloPlayer.Tests;

// Busy native callers must not starve timing-sensitive tests running in parallel.
[Collection("Native streaming")]
public sealed class MpvTeardownRaceTests
{
    [Fact]
    public void FlagReadsDistinguishPlayingFromUnavailableAndRetiredPlayers()
    {
        using var player = new MpvPlayer();
        Assert.False(player.TryGetPropertyFlag("pause", out _));
        player.Initialize(16, 16);
        player.SetProperty("pause", "yes");
        Assert.True(player.TryGetPropertyFlag("pause", out var paused));
        Assert.True(paused);
        player.Play();
        Assert.True(player.TryGetPropertyFlag("pause", out paused));
        Assert.False(paused);
        Assert.False(player.TryGetPropertyFlag("silo-unknown-native-flag", out _));
        player.Dispose();
        Assert.False(player.TryGetPropertyFlag("pause", out _));
    }

    [Fact]
    public async Task FailedInitializationNeverAdmitsConcurrentNativeCalls()
    {
        using var player = new MpvPlayer();
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var initialize = typeof(MpvPlayer).GetMethod("InitializeNative", flags)!;
        var enter = typeof(MpvPlayer).GetMethod("EnterNative", flags)!;
        var created = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var failure = new InvalidOperationException("Injected initialization failure");
        Action configure = () =>
        {
            created.SetResult();
            release.Wait(TimeSpan.FromSeconds(8));
            throw failure;
        };
        var attempt = Task.Run(() => Assert.Throws<System.Reflection.TargetInvocationException>(
            () => initialize.Invoke(player, [configure])));
        try
        {
            await created.Task.WaitAsync(TimeSpan.FromSeconds(4));
            using var lease = Assert.IsAssignableFrom<IDisposable>(enter.Invoke(player, null));
            Assert.False((bool)lease.GetType().GetProperty("Active")!.GetValue(lease)!);
            Assert.False(player.TryGetPropertyFlag("pause", out _));
        }
        finally { release.Set(); }
        Assert.Same(failure, (await attempt).InnerException);
        await player.NativeCleanupCompletion.WaitAsync(TimeSpan.FromSeconds(8));
        Assert.False(player.TryGetPropertyFlag("pause", out _));
    }

    [Fact]
    public async Task DisposeReturnsBeforeAnInFlightCallRetires()
    {
        using var player = new MpvPlayer();
        player.Initialize(16, 16);
        var enterNative = typeof(MpvPlayer).GetMethod("EnterNative", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(enterNative);
        using (var lease = Assert.IsAssignableFrom<IDisposable>(enterNative.Invoke(player, null)))
        {
            var dispose = Task.Factory.StartNew(player.Dispose, CancellationToken.None,
                TaskCreationOptions.LongRunning, TaskScheduler.Default);
            await dispose.WaitAsync(TimeSpan.FromSeconds(1));
            Assert.False(player.NativeCleanupCompletion.IsCompleted);
            Assert.False(player.TryGetPropertyFlag("pause", out _));
        }
        await player.NativeCleanupCompletion.WaitAsync(TimeSpan.FromSeconds(8));
        Assert.Throws<ObjectDisposedException>(() => player.Initialize(16, 16));
    }

    // UI timers and background playback tasks read and write mpv properties
    // while the player can be disposed. Without call leases, a caller that
    // passed the handle check could enter libmpv after mpv_terminate_destroy.
    [Fact]
    public async Task ConcurrentPropertyCallsDuringDisposeNeverReachADestroyedHandle()
    {
        for (var round = 0; round < 25; round++)
        {
            var player = new MpvPlayer();
            player.Initialize(16, 16);
            player.SetProperty("ao", "null");
            player.SetProperty("video", "no");

            using var stop = new CancellationTokenSource();
            var calls = 0L;
            var workers = Enumerable.Range(0, 4).Select(worker => Task.Run(() =>
            {
                while (!stop.IsCancellationRequested)
                {
                    try
                    {
                        _ = player.GetPropertyDouble("volume");
                        _ = player.GetPropertyFlag("pause");
                        player.SetProperty("volume", worker % 2 == 0 ? "40" : "60");
                        _ = player.IsPositionCached(1);
                        _ = player.GetMute();
                        _ = player.ReadMediaNetworkObservation();
                        player.SendKeypress("ignored-key");
                    }
                    catch (ObjectDisposedException)
                    {
                        // Command-based calls report disposal instead of entering native code.
                    }
                    Interlocked.Increment(ref calls);
                }
            })).ToArray();

            try
            {
                await Task.Delay(15 + round % 5 * 5);
                var dispose = Task.Factory.StartNew(player.Dispose, CancellationToken.None,
                    TaskCreationOptions.LongRunning, TaskScheduler.Default);
                try { await dispose.WaitAsync(TimeSpan.FromSeconds(3)); }
                catch (TimeoutException error) { throw new TimeoutException($"Dispose did not return in three seconds in round {round + 1}.", error); }
            }
            finally
            {
                stop.Cancel();
                await Task.WhenAll(workers).WaitAsync(TimeSpan.FromSeconds(4));
            }
            await player.NativeCleanupCompletion.WaitAsync(TimeSpan.FromSeconds(8));

            Assert.True(Interlocked.Read(ref calls) > 0);
            Assert.Equal(0, player.GetPropertyDouble("volume"));
            Assert.False(player.GetPropertyFlag("pause"));
            player.SetProperty("volume", "10");
        }
    }
}
