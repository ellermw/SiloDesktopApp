using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SiloPlayer.Core.Services.DirectConnections;
using static SiloPlayer.Tests.DirectConnectionSamples;

namespace SiloPlayer.Tests;

/// <summary>The engine host over a scripted process: start message, gateway pipe and token, liveness, give-up, standard error.</summary>
public sealed class DirectConnectionEngineHostTests
{
    private static readonly string[] StartMembers =
    [
        "op", "protocol", "coordination_url", "authority", "node_private_key", "host", "stun_servers", "gateway_pipe", "gateway_token",
        "policy", "port_mapping", "ticket",
    ];

    private sealed class Harness : IAsyncDisposable
    {
        public string Directory { get; } = Path.Combine(Path.GetTempPath(), "dc-host-" + Guid.NewGuid().ToString("N"));
        public string HelperPath { get; }
        public string Sha256 { get; }
        public DirectConnectionTestClock Clock { get; } = new();
        public FakeDirectEngineLauncher Launcher { get; } = new();
        public DirectConnectionCaptureLog Log { get; } = new();
        public ConcurrentQueue<DirectEngineHostEvent> Events { get; } = new();
        public DirectEngineHost Host { get; }
        public const string NodePrivateKey = "7f7e7d7c7b7a79787776757473727170f0e0d0c0b0a090807060504030201011";

        public static readonly Dictionary<string, string> AppEnvironment = new(StringComparer.OrdinalIgnoreCase)
        {
            ["SystemRoot"] = @"C:\Windows", ["windir"] = @"C:\Windows", ["TEMP"] = @"C:\Temp", ["TMP"] = @"C:\Temp",
            ["GODEBUG"] = "x=1", ["HTTPS_PROXY"] = "http://proxy.invalid", ["TS_DEBUG_ANY"] = "1", ["USERPROFILE"] = @"C:\Users\someone",
        };

        public Harness(string? expectedSha256 = null)
        {
            System.IO.Directory.CreateDirectory(Directory);
            HelperPath = Path.Combine(Directory, DirectEngineFileGuard.HelperFileName);
            File.WriteAllBytes(HelperPath, Encoding.ASCII.GetBytes("not a real helper, only hashed"));
            Sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(HelperPath))).ToLowerInvariant();
            Host = new DirectEngineHost(new(HelperPath, expectedSha256 ?? Sha256, Directory), Launcher, Clock, Log,
                name => AppEnvironment.TryGetValue(name, out var value) ? value : null);
            Host.EventReceived += Events.Enqueue;
        }

        public static DirectEngineStartParameters Parameters() => new(new Uri("https://silo.example/base/api/v2/direct-connections"),
            "silo.example", NodePrivateKey, new(ApiNodeKey, TlsPin), ["stun.example:3478"], new(true, 16), portMapping: true);

        public async Task<FakeDirectEngineProcess> StartAsync(string? ticket = null, int expected = 1)
        {
            Host.Start(Parameters(), ticket);
            return await LaunchedAsync(expected);
        }

        public async Task<FakeDirectEngineProcess> LaunchedAsync(int count)
        {
            await DirectConnectionWait.UntilAsync(() => Launcher.Count >= count, "launch " + count);
            return Launcher.Started.ElementAt(count - 1);
        }

        public async Task<T> EventAsync<T>(Func<T, bool>? match = null) where T : DirectEngineEvent
        {
            T? found = null;
            await DirectConnectionWait.UntilAsync(() =>
                (found = Events.Select(e => e.Event).OfType<T>().FirstOrDefault(e => match == null || match(e))) != null, typeof(T).Name);
            return found!;
        }

        public DirectEngineHostEvent Item<T>() where T : DirectEngineEvent => Events.First(e => e.Event is T);

        public async ValueTask DisposeAsync()
        {
            await Host.DisposeAsync();
            try { System.IO.Directory.Delete(Directory, recursive: true); } catch (IOException) { }
        }
    }

    private static JsonElement Json(string line) => JsonDocument.Parse(line).RootElement.Clone();

    private static string StartedLine(string nodeKey = DeviceNodeKey)
        => "{\"ev\":\"started\",\"protocol\":1,\"node_key\":\"" + nodeKey + "\",\"udp_port\":50000,\"engine_version\":\"test\",\"protocol_revisions\":[\"1\"],\"future\":true}\n";

    [Fact]
    public async Task DirectConnectionHostStartSendsExactlyTheDocumentedMembersFirst()
    {
        await using var h = new Harness();
        var process = await h.StartAsync(Ticket(1));
        var start = Json(await process.NextInputAsync());
        Assert.Equal(StartMembers.Order(), start.EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal("start", start.GetProperty("op").GetString());
        Assert.Equal(1, start.GetProperty("protocol").GetInt32());
        Assert.Equal("https://silo.example/base/api/v2/direct-connections", start.GetProperty("coordination_url").GetString());
        Assert.Equal("silo.example", start.GetProperty("authority").GetString());
        Assert.Equal(Harness.NodePrivateKey, start.GetProperty("node_private_key").GetString());
        Assert.Equal(new[] { "node_key", "tls_pin" }, start.GetProperty("host").EnumerateObject().Select(p => p.Name));
        Assert.Matches("^SiloPlayer\\.DirectEngine\\.[0-9a-f]{32}$", start.GetProperty("gateway_pipe").GetString());
        Assert.Matches("^[0-9a-f]{64}$", start.GetProperty("gateway_token").GetString());
        Assert.True(start.GetProperty("port_mapping").GetBoolean());
        Assert.Equal(Ticket(1), start.GetProperty("ticket").GetString());

        // No arguments, its own directory, and only the four variables.
        var spec = process.Spec!;
        Assert.Equal(h.HelperPath, spec.FileName, ignoreCase: true);
        Assert.Equal(h.Directory, spec.WorkingDirectory, ignoreCase: true);
        Assert.Null(spec.Arguments);
        Assert.Equal(new[] { "SystemRoot", "TEMP", "TMP", "windir" }, spec.Environment.Keys.Order(StringComparer.OrdinalIgnoreCase));

        // started carries the gateway the host chose and the process it started.
        await process.WriteOutputAsync(StartedLine());
        var started = await h.EventAsync<DirectEngineStarted>();
        Assert.Equal(DeviceNodeKey, started.NodeKey);
        var gateway = h.Item<DirectEngineStarted>().Gateway!;
        Assert.Equal(start.GetProperty("gateway_pipe").GetString(), gateway.PipeName);
        Assert.Equal(start.GetProperty("gateway_token").GetString(), gateway.Token);
        Assert.Equal(process.Id, gateway.ProcessId);
        Assert.DoesNotContain(gateway.Token, gateway.ToString());
        Assert.DoesNotContain(gateway.Token, h.Log.All);
        Assert.DoesNotContain(Harness.NodePrivateKey, h.Log.All);
        Assert.DoesNotContain("dct1_", h.Log.All);
    }

    [Fact]
    public async Task DirectConnectionHostChoosesAFreshPipeAndTokenForEveryStart()
    {
        await using var h = new Harness();
        var first = Json(await (await h.StartAsync()).NextInputAsync());
        var second = Json(await (await h.StartAsync(expected: 2)).NextInputAsync());
        Assert.NotEqual(first.GetProperty("gateway_pipe").GetString(), second.GetProperty("gateway_pipe").GetString());
        Assert.NotEqual(first.GetProperty("gateway_token").GetString(), second.GetProperty("gateway_token").GetString());
        // The first process was asked to stop by closing its input.
        await h.Launcher.Started.First().InputClosed.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task DirectConnectionHostSendsTicketUpdateAndPingWithOnlyTheirMembers()
    {
        await using var h = new Harness();
        var process = await h.StartAsync();
        await process.NextInputAsync();
        h.Host.SendTicket(1, Ticket(2));
        h.Host.SendUpdate(1, new(null, null, ["stun2.example:3478"]));
        h.Host.SendTicket(99, Ticket(3)); // Another instance: dropped.
        Assert.Equal("{\"op\":\"ticket\",\"ticket\":\"" + Ticket(2) + "\"}", await process.NextInputAsync());
        Assert.Equal("{\"op\":\"update\",\"stun_servers\":[\"stun2.example:3478\"]}", await process.NextInputAsync());

        await process.WriteOutputAsync(StartedLine());
        await h.EventAsync<DirectEngineStarted>();
        h.Clock.Advance(DirectEngineHost.PingInterval);
        Assert.Equal("{\"op\":\"ping\",\"id\":1}", await process.NextInputAsync());
    }

    [Fact]
    public async Task DirectConnectionHostPongKeepsTheHelperAliveAndAMissedPongRestartsIt()
    {
        await using var h = new Harness();
        var process = await h.StartAsync();
        await process.NextInputAsync();
        Assert.Empty(h.Clock.Pending.Where(p => p == DirectEngineHost.PingInterval)); // No ping before started.
        await process.WriteOutputAsync(StartedLine());
        await h.EventAsync<DirectEngineStarted>();

        h.Clock.Advance(DirectEngineHost.PingInterval);
        Assert.Equal("{\"op\":\"ping\",\"id\":1}", await process.NextInputAsync());
        await process.WriteOutputAsync("{\"ev\":\"pong\",\"id\":1}\n{\"ev\":\"log\",\"level\":\"info\",\"msg\":\"after-pong\"}\n");
        await h.EventAsync<DirectEngineLog>(log => log.Message == "after-pong");
        h.Clock.Advance(DirectEngineHost.PongTimeout);
        Assert.Equal(0, process.Kills);

        // The next ping goes unanswered.
        h.Clock.Advance(DirectEngineHost.PingInterval - DirectEngineHost.PongTimeout);
        Assert.Equal("{\"op\":\"ping\",\"id\":2}", await process.NextInputAsync());
        h.Clock.Advance(DirectEngineHost.PongTimeout - TimeSpan.FromMilliseconds(1));
        Assert.Equal(0, process.Kills);
        h.Clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal("ping_timeout", (await h.EventAsync<DirectEngineProtocolFailure>()).Reason);
        Assert.Equal(1, process.Kills);
        Assert.True((await h.EventAsync<DirectEngineExited>()).Unexpected);

        // Restarted after one second, with a new start message.
        await DirectConnectionWait.UntilAsync(() => h.Clock.Pending.Contains(TimeSpan.FromSeconds(1)), "restart timer");
        h.Clock.Advance(TimeSpan.FromSeconds(1));
        var restarted = await h.LaunchedAsync(2);
        Assert.Equal("start", Json(await restarted.NextInputAsync()).GetProperty("op").GetString());
    }

    [Fact]
    public async Task DirectConnectionHostGivesUpAfterThreeFailuresInTenMinutes()
    {
        await using var h = new Harness();
        var process = await h.StartAsync();
        for (var failure = 1; failure <= 3; failure++)
        {
            await process.NextInputAsync();
            process.Exit(2);
            await DirectConnectionWait.UntilAsync(() => h.Events.Count(e => e.Event is DirectEngineExited) == failure, "exit " + failure);
            if (failure == 3) break;
            var delay = TimeSpan.FromSeconds(failure == 1 ? 1 : 2);
            await DirectConnectionWait.UntilAsync(() => h.Clock.Pending.Contains(delay), "restart timer " + failure);
            h.Clock.Advance(delay);
            process = await h.LaunchedAsync(failure + 1);
        }
        Assert.Equal(3, (await h.EventAsync<DirectEngineGaveUp>()).Failures);
        Assert.True(h.Host.GaveUp);
        h.Clock.Advance(TimeSpan.FromMinutes(30));
        Assert.Equal(3, h.Launcher.Count);

        // Not started again for any later request, until the app restarts.
        h.Host.Start(Harness.Parameters(), null);
        await DirectConnectionWait.UntilAsync(() => h.Events.Count(e => e.Event is DirectEngineGaveUp) == 2, "second give-up");
        Assert.Equal(3, h.Launcher.Count);
    }

    [Fact]
    public async Task DirectConnectionHostFailuresSpreadOverMoreThanTenMinutesDoNotGiveUp()
    {
        await using var h = new Harness();
        var process = await h.StartAsync();
        for (var failure = 1; failure <= 4; failure++)
        {
            await process.NextInputAsync();
            await process.WriteOutputAsync(StartedLine());
            await DirectConnectionWait.UntilAsync(() => h.Events.Count(e => e.Event is DirectEngineStarted) == failure, "started " + failure);
            // Answer pings while the helper runs for six minutes.
            for (var minute = 0; minute < 24; minute++)
            {
                h.Clock.Advance(DirectEngineHost.PingInterval);
                var ping = Json(await process.NextInputAsync());
                await process.WriteOutputAsync("{\"ev\":\"pong\",\"id\":" + ping.GetProperty("id").GetUInt64() + "}\n{\"ev\":\"log\",\"msg\":\"p" + failure + "-" + minute + "\"}\n");
                var marker = "p" + failure + "-" + minute;
                await h.EventAsync<DirectEngineLog>(log => log.Message == marker);
            }
            process.Exit(2);
            await DirectConnectionWait.UntilAsync(() => h.Events.Count(e => e.Event is DirectEngineExited) == failure, "exit " + failure);
            // It ran longer than StableRun: the delay is back to one second.
            await DirectConnectionWait.UntilAsync(() => h.Clock.Pending.Contains(TimeSpan.FromSeconds(1)), "restart timer " + failure);
            h.Clock.Advance(TimeSpan.FromSeconds(1));
            process = await h.LaunchedAsync(failure + 1);
        }
        Assert.False(h.Host.GaveUp);
        Assert.DoesNotContain(h.Events, e => e.Event is DirectEngineGaveUp);
    }

    [Fact]
    public async Task DirectConnectionHostLogsStandardErrorRedactedAndBounded()
    {
        await using var h = new Harness();
        var process = await h.StartAsync(Ticket(5));
        var token = Json(await process.NextInputAsync()).GetProperty("gateway_token").GetString()!;
        var panic = "panic: oops gateway=" + token + " key " + Harness.NodePrivateKey + " ticket " + Ticket(5) + "\n" + new string('x', 40_000);
        await process.WriteErrorAsync(panic);
        process.Exit(2);
        await h.EventAsync<DirectEngineExited>();
        await DirectConnectionWait.UntilAsync(() => h.Log.Lines.Any(line => line.Contains("stderr ")), "stderr log");
        var line = h.Log.Lines.Single(l => l.Contains("stderr "));
        Assert.Contains("bytes=" + Encoding.UTF8.GetByteCount(panic), line);
        Assert.Contains("panic: oops", line);
        Assert.DoesNotContain(token, line);
        Assert.DoesNotContain(Harness.NodePrivateKey, line);
        Assert.DoesNotContain(Ticket(5), line);
        Assert.True(line.Length < 1200);
    }

    [Fact]
    public async Task DirectConnectionHostIgnoresUnknownEventsAndRedactsHelperLogs()
    {
        await using var h = new Harness();
        var process = await h.StartAsync(Ticket(7));
        await process.NextInputAsync();
        await process.WriteOutputAsync("{\"ev\":\"from_the_future\",\"x\":1}\n{\"ev\":\"log\",\"level\":\"warn\",\"msg\":\"got " + Ticket(7) + " https://silo.example/x?api_key=abc\"}\n");
        var log = await h.EventAsync<DirectEngineLog>();
        Assert.DoesNotContain(Ticket(7), log.Message);
        Assert.DoesNotContain("api_key=abc", log.Message);
        Assert.DoesNotContain(Ticket(7), h.Log.All);
        Assert.Equal(0, process.Kills);
    }

    [Theory]
    [InlineData("line_too_long")]
    [InlineData("invalid_json")]
    [InlineData("invalid_event")]
    public async Task DirectConnectionHostEndsAHelperThatBreaksTheProtocol(string reason)
    {
        await using var h = new Harness();
        var process = await h.StartAsync();
        await process.NextInputAsync();
        await process.WriteOutputAsync(reason switch
        {
            "line_too_long" => new string('a', DirectEngineProtocol.MaxLineBytes + 10),
            "invalid_json" => "{not json\n",
            _ => "{\"ev\":\"started\",\"node_key\":\"nodekey:00\"}\n",
        });
        Assert.Equal(reason, (await h.EventAsync<DirectEngineProtocolFailure>()).Reason);
        Assert.Equal(1, process.Kills);
    }

    [Fact]
    public async Task DirectConnectionHostStopClosesInputThenKillsAfterTheGrace()
    {
        await using var h = new Harness();
        h.Launcher.Create = () => new FakeDirectEngineProcess { ExitOnInputClose = false };
        var process = await h.StartAsync();
        await process.NextInputAsync();
        h.Host.Stop();
        await process.InputClosed.WaitAsync(TimeSpan.FromSeconds(10));
        await DirectConnectionWait.UntilAsync(() => h.Clock.Pending.Contains(DirectEngineHost.StopGrace), "stop grace");
        Assert.Equal(0, process.Kills);
        h.Clock.Advance(DirectEngineHost.StopGrace);
        Assert.False((await h.EventAsync<DirectEngineExited>()).Unexpected);
        Assert.Equal(1, process.Kills);
        h.Clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(1, h.Launcher.Count);
    }

    [Fact]
    public async Task DirectConnectionHostRefusesAHelperWhoseHashDoesNotMatch()
    {
        await using var h = new Harness(expectedSha256: new string('0', 63) + "1");
        h.Host.Start(Harness.Parameters(), null);
        Assert.Equal("hash_mismatch", (await h.EventAsync<DirectEngineLaunchRefused>()).Reason);
        Assert.Equal(0, h.Launcher.Count);
    }

    [Fact]
    public void DirectConnectionHostPipeNamesAreRandomAndPrefixed()
    {
        var names = Enumerable.Range(0, 64).Select(_ => DirectEngineHost.NewPipeName()).ToList();
        Assert.All(names, name => Assert.Matches("^SiloPlayer\\.DirectEngine\\.[0-9a-f]{32}$", name));
        Assert.Equal(names.Count, names.Distinct().Count());
    }
}
