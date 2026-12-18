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
    internal static string? Start(ProcessSpec spec, string? logPath = null)
    {
        try
        {
            var isWindows = HostPlatform.IsWindows;
            if (isWindows) MakeOwnStandardHandlesNonInheritable();
            else MarkOpenDescriptorsCloseOnExec();
            if (!isWindows)
            {
                StartInOwnSession(spec.Describe(redirectInput: false), logPath);
                return null;
            }
            var redirect = logPath is not null;
            var start = spec.Describe(redirectInput: redirect);
            start.RedirectStandardOutput = redirect;
            start.RedirectStandardError = redirect;
            if (!redirect)
            {
                // Unredirected Windows streams cannot carry a non-null encoding; Process.Start throws otherwise.
                start.StandardOutputEncoding = null;
                start.StandardErrorEncoding = null;
            }
            var process = Process.Start(start);
            if (process is null) return "the operating system returned no process";
            if (!redirect) process.Dispose();
            else _ = DrainAndDisposeAsync(process, logPath);
            return null;
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or Win32Exception)
        {
            return exception.Message;
        }
    }

    // A session leader from its first instruction cannot be caught by its caller's group kill.
    [UnsupportedOSPlatform("windows")]
    private static void StartInOwnSession(ProcessStartInfo start, string? logPath)
    {
        if (start.WorkingDirectory.Length > 0) throw new InvalidOperationException("A detached child on Unix cannot change its working directory.");
        var program = ResolveProgram(start);
        var environment = start.Environment.Where(pair => pair.Value is not null).ToDictionary(pair => pair.Key, pair => pair.Value!);
        SessionLeaderSpawn.ReapInBackground(SessionLeaderSpawn.Start(program, start.ArgumentList.ToList(), environment, logPath));
    }

    [UnsupportedOSPlatform("windows")]
    private static string ResolveProgram(ProcessStartInfo start)
    {
        var program = start.FileName;
        if (!Path.IsPathRooted(program))
        {
            if (program.Contains('/') || FindOnPath(program, start.Environment.TryGetValue("PATH", out var path) ? path : null) is not { } found)
                throw new Win32Exception(2, $"The program '{program}' is not an absolute path and was not found on PATH.");
            program = found;
        }
        if (!File.Exists(program)) throw new Win32Exception(2, $"The file '{program}' does not exist.");
        if (!IsExecutable(program)) throw new Win32Exception(13, $"The file '{program}' is not executable.");
        return program;
    }

    [UnsupportedOSPlatform("windows")]
    private static bool IsExecutable(string path) =>
        (File.GetUnixFileMode(path) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;

    [UnsupportedOSPlatform("windows")]
    private static string? FindOnPath(string name, string? searchPath)
    {
        foreach (var directory in (searchPath ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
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
