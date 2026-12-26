using System.Reflection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;
using SiloPlayer.Services;
using SiloPlayer.ViewModels;

/// <summary>The leave-party question (official #7062): button, host footer and lobby line, mounted and remembered.</summary>
internal static class LeavePartyConfirmNativeFixture
{
    private const BindingFlags Hidden = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static;
    private const string HostFooter = "If you drop, the room waits 2 minutes for you before it ends.";
    private const string GuestNote = "Playback keeps going for the others. Rejoining puts you at the room's position.";

    internal static async Task RunAsync()
    {
        var slot = typeof(SiloPlayer.App).GetField("_services", BindingFlags.NonPublic | BindingFlags.Static)!;
        var previous = (IServiceProvider)slot.GetValue(null)!;
        using var http = new HttpClient(new Refuse()); var client = new SiloApiClient(http);
        client.SetBaseUrl("https://leave-party.fixture.invalid");
        using var auth = new AuthService(client, new AuthApi(client), credentialStore: null);
        auth.SetCurrentUser(new() { Id = "fixture", Role = "user" });
        auth.SelectProfile("fixture", profile: new() { Id = "fixture", Name = "Fixture" });
        using var player = new PlayerService(new PlaybackApi(client), new CatalogApi(client), auth, client,
            new SettingsService(Path.Combine(Program.ResultDirectory, "leave-party-settings")), new SettingsApi(client));
        slot.SetValue(null, new Provider(previous, new() { [typeof(SiloApiClient)] = client, [typeof(AuthService)] = auth }));
        var host = new Grid { RequestedTheme = ElementTheme.Dark }; var window = new Window { Content = host };
        try
        {
            window.AppWindow.Move(new Windows.Graphics.PointInt32(-20000, -20000));
            window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(1440, 900)); window.AppWindow.Show(false);
            await Task.Delay(100);
            await CheckStoreAsync(client, auth);

            var store = typeof(PlayerService).Assembly.GetType("SiloPlayer.Services.RecentPartyStore")!;
            var entryType = store.GetNestedType("Entry", Hidden)!;
            object Entry(string phase, string? role, string? title)
            {
                var entry = Activator.CreateInstance(entryType,
                    "room", "ABCD23", "fixture-proof", DateTimeOffset.UtcNow, phase, false, role, title)!;
                if (title != null)
                {
                    entryType.GetProperty("TitleContentId")!.SetValue(entry, "first");
                    entryType.GetProperty("TitleLibraryId")!.SetValue(entry, 7);
                }
                return entry;
            }

            // (mounted role, remembered entry, phase, expected body, capture)
            var cases = new (string? Mounted, string? Role, string? Title, string Phase, string Body, string? Capture, Action<WatchTogetherRoomViewModel>? DuringRead)[]
            {
                ("host", "host", "The Long Voyage (2024)", "playing", HostFooter, "host-playing", null),
                ("guest", "guest", null, "playing", GuestNote, null, null),
                ("host", "host", "Harbor Lights — S1 E2 \"The Tide\"", "lobby", "Room code · ABCD23 · Harbor Lights — S1 E2 \"The Tide\"", "lobby", null),
                ("guest", null, null, "lobby", "Room code · ABCD23", null, null),
                (null, "host", null, "playing", HostFooter, null, null),
                (null, null, null, "playing", GuestNote, "guest-playing", null),
                (null, "guest", "The Long Voyage (2024)", "lobby", "Room code · ABCD23 · The Long Voyage (2024)", null, null),
                ("guest", "guest", "Previous title", "lobby", "Room code · ABCD23", null, vm => vm.Room = Lobby("second", 7)),
                ("guest", "guest", "Other library", "lobby", "Room code · ABCD23", null, vm => vm.Room = Lobby("first", 8)),
                ("guest", "guest", "No longer staged", "lobby", "Room code · ABCD23", null, vm => vm.Room = Lobby(null, null)),
            };
            static WatchTogetherRoomSnapshot Lobby(string? content, int? library) => new()
            {
                RoomId = "room", Code = "ABCD23", Phase = "lobby", SelfRole = "guest", SelectedContentId = content, SelectedLibraryId = library,
            };
            foreach (var test in cases)
            {
                var coordinator = new WatchTogetherCoordinator(player);
                using var room = new WatchTogetherRoomViewModel(new PlaybackApi(client), client);
                var entry = Entry(test.Phase, test.Role, test.Title);
                var lookup = typeof(WatchTogetherCoordinator).GetProperty("ReadRecentPartyAsync", Hidden)!;
                lookup.SetValue(coordinator, typeof(LeavePartyConfirmNativeFixture).GetMethod(nameof(Remembered), Hidden)!
                    .MakeGenericMethod(entryType).Invoke(null, [entry, (Action)(() => test.DuringRead?.Invoke(room))]));
                typeof(WatchTogetherCoordinator).GetProperty("ConfirmationRoot", Hidden)!
                    .SetValue(coordinator, (Func<XamlRoot?>)(() => host.XamlRoot));
                if (test.Mounted != null)
                {
                    room.RoomId = "room"; room.RoomToken = "fixture-proof"; room.Capabilities.PartyUpgrades = true;
                    var snapshot = test.Phase == "lobby" && test.Title != null ? Lobby("first", 7) : Lobby(null, null);
                    snapshot.Phase = test.Phase;
                    snapshot.SelfRole = test.Mounted;
                    room.Room = snapshot;
                    coordinator.SetActiveRoom(room);
                }
                try
                {
                    var answer = coordinator.ConfirmSoloPlaybackAsync(CancellationToken.None);
                    var dialog = await DialogAsync(host.XamlRoot);
                    Require((string)dialog.Content == test.Body, $"Leave question for {test.Mounted ?? "remembered"} {test.Phase} read: {dialog.Content}");
                    Require((string)dialog.Title == "Leave Watch Party" && dialog.PrimaryButtonText == "Leave and play" &&
                        dialog.CloseButtonText == "Cancel", "Leave question title or buttons differ from the WebUI's.");
                    if (test.Capture != null)
                        foreach (var width in new[] { 1440, 480 })
                        {
                            window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(width, 900)); await Task.Delay(300);
                            await MediaParityNativeFixture.CaptureAsync(dialog, $"leave-party-{test.Capture}-{width}.png");
                        }
                    dialog.Hide();
                    Require(!await answer, "A cancelled leave question allowed playback.");
                    await Task.Delay(200);
                }
                finally { coordinator.ClearActiveRoom(); }
            }
            Program.Log("PASS: leave-party question button, host footer, guest note and code-and-title line, mounted and remembered.");
        }
        finally { window.Close(); slot.SetValue(null, previous); }
    }

    private static async Task CheckStoreAsync(SiloApiClient client, AuthService auth)
    {
        var store = typeof(PlayerService).Assembly.GetType("SiloPlayer.Services.RecentPartyStore")!;
        var directory = Path.Combine(Program.ResultDirectory, "leave-party-history");
        async Task<object> FirstAsync()
        {
            var read = (Task)store.GetMethod("ReadAsync")!.Invoke(null, [client, auth, directory])!; await read;
            return ((System.Collections.IList)read.GetType().GetProperty("Result")!.GetValue(read)!)[0]!;
        }
        static string? Read(object entry, string name) => (string?)entry.GetType().GetProperty(name)!.GetValue(entry);
        var response = new WatchTogetherRoomResponse { Room = new() { RoomId = "room", Code = "ABCD23", SelfRole = "host",
            Phase = "lobby", SelectedContentId = "first", SelectedLibraryId = 7 }, RoomAccessToken = "fixture-proof" };
        Task RememberAsync() => (Task)store.GetMethod("RememberAsync")!.Invoke(null, [client, auth, response, directory])!;
        await RememberAsync();
        var item = new MediaItemDetail { Type = "episode", SeriesTitle = "Harbor Lights", SeasonNumber = 1, EpisodeNumber = 2, Title = "The Tide" };
        var headline = (string)store.GetMethod("Headline", Hidden)!.Invoke(null, [item])!;
        Require(headline == "Harbor Lights — S1 E2 \"The Tide\"", "Stored episode headline: " + headline);
        Task TitleAsync() => (Task)store.GetMethod("SetTitleAsync", Hidden)!.Invoke(null,
            [client, auth, "room", "fixture-proof", response.Room.SelectedContentId, response.Room.SelectedLibraryId, headline, false, directory])!;
        await TitleAsync();
        await RememberAsync();
        var entry = await FirstAsync();
        Require(Read(entry, "Role") == "host" && Read(entry, "Title") == headline, "A remembered party lost its role or title.");

        Task PresenceAsync(bool? left, string proof = "fixture-proof") => (Task)store.GetMethod("MarkPresenceAsync", Hidden)!.Invoke(null,
            [client, auth, "room", proof, "lobby", left, null, response.Room, directory])!;
        await PresenceAsync(true);
        var other = new WatchTogetherRoomResponse { Room = new() { RoomId = "other", Code = "EFGH45" }, RoomAccessToken = "other-proof" };
        await (Task)store.GetMethod("RememberAsync")!.Invoke(null, [client, auth, other, directory])!;
        await PresenceAsync(false, "wrong-proof");
        Require(Read(await FirstAsync(), "RoomId") == "other", "A stale proof promoted an older party.");
        response.Room.SelfRole = "guest";
        await PresenceAsync(false);
        entry = await FirstAsync();
        Require(Read(entry, "RoomId") == "room" && Read(entry, "Role") == "guest" && Read(entry, "Phase") == "lobby" &&
            entry.GetType().GetProperty("Left")!.GetValue(entry) is false && Read(entry, "Title") == headline,
            "Rejoining the second recent room did not restore its presence and headline.");
        response.Room.SelectedLibraryId = 8;
        await PresenceAsync(null);
        Require(Read(await FirstAsync(), "Title") == null, "A library switch retained the previous presentation.");
        await TitleAsync();
        response.Room.SelectedContentId = "second";
        await PresenceAsync(null);
        Require(Read(await FirstAsync(), "Title") == null, "A lobby restage retained the previous headline.");

        // A file written before this change has neither member and must still read.
        var legacy = System.Text.Json.JsonSerializer.Deserialize(
            """{"RoomId":"room","Code":"ABCD23","Token":"t","VisitedAt":"2026-12-25T00:00:00Z","Phase":"lobby","Left":false}""",
            store.GetNestedType("Entry", Hidden)!)!;
        Require(Read(legacy, "Role") == null && Read(legacy, "Title") == null && Read(legacy, "Code") == "ABCD23", "An older remembered party did not read.");
    }

    private static Func<SiloApiClient, AuthService, Task<T?>> Remembered<T>(T entry, Action duringRead) where T : class
        => async (_, _) => { await Task.Yield(); duringRead(); return entry; };

    private static async Task<ContentDialog> DialogAsync(XamlRoot root)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            var dialog = VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Select(popup => popup.Child).OfType<ContentDialog>().FirstOrDefault();
            if (NativeDialogs.IsRealized(dialog)) return dialog;
            await Task.Delay(25);
        }
        throw new InvalidOperationException("The leave question did not open.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class Provider(IServiceProvider fallback, Dictionary<Type, object> values) : IServiceProvider
    {
        public object? GetService(Type type) => values.GetValueOrDefault(type) ?? fallback.GetService(type);
    }

    private sealed class Refuse : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
    }
}
