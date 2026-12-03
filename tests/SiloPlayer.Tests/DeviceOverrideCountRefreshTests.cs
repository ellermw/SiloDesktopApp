using System.Text.Json;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

public sealed class DeviceOverrideCountRefreshTests
{
    [Theory]
    [InlineData("user_settings", "user_settings.changed", """{"scope":"profile_device"}""", true)]
    [InlineData("user_settings", "user_settings.changed", """{"scope":"profile"}""", false)]
    [InlineData("user_settings", "user_settings.changed", """{"scope":null}""", false)]
    [InlineData("user_settings", "user_settings.changed", "null", false)]
    [InlineData("user_settings", "snapshot", """{"scope":"profile_device"}""", false)]
    [InlineData("another_channel", "user_settings.changed", """{"scope":"profile_device"}""", false)]
    public void OnlyProfileDeviceChangesRefreshCounts(string channel, string name, string payload, bool matches)
    {
        using var data = JsonDocument.Parse(payload);
        Assert.Equal(matches, DeviceOverrideCountRefresh.Matches(channel, name, data.RootElement));
    }

    [Fact]
    public async Task ADeviceResetBurstReadsOnceAfter250Milliseconds()
    {
        var clock = new DashboardManualTime();
        var reads = 0;
        using var refresh = new DeviceOverrideCountRefresh(_ => { reads++; return Task.CompletedTask; }, clock);

        var completion = refresh.Signal();
        clock.Advance(TimeSpan.FromMilliseconds(249));
        for (var i = 0; i < 20; i++) Assert.Same(completion, refresh.Signal());
        Assert.Equal(0, reads);

        clock.Advance(TimeSpan.FromMilliseconds(1));
        await completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, reads);
    }

    [Fact]
    public async Task LeavingDuringSettlingCancelsTheRead()
    {
        var clock = new DashboardManualTime();
        using var refresh = new DeviceOverrideCountRefresh(_ => throw new InvalidOperationException("Unexpected read."), clock);
        var completion = refresh.Signal();
        refresh.Dispose();
        clock.Advance(TimeSpan.FromSeconds(1));

        await completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, clock.TimerCallbacks);
    }

    [Fact]
    public async Task LeavingDuringAReadCancelsItAndDropsPendingEvents()
    {
        var clock = new DashboardManualTime();
        var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var refresh = new DeviceOverrideCountRefresh(async token =>
        {
            Assert.True(entered.TrySetResult(token));
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        }, clock);
        var completion = refresh.Signal();
        clock.Advance(TimeSpan.FromMilliseconds(250));
        var read = await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        refresh.Signal();
        refresh.Dispose();

        await completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(read.IsCancellationRequested);
        Assert.Equal(1, clock.TimerCallbacks);
    }
}
