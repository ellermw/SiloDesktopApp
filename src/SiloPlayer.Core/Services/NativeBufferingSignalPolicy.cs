namespace SiloPlayer.Core.Services;

public static class NativeBufferingSignalPolicy
{
    public static bool IsPositionJump(double? previous, long previousAt, double position, long now)
        => previous is double last && Math.Abs(position - last) > Math.Max(4, (now - previousAt) / 1000d * 3);

    public static bool IsOutage(bool waiting, bool terminalTransportFailure, double sinceLastByteMs, bool segmented = false)
        => waiting && (terminalTransportFailure || sinceLastByteMs >= (segmented ? 15000 : 4000));
}
