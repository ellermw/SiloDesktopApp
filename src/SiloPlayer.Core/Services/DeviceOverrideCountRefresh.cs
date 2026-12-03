using System.Text.Json;

namespace SiloPlayer.Core.Services;

/// <summary>One settled refresh for each burst of device-scoped setting changes.</summary>
public sealed class DeviceOverrideCountRefresh(Func<CancellationToken, Task> refresh, TimeProvider? clock = null) : IDisposable
{
    private static readonly TimeSpan SettleTime = TimeSpan.FromMilliseconds(250);
    private readonly object _gate = new();
    private readonly CancellationTokenSource _lifetime = new();
    private bool _pending;
    private bool _disposed;
    private Task _running = Task.CompletedTask;

    public static bool Matches(string channel, string eventName, JsonElement data) =>
        channel == "user_settings" && eventName == "user_settings.changed" &&
        data.ValueKind == JsonValueKind.Object && data.TryGetProperty("scope", out var scope) &&
        scope.ValueKind == JsonValueKind.String && scope.GetString() == "profile_device";

    public Task Signal()
    {
        lock (_gate)
        {
            if (_disposed) return Task.CompletedTask;
            _pending = true;
            if (_running.IsCompleted) _running = RefreshAsync(_lifetime.Token);
            return _running;
        }
    }

    private async Task RefreshAsync(CancellationToken token)
    {
        try
        {
            while (true)
            {
                await Task.Delay(SettleTime, clock ?? TimeProvider.System, token);
                lock (_gate) _pending = false;
                token.ThrowIfCancellationRequested();
                await refresh(token);
                lock (_gate)
                {
                    if (_pending) continue;
                    _running = Task.CompletedTask;
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        _lifetime.Cancel();
        _lifetime.Dispose();
    }
}
