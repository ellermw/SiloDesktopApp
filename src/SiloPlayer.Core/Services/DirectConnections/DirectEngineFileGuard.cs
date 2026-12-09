using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace SiloPlayer.Core.Services.DirectConnections;

public sealed class DirectEngineLaunchRefusedException(string reason) : Exception("The direct engine was not started: " + reason)
{
    public string Reason { get; } = reason;
}

/// <summary>
/// Checks the helper before it runs: an absolute path inside the app's own install directory, named
/// <c>SiloPlayer.DirectEngine.exe</c>, with no reparse point on the file or any directory below the install directory, whose
/// opened handle resolves to that same place, and whose SHA-256 equals the expected value. The file stays open without write or
/// delete sharing until the process has started, so it cannot be replaced between the check and the start.
/// </summary>
public static class DirectEngineFileGuard
{
    public const string HelperFileName = "SiloPlayer.DirectEngine.exe";

    /// <summary>Returns the verified, open file. The caller disposes it once the process has started.</summary>
    public static async Task<FileStream> OpenVerifiedAsync(string helperPath, string installDirectory, string expectedSha256, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(expectedSha256) || expectedSha256.Length != 64 || !expectedSha256.All(Uri.IsHexDigit))
            throw new DirectEngineLaunchRefusedException("hash_mismatch");
        if (string.IsNullOrWhiteSpace(helperPath) || string.IsNullOrWhiteSpace(installDirectory) ||
            !Path.IsPathFullyQualified(helperPath) || !Path.IsPathFullyQualified(installDirectory))
            throw new DirectEngineLaunchRefusedException("outside_install_directory");
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installDirectory));
        var file = Path.GetFullPath(helperPath);
        if (file.StartsWith(@"\\?\", StringComparison.Ordinal) || file.StartsWith(@"\\.\", StringComparison.Ordinal) ||
            !file.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetFileName(file), HelperFileName, StringComparison.OrdinalIgnoreCase))
            throw new DirectEngineLaunchRefusedException("outside_install_directory");
        if (!File.Exists(file)) throw new DirectEngineLaunchRefusedException("not_found");

        // The file and every directory between it and the install directory.
        for (var path = file; path.Length > root.Length; path = Path.GetDirectoryName(path)!)
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new DirectEngineLaunchRefusedException("reparse_point");

        FileStream stream;
        try { stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { throw new DirectEngineLaunchRefusedException("not_found"); }
        try
        {
            // The opened handle must resolve under the install directory's own final path, to the same relative name:
            // no junction, symbolic link or hard-to-see redirection anywhere in between.
            var finalRoot = FinalPathOfDirectory(root);
            var finalFile = FinalPath(stream.SafeFileHandle);
            var relative = file[(root.Length + 1)..];
            if (finalRoot == null || finalFile == null ||
                !string.Equals(finalFile, finalRoot.TrimEnd('\\') + "\\" + relative, StringComparison.OrdinalIgnoreCase))
                throw new DirectEngineLaunchRefusedException("reparse_point");
            var actual = await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
            if (!CryptographicOperations.FixedTimeEquals(actual, Convert.FromHexString(expectedSha256)))
                throw new DirectEngineLaunchRefusedException("hash_mismatch");
            return stream;
        }
        catch
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static string? FinalPathOfDirectory(string directory)
    {
        using var handle = CreateFileW(directory, 0, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero, FileMode.Open, BackupSemantics, IntPtr.Zero);
        return handle.IsInvalid ? null : FinalPath(handle);
    }

    private static string? FinalPath(SafeFileHandle handle)
    {
        var buffer = new StringBuilder(1024);
        var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
        if (length == 0) return null;
        if (length >= buffer.Capacity)
        {
            buffer = new StringBuilder((int)length + 1);
            length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
            if (length == 0 || length >= buffer.Capacity) return null;
        }
        var path = buffer.ToString();
        if (path.StartsWith(@"\\?\UNC\", StringComparison.Ordinal)) return @"\\" + path[8..];
        return path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : path;
    }

    private const uint BackupSemantics = 0x02000000;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, FileShare share, IntPtr security, FileMode mode, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, uint length, uint flags);
}
