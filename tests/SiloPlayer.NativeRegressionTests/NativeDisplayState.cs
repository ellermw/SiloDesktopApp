using System.Runtime.InteropServices;

/// <summary>
/// Writes the PC's display state into results.txt, first thing and whenever it changes. Once the display has switched off
/// (its idle timeout is enough), frames are slow and scrolling can stall, so checks that wait for either fail on correct code.
/// It is a note for the reader: whatever goes wrong here must not fail or hold up a run.
/// </summary>
internal static class NativeDisplayState
{
    private delegate uint Changed(nint context, uint type, nint setting);
    [StructLayout(LayoutKind.Sequential)] private struct Subscription { public Changed Callback; public nint Context; }
    [DllImport("powrprof.dll")] private static extern uint PowerSettingRegisterNotification(in Guid setting, uint flags, in Subscription recipient, out nint registration);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);

    private static readonly Guid ConsoleDisplayState = new("6fe69556-704a-47a0-8f24-c28d936fda47");
    private const uint DeviceNotifyCallback = 2, PowerSettingChange = 0x8013;
    private const int RemoteSession = 0x1000;
    private const int LengthOffset = 16, DataOffset = 20; // POWERBROADCAST_SETTING: a GUID, the data's length, the data.
    private static readonly Changed Callback = Write; // Windows keeps calling it, so it must not be collected.
    private static readonly ManualResetEventSlim Reported = new();

    /// <summary>Windows reports the current state right after registration, on a thread of its own.</summary>
    internal static void Start()
    {
        try
        {
            // The setting describes the PC's own display, which says nothing about a remote session's.
            if (GetSystemMetrics(RemoteSession) == 0
                && PowerSettingRegisterNotification(ConsoleDisplayState, DeviceNotifyCallback, new Subscription { Callback = Callback }, out _) == 0
                && Reported.Wait(TimeSpan.FromSeconds(1))) return;
        }
        catch (Exception) { /* Reported below as unknown. */ }
        Log("ENVIRONMENT: the display state is unknown.");
    }

    // Called by Windows: nothing may be thrown across this boundary, and unexpected data is ignored.
    private static uint Write(nint context, uint type, nint setting)
    {
        try
        {
            if (type != PowerSettingChange || setting == 0 || Marshal.PtrToStructure<Guid>(setting) != ConsoleDisplayState
                || Marshal.ReadInt32(setting, LengthOffset) < sizeof(int)) return 0;
            Log(Marshal.ReadInt32(setting, DataOffset) switch
            {
                0 => "ENVIRONMENT: the display is OFF. Frames are slow and scrolling can stall; confirm any failure with the display on before blaming the code.",
                1 => "ENVIRONMENT: the display is on.",
                2 => "ENVIRONMENT: the display is dimmed.",
                _ => "ENVIRONMENT: the display state is unknown.",
            });
            Reported.Set();
        }
        catch (Exception) { }
        return 0;
    }

    private static void Log(string message)
    {
        try { Program.Log(message); }
        catch (Exception) { }
    }
}
