using System.Net;
using System.Reflection;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Player;
using SiloPlayer.Services;

internal static class VolumePersistenceNativeFixture
{
    internal static async Task RunAsync()
    {
        using var http = new HttpClient(new RejectNetwork());
        var client = new SiloApiClient(http); client.SetBaseUrl("https://volume.fixture.invalid");
        using var auth = new AuthService(client, new AuthApi(client));
        var settings = new SettingsService(Path.Combine(Program.ResultDirectory, "volume-settings"));
        var initial = settings.Load(); initial.PlayerVolume = 75; initial.PlayerMuted = false; settings.Save(initial);
        PlayerService Create() => new(new PlaybackApi(client), new CatalogApi(client), auth, client, settings, new SettingsApi(client));
        // A real MainWindow supplies the dispatcher; otherwise SaveVolumeState
        // takes its immediate fallback and would not exercise the deferred write.
        if (SiloPlayer.App.MainWindowInstance == null) throw new InvalidOperationException("Volume test requires a real shell dispatcher.");
        using (var player = Create())
        {
            for (var value = 10; value <= 30; value++) { player.Volume = value; player.SaveVolumeState(); }
            if (settings.Load().PlayerVolume != 75) throw new InvalidOperationException("Volume writes were not deferred during input.");
            await Task.Delay(750);
            if (settings.Load().PlayerVolume != 30) throw new InvalidOperationException("Debounced final volume did not persist.");
            player.Volume = 0; player.IsMuted = false; player.SaveVolumeState();
            player.Dispose();
            if (settings.Load().PlayerVolume != 0 || settings.Load().PlayerMuted)
                throw new InvalidOperationException("Immediate shutdown lost pending zero/unmuted volume.");
        }
        await Task.Delay(650);
        if (settings.Load().PlayerVolume != 0) throw new InvalidOperationException("A stale timer overwrote shutdown volume.");
        using (var reopened = Create())
            if (reopened.Volume != 0 || reopened.IsMuted) throw new InvalidOperationException("Reopened player did not restore zero/unmuted volume.");
        Program.Log("PASS: actual shell dispatcher defers volume bursts, flushes zero/unmuted before500ms at shutdown and restores it without stale timer writes.");

        // No native handle: the synchronous getters would return zero/false, not the last observation.
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        foreach (var pending in new[] { false, true })
        {
            using var unavailable = new MpvPlayer();
            typeof(MpvPlayer).GetField("_observedVolume", flags)!.SetValue(unavailable, 37d);
            using (var service = Create())
            {
                typeof(PlayerService).GetField("_mpv", flags)!.SetValue(service, unavailable);
                service.IsMuted = !pending;
                if (pending) { service.Volume = 0; service.SaveVolumeState(); }
            }
            await unavailable.NativeCleanupCompletion.WaitAsync(TimeSpan.FromSeconds(3));
            var saved = settings.Load();
            if (saved.PlayerVolume != (pending ? 0 : 37) || saved.PlayerMuted != !pending)
                throw new InvalidOperationException("Shutdown lost the cached volume/mute or overrode explicit input.");
        }
        Program.Log("PASS: disposal uses cached controls without a native reader and respects pending input.");

        // Like the OSC speaker button, change mute only in mpv, not in PlayerService.
        var lastMute = typeof(MpvPlayer).GetProperty("LastObservedMute", flags)!;
        foreach (var muted in new[] { true, false })
        {
            using var native = new MpvPlayer();
            native.Initialize(16, 16);
            using (var service = Create())
            {
                typeof(PlayerService).GetField("_mpv", flags)!.SetValue(service, native);
                service.IsMuted = !muted;
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                foreach (var value in new[] { !muted, muted })
                {
                    native.SetMute(value);
                    while ((bool?)lastMute.GetValue(native) != value) await Task.Delay(10, timeout.Token);
                }
            }
            await native.NativeCleanupCompletion.WaitAsync(TimeSpan.FromSeconds(3));
            if (settings.Load().PlayerMuted != muted)
                throw new InvalidOperationException($"Shutdown did not save mpv's observed mute={muted}.");
        }
        Program.Log("PASS: shutdown persists both mute and unmute made inside mpv.");
    }

    private sealed class RejectNetwork : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }
}
