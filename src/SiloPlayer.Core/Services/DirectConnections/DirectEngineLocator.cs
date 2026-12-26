using System.Text.Json;
using SiloPlayer.Core.Services.Updates;

namespace SiloPlayer.Core.Services.DirectConnections;

/// <summary>Where the helper is, or the fixed reason it cannot be used (no secret, no path).</summary>
public sealed record DirectEngineLocation(DirectEngineHostOptions? Options, string? Refusal)
{
    public bool Found => Options != null;
}

/// <summary>
/// Finds <c>DirectEngine\SiloPlayer.DirectEngine.exe</c> and the SHA-256 it must hash to. An installed app reads the hash from the
/// owned inventory of its own version directory (written by the installer or updater); a development or test layout reads the
/// <c>engine.json</c> beside the helper. A missing helper, record or entry, or a malformed record, means no direct connections.
/// Nothing here hashes a file: <see cref="DirectEngineFileGuard"/> does that when the helper starts.
/// </summary>
public static class DirectEngineLocator
{
    public const string DirectoryName = "DirectEngine";
    public const string HelperFileName = "SiloPlayer.DirectEngine.exe";
    public const string RecordFileName = "engine.json";
    /// <summary>The helper's path in the owned inventory (forward slashes, relative to the version directory).</summary>
    public const string InventoryPath = DirectoryName + "/" + HelperFileName;

    public const string HelperMissing = "helper_missing";
    public const string RecordMissing = "record_missing";
    public const string RecordInvalid = "record_invalid";
    public const string EntryMissing = "entry_missing";

    private const int MaxRecordBytes = 64 * 1024;

    /// <summary>The running app's helper.</summary>
    public static DirectEngineLocation Locate()
        => Locate(Environment.ProcessPath, AppContext.BaseDirectory, path => UpdateInstallation.FindRegisteredRoot(path));

    /// <summary>
    /// <paramref name="findRegisteredRoot"/> maps the process path to its registered installation root (null when the app is not
    /// installed).
    /// </summary>
    public static DirectEngineLocation Locate(string? processPath, string baseDirectory, Func<string, string?> findRegisteredRoot)
    {
        try
        {
            var root = string.IsNullOrWhiteSpace(processPath) ? null : findRegisteredRoot(processPath);
            return root != null
                ? LocateInstalled(root, Path.GetDirectoryName(Path.GetFullPath(processPath!))!)
                : LocateUnpackaged(baseDirectory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or
            ArgumentException or NotSupportedException)
        {
            return new(null, RecordInvalid);
        }
    }

    private static DirectEngineLocation LocateInstalled(string root, string versionDirectory)
    {
        var helper = Path.Combine(versionDirectory, DirectoryName, HelperFileName);
        if (!File.Exists(helper)) return new(null, HelperMissing);
        if (!File.Exists(Path.Combine(versionDirectory, SideBySideInstallation.InventoryFileName))) return new(null, RecordMissing);
        var sha = SideBySideInstallation.ReadInstalledClientFileSha256(root, versionDirectory, InventoryPath);
        if (sha == null) return new(null, EntryMissing);
        return IsSha256(sha) ? new(new(helper, sha, Path.TrimEndingDirectorySeparator(Path.GetFullPath(versionDirectory))), null)
            : new(null, RecordInvalid);
    }

    private static DirectEngineLocation LocateUnpackaged(string baseDirectory)
    {
        var install = Path.TrimEndingDirectorySeparator(Path.GetFullPath(baseDirectory));
        var helper = Path.Combine(install, DirectoryName, HelperFileName);
        if (!File.Exists(helper)) return new(null, HelperMissing);
        var recordPath = Path.Combine(install, DirectoryName, RecordFileName);
        if (!File.Exists(recordPath)) return new(null, RecordMissing);
        using var stream = new FileStream(recordPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length is <= 0 or > MaxRecordBytes) return new(null, RecordInvalid);
        using var document = JsonDocument.Parse(stream);
        if (document.RootElement.ValueKind != JsonValueKind.Object ||
            !document.RootElement.TryGetProperty("sha256", out var value) || value.ValueKind != JsonValueKind.String)
            return new(null, RecordInvalid);
        var sha = value.GetString();
        return sha != null && IsSha256(sha) ? new(new(helper, sha, install), null) : new(null, RecordInvalid);
    }

    private static bool IsSha256(string value) => value.Length == 64 && value.All(Uri.IsHexDigit);
}
