using System.Buffers;
using System.Text;
using System.Text.Json;
using SiloPlayer.Core.Models.DirectConnections;

namespace SiloPlayer.Core.Services.DirectConnections;

/// <summary>A message from the helper, or one the host makes about the helper's process.</summary>
public abstract record DirectEngineEvent;

/// <summary><c>started</c>: the gateway listens and the engine runs. The gateway pipe and token are the host's, never the helper's.</summary>
public sealed record DirectEngineStarted(int Protocol, string NodeKey, int UdpPort, string? EngineVersion,
    IReadOnlyList<string> ProtocolRevisions) : DirectEngineEvent;

/// <summary><c>path</c>: <c>none</c> or <c>direct</c>, and whether the engine holds a router port mapping.</summary>
public sealed record DirectEnginePath(string State, bool PortMapped) : DirectEngineEvent;

/// <summary><c>coordination</c>: <c>ok</c>, <c>retrying</c>, <c>rejected</c> (a 401 or 403; enroll again) or <c>host_mismatch</c>
/// (the netmap's host is not the one the app gave; refetch the capability document).</summary>
public sealed record DirectEngineCoordination(string State, int? Status, int? RetryAfterMs) : DirectEngineEvent;

/// <summary><c>pong</c>: the answer to <c>ping</c> with the same <c>id</c>.</summary>
public sealed record DirectEnginePong(ulong Id) : DirectEngineEvent;

/// <summary><c>log</c>, already redacted by the host.</summary>
public sealed record DirectEngineLog(string Level, string Message) : DirectEngineEvent;

/// <summary><c>error</c>: a refused control message or a failed start.</summary>
public sealed record DirectEngineError(string Code, string Message) : DirectEngineEvent;

/// <summary><c>stopped</c>: the helper's last line before it exits.</summary>
public sealed record DirectEngineStopped(string Reason) : DirectEngineEvent;

/// <summary>Host event: the process ended. <see cref="Unexpected"/> when nobody asked it to stop.</summary>
public sealed record DirectEngineExited(int? ExitCode, bool Unexpected) : DirectEngineEvent;

/// <summary>Host event: the helper was not started (<c>outside_install_directory</c>, <c>reparse_point</c>, <c>hash_mismatch</c>,
/// <c>not_found</c>, <c>launch_failed</c>). It is not retried until the service asks again.</summary>
public sealed record DirectEngineLaunchRefused(string Reason) : DirectEngineEvent;

/// <summary>Host event: three failures (unexpected exits, missed pongs) within ten minutes. The helper is not started again until the app
/// is.</summary>
public sealed record DirectEngineGaveUp(int Failures) : DirectEngineEvent;

/// <summary>Host event: the helper broke the control protocol (<c>line_too_long</c>, <c>invalid_json</c>, <c>invalid_event</c>,
/// <c>write_failed</c>, <c>ping_timeout</c>) and was stopped.</summary>
public sealed record DirectEngineProtocolFailure(string Reason) : DirectEngineEvent;

public sealed class DirectEngineProtocolException(string reason) : Exception("The direct engine broke the control protocol: " + reason)
{
    public string Reason { get; } = reason;
}

/// <summary>The policy members of <c>start</c> and <c>update</c>. Absent members keep the helper's defaults.</summary>
public sealed record DirectEnginePolicy(bool? AckDecimation, int? ReceiveWindowMib);

/// <summary>The API host the helper connects to.</summary>
public sealed record DirectEngineHostKey(string NodeKey, string TlsPin);

/// <summary>An <c>update</c>: each member is sent only when it changed.</summary>
public sealed record DirectEngineUpdate(DirectEngineHostKey? Host, DirectEnginePolicy? Policy, IReadOnlyList<string>? StunServers)
{
    public bool IsEmpty => Host == null && Policy == null && StunServers == null;
}

/// <summary>
/// What the helper needs to start. Holds the node private key; <see cref="ToString"/> never shows it. The ticket is not here:
/// the host sends the latest one it was given.
/// </summary>
public sealed class DirectEngineStartParameters(Uri coordinationUrl, string authority, string nodePrivateKeyHex, DirectEngineHostKey host,
    IReadOnlyList<string> stunServers, DirectEnginePolicy policy, bool portMapping)
{
    public Uri CoordinationUrl { get; } = coordinationUrl;
    /// <summary>The saved base URL's host and port, which the gateway sends as <c>:authority</c> on the direct path.</summary>
    public string Authority { get; } = authority;
    internal string NodePrivateKeyHex { get; } = nodePrivateKeyHex;
    public DirectEngineHostKey Host { get; } = host;
    public IReadOnlyList<string> StunServers { get; } = stunServers;
    public DirectEnginePolicy Policy { get; } = policy;
    public bool PortMapping { get; } = portMapping;
    public override string ToString() => $"DirectEngineStartParameters {{ CoordinationUrl = {CoordinationUrl.GetLeftPart(UriPartial.Path)}, NodePrivateKey = <redacted> }}";
}

/// <summary>
/// The helper control protocol from <c>docs/direct-connections-client.md</c>: one UTF-8 JSON object per line, at most 65,536
/// bytes. A longer line, invalid JSON or a known event with unusable members is a protocol failure. Unknown events and unknown
/// members are ignored.
/// </summary>
public static class DirectEngineProtocol
{
    public const int MaxLineBytes = 65_536;
    public const int ControlProtocolVersion = 1;
    private const int MaxText = 4096;

    /// <summary>Reads one line without its terminator, or null at the end of the stream. A partial last line is dropped.</summary>
    public static async Task<byte[]?> ReadLineAsync(Stream stream, LineBuffer buffer, CancellationToken ct)
    {
        while (true)
        {
            if (buffer.TryTakeLine(out var line)) return line;
            if (buffer.IsFull) throw new DirectEngineProtocolException("line_too_long");
            var read = await stream.ReadAsync(buffer.FreeSpace(), ct).ConfigureAwait(false);
            if (read == 0) return null;
            buffer.Commit(read);
        }
    }

    /// <summary>Accumulates helper output: room for one longest line and its CR LF, never more.</summary>
    public sealed class LineBuffer
    {
        private const int Capacity = MaxLineBytes + 2;
        private readonly byte[] _data = new byte[Capacity];
        private int _start, _end;
        internal bool IsFull => _start == 0 && _end == Capacity;

        internal Memory<byte> FreeSpace()
        {
            if (_start > 0)
            {
                Buffer.BlockCopy(_data, _start, _data, 0, _end - _start);
                _end -= _start;
                _start = 0;
            }
            return _data.AsMemory(_end);
        }

        internal void Commit(int count) => _end += count;

        internal bool TryTakeLine(out byte[] line)
        {
            var index = Array.IndexOf(_data, (byte)'\n', _start, _end - _start);
            if (index < 0) { line = []; return false; }
            var length = index - _start;
            if (length > 0 && _data[index - 1] == '\r') length--;
            if (length > MaxLineBytes) throw new DirectEngineProtocolException("line_too_long");
            line = _data.AsSpan(_start, length).ToArray();
            _start = index + 1;
            return true;
        }
    }

    /// <summary>Parses one helper line. Null for an unknown event; throws for invalid JSON or a malformed known event.</summary>
    public static DirectEngineEvent? ParseEvent(ReadOnlySpan<byte> line)
    {
        if (line.Length > MaxLineBytes) throw new DirectEngineProtocolException("line_too_long");
        JsonDocument document;
        try { document = JsonDocument.Parse(line.ToArray(), new JsonDocumentOptions { MaxDepth = 16 }); }
        catch (JsonException) { throw new DirectEngineProtocolException("invalid_json"); }
        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("ev", out var ev) || ev.ValueKind != JsonValueKind.String)
                throw new DirectEngineProtocolException("invalid_event");
            return ev.GetString() switch
            {
                "started" => Started(root),
                "path" => new DirectEnginePath(Text(root, "state", required: true) == "direct" ? "direct" : "none", Bool(root, "port_mapped") ?? false),
                "pong" => new DirectEnginePong(Id(root)),
                "coordination" => new DirectEngineCoordination(Text(root, "state", required: true)!, Int(root, "status"), Int(root, "retry_after_ms")),
                "log" => new DirectEngineLog(Text(root, "level") ?? "info", Text(root, "msg") ?? ""),
                "error" => new DirectEngineError(Text(root, "code", required: true)!, Text(root, "msg") ?? ""),
                "stopped" => new DirectEngineStopped(Text(root, "reason") ?? ""),
                _ => null,
            };
        }
    }

    private static DirectEngineStarted Started(JsonElement root)
    {
        var nodeKey = Text(root, "node_key", required: true);
        if (!DirectConnectionValues.IsNodeKey(nodeKey)) throw new DirectEngineProtocolException("invalid_event");
        var revisions = new List<string>();
        if (root.TryGetProperty("protocol_revisions", out var list))
        {
            if (list.ValueKind != JsonValueKind.Array || list.GetArrayLength() > 32) throw new DirectEngineProtocolException("invalid_event");
            foreach (var item in list.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String || item.GetString() is not { Length: > 0 and <= 64 } revision)
                    throw new DirectEngineProtocolException("invalid_event");
                revisions.Add(revision);
            }
        }
        return new(Int(root, "protocol") ?? 0, nodeKey!, Int(root, "udp_port") ?? 0, Text(root, "engine_version"), revisions.AsReadOnly());
    }

    private static string? Text(JsonElement root, string name, bool required = false)
    {
        if (!root.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
            return required ? throw new DirectEngineProtocolException("invalid_event") : null;
        if (value.ValueKind != JsonValueKind.String) throw new DirectEngineProtocolException("invalid_event");
        var text = value.GetString() ?? "";
        return text.Length > MaxText ? text[..MaxText] : text;
    }

    private static int? Int(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var number)) throw new DirectEngineProtocolException("invalid_event");
        return number;
    }

    private static bool? Bool(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null) return null;
        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new DirectEngineProtocolException("invalid_event"),
        };
    }

    private static ulong Id(JsonElement root)
    {
        if (!root.TryGetProperty("id", out var value) || value.ValueKind != JsonValueKind.Number || !value.TryGetUInt64(out var id))
            throw new DirectEngineProtocolException("invalid_event");
        return id;
    }

    /// <summary>The first message. Holds the node private key, the gateway token and possibly a ticket: never log it.</summary>
    public static byte[] BuildStart(DirectEngineStartParameters parameters, string gatewayPipe, string gatewayTokenHex, string? ticket)
        => Build(writer =>
        {
            writer.WriteString("op", "start");
            writer.WriteNumber("protocol", ControlProtocolVersion);
            writer.WriteString("coordination_url", parameters.CoordinationUrl.AbsoluteUri.TrimEnd('/'));
            writer.WriteString("authority", parameters.Authority);
            writer.WriteString("node_private_key", parameters.NodePrivateKeyHex);
            WriteHost(writer, parameters.Host);
            WriteStun(writer, parameters.StunServers);
            writer.WriteString("gateway_pipe", gatewayPipe);
            writer.WriteString("gateway_token", gatewayTokenHex);
            WritePolicy(writer, parameters.Policy);
            writer.WriteBoolean("port_mapping", parameters.PortMapping);
            if (!string.IsNullOrEmpty(ticket)) writer.WriteString("ticket", ticket);
        });

    public static byte[] BuildTicket(string ticket) => Build(writer =>
    {
        writer.WriteString("op", "ticket");
        writer.WriteString("ticket", ticket);
    });

    public static byte[] BuildUpdate(DirectEngineUpdate update) => Build(writer =>
    {
        writer.WriteString("op", "update");
        if (update.Host != null) WriteHost(writer, update.Host);
        if (update.Policy != null) WritePolicy(writer, update.Policy);
        if (update.StunServers != null) WriteStun(writer, update.StunServers);
    });

    public static byte[] BuildPing(ulong id) => Build(writer =>
    {
        writer.WriteString("op", "ping");
        writer.WriteNumber("id", id);
    });

    public static byte[] BuildStop() => Build(writer => writer.WriteString("op", "stop"));

    private static void WriteHost(Utf8JsonWriter writer, DirectEngineHostKey host)
    {
        writer.WriteStartObject("host");
        writer.WriteString("node_key", host.NodeKey);
        writer.WriteString("tls_pin", host.TlsPin);
        writer.WriteEndObject();
    }

    private static void WritePolicy(Utf8JsonWriter writer, DirectEnginePolicy policy)
    {
        writer.WriteStartObject("policy");
        if (policy.AckDecimation is { } ack) writer.WriteBoolean("ack_decimation", ack);
        if (policy.ReceiveWindowMib is { } window) writer.WriteNumber("receive_window_mib", window);
        writer.WriteEndObject();
    }

    private static void WriteStun(Utf8JsonWriter writer, IReadOnlyList<string> servers)
    {
        writer.WriteStartArray("stun_servers");
        foreach (var server in servers) writer.WriteStringValue(server);
        writer.WriteEndArray();
    }

    private static byte[] Build(Action<Utf8JsonWriter> body)
    {
        var buffer = new ArrayBufferWriter<byte>(512);
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = false }))
        {
            writer.WriteStartObject();
            body(writer);
            writer.WriteEndObject();
        }
        if (buffer.WrittenCount > MaxLineBytes) throw new InvalidOperationException("A control message is longer than the protocol allows.");
        var line = new byte[buffer.WrittenCount + 1];
        buffer.WrittenSpan.CopyTo(line);
        line[^1] = (byte)'\n';
        return line;
    }

    internal static string Utf8(ReadOnlySpan<byte> bytes) => Encoding.UTF8.GetString(bytes);
}
