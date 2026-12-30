using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.ViewModels;

internal static class WatchPartyUpgradesSocketFixture
{
    public static async Task RunAsync()
    {
        using var portProbe = new TcpListener(IPAddress.Loopback, 0);
        portProbe.Start();
        var port = ((IPEndPoint)portProbe.LocalEndpoint).Port;
        portProbe.Stop();
        using var listener = new HttpListener();
        var origin = $"http://127.0.0.1:{port}";
        listener.Prefixes.Add(origin + "/");
        listener.Start();
        var wire = new RoomWire();
        using var http = new HttpClient(wire);
        var api = new SiloApiClient(http);
        api.SetBaseUrl(origin);
        api.SetAccessToken("fixture-access");
        api.SetProfile("profile");
        using var room = new WatchTogetherRoomViewModel(new PlaybackApi(api), api);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        await room.LoadCapabilitiesAsync();
        await room.InitializeAsync("room", "fixture-proof");
        async Task<WebSocket> OpenAsync()
        {
            var connection = await listener.GetContextAsync().WaitAsync(deadline.Token);
            Require(connection.Request.Headers["X-Silo-Client-Version"] == InstalledClientVersion.Current,
                "The room upgrade did not send the installed client version.");
            return (await connection.AcceptWebSocketAsync("silo.room.v2")).WebSocket;
        }

        using var first = await OpenAsync();
        var hello = await ReceiveAsync(first, deadline.Token);
        Require(hello.GetProperty("type").GetString() == "party_features" && hello.GetProperty("preparation").GetBoolean(),
            "An upgraded room socket did not advertise preparation before other messages.");
        await first.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "fixture reconnect", deadline.Token);

        using var second = await OpenAsync();
        hello = await ReceiveAsync(second, deadline.Token);
        Require(hello.GetProperty("type").GetString() == "party_features" && hello.GetProperty("preparation").GetBoolean(),
            "The replacement socket did not advertise preparation.");
        var shown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        room.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(room.PartyActivity) && room.PartyActivity.Count == 1) shown.TrySetResult();
        };
        await SendAsync(second, new { type = "room_activity", event_id = "event", actor_name = "Guest", action = "skip_intro", position_seconds = 30 }, deadline.Token);
        await shown.Task.WaitAsync(deadline.Token);
        var hide = room.SetPickerHiddenAsync(shared: true, "episode", hidden: true);
        var request = await ReceiveTypeAsync(second, "hide_together", deadline.Token);
        var id = request.GetProperty("request_id").GetString();
        Require(request.GetProperty("content_id").GetString() == "episode" && request.GetProperty("hidden").GetBoolean(),
            "Shared dismissal sent the wrong item or visibility.");
        await SendAsync(second, new { type = "party_result", action = "hide_personal", request_id = id, ok = true }, deadline.Token);
        await SendAsync(second, new { type = "party_result", action = "hide_together", request_id = id, ok = false }, deadline.Token);
        Require(!await hide.WaitAsync(deadline.Token), "A mismatched result completed the actual shared dismissal.");

        var accepted = room.SetPickerHiddenAsync(shared: false, "episode", hidden: false);
        var undo = await ReceiveTypeAsync(second, "hide_personal", deadline.Token);
        Require(!undo.GetProperty("hidden").GetBoolean(), "Undo did not restore a personal row item.");
        await SendAsync(second, new { type = "party_result", action = "hide_personal", request_id = undo.GetProperty("request_id").GetString(), ok = true }, deadline.Token);
        Require(await accepted.WaitAsync(deadline.Token), "The correlated personal undo reply was not consumed.");
        foreach (var order in new[] { "result-first", "lobby-first", "conflict" })
        {
            room.ApplyRoomSnapshot(new()
            {
                RoomId = "room", Phase = "playing", SelfCanManageRoom = true, SelectionRevision = 4,
                SelectedContentId = "episode", UpNext = new(order, DateTimeOffset.UtcNow.AddSeconds(8), 1, 2),
            });
            var change = room.AdvancePartyAsync(order, "change");
            var cancel = await ReceiveTypeAsync(second, "advance_action", deadline.Token);
            Require(cancel.GetProperty("action").GetString() == "cancel" && cancel.GetProperty("transition_id").GetString() == order,
                "Change title must cancel the current transition.");
            var result = new { type = "party_result", action = "advance_action", request_id = cancel.GetProperty("request_id").GetString(), ok = true };
            var lobby = new { type = "snapshot", room = new { room_id = "room", phase = "lobby", selection_revision = 5,
                selected_content_id = order == "conflict" ? "other" : "episode" } };
            await SendAsync(second, order == "lobby-first" ? lobby : result, deadline.Token);
            // A following correlated reply is a barrier for processing the first frame.
            var barrier = room.SetPickerHiddenAsync(false, "episode", false);
            var sync = await ReceiveTypeAsync(second, "hide_personal", deadline.Token);
            await SendAsync(second, new { type = "party_result", action = "hide_personal", request_id = sync.GetProperty("request_id").GetString(), ok = true }, deadline.Token);
            Require(await barrier.WaitAsync(deadline.Token) && !change.IsCompleted, "Change title completed on only one frame.");
            await SendAsync(second, order == "lobby-first" ? result : lobby, deadline.Token);
            Require(await change.WaitAsync(deadline.Token) == (order != "conflict"), "Change title accepted the wrong lobby or lost a matching one.");
        }
        Program.Log("PASS: Watch Party preparation negotiation on connect/reconnect, activity and correlated row dismissal/undo.");

        // Official #7004: the sign-in runs out while the server is briefly away. The socket closes, the renewal gets no answer, so the next ticket is
        // refused with a 401 that stands; and a permission change moves the request context meanwhile. The party goes on over a new connection.
        api.SetTokenRefresher(_ => Task.FromResult(false));
        wire.RefusedTickets = 2;
        api.InvalidateAccessContext();
        await second.CloseOutputAsync((WebSocketCloseStatus)4003, "credential expired", deadline.Token);
        using var third = await OpenAsync();
        await ReceiveTypeAsync(third, "party_features", deadline.Token);
        Require(wire.RefusedTickets == 0, "The party came back without asking for its ticket again.");
        api.InvalidateAccessContext();
        // The room says it is connected a moment after its first message went out.
        while (room.ConnectionState != "connected") await Task.Delay(20, deadline.Token);
        var kept = room.SetPickerHiddenAsync(shared: false, "episode", hidden: true);
        var sent = await ReceiveTypeAsync(third, "hide_personal", deadline.Token);
        await SendAsync(third, new { type = "snapshot", room = new { room_id = "room", phase = "lobby",
            selection_revision = 6, selected_content_id = "new-title" } }, deadline.Token);
        await SendAsync(third, new { type = "party_result", action = "hide_personal", request_id = sent.GetProperty("request_id").GetString(), ok = true }, deadline.Token);
        Require(await kept.WaitAsync(deadline.Token), "A permission change made the room connection deaf.");
        bool CanAdopt() => (bool)room.GetType().GetProperty("CanAdoptRoom",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(room)!;
        Require(room.Room?.SelectedContentId == "new-title" && CanAdopt() && room.ConnectionState == "connected",
            "A new staged title or a return to the room lost ownership after a permission change.");
        // Another profile is another viewer: that connection ends and does not come back.
        var asked = wire.Tickets;
        api.SetProfile("someone-else");
        await third.CloseOutputAsync((WebSocketCloseStatus)4003, "credential expired", deadline.Token);
        await Task.Delay(1500, deadline.Token);
        Require(wire.Tickets == asked, "The room connection was opened again for another profile.");
        Program.Log("PASS: Watch Party stays connected through an unanswered sign-in renewal and a permission change, and ends with its profile.");

        async Task<WebSocket> RejoinAsync()
        {
            await room.InitializeAsync("room", "fixture-proof");
            var socket = await OpenAsync();
            await ReceiveTypeAsync(socket, "party_features", deadline.Token);
            while (room.ConnectionState != "connected") await Task.Delay(20, deadline.Token);
            return socket;
        }

        api.SetProfile("profile");
        using var fourth = await RejoinAsync();
        wire.RefusalStatus = HttpStatusCode.Gone;
        wire.RefusedTickets = 1;
        await fourth.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "missed room end", deadline.Token);
        while (room.ConnectionState != "disconnected") await Task.Delay(20, deadline.Token);
        Require(room.ClosedReason == "room_closed" && !CanAdopt(), "A terminal ticket refusal left a reusable room.");

        using var fifth = await RejoinAsync();
        Require(room.ClosedReason == null && CanAdopt(), "Reopening the room retained the terminal refusal.");
        var renewals = 0;
        api.SetTokenRefresher(_ =>
        {
            Interlocked.Increment(ref renewals);
            api.SetAccessToken("fixture-renewed");
            return Task.FromResult(true);
        });
        asked = wire.Tickets;
        wire.RefusalStatus = HttpStatusCode.Unauthorized;
        wire.RefusedTickets = 2;
        await fifth.CloseOutputAsync((WebSocketCloseStatus)4003, "credential expired", deadline.Token);
        while (room.ConnectionState != "disconnected") await Task.Delay(20, deadline.Token);
        Require(wire.Tickets == asked + 2 && renewals == 1 && api.AccessToken == "fixture-renewed",
            "A rejected ticket replay did not stop after one successful renewal.");

        using var sixth = await RejoinAsync();
        asked = wire.Tickets;
        api.SetProfile("replacement");
        Require(!await room.SetPickerHiddenAsync(false, "episode", true).WaitAsync(TimeSpan.FromSeconds(1), deadline.Token),
            "The replacement profile used the previous profile's socket.");
        while (room.ConnectionState != "disconnected") await Task.Delay(20, deadline.Token);
        Require(!CanAdopt() && wire.Tickets == asked, "The old socket survived a send by another profile.");
        Program.Log("PASS: Watch Party retires terminal tickets, rejected refresh replays and outbound sockets owned by another profile.");
    }

    private static async Task<JsonElement> ReceiveTypeAsync(WebSocket socket, string type, CancellationToken ct)
    {
        while (true)
        {
            var message = await ReceiveAsync(socket, ct);
            if (message.GetProperty("type").GetString() == type) return message;
        }
    }

    private static async Task<JsonElement> ReceiveAsync(WebSocket socket, CancellationToken ct)
    {
        var buffer = new byte[4096];
        using var payload = new MemoryStream();
        WebSocketReceiveResult received;
        do
        {
            received = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
            if (received.MessageType != WebSocketMessageType.Text) throw new InvalidOperationException("Expected a text frame from the room client.");
            payload.Write(buffer, 0, received.Count);
        } while (!received.EndOfMessage);
        using var json = JsonDocument.Parse(payload.ToArray());
        return json.RootElement.Clone();
    }

    private static Task SendAsync(WebSocket socket, object message, CancellationToken ct)
        => socket.SendAsync(new ArraySegment<byte>(JsonSerializer.SerializeToUtf8Bytes(message)), WebSocketMessageType.Text, true, ct);

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class RoomWire : HttpMessageHandler
    {
        private int _refused, _tickets;
        internal HttpStatusCode RefusalStatus = HttpStatusCode.Unauthorized;
        internal int RefusedTickets { get => Volatile.Read(ref _refused); set => Volatile.Write(ref _refused, value); }
        internal int Tickets => Volatile.Read(ref _tickets);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/ws-ticket", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _tickets);
                if (RefusedTickets > 0)
                {
                    Interlocked.Decrement(ref _refused);
                    return Task.FromResult(new HttpResponseMessage(RefusalStatus)
                    {
                        Content = new StringContent(JsonSerializer.Serialize(new { title = RefusalStatus.ToString(), status = (int)RefusalStatus }), Encoding.UTF8, "application/problem+json"),
                        RequestMessage = request,
                    });
                }
            }
            var body = request.RequestUri!.AbsolutePath switch
            {
                "/api/v2/watch-together/capabilities" => """{"allowed":true,"state":"available","party_upgrades":true}""",
                "/api/v2/watch-together/rooms/room" => """{"room":{"room_id":"room","phase":"lobby"}}""",
                "/api/v2/watch-together/rooms/room/suggestions" => """{"items":[]}""",
                "/api/v2/watch-together/rooms/room/ws-ticket" => """{"protocol":"silo.room.v2","ticket":"fixture"}""",
                _ => throw new InvalidOperationException("Unexpected synthetic room route."),
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }
    }
}
