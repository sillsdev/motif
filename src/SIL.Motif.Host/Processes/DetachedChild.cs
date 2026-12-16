using SIL.Motif.Host.Platform;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace SIL.Motif.Host.Processes;

/// <summary>Starts a child that outlives this process, such as the job runner, without letting it keep this process's handles or locks.</summary>
internal static class DetachedChild
{
    /// <summary>Null when the child started; otherwise why it did not. A <paramref name="logPath"/> receives what the child writes to its output and error.</summary>
    internal static string? Start(ProcessSpec spec, string? logPath = null, string? searchPath = null)
    {
        try
        {
            var isWindows = HostPlatform.IsWindows;
            if (isWindows) MakeOwnStandardHandlesNonInheritable();
            else MarkOpenDescriptorsCloseOnExec();
            var redirect = !isWindows || logPath is not null;
            var start = spec.Describe(redirectInput: redirect);
            start.RedirectStandardOutput = redirect;
            start.RedirectStandardError = redirect;
            if (!HostPlatform.IsWindows) InOwnProcessGroup(start, searchPath, logPath);
            var process = Process.Start(start);
            if (process is null) return "the operating system returned no process";
            if (!redirect) process.Dispose();
            else _ = DrainAndDisposeAsync(process, isWindows ? logPath : null);
            return null;
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or Win32Exception)
        {
            return exception.Message;
        }
    }

    // A session of its own keeps the runner out of its caller's group kill.
    [UnsupportedOSPlatform("windows")]
    private static void InOwnProcessGroup(ProcessStartInfo start, string? searchPath, string? logPath)
    {
        // The wrapper would hide a spawn failure behind a successful start, so refuse here what the OS would refuse.
        if (!Path.IsPathRooted(start.FileName)) throw new Win32Exception(2, $"The program '{start.FileName}' is not an absolute path.");
        if (!File.Exists(start.FileName)) throw new Win32Exception(2, $"The file '{start.FileName}' does not exist.");
        if (!IsExecutable(start.FileName)) throw new Win32Exception(13, $"The file '{start.FileName}' is not executable.");
        var arguments = start.ArgumentList.ToList();
        var program = start.FileName;
        if (logPath is not null)
        {
            // The shell sends the child's output to the log first, so a death before its own logging is kept.
            arguments.InsertRange(0, ["-c", "log=$1; shift; exec \"$@\" >>\"$log\" 2>&1", "sh", logPath, program]);
            program = "/bin/sh";
        }
        string[] wrapper;
        if (FindOnPath("setsid", searchPath) is { } setsid) wrapper = [setsid, program];
        else if (FindOnPath("perl", searchPath) is { } perl)
            wrapper = [perl, "-e", "use POSIX qw(setsid); setsid(); exec @ARGV or exit 127", program];
        else
            throw new Win32Exception(2, "Neither setsid nor perl was found on PATH, and the runner cannot be kept out of its caller's process group without one; install util-linux (setsid) or perl.");
        start.ArgumentList.Clear();
        foreach (var argument in wrapper.Skip(1).Concat(arguments)) start.ArgumentList.Add(argument);
        start.FileName = wrapper[0];
    }

    [UnsupportedOSPlatform("windows")]
    private static bool IsExecutable(string path) =>
        (File.GetUnixFileMode(path) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;

    [UnsupportedOSPlatform("windows")]
    private static string? FindOnPath(string name, string? searchPath)
    {
        foreach (var directory in (searchPath ?? Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(directory, name);
            if (File.Exists(candidate) && IsExecutable(candidate)) return candidate;
        }
        return null;
    }

    private static async Task DrainAndDisposeAsync(Process process, string? logPath)
    {
        try
        {
            process.StandardInput.Close();
            var text = await Task.WhenAll(process.StandardOutput.ReadToEndAsync(), process.StandardError.ReadToEndAsync())
                .ConfigureAwait(false);
            var output = string.Concat(text);
            if (logPath is not null && output.Length > 0) await File.AppendAllTextAsync(logPath, output).ConfigureAwait(false);
        }
        catch (IOException) { }
        catch (InvalidOperationException) { }
        finally { process.Dispose(); }
    }

    private const int StdInputHandle = -10;
    private const int StdOutputHandle = -11;
    private const int StdErrorHandle = -12;
    private const uint HandleFlagInherit = 1;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetStdHandle(int nStdHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetHandleInformation(IntPtr hObject, uint dwMask, uint dwFlags);

    private static void MakeOwnStandardHandlesNonInheritable()
    {
        foreach (var which in new[] { StdInputHandle, StdOutputHandle, StdErrorHandle })
        {
            var handle = GetStdHandle(which);
            if (handle != IntPtr.Zero && handle != new IntPtr(-1))
                SetHandleInformation(handle, HandleFlagInherit, 0);
        }
    }

    private const int GetFlags = 1;
    private const int SetFlags = 2;
    private const int CloseOnExec = 1;
    private const int FirstInheritable = 3;

    // Linux only: Apple arm64 passes fcntl's variadic arguments differently from this fixed signature.
    private static void MarkOpenDescriptorsCloseOnExec()
    {
        if (!HostPlatform.IsLinux) return;
        foreach (var descriptor in OpenDescriptors())
        {
            var flags = fcntl(descriptor, GetFlags, 0);
            if (flags >= 0 && (flags & CloseOnExec) == 0) _ = fcntl(descriptor, SetFlags, flags | CloseOnExec);
        }
    }

    private static List<int> OpenDescriptors()
    {
        var descriptors = new List<int>();
        try
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries("/proc/self/fd"))
                if (int.TryParse(Path.GetFileName(entry), NumberStyles.None, CultureInfo.InvariantCulture, out var number) &&
                    number >= FirstInheritable)
                    descriptors.Add(number);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        return descriptors;
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int fcntl(int fd, int command, int argument);
}
