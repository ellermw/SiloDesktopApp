using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using SiloPlayer.Core.Models.DirectConnections;
using SiloPlayer.Core.Services.DirectConnections;
using static SiloPlayer.Tests.DirectConnectionSamples;

namespace SiloPlayer.Tests;

/// <summary>
/// Runs only with <c>SILO_DIRECT_ENGINE_SMOKE=1</c> and a real helper binary (not a Git LFS pointer): the helper opens a UDP
/// socket, and Windows may ask about the firewall on the desktop it runs on.
/// </summary>
internal sealed class DirectEngineSmokeFactAttribute : FactAttribute
{
    public const string Variable = "SILO_DIRECT_ENGINE_SMOKE";

    public DirectEngineSmokeFactAttribute()
    {
        if (Environment.GetEnvironmentVariable(Variable) != "1")
            Skip = "Opt-in: set " + Variable + "=1 to start the real direct-connection helper.";
        else if (DirectConnectionHelperSmokeTests.HelperDirectory() is not { } directory)
            Skip = "libs/direct-engine was not found above the test output.";
        else if (!DirectConnectionHelperSmokeTests.IsRealBinary(Path.Combine(directory, DirectEngineLocator.HelperFileName)))
            Skip = "The helper binary is a Git LFS pointer or missing.";
    }
}

public sealed class DirectConnectionHelperSmokeTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    internal static string? HelperDirectory()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
        {
            var candidate = Path.Combine(directory.FullName, "libs", "direct-engine");
            if (File.Exists(Path.Combine(candidate, DirectEngineLocator.RecordFileName))) return candidate;
        }
        return null;
    }

    internal static bool IsRealBinary(string path)
    {
        if (!File.Exists(path) || new FileInfo(path).Length < 1024) return false;
        using var stream = File.OpenRead(path);
        Span<byte> head = stackalloc byte[2];
        return stream.Read(head) == 2 && head[0] == (byte)'M' && head[1] == (byte)'Z';
    }

    private static bool Running(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    [DirectEngineSmokeFact]
    public async Task DirectConnectionRealHelperStartsAndAnswersPathNotReady()
    {
        var directory = HelperDirectory()!;
        string sha;
        using (var record = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, DirectEngineLocator.RecordFileName))))
            sha = record.RootElement.GetProperty("sha256").GetString()!;
        var log = new DirectConnectionCaptureLog();
        await using var host = new DirectEngineHost(
            new DirectEngineHostOptions(Path.Combine(directory, DirectEngineLocator.HelperFileName), sha, directory), log: log);
        var started = new TaskCompletionSource<DirectEngineHostEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource<DirectEngineExited>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.EventReceived += item =>
        {
            switch (item.Event)
            {
                case DirectEngineStarted: started.TrySetResult(item); break;
                case DirectEngineExited exit: exited.TrySetResult(exit); started.TrySetException(new InvalidOperationException("The helper exited before started.")); break;
                case DirectEngineLaunchRefused refused: started.TrySetException(new InvalidOperationException("Launch refused: " + refused.Reason)); break;
            }
        };

        var nodeKey = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        host.Start(new DirectEngineStartParameters(new Uri("https://silo.example/api/v2/direct-connections"), "silo.example", nodeKey,
            new DirectEngineHostKey(ApiNodeKey, TlsPin), [], new DirectEnginePolicy(null, null), portMapping: false), ticket: null);

        var startedEvent = await started.Task.WaitAsync(Bound);
        var start = Assert.IsType<DirectEngineStarted>(startedEvent.Event);
        Assert.True(DirectConnectionValues.IsNodeKey(start.NodeKey));
        Assert.Equal(DirectEngineProtocol.ControlProtocolVersion, start.Protocol);
        var access = startedEvent.Gateway!;
        Assert.DoesNotContain(access.Token, access.ToString());

        // One request through the gateway: no ticket, so no path, so 502 path_not_ready, quickly.
        var gateway = new DirectConnectionGateway(access.PipeName, access.Token, access.ProcessId, 1, "https://silo.example");
        using (var client = new DirectConnectionGatewayClient(gateway))
        {
            var clock = Stopwatch.StartNew();
            using var request = new HttpRequestMessage(HttpMethod.Get, DirectConnectionGatewayClient.PlaceholderOrigin + "/api/v2/stream/smoke");
            request.Headers.TryAddWithoutValidation(DirectConnectionGateway.TokenHeader, client.Token);
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var response = await client.SendAsync(request, cancel.Token);
            Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
            Assert.Equal(DirectMediaPathClassifier.PathNotReady, DirectMediaPathClassifier.Classify(response));
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(4), "path_not_ready took " + clock.Elapsed);

            // The same answer through the media handler is "unavailable", not an answer.
            var transport = new DirectMediaSessionTransport(null, client, new Uri("https://silo.example"), 1);
            using var http = new HttpClient(transport.CreateHandler(new DirectConnectionRegularHandler())) { Timeout = Bound };
            var failure = await Assert.ThrowsAsync<DirectMediaPathUnavailableException>(() => http.GetAsync("https://silo.example/api/v2/stream/smoke"));
            Assert.Equal(DirectMediaPathClassifier.PathNotReady, failure.Reason);
        }

        host.Stop();
        var exit = await exited.Task.WaitAsync(Bound);
        Assert.False(exit.Unexpected);
        await DirectConnectionWait.UntilAsync(() => !Running(access.ProcessId), "the helper process to end");
        Assert.DoesNotContain(access.Token, log.All);
        Assert.DoesNotContain(nodeKey, log.All);
    }
}
