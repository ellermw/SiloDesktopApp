using System.Diagnostics;
using System.Text.Json;
using SiloPlayer.Core.Models.Updates;

namespace SiloPlayer.Core.Services.Updates;

public static partial class SideBySideInstallation
{
    public const string LaunchStartEnvironmentVariable = "SILO_LAUNCHER_START_UTC_TICKS";

    public static void BeginLaunch(string root, string executable, string? receiptDirectory = null)
    {
        root = CanonicalRoot(root);
        var state = ReadState(root);
        if (state?.PendingVersion is null || state.TransactionId is null) return;
        var expected = Path.Combine(VersionPath(root, state.PendingVersion), "SiloPlayer.exe");
        if (!Path.GetFullPath(executable).Equals(expected, StringComparison.OrdinalIgnoreCase)) return;
        var existing = ReadBootReceipt(root, receiptDirectory);
        if (existing is { Failed: false } && (existing.Starting ? IsStartingObserverAlive(root, existing) : IsObservedProcessAlive(existing))) return;
        using var observer = Process.GetCurrentProcess();
        WriteRecord(BootReceiptPath(root, receiptDirectory), new SideBySideBootReceipt(RootHash(root), state.TransactionId,
            state.PendingVersion, 0, 0, expected, false)
        { Starting = true, ObserverProcessId = observer.Id, ObserverStartUtcTicks = observer.StartTime.ToUniversalTime().Ticks });
    }
    public static string GetBootReceiptDirectory(string root) => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SiloPlayer", "updates", "boots", RootHash(CanonicalRoot(root)));

    /// <summary>Per-user observation only; it never modifies or authorizes changes to the protected installation.</summary>
    public static void RecordBoot(string root, Process process, string? receiptDirectory = null)
        => RecordProcessObservation(root, process, false, receiptDirectory);

    public static bool RecordReady(string root, string? receiptDirectory = null)
    {
        if (ReadState(root)?.PendingVersion is null) return false;
        using var process = Process.GetCurrentProcess();
        RecordReady(root, process, receiptDirectory);
        return true;
    }

    public static void RecordReady(string root, Process process, string? receiptDirectory = null)
        => RecordProcessObservation(root, process, true, receiptDirectory);

    private static void RecordProcessObservation(string root, Process process, bool ready, string? receiptDirectory)
    {
        root = CanonicalRoot(root);
        var state = ReadState(root) ?? throw new InvalidOperationException("Installation is not initialized.");
        if (state.PendingVersion is null || state.TransactionId is null) throw new InvalidOperationException("There is no pending boot.");
        var executable = Path.Combine(VersionPath(root, state.PendingVersion), "SiloPlayer.exe");
        if (!string.Equals(ObservedExecutable(process, executable), executable, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Boot observation is not from the pending version.");
        var ticks = process.StartTime.ToUniversalTime().Ticks;
        var receipt = new SideBySideBootReceipt(RootHash(root), state.TransactionId, state.PendingVersion,
            process.Id, ticks, executable, ready);
        // The launcher may return after its child has already signaled readiness. Do not
        // overwrite that signal with the earlier start observation for the same identity.
        var existing = ReadBootReceipt(root, receiptDirectory);
        if (!ready && existing is { Failed: false, Starting: false } && IsObservedProcessAlive(existing)) return;
        WriteRecord(BootReceiptPath(root, receiptDirectory), receipt);
    }

    // A process that was only just created has no readable main module until its loader has run
    // (Process.MainModule is null, its module list cannot be read yet, or the first module it reports
    // is still a loader module). The launcher observes its child at exactly that moment, so wait
    // briefly for the expected image instead of reading the path once. The calling process has
    // already loaded its own image, so a different path there is final and is returned at once.
    // Null means the expected image could not be observed: exited, unreadable or still different.
    private static string? ObservedExecutable(Process process, string expected)
    {
        const int waitMilliseconds = 5000;
        var settled = process.Id == Environment.ProcessId;
        var waited = Stopwatch.StartNew();
        while (true)
        {
            process.Refresh();
            if (process.HasExited) return null;
            try
            {
                if (process.MainModule?.FileName is { Length: > 0 } path)
                {
                    path = Path.GetFullPath(path);
                    if (settled || path.Equals(expected, StringComparison.OrdinalIgnoreCase)) return path;
                }
            }
            catch (System.ComponentModel.Win32Exception) { }
            if (waited.ElapsedMilliseconds >= waitMilliseconds) return null;
            Thread.Sleep(15);
        }
    }

    public static SideBySideBootReceipt? ReadBootReceipt(string root, string? receiptDirectory = null)
    {
        root = CanonicalRoot(root);
        var state = ReadState(root);
        if (state?.PendingVersion is null || state.TransactionId is null) return null;
        var path = BootReceiptPath(root, receiptDirectory);
        try
        {
            if (!File.Exists(path)) return null;
            using var parents = LockDirectories(Path.GetDirectoryName(path)!);
            using var input = OpenFile(path, FileAccess.Read, FileShare.Read);
            if (input.Length is <= 0 or > 65536) return null;
            var receipt = JsonSerializer.Deserialize<SideBySideBootReceipt>(input, JsonOptions);
            var executable = Path.Combine(VersionPath(root, state.PendingVersion), "SiloPlayer.exe");
            return receipt is not null && receipt.RootHash == RootHash(root) && receipt.TransactionId == state.TransactionId &&
                receipt.Version == state.PendingVersion && ((receipt.ProcessId > 0 && receipt.ProcessStartUtcTicks > 0) ||
                    ((receipt.Failed || (receipt.Starting && receipt.ObserverProcessId > 0 && receipt.ObserverStartUtcTicks > 0)) &&
                     receipt.ProcessId == 0 && receipt.ProcessStartUtcTicks == 0)) &&
                string.Equals(receipt.Executable, executable, StringComparison.OrdinalIgnoreCase) ? receipt : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or ArgumentException) { return null; }
    }

    /// <summary>The host must additionally authenticate its IPC peer; an observation is not release authority.</summary>
    public static bool IsBootReady(string root, string? receiptDirectory = null)
        => ReadBootReceipt(root, receiptDirectory) is { Ready: true, Failed: false, Starting: false } receipt && IsObservedProcessAlive(receipt);

    public static string ResolveLaunchExecutable(string root, string? receiptDirectory = null)
        => ResolveLaunchExecutable(root, receiptDirectory, CanReuseLaunchVerification);

    internal static string ResolveLaunchExecutable(string root, string? receiptDirectory,
        Func<string, string, bool> canReuse, Action? onFullVerification = null)
    {
        root = CanonicalRoot(root);
        var state = ReadState(root) ?? throw new InvalidOperationException("Installation is not initialized.");
        if (state.PendingVersion is null)
            return VerifyConfirmedLaunch(root, state.ActiveVersion, receiptDirectory, canReuse, onFullVerification);

        // A pending launch and any fallback must verify bytes. An older receipt
        // must not survive rollback and then skip the next confirmed launch's check.
        ForgetLaunchVerification(root, receiptDirectory);
        var receipt = ReadBootReceipt(root, receiptDirectory);
        if (state.PreviousVersion is not null && receipt is not null &&
            (receipt.Failed || (receipt.Starting ? !IsStartingObserverAlive(root, receipt) : !receipt.Ready && !IsObservedProcessAlive(receipt))))
            return VerifiedExecutable(root, state.PreviousVersion, onFullVerification);
        try { return VerifiedExecutable(root, state.ActiveVersion, onFullVerification); }
        catch (Exception ex) when (state.PreviousVersion is not null &&
            ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            // Pending files can disappear before a child can create any observation.
            // Select only a fully verified prior payload; confirmed-active failures
            // remain repair errors rather than silently selecting a historic version.
            return VerifiedExecutable(root, state.PreviousVersion, onFullVerification);
        }
    }

    public static void MarkBootFailed(string root, string transactionId, string? receiptDirectory = null)
    {
        var receipt = ReadBootReceipt(root, receiptDirectory);
        if (receipt is null || receipt.TransactionId != transactionId) throw new InvalidOperationException("Boot observation is stale or missing.");
        ForgetLaunchVerification(root, receiptDirectory);
        WriteRecord(BootReceiptPath(root, receiptDirectory), receipt with { Failed = true, Ready = false });
    }

    /// <summary>Records inability to create/observe a child. This is a per-user fallback hint only.</summary>
    public static void RecordFailedLaunch(string root, string executable, string? receiptDirectory = null)
    {
        root = CanonicalRoot(root);
        ForgetLaunchVerification(root, receiptDirectory);
        var state = ReadState(root);
        if (state?.PendingVersion is null || state.TransactionId is null) return;
        var expected = Path.Combine(VersionPath(root, state.PendingVersion), "SiloPlayer.exe");
        if (!Path.GetFullPath(executable).Equals(expected, StringComparison.OrdinalIgnoreCase)) return;
        var existing = ReadBootReceipt(root, receiptDirectory);
        if (existing is { Starting: false, Failed: false } && IsObservedProcessAlive(existing)) return;
        WriteRecord(BootReceiptPath(root, receiptDirectory), new SideBySideBootReceipt(RootHash(root), state.TransactionId,
            state.PendingVersion, 0, 0, expected, false, true));
    }

    private static string BootReceiptPath(string root, string? receiptDirectory)
    {
        var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(receiptDirectory ?? GetBootReceiptDirectory(root)));
        root = CanonicalRoot(root);
        if (directory.Equals(root, StringComparison.OrdinalIgnoreCase) || directory.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Boot observations must remain outside the installation.");
        return Path.Combine(directory, "boot.json");
    }

    private static bool IsObservedProcessAlive(SideBySideBootReceipt receipt)
    {
        try
        {
            using var process = Process.GetProcessById(receipt.ProcessId);
            return !process.HasExited && process.StartTime.ToUniversalTime().Ticks == receipt.ProcessStartUtcTicks &&
                Path.GetFullPath(process.MainModule?.FileName ?? "").Equals(receipt.Executable, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or IOException) { return false; }
    }

    private static bool IsStartingObserverAlive(string root, SideBySideBootReceipt receipt)
    {
        try
        {
            using var process = Process.GetProcessById(receipt.ObserverProcessId);
            return !process.HasExited && process.StartTime.ToUniversalTime().Ticks == receipt.ObserverStartUtcTicks &&
                Path.GetFullPath(process.MainModule?.FileName ?? "").Equals(Path.Combine(root, "SiloPlayer.exe"), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or IOException) { return false; }
    }

    /// <summary>Checks an installed helper against the protected version inventory before it is started/elevated.</summary>
    public static string VerifyInstalledClientFile(string root, string version, string relativePath) =>
        FindInstalledClientFile(root, version, relativePath)
            ?? throw new InvalidDataException("The helper is absent from the installed inventory.");

    /// <summary>As <see cref="VerifyInstalledClientFile"/>, but null when the version's verified inventory has no such file (an older build).</summary>
    public static string? FindInstalledClientFile(string root, string version, string relativePath)
    {
        root = CanonicalRoot(root);
        var inventory = VerifyOwnedVersion(root, version);
        var entry = inventory.Manifest.Files.SingleOrDefault(f => f.Area == "client" && f.Path.Equals(relativePath, StringComparison.OrdinalIgnoreCase));
        return entry is null ? null : RelativeFile(VersionPath(root, version), entry.Path);
    }

    /// <summary>Read stamps as data, never load client code in the privileged updater.</summary>
    public static ReleaseVersion VerifyInstalledClientIdentity(string root, string version)
    {
        root = CanonicalRoot(root);
        var inventory = VerifyOwnedVersion(root, version);
        var entry = inventory.Manifest.Files.SingleOrDefault(f => f.Area == "client" && f.Path.Equals("SiloPlayer.dll", StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidDataException("The client assembly is absent from the installed inventory.");
        var assembly = RelativeFile(VersionPath(root, version), entry.Path);
        var info = FileVersionInfo.GetVersionInfo(assembly);
        var numeric = System.Reflection.AssemblyName.GetAssemblyName(assembly).Version
            ?? throw new InvalidDataException("The installed assembly version is missing.");
        var release = ReleaseVersion.FromBuild(info.ProductVersion ?? "", numeric);
        if (numeric.ToString(4) != version
            || new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart, info.FilePrivatePart) != numeric
            || (inventory.Manifest.ReleaseVersion is { } semantic && release.Text != semantic))
            throw new InvalidDataException("The installed client stamps disagree with the verified manifest.");
        return release;
    }
}
