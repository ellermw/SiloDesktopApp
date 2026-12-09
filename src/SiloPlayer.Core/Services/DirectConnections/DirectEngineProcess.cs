using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace SiloPlayer.Core.Services.DirectConnections;

/// <summary>How the helper is started: the executable, its own directory and the whole environment. No arguments.</summary>
public sealed record DirectEngineLaunchSpec(string FileName, string WorkingDirectory, IReadOnlyDictionary<string, string> Environment)
{
    /// <summary>Always empty for the helper; only the job-object test gives a stand-in process a command.</summary>
    internal string? Arguments { get; init; }
}

/// <summary>A started helper process. Disposing it ends the process.</summary>
public interface IDirectEngineProcess : IDisposable
{
    int Id { get; }
    Stream StandardInput { get; }
    Stream StandardOutput { get; }
    Stream StandardError { get; }
    /// <summary>Completes with the exit code once the process has ended, or is canceled if disposed before exit is observed.</summary>
    Task<int> Exited { get; }
    void Kill();
}

/// <summary>The seam that starts a process, so the host and the service are testable without one.</summary>
public interface IDirectEngineProcessLauncher
{
    IDirectEngineProcess Start(DirectEngineLaunchSpec spec);
}

/// <summary>
/// Starts the helper with <c>CreateProcessW</c>: suspended, with no console (<c>DETACHED_PROCESS</c>), exactly the environment given,
/// and a <c>PROC_THREAD_ATTRIBUTE_HANDLE_LIST</c> holding only its three standard-stream pipe ends, so it inherits no other handle
/// of the app. It is placed in a job object before its first instruction runs. The job kills it when the job handle closes (also
/// when the app ends), allows one active process (no children), suppresses the crash dialog, and denies desktops, global atoms,
/// the clipboard, system parameters and exit-windows.
/// </summary>
public sealed class JobObjectDirectEngineProcessLauncher : IDirectEngineProcessLauncher
{
    public static JobObjectDirectEngineProcessLauncher Instance { get; } = new();

    public IDirectEngineProcess Start(DirectEngineLaunchSpec spec)
    {
        var job = JobObject.Create();
        SafeFileHandle? inputRead = null, inputWrite = null, outputRead = null, outputWrite = null, errorRead = null, errorWrite = null;
        var attributes = IntPtr.Zero;
        var handleList = IntPtr.Zero;
        var info = default(PROCESS_INFORMATION);
        try
        {
            CreatePipe(out inputRead, out inputWrite);
            CreatePipe(out outputRead, out outputWrite);
            CreatePipe(out errorRead, out errorWrite);
            // Only the child's ends become inheritable, and the handle list limits inheritance to them.
            MakeInheritable(inputRead);
            MakeInheritable(outputWrite);
            MakeInheritable(errorWrite);

            var size = IntPtr.Zero;
            InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
            attributes = Marshal.AllocHGlobal(size);
            if (!InitializeProcThreadAttributeList(attributes, 1, 0, ref size)) throw Win32("initialize the attribute list");
            handleList = Marshal.AllocHGlobal(IntPtr.Size * 3);
            Marshal.WriteIntPtr(handleList, 0, inputRead.DangerousGetHandle());
            Marshal.WriteIntPtr(handleList, IntPtr.Size, outputWrite.DangerousGetHandle());
            Marshal.WriteIntPtr(handleList, IntPtr.Size * 2, errorWrite.DangerousGetHandle());
            if (!UpdateProcThreadAttribute(attributes, 0, ProcThreadAttributeHandleList, handleList, IntPtr.Size * 3, IntPtr.Zero, IntPtr.Zero))
                throw Win32("limit the inherited handles");

            var startup = new STARTUPINFOEXW
            {
                StartupInfo = new STARTUPINFOW
                {
                    cb = Marshal.SizeOf<STARTUPINFOEXW>(),
                    dwFlags = StartfUseStdHandles,
                    hStdInput = inputRead.DangerousGetHandle(),
                    hStdOutput = outputWrite.DangerousGetHandle(),
                    hStdError = errorWrite.DangerousGetHandle(),
                },
                lpAttributeList = attributes,
            };
            var commandLine = new StringBuilder("\"" + spec.FileName + "\"" + (string.IsNullOrEmpty(spec.Arguments) ? "" : " " + spec.Arguments));
            if (!CreateProcessW(spec.FileName, commandLine, IntPtr.Zero, IntPtr.Zero, true,
                    ExtendedStartupInfoPresent | CreateSuspended | DetachedProcess | CreateUnicodeEnvironment,
                    EnvironmentBlock(spec.Environment), spec.WorkingDirectory, ref startup, out info))
                throw Win32("start the direct engine");

            var process = new SafeProcessHandle(info.hProcess, ownsHandle: true);
            using var thread = new SafeFileHandle(info.hThread, ownsHandle: true);
            info = default;
            if (!job.TryAssign(process) || ResumeThread(thread) == uint.MaxValue)
            {
                var error = Marshal.GetLastWin32Error();
                TerminateProcess(process, 1);
                process.Dispose();
                throw new Win32Exception(error, "Could not start the direct engine inside its job object.");
            }
            var result = new JobProcess(process, GetProcessId(process), job,
                new FileStream(inputWrite, FileAccess.Write, 1, isAsync: false),
                new FileStream(outputRead, FileAccess.Read, 1, isAsync: false),
                new FileStream(errorRead, FileAccess.Read, 1, isAsync: false));
            inputWrite = outputRead = errorRead = null;
            return result;
        }
        catch
        {
            if (info.hProcess != IntPtr.Zero) { TerminateProcess(new SafeProcessHandle(info.hProcess, true), 1); }
            if (info.hThread != IntPtr.Zero) CloseHandle(info.hThread);
            inputWrite?.Dispose();
            outputRead?.Dispose();
            errorRead?.Dispose();
            job.Dispose();
            throw;
        }
        finally
        {
            // The child's ends belong to the child now (or to nobody).
            inputRead?.Dispose();
            outputWrite?.Dispose();
            errorWrite?.Dispose();
            if (attributes != IntPtr.Zero) { DeleteProcThreadAttributeList(attributes); Marshal.FreeHGlobal(attributes); }
            if (handleList != IntPtr.Zero) Marshal.FreeHGlobal(handleList);
        }
    }

    internal static void CloseJobForTest(IDirectEngineProcess process) => ((JobProcess)process).CloseJob();

    private static void CreatePipe(out SafeFileHandle read, out SafeFileHandle write)
    {
        if (!CreatePipeNative(out read, out write, IntPtr.Zero, 0)) throw Win32("create a pipe");
    }

    private static void MakeInheritable(SafeFileHandle handle)
    {
        if (!SetHandleInformation(handle, HandleFlagInherit, HandleFlagInherit)) throw Win32("mark a pipe for the direct engine");
    }

    /// <summary>A sorted, double-NUL-terminated Unicode environment block.</summary>
    internal static string EnvironmentBlock(IReadOnlyDictionary<string, string> environment)
    {
        var builder = new StringBuilder();
        foreach (var (name, value) in environment.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (name.Length == 0 || name.Contains('=') || name.Contains('\0') || value.Contains('\0'))
                throw new ArgumentException("Invalid environment variable.", nameof(environment));
            builder.Append(name).Append('=').Append(value).Append('\0');
        }
        if (builder.Length == 0) builder.Append('\0');
        return builder.Append('\0').ToString();
    }

    private static Win32Exception Win32(string what) => new(Marshal.GetLastWin32Error(), "Could not " + what + ".");

    private sealed class JobProcess : IDirectEngineProcess
    {
        private readonly SafeProcessHandle _process;
        private readonly JobObject _job;
        private readonly TaskCompletionSource<int> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ProcessWaitHandle _wait;
        private readonly RegisteredWaitHandle _registration;
        private readonly object _processGate = new();
        private bool _disposed;

        public JobProcess(SafeProcessHandle process, int id, JobObject job, Stream input, Stream output, Stream error)
        {
            _process = process;
            _job = job;
            Id = id;
            StandardInput = input;
            StandardOutput = output;
            StandardError = error;
            _wait = new ProcessWaitHandle(process);
            _registration = ThreadPool.RegisterWaitForSingleObject(_wait, (_, _) => Complete(), null, Timeout.Infinite, executeOnlyOnce: true);
        }

        private void Complete()
        {
            lock (_processGate)
            {
                // Unregister does not drain callbacks already queued by the exit signal.
                if (_disposed) return;
                var code = GetExitCodeProcess(_process, out var exitCode) ? unchecked((int)exitCode) : -1;
                _exited.TrySetResult(code);
            }
        }

        public int Id { get; }
        public Stream StandardInput { get; }
        public Stream StandardOutput { get; }
        public Stream StandardError { get; }
        public Task<int> Exited => _exited.Task;

        public void Kill()
        {
            lock (_processGate)
            {
                if (_disposed) return;
                _job.Terminate();
                TerminateProcess(_process, 1);
            }
        }

        /// <summary>Closes the job handle only; kill-on-close ends the process. Used by the job-object test.</summary>
        internal void CloseJob() => _job.Dispose();

        public void Dispose()
        {
            lock (_processGate)
            {
                if (_disposed) return;
                _disposed = true;
                _registration.Unregister(null);
                _job.Dispose();
                _wait.Dispose();
                _process.Dispose();
                _exited.TrySetCanceled();
            }
            try { StandardInput.Dispose(); } catch { }
            try { StandardOutput.Dispose(); } catch { }
            try { StandardError.Dispose(); } catch { }
        }
    }

    private sealed class ProcessWaitHandle : WaitHandle
    {
        public ProcessWaitHandle(SafeProcessHandle process)
        {
            var current = GetCurrentProcess();
            if (!DuplicateHandle(current, process, current, out var duplicate, 0, false, DuplicateSameAccess))
                throw Win32("watch the direct engine");
            SafeWaitHandle = duplicate;
        }
    }

    /// <summary>A Windows job object for the helper.</summary>
    internal sealed class JobObject : IDisposable
    {
        private const int JobObjectBasicUIRestrictions = 4;
        private const int JobObjectExtendedLimitInformation = 9;
        private const uint LimitActiveProcess = 0x00000008;
        private const uint LimitDieOnUnhandledException = 0x00000400;
        private const uint LimitKillOnJobClose = 0x00002000;
        internal const uint UiRestrictions = 0x02 /* READCLIPBOARD */ | 0x04 /* WRITECLIPBOARD */ | 0x08 /* SYSTEMPARAMETERS */ |
            0x20 /* GLOBALATOMS */ | 0x40 /* DESKTOP */ | 0x80 /* EXITWINDOWS */;
        private readonly SafeFileHandle _handle;

        private JobObject(SafeFileHandle handle) => _handle = handle;

        public static JobObject Create()
        {
            var handle = CreateJobObjectW(IntPtr.Zero, null);
            if (handle.IsInvalid) throw Win32("create a job object");
            try
            {
                var limits = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
                {
                    BasicLimitInformation = new()
                    {
                        LimitFlags = LimitKillOnJobClose | LimitDieOnUnhandledException | LimitActiveProcess,
                        ActiveProcessLimit = 1,
                    },
                };
                Set(handle, JobObjectExtendedLimitInformation, limits);
                Set(handle, JobObjectBasicUIRestrictions, new JOBOBJECT_BASIC_UI_RESTRICTIONS { UIRestrictionsClass = UiRestrictions });
            }
            catch
            {
                handle.Dispose();
                throw;
            }
            return new(handle);
        }

        private static void Set<T>(SafeFileHandle handle, int infoClass, T value) where T : struct
        {
            var size = Marshal.SizeOf<T>();
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(value, buffer, false);
                if (!SetInformationJobObject(handle, infoClass, buffer, (uint)size)) throw Win32("limit the job object");
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }

        public bool TryAssign(SafeProcessHandle process) => AssignProcessToJobObject(_handle, process);

        public void Terminate()
        {
            if (!_handle.IsClosed) TerminateJobObject(_handle, 1);
        }

        public void Dispose() => _handle.Dispose();
    }

    // ---- Win32 ----

    private const int ProcThreadAttributeHandleList = 0x00020002;
    private const uint ExtendedStartupInfoPresent = 0x00080000;
    private const uint CreateSuspended = 0x00000004;
    private const uint DetachedProcess = 0x00000008;
    private const uint CreateUnicodeEnvironment = 0x00000400;
    private const int StartfUseStdHandles = 0x00000100;
    private const uint HandleFlagInherit = 0x00000001;
    private const uint DuplicateSameAccess = 0x00000002;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFOW
    {
        public int cb;
        public IntPtr lpReserved, lpDesktop, lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct STARTUPINFOEXW
    {
        public STARTUPINFOW StartupInfo;
        public IntPtr lpAttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess, hThread;
        public int dwProcessId, dwThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_UI_RESTRICTIONS
    {
        public uint UIRestrictionsClass;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "CreateProcessW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessW(string applicationName, StringBuilder commandLine, IntPtr processAttributes, IntPtr threadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint creationFlags, string environment, string currentDirectory,
        ref STARTUPINFOEXW startupInfo, out PROCESS_INFORMATION processInformation);

    [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "CreatePipe")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreatePipeNative(out SafeFileHandle read, out SafeFileHandle write, IntPtr attributes, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetHandleInformation(SafeFileHandle handle, uint mask, uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref IntPtr size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, IntPtr attribute, IntPtr value, IntPtr size, IntPtr previous, IntPtr returnSize);

    private static bool UpdateProcThreadAttribute(IntPtr list, uint flags, int attribute, IntPtr value, int size, IntPtr previous, IntPtr returnSize)
        => UpdateProcThreadAttribute(list, flags, (IntPtr)attribute, value, (IntPtr)size, previous, returnSize);

    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(IntPtr list);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(SafeFileHandle thread);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(SafeProcessHandle process, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int GetProcessId(SafeProcessHandle process);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(SafeProcessHandle process, out uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateHandle(IntPtr sourceProcess, SafeProcessHandle source, IntPtr targetProcess, out SafeWaitHandle target,
        uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint options);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateJobObjectW(IntPtr attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int infoClass, IntPtr info, uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateJobObject(SafeFileHandle job, uint exitCode);
}
