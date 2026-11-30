using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SIL.Motif.Host.PanGloss;

/// <summary>
/// A child process that dies when the process that started it dies, however that process stops: Ctrl-C, SIGTERM, SIGKILL or a crash.
/// On Windows the child belongs to a Job Object that kills its members when the last handle closes, which the operating system does
/// when this process goes. On Linux and macOS the child runs under a short <c>sh</c> wrapper that kills the child
/// within a second of the parent's death (a kernel parent-death signal would fire when the starting thread ends, not the process).
/// </summary>
public sealed class ParentBoundProcess : IDisposable
{
    private readonly SafeJobObjectHandle? _job;

    private ParentBoundProcess(Process process, SafeJobObjectHandle? job)
    {
        Process = process;
        _job = job;
    }

    /// <summary>The started process; on Unix it is the wrapper that waits for the real child and returns its exit status.</summary>
    public Process Process { get; }

    /// <summary>Starts <paramref name="startInfo"/> bound to this process's lifetime.</summary>
    public static ParentBoundProcess Start(ProcessStartInfo startInfo) => Start(startInfo, Environment.ProcessId);

    /// <summary>Starts <paramref name="startInfo"/> bound to the lifetime of process <paramref name="parentId"/> (Unix only; Windows binds to this process).</summary>
    internal static ParentBoundProcess Start(ProcessStartInfo startInfo, int parentId)
    {
        ArgumentNullException.ThrowIfNull(startInfo);
        if (OperatingSystem.IsWindows()) return StartInJob(startInfo);
        var wrapped = new ProcessStartInfo("/bin/sh")
        {
            RedirectStandardOutput = startInfo.RedirectStandardOutput,
            RedirectStandardError = startInfo.RedirectStandardError,
            RedirectStandardInput = startInfo.RedirectStandardInput,
            UseShellExecute = false,
            WorkingDirectory = startInfo.WorkingDirectory,
        };
        foreach (var variable in startInfo.Environment) wrapped.Environment[variable.Key] = variable.Value;
        wrapped.ArgumentList.Add("-c");
        wrapped.ArgumentList.Add(WatchScript(parentId));
        wrapped.ArgumentList.Add(startInfo.FileName);
        foreach (var argument in startInfo.ArgumentList) wrapped.ArgumentList.Add(argument);
        var process = Process.Start(wrapped) ?? throw new InvalidOperationException("The child process did not start.");
        return new ParentBoundProcess(process, null);
    }

    // The child runs in the wrapper's background; a watcher kills child and wrapper once the parent is gone.
    internal static string WatchScript(int parentId) =>
        $"\"$0\" \"$@\" & child=$!; " +
        $"( while kill -0 $child 2>/dev/null; do if ! kill -0 {parentId} 2>/dev/null; then kill -9 $child $$ 2>/dev/null; fi; sleep 1; done ) >/dev/null 2>&1 & " +
        "wait $child";

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static ParentBoundProcess StartInJob(ProcessStartInfo startInfo)
    {
        var job = NativeMethods.CreateJobObject(IntPtr.Zero, null);
        if (job.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        var size = Marshal.SizeOf<NativeMethods.JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(new NativeMethods.JOBOBJECT_EXTENDED_LIMIT_INFORMATION
            {
                BasicLimitInformation = new NativeMethods.JOBOBJECT_BASIC_LIMIT_INFORMATION
                {
                    LimitFlags = NativeMethods.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE,
                },
            }, buffer, false);
            if (!NativeMethods.SetInformationJobObject(job, NativeMethods.JobObjectInfoClass.JobObjectExtendedLimitInformation, buffer, (uint)size))
                throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        catch
        {
            job.Dispose();
            throw;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
        var process = Process.Start(startInfo);
        if (process is null)
        {
            job.Dispose();
            throw new InvalidOperationException("The child process did not start.");
        }
        // Suspended while it joins, so a grandchild it starts cannot escape the job.
        var suspended = NativeMethods.NtSuspendProcess(process.SafeHandle) == 0;
        try
        {
            if (!NativeMethods.AssignProcessToJobObject(job, process.SafeHandle) && !process.HasExited)
                throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        catch
        {
            try { process.Kill(true); } catch (InvalidOperationException) { }
            process.Dispose();
            job.Dispose();
            throw;
        }
        finally
        {
            if (suspended) NativeMethods.NtResumeProcess(process.SafeHandle);
        }
        return new ParentBoundProcess(process, job);
    }

    /// <summary>Disposes the process and, on Windows, closes the job, which ends anything still in it.</summary>
    public void Dispose()
    {
        Process.Dispose();
        _job?.Dispose();
    }
}
