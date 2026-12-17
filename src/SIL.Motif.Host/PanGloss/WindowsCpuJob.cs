using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using SIL.Motif.Host.Timing;
using Microsoft.Win32.SafeHandles;

namespace SIL.Motif.Host.PanGloss;

/// <summary>
/// A Windows Job Object that hard-caps every process assigned to it at
/// <see cref="CpuRateHardCapBasisPoints"/> of total machine CPU and terminates every member when the
/// job handle closes.
/// </summary>
/// <remarks>
/// The rate control targets the job's aggregate CPU time rather than any one member, so a job holding a
/// single process is capped exactly as a job holding several (pinned by
/// `ConfiguresCpuRateHardCapAt5000BasisPointsEvenAlone`). <see cref="AssignProcess"/> suspends the
/// process before assigning it, so a child it has not yet spawned cannot start running, and therefore
/// cannot escape the job, before the assignment lands (pinned by
/// `AssignProcess_ContainsTheWholeProcessTreeAcrossItsLifetime`).
/// </remarks>
[SupportedOSPlatform("windows")]
public sealed class WindowsCpuJob : PanGlossContainmentJob
{
    /// <summary>The CPU hard-cap rate, in basis points of total machine CPU capacity.</summary>
    public const int CpuRateHardCapBasisPoints = PanGlossCpuBudget.CpuRateHardCapBasisPoints;

    private readonly SafeJobObjectHandle _handle;
    private readonly ulong? _memoryLimitBytes;
    private bool _disposed;

    /// <summary>Creates a job object held to the memory ceiling the environment asks for.</summary>
    public WindowsCpuJob() : this(PanGlossMemoryLimit.FromEnvironment())
    {
    }

    /// <summary>
    /// Creates a job object and immediately applies the CPU hard cap, kill-on-close, and a committed-memory
    /// ceiling for everything in the job, or none when <paramref name="memoryLimitBytes"/> is null.
    /// </summary>
    /// <remarks>
    /// A single word can drive the parser into an allocation far larger than the machine has any reason to
    /// grant it, and an unbounded job takes the whole process tree down when that allocation fails rather
    /// than refusing the word. The job charges every member, so a runaway is stopped by the governor
    /// instead of by the allocator.
    /// </remarks>
    public WindowsCpuJob(ulong? memoryLimitBytes) : base(new PanGlossContainmentReport(
        CpuRateHardCapBasisPoints,
        memoryLimitBytes,
        AggregateMemoryLimit: memoryLimitBytes is not null,
        Cpu: "Windows Job Object hard cap at 5000 basis points.",
        Memory: memoryLimitBytes is { } ceiling
            ? $"{PanGlossMemoryLimit.Format(ceiling)} aggregate committed-memory hard limit."
            : "No memory ceiling, by the user's choice.",
        ProcessTree: "Job Object kill-on-close; each child is suspended until assigned.",
        Limitations: Array.Empty<string>()))
    {
        _memoryLimitBytes = memoryLimitBytes;
        var jobMemoryLimit = CreateNativeMemoryLimit(memoryLimitBytes);
        _handle = NativeMethods.CreateJobObject(IntPtr.Zero, null);
        if (_handle.IsInvalid)
            throw new Win32Exception(Marshal.GetLastWin32Error());
        ApplyCpuRateControl();
        ApplyKillOnClose(jobMemoryLimit);
    }

    /// <summary>
    /// Suspends <paramref name="process"/>, assigns it (and so its whole future process tree) to this
    /// job, then resumes it.
    /// </summary>
    public void AssignProcess(Process process)
    {
        ArgumentNullException.ThrowIfNull(process);
        ThrowIfDisposed();
        var suspended = NativeMethods.NtSuspendProcess(process.SafeHandle) == 0;
        try
        {
            if (!NativeMethods.AssignProcessToJobObject(_handle, process.SafeHandle))
            {
                var error = Marshal.GetLastWin32Error();
                // A process that already finished has nothing left to cap or kill.
                if (process.HasExited) return;
                throw new Win32Exception(error, $"Assigning process {process.Id} to the CPU job failed (error {error}).");
            }
        }
        finally
        {
            if (suspended) NativeMethods.NtResumeProcess(process.SafeHandle);
        }
    }

    /// <inheritdoc />
    public override PanGlossChildProcess Start(ProcessStartInfo startInfo)
    {
        ArgumentNullException.ThrowIfNull(startInfo);
        ThrowIfDisposed();
        // A child that talks over pipes keeps its input; any other gets an input that is already at its end.
        var interactive = startInfo.RedirectStandardInput;
        var redirectOutput = startInfo.RedirectStandardOutput;
        var redirectError = startInfo.RedirectStandardError;
        startInfo.RedirectStandardInput = true;
        var process = Process.Start(startInfo) ?? throw new InvalidOperationException("The parser process did not start.");
        try
        {
            AssignProcess(process);
            if (!interactive) process.StandardInput.Close();
            return new PanGlossChildProcess(new WindowsPanGlossChildProcess(
                process, ReadMemoryKill, interactive, redirectOutput, redirectError));
        }
        catch
        {
            process.Dispose();
            throw;
        }
    }

    /// <inheritdoc />
    public override void Terminate(PanGlossChildProcess process)
    {
        ArgumentNullException.ThrowIfNull(process);
        if (!_disposed) Terminate();
    }

    /// <summary>Terminates every process currently assigned to this job.</summary>
    public void Terminate()
    {
        ThrowIfDisposed();
        if (!NativeMethods.TerminateJobObject(_handle, unchecked((uint)-1)))
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    internal override async Task WaitForTerminatedDescendantsAsync(int processId, CancellationToken cancellationToken)
    {
        while (Query<NativeMethods.JOBOBJECT_BASIC_ACCOUNTING_INFORMATION>(
            NativeMethods.JobObjectInfoClass.JobObjectBasicAccountingInformation).ActiveProcesses != 0)
            await Task.Delay(TimeSpan.FromMilliseconds(50), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Reads back the CPU rate control Windows currently has recorded for this job.</summary>
    internal NativeMethods.JOBOBJECT_CPU_RATE_CONTROL_INFORMATION QueryCpuRateControl()
    {
        ThrowIfDisposed();
        return Query<NativeMethods.JOBOBJECT_CPU_RATE_CONTROL_INFORMATION>(
            NativeMethods.JobObjectInfoClass.JobObjectCpuRateControlInformation);
    }

    /// <summary>Returns how many processes have ever been assigned to this job, including exited ones.</summary>
    internal uint QueryTotalProcessCount()
    {
        ThrowIfDisposed();
        return Query<NativeMethods.JOBOBJECT_BASIC_ACCOUNTING_INFORMATION>(
            NativeMethods.JobObjectInfoClass.JobObjectBasicAccountingInformation).TotalProcesses;
    }

    public override void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _handle.Dispose();
    }

    private void ApplyCpuRateControl()
    {
        SetInformation(NativeMethods.JobObjectInfoClass.JobObjectCpuRateControlInformation,
            new NativeMethods.JOBOBJECT_CPU_RATE_CONTROL_INFORMATION
            {
                ControlFlags = NativeMethods.JOB_OBJECT_CPU_RATE_CONTROL_ENABLE |
                               NativeMethods.JOB_OBJECT_CPU_RATE_CONTROL_HARD_CAP,
                CpuRate = CpuRateHardCapBasisPoints,
            });
    }

    private static UIntPtr CreateNativeMemoryLimit(ulong? memoryLimitBytes)
    {
        if (memoryLimitBytes is null) return UIntPtr.Zero;
        if (UIntPtr.Size != sizeof(ulong))
            throw new PlatformNotSupportedException("The PanGloss memory limit requires a 64-bit process.");
        return new UIntPtr(memoryLimitBytes.Value);
    }

    internal override void LeaveDescendantsOnDispose() => ApplyKillOnClose(CreateNativeMemoryLimit(_memoryLimitBytes), killOnClose: false);

    private void ApplyKillOnClose(UIntPtr jobMemoryLimit, bool killOnClose = true)
    {
        SetInformation(NativeMethods.JobObjectInfoClass.JobObjectExtendedLimitInformation,
            new NativeMethods.JOBOBJECT_EXTENDED_LIMIT_INFORMATION
            {
                BasicLimitInformation = new NativeMethods.JOBOBJECT_BASIC_LIMIT_INFORMATION
                {
                    LimitFlags = (killOnClose ? NativeMethods.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE : 0)
                        | (_memoryLimitBytes is null ? 0 : NativeMethods.JOB_OBJECT_LIMIT_JOB_MEMORY),
                },
                JobMemoryLimit = jobMemoryLimit,
            });
    }

    private PanGlossMemoryKill? ReadMemoryKill(int exitCode)
    {
        if (_memoryLimitBytes is not { } limit || _disposed) return null;
        return PanGlossMemoryKill.FromJobPeak(limit, (ulong)QueryExtendedLimits().PeakJobMemoryUsed, exitCode);
    }

    /// <summary>The job's configured extended limits, so a test can read back what was actually set.</summary>
    internal NativeMethods.JOBOBJECT_EXTENDED_LIMIT_INFORMATION QueryExtendedLimits()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return Query<NativeMethods.JOBOBJECT_EXTENDED_LIMIT_INFORMATION>(
            NativeMethods.JobObjectInfoClass.JobObjectExtendedLimitInformation);
    }

    private void SetInformation<T>(NativeMethods.JobObjectInfoClass infoClass, T info) where T : struct
    {
        var size = Marshal.SizeOf<T>();
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(info, buffer, false);
            if (!NativeMethods.SetInformationJobObject(_handle, infoClass, buffer, (uint)size))
                throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private T Query<T>(NativeMethods.JobObjectInfoClass infoClass) where T : struct
    {
        var size = Marshal.SizeOf<T>();
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (!NativeMethods.QueryInformationJobObject(_handle, infoClass, buffer, (uint)size, out _))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            return Marshal.PtrToStructure<T>(buffer);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private void ThrowIfDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(WindowsCpuJob));
    }
}

[SupportedOSPlatform("windows")]
internal sealed class WindowsPanGlossChildProcess(Process process, Func<int, PanGlossMemoryKill?> readMemoryKill,
    bool interactive, bool redirectOutput = true, bool redirectError = true)
    : IPanGlossChildProcess
{
    public int Id => process.Id;
    public Stream? InteractiveInput => interactive ? process.StandardInput.BaseStream : null;
    public Stream? InteractiveOutput => interactive && redirectOutput ? process.StandardOutput.BaseStream : null;
    public int ExitCode => process.ExitCode;
    public PanGlossMemoryKill? MemoryKill => process.HasExited ? readMemoryKill(process.ExitCode) : null;
    public bool HasExited => process.HasExited;
    public Task WaitForExitAsync(CancellationToken cancellationToken) => process.WaitForExitAsync(cancellationToken);
    public Task<string> ReadStandardOutputAsync() => redirectOutput ? ReadToEndOnOwnThread(process.StandardOutput) : Task.FromResult(string.Empty);
    public Task<string> ReadStandardErrorAsync() => redirectError ? ReadToEndOnOwnThread(process.StandardError) : Task.FromResult(string.Empty);

    // The pipes are synchronous here, so ReadToEndAsync would hold a pool thread for the parser's whole run.
    private static Task<string> ReadToEndOnOwnThread(StreamReader reader) =>
        RealLane.Instance.Block("pipe-read", reader.ReadToEnd);

    public void KillProcessTree()
    {
        try { process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        catch (Win32Exception) { }
    }

    public void Dispose() => process.Dispose();
}

[SupportedOSPlatform("windows")]
internal sealed class SafeJobObjectHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    public SafeJobObjectHandle() : base(true)
    {
    }

    protected override bool ReleaseHandle() => NativeMethods.CloseHandle(handle);
}

[SupportedOSPlatform("windows")]
internal static class NativeMethods
{
    internal const uint JOB_OBJECT_CPU_RATE_CONTROL_ENABLE = 0x1;
    internal const uint JOB_OBJECT_CPU_RATE_CONTROL_HARD_CAP = 0x4;
    internal const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;
    internal const uint JOB_OBJECT_LIMIT_JOB_MEMORY = 0x200;

    internal enum JobObjectInfoClass
    {
        JobObjectBasicAccountingInformation = 1,
        JobObjectExtendedLimitInformation = 9,
        JobObjectCpuRateControlInformation = 15,
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct JOBOBJECT_CPU_RATE_CONTROL_INFORMATION
    {
        public uint ControlFlags;
        public uint CpuRate;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct JOBOBJECT_BASIC_LIMIT_INFORMATION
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
    internal struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct JOBOBJECT_BASIC_ACCOUNTING_INFORMATION
    {
        public long TotalUserTime;
        public long TotalKernelTime;
        public long ThisPeriodTotalUserTime;
        public long ThisPeriodTotalKernelTime;
        public uint TotalPageFaultCount;
        public uint TotalProcesses;
        public uint ActiveProcesses;
        public uint TotalTerminatedProcesses;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    internal static extern SafeJobObjectHandle CreateJobObject(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern bool SetInformationJobObject(SafeJobObjectHandle hJob, JobObjectInfoClass infoClass,
        IntPtr lpJobObjectInfo, uint cbJobObjectInfoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern bool QueryInformationJobObject(SafeJobObjectHandle hJob, JobObjectInfoClass infoClass,
        IntPtr lpJobObjectInfo, uint cbJobObjectInfoLength, out uint lpReturnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern bool AssignProcessToJobObject(SafeJobObjectHandle hJob, SafeHandle hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern bool TerminateJobObject(SafeJobObjectHandle hJob, uint uExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern bool CloseHandle(IntPtr hObject);

    [DllImport("ntdll.dll")]
    internal static extern int NtSuspendProcess(SafeHandle processHandle);

    [DllImport("ntdll.dll")]
    internal static extern int NtResumeProcess(SafeHandle processHandle);
}
