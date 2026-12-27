using System.Diagnostics;
using System.Net.WebSockets;

namespace SiloPlayer.Core.Services;

/// <summary>
/// The installed app's release, as every request names it (<c>X-Silo-Client-Version</c>) and as playback start reports it
/// (<c>app_version</c>): the running program's product version without its build metadata.
/// </summary>
public static class InstalledClientVersion
{
    /// <summary>Null when the running program says no version.</summary>
    public static string? Current { get; } = Read(Environment.ProcessPath);

    internal const string HeaderName = "X-Silo-Client-Version";

    internal static void ApplyTo(ClientWebSocketOptions options)
    {
        if (Current is { } release) options.SetRequestHeader(HeaderName, release);
    }

    /// <summary>"1.2.3-beta.1+source" is release "1.2.3-beta.1"; nothing, or build metadata alone, is no version.</summary>
    internal static string? FromProductVersion(string? productVersion)
    {
        var release = productVersion?.Split('+')[0].Trim();
        return string.IsNullOrEmpty(release) ? null : release;
    }

    private static string? Read(string? path)
    {
        try
        {
            return string.IsNullOrWhiteSpace(path) ? null : FromProductVersion(FileVersionInfo.GetVersionInfo(path).ProductVersion);
        }
        catch
        {
            return null;
        }
    }
}
