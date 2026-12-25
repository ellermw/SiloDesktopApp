using System.Runtime.InteropServices;

/// <summary>
/// Writes the PC's display state into results.txt, at the start and whenever it changes. Once the display has switched off
/// (its idle timeout is enough), frames are slow and scrolling can stall, so checks that wait for either fail on correct code.
/// </summary>
internal static class NativeDisplayState
{
    private delegate uint Changed(nint context, uint type, nint setting);
    [StructLayout(LayoutKind.Sequential)] private struct Subscription { public Changed Callback; public nint Context; }
    [DllImport("powrprof.dll")] private static extern uint PowerSettingRegisterNotification(in Guid setting, uint flags, in Subscription recipient, out nint registration);

    private static readonly Guid ConsoleDisplayState = new("6fe69556-704a-47a0-8f24-c28d936fda47");
    private const uint DeviceNotifyCallback = 2;
    private const int DataOffset = 20; // POWERBROADCAST_SETTING: a GUID and a length precede the value.
    private static readonly Changed Callback = Write; // Windows keeps calling it, so it must not be collected.

    /// <summary>Windows reports the current state right after registration.</summary>
    internal static void Start() => _ = PowerSettingRegisterNotification(ConsoleDisplayState, DeviceNotifyCallback, new Subscription { Callback = Callback }, out _);

    private static uint Write(nint context, uint type, nint setting)
    {
        Program.Log(Marshal.ReadInt32(setting, DataOffset) switch
        {
            0 => "ENVIRONMENT: the display is OFF. Frames are slow and scrolling can stall; confirm any failure with the display on before blaming the code.",
            1 => "ENVIRONMENT: the display is on.",
            _ => "ENVIRONMENT: the display is dimmed.",
        });
        return 0;
    }
}
