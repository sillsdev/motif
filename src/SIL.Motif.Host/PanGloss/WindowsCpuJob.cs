using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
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

    private static readonly object ProcessCreationLock = new();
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
        if (startInfo.UseShellExecute)
            throw new ArgumentException("Contained parser processes must disable shell execution.", nameof(startInfo));
        if (startInfo.ArgumentList.Count == 0 && !string.IsNullOrEmpty(startInfo.Arguments))
            throw new ArgumentException("Contained parser arguments must use ArgumentList.", nameof(startInfo));
        if (string.IsNullOrWhiteSpace(startInfo.FileName))
            throw new InvalidOperationException("The process executable path is empty.");

        var interactive = startInfo.RedirectStandardInput;
        var redirectOutput = startInfo.RedirectStandardOutput;
        var redirectError = startInfo.RedirectStandardError;
        if (!redirectOutput && startInfo.StandardOutputEncoding is not null)
            throw new InvalidOperationException("StandardOutputEncoding is only supported when standard output is redirected.");
        if (!redirectError && startInfo.StandardErrorEncoding is not null)
            throw new InvalidOperationException("StandardErrorEncoding is only supported when standard error is redirected.");

        AnonymousPipeServerStream? inputPipe = null, outputPipe = null, errorPipe = null;
        SafeFileHandle? nulInput = null;
        SafeHandle? inheritedOutput = null, inheritedError = null;
        SafeProcessHandle? processHandle = null;
        var threadHandle = IntPtr.Zero;
        var environmentBlock = IntPtr.Zero;
        var attributeList = IntPtr.Zero;
        var handleListBuffer = IntPtr.Zero;
        try
        {
            var commandLine = BuildCommandLine(startInfo.FileName, startInfo.ArgumentList);
            environmentBlock = BuildEnvironmentBlock(startInfo.Environment);
            var workingDirectory = string.IsNullOrWhiteSpace(startInfo.WorkingDirectory)
                ? null : startInfo.WorkingDirectory;
            var creationFlags = NativeMethods.CREATE_SUSPENDED
                | NativeMethods.CREATE_NEW_PROCESS_GROUP
                | NativeMethods.CREATE_UNICODE_ENVIRONMENT
                | NativeMethods.EXTENDED_STARTUPINFO_PRESENT
                | (startInfo.CreateNoWindow ? NativeMethods.CREATE_NO_WINDOW : 0);

            NativeMethods.PROCESS_INFORMATION processInfo;
            lock (ProcessCreationLock)
            {
                if (interactive)
                    inputPipe = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
                else
                    nulInput = OpenNulHandle(write: false);

                if (redirectOutput)
                    outputPipe = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
                else
                    inheritedOutput = DuplicateStdHandleOrNul(NativeMethods.STD_OUTPUT_HANDLE);

                if (redirectError)
                    errorPipe = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
                else
                    inheritedError = DuplicateStdHandleOrNul(NativeMethods.STD_ERROR_HANDLE);

                var stdIn = interactive ? inputPipe!.ClientSafePipeHandle.DangerousGetHandle() : nulInput!.DangerousGetHandle();
                var stdOut = redirectOutput ? outputPipe!.ClientSafePipeHandle.DangerousGetHandle() : inheritedOutput!.DangerousGetHandle();
                var stdErr = redirectError ? errorPipe!.ClientSafePipeHandle.DangerousGetHandle() : inheritedError!.DangerousGetHandle();

                (attributeList, handleListBuffer) = BuildInheritHandleAttributeList(stdIn, stdOut, stdErr);
                var startup = new NativeMethods.STARTUPINFOEX
                {
                    StartupInfo = new NativeMethods.STARTUPINFO
                    {
                        cb = Marshal.SizeOf<NativeMethods.STARTUPINFOEX>(),
                        dwFlags = NativeMethods.STARTF_USESTDHANDLES,
                        hStdInput = stdIn,
                        hStdOutput = stdOut,
                        hStdError = stdErr,
                    },
                    lpAttributeList = attributeList,
                };

                var started = NativeMethods.CreateProcess(
                    null, commandLine, IntPtr.Zero, IntPtr.Zero, true, creationFlags,
                    environmentBlock, workingDirectory, ref startup, out processInfo);
                var startError = started ? 0 : Marshal.GetLastPInvokeError();

                // Close our copies of the child handles inside the lock so no concurrent spawn can inherit them.
                inputPipe?.DisposeLocalCopyOfClientHandle();
                outputPipe?.DisposeLocalCopyOfClientHandle();
                errorPipe?.DisposeLocalCopyOfClientHandle();
                nulInput?.Dispose();
                nulInput = null;
                inheritedOutput?.Dispose();
                inheritedOutput = null;
                inheritedError?.Dispose();
                inheritedError = null;

                if (!started) throw new Win32Exception(startError);
            }

            threadHandle = processInfo.hThread;
            processHandle = new SafeProcessHandle(processInfo.hProcess, ownsHandle: true);
            if (!NativeMethods.AssignProcessToJobObject(_handle, processHandle))
            {
                var error = Marshal.GetLastPInvokeError();
                NativeMethods.TerminateProcess(processHandle, unchecked((uint)-1));
                throw new Win32Exception(error, $"Assigning process {processInfo.dwProcessId} to the CPU job failed (error {error}).");
            }
            if (NativeMethods.ResumeThread(threadHandle) == unchecked((uint)-1))
            {
                var error = Marshal.GetLastPInvokeError();
                NativeMethods.TerminateProcess(processHandle, unchecked((uint)-1));
                throw new Win32Exception(error);
            }

            var child = new WindowsPanGlossChildProcess(
                (int)processInfo.dwProcessId, processHandle, ReadMemoryKill, Terminate,
                inputPipe, outputPipe, errorPipe, startInfo.StandardOutputEncoding, startInfo.StandardErrorEncoding);
            processHandle = null;
            inputPipe = null;
            outputPipe = null;
            errorPipe = null;
            return new PanGlossChildProcess(child);
        }
        catch
        {
            processHandle?.Dispose();
            inputPipe?.Dispose();
            outputPipe?.Dispose();
            errorPipe?.Dispose();
            throw;
        }
        finally
        {
            nulInput?.Dispose();
            inheritedOutput?.Dispose();
            inheritedError?.Dispose();
            if (threadHandle != IntPtr.Zero) NativeMethods.CloseHandle(threadHandle);
            if (attributeList != IntPtr.Zero)
            {
                NativeMethods.DeleteProcThreadAttributeList(attributeList);
                Marshal.FreeHGlobal(attributeList);
            }
            if (handleListBuffer != IntPtr.Zero) Marshal.FreeHGlobal(handleListBuffer);
            if (environmentBlock != IntPtr.Zero) Marshal.FreeHGlobal(environmentBlock);
        }
    }

    /// <inheritdoc />
    public override void Terminate(PanGlossChildProcess process)
    {
        ArgumentNullException.ThrowIfNull(process);
        if (!_disposed) Terminate();
    }

    internal override bool Interrupt(PanGlossChildProcess process)
    {
        ArgumentNullException.ThrowIfNull(process);
        if (_disposed || process.HasExited || process.Id <= 0) return false;
        // Each child starts with CREATE_NEW_PROCESS_GROUP (pgid == pid), so Ctrl+Break reaches only that child's group.
        return NativeMethods.GenerateConsoleCtrlEvent(NativeMethods.CTRL_BREAK_EVENT, (uint)process.Id);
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

    private static StringBuilder BuildCommandLine(string executable, IReadOnlyList<string> arguments)
    {
        var builder = new StringBuilder(QuoteArgument(executable));
        foreach (var argument in arguments)
            builder.Append(' ').Append(QuoteArgument(argument));
        return builder;
    }

    private static string QuoteArgument(string argument)
    {
        if (argument.Length > 0 && !argument.Any(char.IsWhiteSpace) && !argument.Contains('"')) return argument;
        var builder = new StringBuilder("\"");
        var backslashes = 0;
        foreach (var character in argument)
        {
            if (character == '\\')
            {
                backslashes++;
                continue;
            }
            if (character == '"') builder.Append('\\', backslashes * 2 + 1);
            else builder.Append('\\', backslashes);
            builder.Append(character);
            backslashes = 0;
        }
        builder.Append('\\', backslashes * 2).Append('"');
        return builder.ToString();
    }

    private static IntPtr BuildEnvironmentBlock(IDictionary<string, string?> environment)
    {
        var entries = environment
            .Where(entry => entry.Value is not null)
            .OrderBy(entry => entry.Key, StringComparer.OrdinalIgnoreCase)
            .Select(entry => entry.Key + "=" + entry.Value);
        return Marshal.StringToHGlobalUni(string.Join('\0', entries) + "\0\0");
    }

    private static SafeFileHandle OpenNulHandle(bool write)
    {
        var security = new NativeMethods.SECURITY_ATTRIBUTES
        {
            nLength = Marshal.SizeOf<NativeMethods.SECURITY_ATTRIBUTES>(),
            bInheritHandle = true,
        };
        var handle = NativeMethods.CreateFile(
            "NUL",
            write ? NativeMethods.GENERIC_WRITE : NativeMethods.GENERIC_READ,
            NativeMethods.FILE_SHARE_READ | NativeMethods.FILE_SHARE_WRITE,
            ref security,
            NativeMethods.OPEN_EXISTING,
            NativeMethods.FILE_ATTRIBUTE_NORMAL,
            IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw new Win32Exception(error);
        }
        return handle;
    }

    private static SafeHandle DuplicateStdHandleOrNul(int standardHandle)
    {
        var source = NativeMethods.GetStdHandle(standardHandle);
        if (source != IntPtr.Zero && source != new IntPtr(-1))
        {
            var currentProcess = NativeMethods.GetCurrentProcess();
            if (NativeMethods.DuplicateHandle(currentProcess, source, currentProcess, out var duplicated,
                0, true, NativeMethods.DUPLICATE_SAME_ACCESS))
            {
                return duplicated;
            }
            duplicated.Dispose();
        }
        return OpenNulHandle(write: true);
    }

    private static (IntPtr AttributeList, IntPtr HandleBuffer) BuildInheritHandleAttributeList(
        IntPtr stdIn, IntPtr stdOut, IntPtr stdErr)
    {
        var size = UIntPtr.Zero;
        NativeMethods.InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
        if (size == UIntPtr.Zero) throw new Win32Exception(Marshal.GetLastPInvokeError());
        var attributeList = Marshal.AllocHGlobal(checked((int)(ulong)size));
        var handleBuffer = IntPtr.Zero;
        var initialized = false;
        try
        {
            if (!NativeMethods.InitializeProcThreadAttributeList(attributeList, 1, 0, ref size))
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            initialized = true;
            var handles = new[] { stdIn, stdOut, stdErr }.Distinct().ToArray();
            handleBuffer = Marshal.AllocHGlobal(handles.Length * IntPtr.Size);
            Marshal.Copy(handles, 0, handleBuffer, handles.Length);
            if (!NativeMethods.UpdateProcThreadAttribute(
                attributeList, 0, NativeMethods.PROC_THREAD_ATTRIBUTE_HANDLE_LIST,
                handleBuffer, (UIntPtr)(handles.Length * IntPtr.Size), IntPtr.Zero, IntPtr.Zero))
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            }
            return (attributeList, handleBuffer);
        }
        catch
        {
            if (handleBuffer != IntPtr.Zero) Marshal.FreeHGlobal(handleBuffer);
            if (initialized) NativeMethods.DeleteProcThreadAttributeList(attributeList);
            Marshal.FreeHGlobal(attributeList);
            throw;
        }
    }
}

[SupportedOSPlatform("windows")]
internal sealed class WindowsPanGlossChildProcess(
    int processId,
    SafeProcessHandle processHandle,
    Func<int, PanGlossMemoryKill?> readMemoryKill,
    Action terminateJob,
    AnonymousPipeServerStream? inputPipe,
    AnonymousPipeServerStream? outputPipe,
    AnonymousPipeServerStream? errorPipe,
    Encoding? outputEncoding,
    Encoding? errorEncoding)
    : IPanGlossChildProcess
{
    private readonly SafeProcessHandle _processHandle = processHandle;
    private readonly bool _interactive = inputPipe is not null;
    private readonly object _stateGate = new();
    private bool _exited;
    private bool _hasExitCode;
    private int _exitCode;
    private bool _disposed;

    public int Id => processId;
    public Stream? InteractiveInput => inputPipe;
    public Stream? InteractiveOutput => _interactive ? outputPipe : null;

    public int ExitCode
    {
        get
        {
            lock (_stateGate)
            {
                if (!_hasExitCode)
                {
                    if (_disposed) throw new ObjectDisposedException(nameof(WindowsPanGlossChildProcess));
                    if (!HasExitedLocked()) throw new InvalidOperationException("Process must exit before its exit code is read.");
                }
                return _exitCode;
            }
        }
    }

    public PanGlossMemoryKill? MemoryKill => HasExited ? readMemoryKill(ExitCode) : null;

    public bool HasExited
    {
        get
        {
            lock (_stateGate) return HasExitedLocked();
        }
    }

    public Task WaitForExitAsync(CancellationToken cancellationToken)
    {
        SafeWaitHandle waitSafeHandle;
        lock (_stateGate)
        {
            if (HasExitedLocked()) return Task.CompletedTask;
            if (cancellationToken.IsCancellationRequested) return Task.FromCanceled(cancellationToken);
            if (_processHandle.IsInvalid || _processHandle.IsClosed)
                throw new ObjectDisposedException(nameof(WindowsPanGlossChildProcess));
            var current = NativeMethods.GetCurrentProcess();
            if (!NativeMethods.DuplicateHandle(current, _processHandle, current, out waitSafeHandle,
                0, false, NativeMethods.DUPLICATE_SAME_ACCESS))
            {
                var error = Marshal.GetLastPInvokeError();
                waitSafeHandle.Dispose();
                throw new Win32Exception(error);
            }
        }

        var waitHandle = new NativeWaitHandle(waitSafeHandle);
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var state = new ExitWaitState(waitHandle, completion, CacheExitCode);
        var registered = ThreadPool.RegisterWaitForSingleObject(
            waitHandle, static (raw, _) => ((ExitWaitState)raw!).Complete(), state, Timeout.Infinite, executeOnlyOnce: true);
        var unregisterNow = false;
        bool alreadyDone;
        lock (state.Gate)
        {
            alreadyDone = state.Done;
            if (alreadyDone) unregisterNow = true;
            else state.Registered = registered;
        }
        if (unregisterNow) registered.Unregister(null);
        if (!alreadyDone && cancellationToken.CanBeCanceled)
        {
            var registration = cancellationToken.Register(
                static raw => { var (s, token) = ((ExitWaitState, CancellationToken))raw!; s.Cancel(token); },
                (state, cancellationToken));
            var disposeRegistrationNow = false;
            lock (state.Gate)
            {
                if (state.Done) disposeRegistrationNow = true;
                else
                {
                    state.Registration = registration;
                    state.HasRegistration = true;
                }
            }
            if (disposeRegistrationNow) registration.Dispose();
        }
        return completion.Task;
    }

    public Task<string> ReadStandardOutputAsync() =>
        !_interactive && outputPipe is not null
            ? ReadToEndOnOwnThread(outputPipe, outputEncoding)
            : Task.FromResult(string.Empty);

    public Task<string> ReadStandardErrorAsync() =>
        errorPipe is not null
            ? ReadToEndOnOwnThread(errorPipe, errorEncoding)
            : Task.FromResult(string.Empty);

    // The pipes are synchronous here, so ReadToEndAsync would hold a pool thread for the parser's whole run.
    private static Task<string> ReadToEndOnOwnThread(Stream stream, Encoding? encoding) =>
        RealLane.Instance.Block("pipe-read", () =>
        {
            using var reader = new StreamReader(stream, encoding ?? ConsoleOutputEncoding(),
                detectEncodingFromByteOrderMarks: true, bufferSize: 4096, leaveOpen: true);
            return reader.ReadToEnd();
        });

    private static Encoding ConsoleOutputEncoding()
    {
        var codePage = NativeMethods.GetConsoleOutputCP();
        if (codePage == 0) return Encoding.UTF8;
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding((int)codePage);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException)
        {
            return Encoding.UTF8;
        }
    }

    public void KillProcessTree()
    {
        try { terminateJob(); }
        catch (ObjectDisposedException) { }
        catch (Win32Exception) { }
        lock (_stateGate)
        {
            if (!_disposed && !_processHandle.IsInvalid && !_processHandle.IsClosed)
                NativeMethods.TerminateProcess(_processHandle, unchecked((uint)-1));
        }
    }

    public void Dispose()
    {
        lock (_stateGate)
        {
            if (_disposed) return;
            if (!_exited && !_processHandle.IsInvalid && !_processHandle.IsClosed &&
                NativeMethods.WaitForSingleObject(_processHandle, 0) == NativeMethods.WAIT_OBJECT_0)
            {
                CacheExitCodeLocked();
            }
            _disposed = true;
            _processHandle.Dispose();
        }
        inputPipe?.Dispose();
        outputPipe?.Dispose();
        errorPipe?.Dispose();
    }

    private bool HasExitedLocked()
    {
        if (_exited) return true;
        if (_disposed) throw new ObjectDisposedException(nameof(WindowsPanGlossChildProcess));
        if (_processHandle.IsInvalid || _processHandle.IsClosed) return false;
        if (NativeMethods.WaitForSingleObject(_processHandle, 0) != NativeMethods.WAIT_OBJECT_0) return false;
        CacheExitCodeLocked();
        return true;
    }

    private void CacheExitCode()
    {
        lock (_stateGate) CacheExitCodeLocked();
    }

    private void CacheExitCodeLocked()
    {
        if (_hasExitCode || _disposed || _processHandle.IsInvalid || _processHandle.IsClosed) return;
        try
        {
            if (NativeMethods.GetExitCodeProcess(_processHandle, out var exitCode))
            {
                _exitCode = unchecked((int)exitCode);
                _hasExitCode = true;
            }
        }
        catch (ObjectDisposedException) { return; }
        _exited = true;
    }

    private sealed class NativeWaitHandle : WaitHandle
    {
        internal NativeWaitHandle(SafeWaitHandle handle) => SafeWaitHandle = handle;
    }

    private sealed class ExitWaitState(NativeWaitHandle waitHandle, TaskCompletionSource completion, Action cacheExitCode)
    {
        internal readonly object Gate = new();
        internal RegisteredWaitHandle? Registered;
        internal CancellationTokenRegistration Registration;
        internal bool HasRegistration;
        internal bool Done;

        internal void Complete()
        {
            if (!TryFinish()) return;
            cacheExitCode();
            completion.TrySetResult();
        }

        internal void Cancel(CancellationToken cancellationToken)
        {
            if (!TryFinish()) return;
            completion.TrySetCanceled(cancellationToken);
        }

        private bool TryFinish()
        {
            RegisteredWaitHandle? registered;
            CancellationTokenRegistration registration;
            bool hasRegistration;
            lock (Gate)
            {
                if (Done) return false;
                Done = true;
                registered = Registered;
                Registered = null;
                registration = Registration;
                hasRegistration = HasRegistration;
                Registration = default;
                HasRegistration = false;
            }
            // Dispose outside the lock so Registration.Dispose() cannot deadlock with an active Cancel callback.
            registered?.Unregister(null);
            if (hasRegistration) registration.Dispose();
            waitHandle.Dispose();
            return true;
        }
    }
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
    internal const uint CREATE_SUSPENDED = 0x00000004;
    internal const uint CREATE_NEW_PROCESS_GROUP = 0x00000200;
    internal const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
    internal const uint EXTENDED_STARTUPINFO_PRESENT = 0x00080000;
    internal const uint CREATE_NO_WINDOW = 0x08000000;
    internal const int STARTF_USESTDHANDLES = 0x00000100;
    internal const int STD_OUTPUT_HANDLE = -11;
    internal const int STD_ERROR_HANDLE = -12;
    internal const uint GENERIC_READ = 0x80000000;
    internal const uint GENERIC_WRITE = 0x40000000;
    internal const uint FILE_SHARE_READ = 0x00000001;
    internal const uint FILE_SHARE_WRITE = 0x00000002;
    internal const uint OPEN_EXISTING = 3;
    internal const uint FILE_ATTRIBUTE_NORMAL = 0x00000080;
    internal const uint DUPLICATE_SAME_ACCESS = 0x00000002;
    internal const uint WAIT_OBJECT_0 = 0;
    internal const uint CTRL_BREAK_EVENT = 1;
    internal static readonly IntPtr PROC_THREAD_ATTRIBUTE_HANDLE_LIST = new(0x00020002);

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

    [DllImport("kernel32.dll", EntryPoint = "CreateProcessW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool CreateProcess(
        string? lpApplicationName,
        StringBuilder lpCommandLine,
        IntPtr lpProcessAttributes,
        IntPtr lpThreadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandles,
        uint dwCreationFlags,
        IntPtr lpEnvironment,
        string? lpCurrentDirectory,
        ref STARTUPINFOEX lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern uint ResumeThread(IntPtr hThread);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool TerminateProcess(SafeProcessHandle hProcess, uint uExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern uint WaitForSingleObject(SafeProcessHandle hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetExitCodeProcess(SafeProcessHandle hProcess, out uint lpExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GenerateConsoleCtrlEvent(uint dwCtrlEvent, uint dwProcessGroupId);

    [DllImport("kernel32.dll")]
    internal static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern IntPtr GetStdHandle(int nStdHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool DuplicateHandle(
        IntPtr hSourceProcessHandle,
        IntPtr hSourceHandle,
        IntPtr hTargetProcessHandle,
        out SafeWaitHandle lpTargetHandle,
        uint dwDesiredAccess,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle,
        uint dwOptions);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool DuplicateHandle(
        IntPtr hSourceProcessHandle,
        SafeHandle hSourceHandle,
        IntPtr hTargetProcessHandle,
        out SafeWaitHandle lpTargetHandle,
        uint dwDesiredAccess,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle,
        uint dwOptions);

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern SafeFileHandle CreateFile(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        ref SECURITY_ATTRIBUTES lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool InitializeProcThreadAttributeList(
        IntPtr lpAttributeList, int dwAttributeCount, uint dwFlags, ref UIntPtr lpSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool UpdateProcThreadAttribute(
        IntPtr lpAttributeList, uint dwFlags, IntPtr Attribute, IntPtr lpValue,
        UIntPtr cbSize, IntPtr lpPreviousValue, IntPtr lpReturnSize);

    [DllImport("kernel32.dll")]
    internal static extern void DeleteProcThreadAttributeList(IntPtr lpAttributeList);

    [DllImport("kernel32.dll")]
    internal static extern uint GetConsoleOutputCP();

    [StructLayout(LayoutKind.Sequential)]
    internal struct SECURITY_ATTRIBUTES
    {
        public int nLength;
        public IntPtr lpSecurityDescriptor;
        [MarshalAs(UnmanagedType.Bool)]
        public bool bInheritHandle;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct STARTUPINFO
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX;
        public int dwY;
        public int dwXSize;
        public int dwYSize;
        public int dwXCountChars;
        public int dwYCountChars;
        public int dwFillAttribute;
        public int dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct STARTUPINFOEX
    {
        public STARTUPINFO StartupInfo;
        public IntPtr lpAttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public uint dwProcessId;
        public uint dwThreadId;
    }

    [DllImport("ntdll.dll")]
    internal static extern int NtSuspendProcess(SafeHandle processHandle);

    [DllImport("ntdll.dll")]
    internal static extern int NtResumeProcess(SafeHandle processHandle);
}
