using System.Reflection;
using Microsoft.UI.Xaml;

internal sealed class AdminLivePositionFixtureClock : TimeProvider
{
    public static readonly DateTimeOffset Start = new(2026, 11, 14, 12, 0, 0, TimeSpan.Zero);
    public DateTimeOffset Now = Start;
    public override DateTimeOffset GetUtcNow() => Now;

    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
    private static object ClockOf(FrameworkElement page) => page.GetType().GetField("_livePositions", PrivateInstance)!.GetValue(page)!;

    public static void Tick(FrameworkElement page)
    {
        var clock = ClockOf(page);
        clock.GetType().GetMethod("Tick", PrivateInstance)!.Invoke(clock, null);
    }

    public static bool IsRunning(FrameworkElement page)
    {
        var clock = ClockOf(page);
        return ((DispatcherTimer)clock.GetType().GetField("_timer", PrivateInstance)!.GetValue(clock)!).IsEnabled;
    }
}
