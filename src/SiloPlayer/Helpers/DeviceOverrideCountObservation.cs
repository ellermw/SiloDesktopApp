using System.Text.Json;
using Microsoft.UI.Dispatching;
using Microsoft.Extensions.DependencyInjection;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Helpers;

/// <summary>Delivers settled device-setting invalidations to a mounted surface.</summary>
internal sealed class DeviceOverrideCountObservation : IDisposable
{
    private readonly EventChannelClient? _events;
    private readonly DispatcherQueue _dispatcher;
    private readonly DeviceOverrideCountRefresh _refresh;

    public DeviceOverrideCountObservation(DispatcherQueue dispatcher, Func<CancellationToken, Task> refresh)
    {
        _dispatcher = dispatcher;
        _refresh = new(async token =>
        {
            try { await refresh(token); }
            catch (OperationCanceledException) { }
            catch (Exception error)
            {
                LocalLog.AppendLine("settings_error.txt", $"Device counts refresh failed: {error.GetType().Name}");
            }
        });
        _events = App.Services.GetService<EventChannelClient>();
        if (_events != null) _events.EventReceived += OnEvent;
    }

    private void OnEvent(string channel, string name, JsonElement data)
    {
        if (DeviceOverrideCountRefresh.Matches(channel, name, data))
            _dispatcher.TryEnqueue(RequestRefresh);
    }

    public void RequestRefresh() => _ = _refresh.Signal();

    public void Dispose()
    {
        if (_events != null) _events.EventReceived -= OnEvent;
        _refresh.Dispose();
    }
}
