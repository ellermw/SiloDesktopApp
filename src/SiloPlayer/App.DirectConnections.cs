using Microsoft.Extensions.DependencyInjection;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.DirectConnections;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.DirectConnections;
using Windows.Networking.Connectivity;

namespace SiloPlayer;

/// <summary>
/// Start-up and shut-down of direct connections. The helper is located and the service constructed off the UI thread after the
/// first window, so neither first paint nor the first API call waits for it. Without a usable helper the app runs exactly as
/// before: no service, one log line, and the routing object keeps answering "regular".
/// </summary>
public partial class App
{
    private const string DirectConnectionsLog = "direct_connections.txt";
    private static DirectConnectionsRuntime? s_directConnections;

    private sealed record DirectConnectionsRuntime(DirectEngineHost Host, DirectConnectionService Service,
        DirectConnectionAuthBinding Binding, DirectConnectionRefetchTriggers Triggers);

    /// <summary>The routing every playback of the signed-in account uses; persists <c>playback.connection_path</c>.</summary>
    private static DirectMediaRouting CreateDirectMediaRouting(IServiceProvider provider)
    {
        var settings = provider.GetRequiredService<SettingsService>();
        return new DirectMediaRouting(settings.Load().PlaybackConnectionPath, path =>
        {
            var saved = settings.Load();
            saved.PlaybackConnectionPath = path == DirectConnectionValues.PathDirectOnly ? path : null;
            settings.Save(saved);
        });
    }

    private static void StartDirectConnections(IServiceProvider provider)
    {
        _ = Task.Run(() =>
        {
            DirectEngineHost? host = null;
            try
            {
                var location = DirectEngineLocator.Locate();
                if (location.Options is not { } options)
                {
                    LocalLog.AppendLine(DirectConnectionsLog, "direct connections unavailable: " + location.Refusal);
                    return;
                }
                var routing = provider.GetRequiredService<DirectMediaRouting>();
                var api = provider.GetRequiredService<DirectConnectionsApi>();
                host = new DirectEngineHost(options);
                var service = new DirectConnectionService(api, host,
                    new DirectConnectionNodeKeyStore(provider.GetRequiredService<CredentialStore>()), routing.ConnectionPath);
                routing.Attach(service);
                var triggers = new DirectConnectionRefetchTriggers(service);
                var binding = new DirectConnectionAuthBinding(provider.GetRequiredService<AuthService>(), api, service);
                s_directConnections = new(host, service, binding, triggers);
                // Reuse the system notifications the app already relies on; neither handler blocks.
                NetworkInformation.NetworkStatusChanged += OnDirectConnectionsNetworkChanged;
                Microsoft.Windows.System.Power.PowerManager.SystemSuspendStatusChanged += OnDirectConnectionsSuspendStatusChanged;
            }
            catch (Exception ex)
            {
                LocalLog.AppendLine(DirectConnectionsLog, "direct connections unavailable: " + ex.GetType().Name);
                if (host != null) _ = host.DisposeAsync().AsTask();
            }
        });
    }

    /// <summary>The main window came to the foreground (rate-limited to once a minute by the triggers).</summary>
    internal static void NotifyDirectConnectionsForeground() => s_directConnections?.Triggers.OnForeground();

    private static void OnDirectConnectionsNetworkChanged(object? sender) => s_directConnections?.Triggers.OnNetworkChanged();

    private static void OnDirectConnectionsSuspendStatusChanged(object? sender, object args)
    {
        if (Microsoft.Windows.System.Power.PowerManager.SystemSuspendStatus is
            Microsoft.Windows.System.Power.SystemSuspendStatus.AutoResume or Microsoft.Windows.System.Power.SystemSuspendStatus.ManualResume)
            s_directConnections?.Triggers.OnResume();
    }

    /// <summary>App exit: stop following events, stop the service (it stops the helper) and the host, bounded.</summary>
    private static void StopDirectConnections()
    {
        var runtime = Interlocked.Exchange(ref s_directConnections, null);
        if (runtime == null) return;
        NetworkInformation.NetworkStatusChanged -= OnDirectConnectionsNetworkChanged;
        try { Microsoft.Windows.System.Power.PowerManager.SystemSuspendStatusChanged -= OnDirectConnectionsSuspendStatusChanged; }
        catch { /* Unsubscribing during shutdown is best effort. */ }
        runtime.Triggers.Dispose();
        runtime.Binding.Dispose();
        try { Services.GetService<DirectMediaRouting>()?.Dispose(); } catch { }
        var stop = Task.Run(async () =>
        {
            await runtime.Service.DisposeAsync().ConfigureAwait(false);
            await runtime.Host.DisposeAsync().ConfigureAwait(false);
        });
        // The helper runs in a kill-on-close job, so a stop that outlasts this bound still ends with the process.
        try { stop.Wait(TimeSpan.FromSeconds(3)); }
        catch (Exception ex) { LocalLog.AppendLine(DirectConnectionsLog, "direct connections stop failed: " + ex.GetType().Name); }
    }
}
