using System.Net;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Services;
using SiloPlayer.ViewModels;
using SiloPlayer.Views;

internal static class RoomNavigationOwnershipNativeFixture
{
    internal static async Task RunAsync()
    {
        var mode = Environment.GetEnvironmentVariable("SILO_NATIVE_ROOM_LIFECYCLE") ?? "superseded";
        await RunNavigationAsync(mode, upgraded: false);
        if (mode == "leave-only") await RunNavigationAsync(mode, upgraded: true);
    }

    private static async Task RunNavigationAsync(string mode, bool upgraded)
    {
        var field = typeof(SiloPlayer.App).GetField("_services", BindingFlags.NonPublic | BindingFlags.Static)!;
        var previous = (IServiceProvider)field.GetValue(null)!;
        using var wire = new Wire(mode); using var http = new HttpClient(wire);
        var client = new SiloApiClient(http); client.SetBaseUrl("https://room-lifecycle.invalid");
        var playback = new PlaybackApi(client);
        using var auth = new AuthService(client, new AuthApi(client), credentialStore: null);
        auth.SetCurrentUser(new() { Id = "fixture", Role = "user" });
        auth.SelectProfile("fixture", profile: new() { Id = "fixture", Name = "Fixture" });
        using var player = new PromptPlayer(playback, auth, client);
        typeof(PlayerService).GetProperty("ConfirmSoloPlayback", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(player, (Func<CancellationToken, Func<bool>, Task<bool>>)((_, _) => { player.Prompts++; return player.Answer; }));
        var owned = new List<WatchTogetherRoomViewModel>();
        var services = new Services(previous, new()
        {
            [typeof(SiloApiClient)] = client, [typeof(HttpClient)] = http, [typeof(PlaybackApi)] = playback,
            [typeof(CatalogApi)] = new CatalogApi(client), [typeof(AuthService)] = auth, [typeof(PlayerService)] = player,
        }, () => { var vm = new WatchTogetherRoomViewModel(playback, client); owned.Add(vm); return vm; });
        field.SetValue(null, services);
        var coordinator = new WatchTogetherCoordinator(player); services.Values[typeof(WatchTogetherCoordinator)] = coordinator;
        var frame = new Frame(); var window = new Window { Content = frame };
        try
        {
            window.AppWindow.Move(new Windows.Graphics.PointInt32(-20000, -20000));
            window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(1100, 900)); window.AppWindow.Show(false);
            if (mode == "shared")
            {
                var initial = new WatchTogetherRoomViewModel(playback, client) { RoomId = "existing", RoomToken = "fixture-existing", Room = new() { RoomId = "existing", Phase = "lobby" } };
                owned.Add(initial); coordinator.SetActiveRoom(initial);
            }
            frame.Navigate(typeof(WatchTogetherRoomPage), new WatchTogetherRoomNavigationArgs { RoomId = "a", RoomAccessToken = "fixture-a" });
            var oldPage = (WatchTogetherRoomPage)frame.Content;
            await wire.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            if (mode is "leave-only" or "clear" or "authority" or "end-join")
            {
                frame.Navigate(typeof(Page));
                if (mode == "leave-only")
                {
                    // Exercise the official response unchanged as well as the upgraded client path.
                    if (upgraded)
                        oldPage.ViewModel.PropertyChanged += (_, e) =>
                        {
                            if (e.PropertyName == nameof(WatchTogetherRoomViewModel.Room))
                                oldPage.ViewModel.Capabilities.PartyUpgrades = true;
                        };
                    await CheckShuffleHandoffAsync(player, client, coordinator, wire, upgraded);
                }
                if (mode == "clear") coordinator.ClearActiveRoom();
                if (mode == "authority") auth.ConfigureServer("https://room-other.invalid");
                if (mode == "end-join")
                {
                    await oldPage.ViewModel.CloseRoomCommand.ExecuteAsync(null);
                    if (oldPage.ViewModel.ClosedReason != "host_left")
                        throw new InvalidOperationException("End did not close the room while its initial snapshot was pending.");
                }
            }
            else
            {
                frame.Navigate(typeof(WatchTogetherRoomPage), new WatchTogetherRoomNavigationArgs { RoomId = "b", RoomAccessToken = "fixture-b" });
                await Until(() => coordinator.ActiveRoom?.RoomId == "b");
            }
            wire.Release.TrySetResult(); await Task.Delay(400);
            var active = coordinator.ActiveRoom;
            var expected = mode is "clear" or "authority" or "end-join" ? null : mode == "leave-only" ? "a" : "b";
            Program.Log($"Room lifecycle {mode}: expected={expected ?? "none"}, actual={active?.RoomId ?? "none"}.");
            if (active?.RoomId != expected) throw new InvalidOperationException("A stale navigation changed authoritative room ownership.");
            var starts = (Delegate?)typeof(WatchTogetherCoordinator).GetField("PlaybackStartRequested", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(coordinator);
            var count = starts?.GetInvocationList().Length ?? 0;
            if (count != (mode is "leave-only" or "clear" or "authority" or "end-join" ? 0 : 1))
                throw new InvalidOperationException("Stale room page retained or duplicated a playback-start handler.");
            if (mode == "held-join" && wire.Requests.Any(path => path.Contains("/rooms/a/", StringComparison.Ordinal)))
                throw new InvalidOperationException("Superseded initialization issued follow-up room requests after its held response.");
            if (mode == "leave-only")
            {
                frame.Navigate(typeof(WatchTogetherRoomPage), new WatchTogetherRoomNavigationArgs { RoomId = "a", RoomAccessToken = "fixture-a" });
                await Task.Delay(150);
                starts = (Delegate?)typeof(WatchTogetherCoordinator).GetField("PlaybackStartRequested", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(coordinator);
                if (starts?.GetInvocationList().Length != 1) throw new InvalidOperationException("Reopening the room duplicated its auto-start handler.");
            }
            Program.Log("PASS: actual room page navigation retains only the authoritative room and current page handler; current off-page room continuation is preserved.");
        }
        finally
        {
            wire.Release.TrySetResult(); frame.Navigate(typeof(Page)); await Task.Delay(100); coordinator.ClearActiveRoom();
            foreach (var room in owned) room.Dispose();
            window.Close(); field.SetValue(null, previous);
        }
    }

    private sealed class PromptPlayer(PlaybackApi playback, AuthService auth, SiloApiClient client)
        : PlayerService(playback, new CatalogApi(client), auth, client,
            new SettingsService(Path.Combine(Program.ResultDirectory, "room-settings")), new SettingsApi(client))
    {
        internal int Prompts;
        internal Task<bool> Answer = Task.FromResult(false);
    }

    private static async Task CheckShuffleHandoffAsync(PromptPlayer player, SiloApiClient client, WatchTogetherCoordinator coordinator, Wire wire, bool upgraded)
    {
        var failures = 0;
        player.ShuffleFailed += _ => failures++;
        await player.StartShuffleAsync(new("library", "7")).WaitAsync(TimeSpan.FromSeconds(3));
        if (player.Prompts != 1 || wire.Creates != 0 || failures != 0)
            throw new InvalidOperationException("Refusing shuffle must not create a shuffle or report a failure.");
        player.Answer = Task.FromException<bool>(new InvalidOperationException("Fixture prompt failed."));
        await player.StartShuffleAsync(new("library", "7")).WaitAsync(TimeSpan.FromSeconds(3));
        if (player.Prompts != 2 || wire.Creates != 0 || failures != 1)
            throw new InvalidOperationException("A failed shuffle prompt must report once without creating a shuffle.");

        // Hold actual playback before the decoder. A scoped Play can be accepted at
        // this gate without changing playback generation, so order matters here.
        object? Field(string name) => typeof(PlayerService).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(player);
        var gate = (SemaphoreSlim)Field("_authoritySwitchGate")!;
        player.Answer = Task.FromResult(true);
        foreach (var scenario in new[] { "newer-play", "accepted", "replacement", "late-lobby" })
        {
            var original = player.ActiveShuffle;
            if (scenario == "replacement" && (original == null || player.ShuffleNext?.ContentId != "next"))
                throw new InvalidOperationException("Expected an established shuffle before replacing it.");
            var reservation = Field("_viewerPlayReservation");
            var expectedPrompts = player.Prompts + 1;
            var creates = wire.Creates;
            wire.ReleaseShuffle = new(TaskCreationOptions.RunContinuationsAsynchronously);
            using var stop = new CancellationTokenSource();
            await gate.WaitAsync();
            var shuffle = player.StartShuffleAsync(new("library", "7"), stop.Token);
            var play = Task.CompletedTask;
            try
            {
                await Until(() => wire.Creates == creates + 1);
                if (player.Prompts != expectedPrompts) throw new InvalidOperationException("Shuffle was created without exactly one confirmation.");
                if (scenario is "newer-play" or "replacement")
                {
                    play = player.PlayAsync("newer", expectedIdentityContext: client.CaptureIdentityContext(), cancellationToken: stop.Token);
                    if (ReferenceEquals(reservation, Field("_viewerPlayReservation")) || play.IsCompleted)
                        throw new InvalidOperationException("Newer Play did not reserve playback.");
                    reservation = Field("_viewerPlayReservation");
                    expectedPrompts++;
                }
                if (scenario == "late-lobby")
                {
                    wire.Release.TrySetResult();
                    await Until(() => coordinator.ActiveRoom is { Capabilities.StagedSelection: true, Room.Phase: "lobby" } room &&
                        room.Capabilities.PartyUpgrades == upgraded);
                }
                var intent = Field("_latestPlayIntent");
                wire.ReleaseShuffle.TrySetResult();
                if (scenario == "accepted")
                {
                    await Until(() => !ReferenceEquals(reservation, Field("_viewerPlayReservation")));
                    if (player.IsShufflePlayback) throw new InvalidOperationException("A queued shuffle displaced the current title before admission.");
                }
                else
                {
                    await shuffle.WaitAsync(TimeSpan.FromSeconds(3));
                    if (player.ActiveShuffleId != original?.Id || !ReferenceEquals(player.ActiveShuffle, original) ||
                        !ReferenceEquals(reservation, Field("_viewerPlayReservation")) ||
                        (scenario is "newer-play" or "replacement") && play.IsCompleted || scenario == "late-lobby" && coordinator.ActiveRoom?.RoomId != "a")
                        throw new InvalidOperationException($"Late shuffle displaced {scenario}.");
                }
                if (player.Prompts != expectedPrompts || failures != 1 ||
                    !ReferenceEquals(intent, Field("_latestPlayIntent")))
                    throw new InvalidOperationException($"Shuffle handoff changed confirmation order, repeated the prompt or failed: {scenario}.");
            }
            finally
            {
                stop.Cancel();
                gate.Release();
                await Task.WhenAll(shuffle, play);
            }
            if (scenario == "accepted")
            {
                if (player.IsShufflePlayback) throw new InvalidOperationException("Canceled admission published a shuffle.");
                var active = (SiloPlayer.Core.Services.ShufflePlaybackController)typeof(PlayerService)
                    .GetProperty("ShuffleController", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(player)!;
                await active.StartAsync(new("library", "7"));
            }
            if (scenario == "replacement")
            {
                if (player.ActiveShuffleId != original!.Id || !ReferenceEquals(player.ShuffleNext, original.Next))
                    throw new InvalidOperationException("Canceling the queued Play lost the original shuffle or next pick.");
                await player.StopShuffleAsync();
            }
        }
    }

    private static async Task Until(Func<bool> done)
    {
        var limit = DateTime.UtcNow.AddSeconds(3);
        while (!done() && DateTime.UtcNow < limit) await Task.Delay(15);
        if (!done()) throw new InvalidOperationException("Current room did not become active.");
    }

    private sealed class Services(IServiceProvider fallback, Dictionary<Type, object> values, Func<WatchTogetherRoomViewModel> factory) : IServiceProvider
    {
        internal Dictionary<Type, object> Values => values;
        public object? GetService(Type type) => type == typeof(WatchTogetherRoomViewModel) ? factory() : values.GetValueOrDefault(type) ?? fallback.GetService(type);
    }

    private sealed class Wire(string mode) : HttpMessageHandler
    {
        private int _capabilities;
        internal int Creates;
        internal TaskCompletionSource ReleaseShuffle = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal List<string> Requests { get; } = [];
        internal TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            if (uri.Host != "room-lifecycle.invalid") throw new InvalidOperationException("External room fixture request refused.");
            var path = uri.AbsolutePath;
            lock (Requests) Requests.Add(path);
            if (path == "/api/v2/shuffles" && request.Method == HttpMethod.Post)
            {
                var id = Interlocked.Increment(ref Creates);
                await ReleaseShuffle.Task.WaitAsync(ct);
                return Json(JsonSerializer.Serialize(new { id = $"shuffle-{id}", scope = new { kind = "library", id = "7", title = "Movies" },
                    current = new { content_id = "current", type = "movie" }, next = new { content_id = "next", type = "movie" } }));
            }
            if (path.EndsWith("/capabilities", StringComparison.Ordinal))
            {
                if (Interlocked.Increment(ref _capabilities) == 1 && mode is not ("held-join" or "end-join"))
                { Started.TrySetResult(); await Release.Task.WaitAsync(ct); }
                if (mode == "leave-only")
                    return Json("""{"revision":"fixture","state":"available","allowed":true,"staged_selection":true,"lobby_ready":true}""");
                return Json("{}");
            }
            if (path.EndsWith("/rooms/a", StringComparison.Ordinal) || path.EndsWith("/rooms/b", StringComparison.Ordinal))
            {
                if (request.Method == HttpMethod.Delete) return new(HttpStatusCode.NoContent);
                var id = path.EndsWith("/a", StringComparison.Ordinal) ? "a" : "b";
                if (id == "a" && mode is "held-join" or "end-join") { Started.TrySetResult(); await Release.Task.WaitAsync(ct); }
                return Json(JsonSerializer.Serialize(new { room = new { room_id = id, phase = "lobby", guest_control_policy = "host_only" } }));
            }
            // The fixture has no socket service, but the lobby still exists. A 404 would retire it.
            if (path.Contains("ticket", StringComparison.Ordinal)) return new(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{}") };
            return Json("{\"items\":[],\"suggestions\":[]}");
        }
        private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };
    }
}
