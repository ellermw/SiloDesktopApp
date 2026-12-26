namespace SiloPlayer.Core.Services.Updates;

public static partial class SideBySideInstallation
{
    /// <summary>
    /// The SHA-256 that the owned inventory of an installed version records for one of its client files, read without hashing
    /// anything (the file guard that opens the file checks the hash). <paramref name="versionDirectory"/> must be
    /// <c>root\versions\&lt;version&gt;</c> of this installation. Null when the inventory has no such client entry; a missing or
    /// malformed inventory, or a directory that is not a version of <paramref name="root"/>, throws.
    /// </summary>
    internal static string? ReadInstalledClientFileSha256(string root, string versionDirectory, string relativePath)
    {
        var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(versionDirectory));
        var version = Path.GetFileName(directory);
        if (!string.Equals(directory, Path.TrimEndingDirectorySeparator(Path.GetFullPath(VersionPath(root, version))),
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The directory is not a version of this installation.");
        RelativeFile(directory, relativePath);
        var inventory = ReadOwnedInventory(directory, version);
        var entry = inventory.Manifest.Files.SingleOrDefault(file => file.Area == "client" &&
            string.Equals(file.Path, relativePath, StringComparison.OrdinalIgnoreCase));
        return entry?.Sha256;
    }
}
