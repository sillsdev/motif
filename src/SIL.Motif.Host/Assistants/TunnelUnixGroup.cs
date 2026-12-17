using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Platform;
using static SIL.Motif.Host.PanGloss.UnixNative;
using System.Diagnostics;
using SIL.Motif.Host.Processes;
using System.Runtime.InteropServices;
using System.Text;

namespace SIL.Motif.Host.Assistants;

/// <summary>Owns the Unix session used by one tunnel supervisor and its descendants.</summary>
public static partial class TunnelUnixGroup
{
    /// <summary>Creates a new session before starting the tunnel, and adopts orphaned descendants on Linux.</summary>
    public static void StartSession()
    {
        if (HostPlatform.IsWindows) throw new PlatformNotSupportedException();
        if (SetSession() < 0) throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
        if (HostPlatform.IsLinux && Prctl(36, 1, 0, 0, 0) != 0)
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
    }

    /// <summary>Resolves a bundled client directory while it exists, for later recovery after an update.</summary>
    public static string CanonicalDirectory(string directory)
    {
        if (HostPlatform.IsWindows) throw new PlatformNotSupportedException();
        var resolved = RealPath(directory, IntPtr.Zero);
        if (resolved == IntPtr.Zero) return string.Empty;
        try { return Marshal.PtrToStringUTF8(resolved) ?? string.Empty; }
        finally { Free(resolved); }
    }

    /// <summary>Stops a verified group, or only verified bundled executables when its leader cannot be identified.</summary>
    public static bool Stop(int groupId, long leaderStart, string bundledDirectory = "")
    {
        if (HostPlatform.IsWindows) throw new PlatformNotSupportedException();
        if (groupId <= 1 || groupId == GetProcessGroupId(0)) return false;
        if (!LeaderMatches(groupId, leaderStart)) return StopBundledMembers(groupId, bundledDirectory);
        if (!HasMembers(groupId)) return true;
        if (!LeaderMatches(groupId, leaderStart)) return StopBundledMembers(groupId, bundledDirectory);
        if (Kill(-groupId, 15) != 0 && Marshal.GetLastPInvokeError() != 3) return false;
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < TimeSpan.FromMilliseconds(500))
        {
            if (!LeaderMatches(groupId, leaderStart)) return StopBundledMembers(groupId, bundledDirectory);
            if (!HasMembers(groupId)) return true;
            Thread.Sleep(25);
        }
        if (!LeaderMatches(groupId, leaderStart)) return StopBundledMembers(groupId, bundledDirectory);
        if (Kill(-groupId, 9) != 0 && Marshal.GetLastPInvokeError() != 3) return false;
        deadline.Restart();
        while (deadline.Elapsed < TimeSpan.FromSeconds(5))
        {
            if (!LeaderMatches(groupId, leaderStart)) return StopBundledMembers(groupId, bundledDirectory);
            if (!HasMembers(groupId)) return true;
            Thread.Sleep(25);
        }
        return LeaderMatches(groupId, leaderStart)
            ? !HasMembers(groupId) : StopBundledMembers(groupId, bundledDirectory);
    }

    /// <summary>Reports whether the identity evidence still identifies a live group or bundled member.</summary>
    public static bool CanForget(int groupId, long leaderStart, string bundledDirectory)
        => LeaderMatches(groupId, leaderStart) ? !HasMembers(groupId) : !BundledMembers(groupId, bundledDirectory).Any();

    private static bool LeaderMatches(int groupId, long leaderStart)
    {
        try
        {
            using var leader = Process.GetProcessById(groupId);
            return !leader.HasExited && TunnelProcessIdentity.Start(leader) == leaderStart && GetProcessGroupId(groupId) == groupId;
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }

    private static bool StopBundledMembers(int groupId, string directory)
    {
        SignalBundledMembers(groupId, directory, 15);
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < TimeSpan.FromMilliseconds(500))
        {
            if (!BundledMembers(groupId, directory).Any()) return true;
            Thread.Sleep(25);
        }
        SignalBundledMembers(groupId, directory, 9);
        deadline.Restart();
        while (deadline.Elapsed < TimeSpan.FromSeconds(5))
        {
            if (!BundledMembers(groupId, directory).Any()) return true;
            Thread.Sleep(25);
        }
        return !BundledMembers(groupId, directory).Any();
    }

    private static void SignalBundledMembers(int groupId, string directory, int signal)
    {
        foreach (var member in BundledMembers(groupId, directory))
        {
            try
            {
                using var process = Process.GetProcessById(member.Pid);
                if (TunnelProcessIdentity.Start(process) == member.Start && IsBundledMember(member.Pid, groupId, directory))
                    Kill(member.Pid, signal);
            }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (System.ComponentModel.Win32Exception) { }
        }
    }

    private static IEnumerable<(int Pid, long Start)> BundledMembers(int groupId, string directory)
    {
        if (string.IsNullOrEmpty(directory) || !Path.IsPathFullyQualified(directory)) yield break;
        foreach (var pid in GroupMembers(groupId))
        {
            if (pid == Environment.ProcessId || !IsBundledMember(pid, groupId, directory)) continue;
            long start;
            try
            {
                using var process = Process.GetProcessById(pid);
                if (process.HasExited) continue;
                start = TunnelProcessIdentity.Start(process);
            }
            catch (ArgumentException) { continue; }
            catch (InvalidOperationException) { continue; }
            catch (IOException) { continue; }
            catch (UnauthorizedAccessException) { continue; }
            catch (System.ComponentModel.Win32Exception) { continue; }
            yield return (pid, start);
        }
    }

    private static bool IsBundledMember(int pid, int groupId, string directory)
    {
        try
        {
            if (GetProcessGroupId(pid) != groupId) return false;
            var path = HostPlatform.IsLinux
                ? File.ResolveLinkTarget($"/proc/{pid}/exe", true)?.FullName
                : MacProcessPath(pid);
            var prefix = directory.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return path is not null && path.StartsWith(prefix, StringComparison.Ordinal);
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static int[] GroupMembers(int groupId)
    {
        if (HostPlatform.IsLinux) return LinuxProcessGroupMemory.ScanProcessGroup(groupId, includeZombies: false);
        if (HostPlatform.IsMacOS) return MacProcessGroupMemory.Instance.ListProcessIds(groupId);
        throw new PlatformNotSupportedException();
    }

    private static unsafe string? MacProcessPath(int pid)
    {
        var path = new byte[4096];
        int length;
        fixed (byte* buffer = path) length = ProcPidPath(pid, buffer, (uint)path.Length);
        if (length <= 0) return null;
        if (path[length - 1] == 0) length--;
        return Encoding.UTF8.GetString(path, 0, length);
    }

    /// <summary>Reports whether a group still has a running non-zombie member.</summary>
    public static bool HasMembers(int groupId)
    {
        if (HostPlatform.IsWindows) throw new PlatformNotSupportedException();
        if (HostPlatform.IsLinux) return LinuxProcessGroupMemory.HasLiveMember(groupId);
        var psId = 0;
        var outcome = ToolRun.Run(new ProcessSpec("/bin/ps", ["-A", "-o", "pid=,pgid=,stat="])
        {
            Environment = ProcessEnvironment.Inherit, EnvironmentRemove = ["ICU_DATA"], Deadline = TimeSpan.FromSeconds(10),
            Started = id => psId = id,
        });
        if (outcome is not ProcessOutcome.Exited { ExitCode: 0 } exited)
            throw new IOException("Could not inspect tunnel process groups: " +
                (outcome is ProcessOutcome.Exited failed ? failed.StandardError : outcome.GetType().Name));
        foreach (var line in exited.StandardOutput.Split('\n'))
        {
            var fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length >= 3 && int.TryParse(fields[0], out var pid) && pid != psId &&
                int.TryParse(fields[1], out var group) && group == groupId && !fields[2].StartsWith('Z')) return true;
        }
        return false;
    }
}
