using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using SiloPlayer.Core.Helpers;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Api;

namespace SiloPlayer.Services;

/// <summary>
/// WebSocket client for the Silo playback real-time control protocol.
/// Connects to /playback/sessions/{session_id}/control/ws, sends hello, receives commands,
/// responds with ack + result.
/// </summary>
public sealed class PlaybackWebSocket : IDisposable
{
    private readonly string _baseUrl;
    private readonly string _sessionId;
    private readonly SiloApiClient _apiClient;
    private readonly PlaybackApi _playbackApi;
    private readonly ApiRequestContext _authority;
    private ClientWebSocket? _ws;
    private CancellationTokenSource? _cts;
    private volatile bool _terminalOnly;
    private readonly TaskCompletionSource _adminEndReceived = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly HashSet<string> _seenCommandIds = new(StringComparer.Ordinal);
    private readonly object _seenCommandGate = new();
    // The backoff and the Retry-After floor come from PlaybackControlRules.ReconnectDelay.
    private double? _retryAfterSeconds;
    // The code of the server's close frame on the last connection (official socket_close.go codes).
    private int? _closeCode;

    private static readonly string[] SupportedCommands =
    [
        "pause", "unpause", "play_pause", "seek", "set_volume",
        "stop", "terminate", "display_message",
        "server_restarting", "server_shutting_down", "plan_invalidated"
    ];

    /// <summary>Fired when a command is received from the server.</summary>
    public event Func<WebSocketCommand, Task<CommandResult>>? CommandReceived;
    public event Action<PlaybackRealtimeEvent>? EventReceived;
    /// <summary>
    /// Fired when a ticket mint learns the server ended this socket's session because it stayed paused too long
    /// (410 playback_session_paused_timeout, official #5180). A 410 playback_session_ended only stops minting.
    /// </summary>
    public event Action<string, PlaybackSessionEndReason>? SessionEnded;
    public string SessionId => _sessionId;
    internal bool HasAuthority(SiloApiClient client) =>
        ReferenceEquals(_apiClient, client) && client.IsCurrentContext(_authority);

    public PlaybackWebSocket(SiloApiClient apiClient, PlaybackApi playbackApi, string sessionId)
    {
        _apiClient = apiClient;
        _playbackApi = playbackApi;
        _authority = apiClient.CaptureContext();
        _baseUrl = _authority.BaseUrl.TrimEnd('/');
        _sessionId = sessionId;
    }

    public async Task ConnectAsync()
    {
        Disconnect();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        var attempt = 0;

        while (!ct.IsCancellationRequested && _apiClient.IsCurrentContext(_authority))
        {
            if (_terminalOnly) break;
            _retryAfterSeconds = null;
            _closeCode = null;
            var connected = await ConnectOnceAsync(ct);
            if (_terminalOnly || ct.IsCancellationRequested) break;
            if (SiloPlayer.Core.Services.PlaybackControlRules.CloseEndsControl(_closeCode))
            {
                Log("Playback control credential is no longer valid (4002); not reconnecting.");
                break;
            }
            if (connected && SiloPlayer.Core.Services.PlaybackControlRules.CloseResetsBackoff(_closeCode)) attempt = 0;

            var delay = SiloPlayer.Core.Services.PlaybackControlRules.ReconnectDelay(attempt, _retryAfterSeconds, _closeCode);
            attempt++;
            Log($"Reconnecting in {delay.TotalSeconds:0}s");
            try { await Task.Delay(delay, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
        }
    }

    private async Task<bool> ConnectOnceAsync(CancellationToken ct)
    {
        var wsUrl = _baseUrl.Replace("https://", "wss://").Replace("http://", "ws://");
        wsUrl += $"/api/v2/playback/sessions/{Uri.EscapeDataString(_sessionId)}/control/ws";

        var ws = new ClientWebSocket();
        _ws = ws;

        try
        {
            // Tickets are single-use and must be freshly minted on every reconnect.
            var ticket = await _playbackApi.CreateControlTicketAsync(_sessionId, ct);
            if (!_apiClient.IsCurrentContext(_authority)) return false;
            InstalledClientVersion.ApplyTo(ws.Options);
            ws.Options.AddSubProtocol(ticket.Protocol);
            ws.Options.AddSubProtocol("silo.ticket." + ticket.Ticket);
            var logUrl = wsUrl.Contains('?') ? wsUrl[..wsUrl.IndexOf('?')] : wsUrl;
            Log($"Connecting to: {logUrl}");
            await ws.ConnectAsync(new Uri(wsUrl), ct);
            if (ws.SubProtocol != ticket.Protocol)
                throw new InvalidOperationException("Playback control protocol was not negotiated.");
            Log($"Connected successfully");

            // Send hello (use dictionaries — anonymous types break with .NET trimmer)
            await SendJsonAsync(new Dictionary<string, object>
            {
                ["type"] = "hello",
                ["session_id"] = _sessionId,
                ["client"] = new Dictionary<string, object> { ["name"] = "silo-desktop", ["version"] = "1" },
                ["capabilities"] = new Dictionary<string, object> { ["commands"] = SupportedCommands }
            });

            lock (_seenCommandGate) _seenCommandIds.Clear();
            await ReceiveLoop(ws, ct);
            return true;
        }
        catch (ApiException ex) when (SiloPlayer.Core.Services.PlaybackControlRules.TicketRefusalEndsControl(ex.StatusCode))
        {
            Log($"Playback control access ended ({ex.StatusCode}).");
            _cts?.Cancel();
            if (PlaybackSessionEndRules.TicketRefusalEndsPlayback(ex) && _apiClient.IsCurrentContext(_authority))
            {
                try { SessionEnded?.Invoke(_sessionId, PlaybackSessionEndReason.PausedTimeout); }
                catch (Exception handlerError) { Log($"SessionEnded handler error: {handlerError.Message}"); }
            }
            return false;
        }
        catch (ApiException ex)
        {
            // A restarted server answers 404 or 503 while it rebuilds the session; keep trying.
            _retryAfterSeconds = ex.RetryAfterSeconds;
            Log($"Playback control ticket refused ({ex.StatusCode}); retrying.");
            return false;
        }
        catch (Exception ex)
        {
            Log($"Connect failed: {ex.Message}");
            return false;
        }
        finally
        {
            Interlocked.CompareExchange(ref _ws, null, ws);
            try { ws.Abort(); } catch { }
            ws.Dispose();
        }
    }

    // A final progress response can beat the admin command on the existing lane.
    // Never reconnect or let that lane control subsequent playback.
    internal Task RestrictToTerminalCommands()
    {
        _terminalOnly = true;
        return _adminEndReceived.Task;
    }

    public void Disconnect()
    {
        var cts = Interlocked.Exchange(ref _cts, null);
        try { cts?.Cancel(); } catch (ObjectDisposedException) { }
        var socket = Interlocked.Exchange(ref _ws, null);
        try
        {
            if (socket?.State is WebSocketState.Open or WebSocketState.CloseReceived or WebSocketState.Connecting)
                socket.Abort();
        }
        catch { }
        socket?.Dispose();
        cts?.Dispose();
    }

    private async Task ReceiveLoop(ClientWebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[8192];
        var messageBuffer = new WebSocketTextMessage();

        while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
        {
            try
            {
                var result = await ws.ReceiveAsync(buffer, ct);

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    _closeCode = (int?)result.CloseStatus;
                    Log($"Server closed connection ({_closeCode?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "no status"})");
                    break;
                }

                if (!messageBuffer.TryAppend(buffer.AsSpan(0, result.Count)))
                {
                    Log($"Message exceeded {WebSocketTextMessage.DefaultMaxBytes} bytes; closing");
                    break;
                }

                if (result.EndOfMessage)
                {
                    if (!_apiClient.IsCurrentContext(_authority)) break;
                    await HandleMessage(messageBuffer.Take());
                }
            }
            catch (OperationCanceledException) { break; }
            catch (WebSocketException ex)
            {
                Log($"WebSocket error: {ex.Message}");
                break;
            }
        }

        Log("Receive loop ended");
    }

    private async Task HandleMessage(string json, Func<object, Task>? send = null)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var type = root.GetProperty("type").GetString();
            if (type == "event")
            {
                var eventName = root.TryGetProperty("name", out var nameEl) ? nameEl.GetString() ?? "" : "";
                var sessionId = root.TryGetProperty("session_id", out var sessionEl) ? sessionEl.GetString() ?? "" : "";
                var eventPayload = root.TryGetProperty("payload", out var eventPayloadEl)
                    ? eventPayloadEl.Clone()
                    : default;

                if (!string.IsNullOrEmpty(eventName))
                {
                    Log($"Event received: {eventName}");
                    try
                    {
                        EventReceived?.Invoke(new PlaybackRealtimeEvent
                        {
                            SessionId = sessionId,
                            Name = eventName,
                            Payload = eventPayload
                        });
                    }
                    catch (Exception ex)
                    {
                        Log($"EventReceived handler error: {ex.Message}");
                    }
                }

                return;
            }

            if (type != "command") return;

            var commandId = root.GetProperty("command_id").GetString() ?? "";
            var name = root.GetProperty("name").GetString() ?? "";
            // Preserve only terminal deliveries across an in-flight ack and unsubscribe.
            var terminalHandler = name is "stop" or "terminate" ? CommandReceived : null;
            lock (_seenCommandGate)
            {
                if (!_seenCommandIds.Add(commandId)) return;
            }

            // Parse payload
            Dictionary<string, JsonElement>? payload = null;
            if (root.TryGetProperty("payload", out var payloadEl) && payloadEl.ValueKind == JsonValueKind.Object)
            {
                payload = new Dictionary<string, JsonElement>();
                foreach (var prop in payloadEl.EnumerateObject())
                    payload[prop.Name] = prop.Value.Clone();
            }

            var command = new WebSocketCommand
            {
                OriginSessionId = _sessionId,
                CommandId = commandId,
                Name = name,
                Payload = payload,
                // An administrator's reason and who issued the command travel in the envelope, not the payload.
                Reason = root.TryGetProperty("reason", out var reasonEl) && reasonEl.ValueKind == JsonValueKind.String ? reasonEl.GetString() : null,
                IssuedByKind = root.TryGetProperty("issued_by", out var issuedEl) && issuedEl.ValueKind == JsonValueKind.Object
                    && issuedEl.TryGetProperty("kind", out var kindEl) && kindEl.ValueKind == JsonValueKind.String ? kindEl.GetString() : null,
            };

            Log($"Command received: {name} (id={commandId})");

            send ??= SendJsonAsync;
            try
            {
                var ack = send(new Dictionary<string, object>
                {
                    ["type"] = "ack",
                    ["command_id"] = commandId,
                    ["session_id"] = _sessionId,
                    ["status"] = "accepted"
                });
                // The captured handler can deliver the detail even if draining interrupts the ack.
                if (terminalHandler != null && command.IssuedByKind == "admin") _adminEndReceived.TrySetResult();
                await ack;
            }
            catch (Exception ex) when (terminalHandler != null)
            {
                Log($"Terminal command ack failed: {ex.Message}");
            }

            // Execute command
            var handler = terminalHandler ?? CommandReceived;
            if (_terminalOnly && (terminalHandler == null || command.IssuedByKind != "admin")) return;
            var result = new CommandResult { Status = "completed" };
            if (handler != null)
            {
                try
                {
                    result = await handler(command);
                }
                catch (Exception ex)
                {
                    result = new CommandResult { Status = "rejected", Error = ex.Message };
                }
            }

            // Send result
            var resultMsg = new Dictionary<string, string>
            {
                ["type"] = "result",
                ["command_id"] = commandId,
                ["session_id"] = _sessionId,
                ["status"] = result.Status
            };
            if (result.Error != null)
                resultMsg["error"] = result.Error;

            await send(resultMsg);
        }
        catch (Exception ex)
        {
            Log($"HandleMessage error: {ex.Message}");
        }
    }

    private async Task SendJsonAsync(object obj)
    {
        if (_ws?.State != WebSocketState.Open) return;
        var json = JsonSerializer.Serialize(obj);
        var bytes = Encoding.UTF8.GetBytes(json);
        await _ws.SendAsync(bytes, WebSocketMessageType.Text, true, _cts?.Token ?? CancellationToken.None);
    }

    private static void Log(string msg)
    {
        LocalLog.AppendLine("websocket.txt", msg);
    }

    public void Dispose()
    {
        Disconnect();
        _cts?.Dispose();
    }
}

public class WebSocketCommand
{
    /// <summary>Local identity of the receiving socket, independent of the command payload.</summary>
    public string OriginSessionId { get; init; } = "";
    public string CommandId { get; set; } = "";
    public string Name { get; set; } = "";
    public Dictionary<string, JsonElement>? Payload { get; set; }
    /// <summary>The command envelope's top-level reason (an administrator's stop reason).</summary>
    public string? Reason { get; set; }
    /// <summary>The envelope's issued_by.kind, "admin" for an administrator's command.</summary>
    public string? IssuedByKind { get; set; }

    public string? GetString(string key)
    {
        if (Payload == null) return null;
        // Try multiple key variants
        foreach (var k in new[] { key, key.Replace("_", "") })
        {
            if (Payload.TryGetValue(k, out var val) && val.ValueKind == JsonValueKind.String)
                return val.GetString();
        }
        return null;
    }

    public double? GetNumber(params string[] keys)
    {
        if (Payload == null) return null;
        foreach (var key in keys)
        {
            if (Payload.TryGetValue(key, out var val) && val.ValueKind == JsonValueKind.Number)
                return val.GetDouble();
        }
        return null;
    }
}

public class PlaybackRealtimeEvent
{
    public string SessionId { get; set; } = "";
    public string Name { get; set; } = "";
    public JsonElement Payload { get; set; }
}

public class CommandResult
{
    public string Status { get; set; } = "completed";
    public string? Error { get; set; }
}
