using System.Runtime.InteropServices;

namespace SIL.Motif.Tests.TestFixtures;

/// <summary>The few system calls a test makes itself, declared here so no test file imports from a system library.</summary>
public static class NativeCalls
{
    /// <summary>Hard-links <paramref name="linkPath"/> to <paramref name="existingPath"/> on Linux; returns 0, or the errno.</summary>
    public static int LinkUnix(string existingPath, string linkPath) =>
        link(existingPath, linkPath) == 0 ? 0 : Marshal.GetLastPInvokeError();

    /// <summary>Opens a file read-write and returns its descriptor, or a negative number.</summary>
    public static int OpenDescriptor(string path) => open(path, 2);

    /// <summary>Applies <c>flock</c> to a descriptor; returns the call's result.</summary>
    public static int Flock(int descriptor, int operation) => flock(descriptor, operation);

    /// <summary>Closes a descriptor.</summary>
    public static void CloseDescriptor(int descriptor) => _ = close(descriptor);

    /// <summary>The Windows error mode of this process.</summary>
    public static uint GetWindowsErrorMode() => GetErrorMode();

    [DllImport("libc", SetLastError = true)]
    private static extern int link(string existing, string link);

    [DllImport("libc", SetLastError = true)]
    private static extern int open(string path, int flags);

    [DllImport("libc", SetLastError = true)]
    private static extern int flock(int fd, int operation);

    [DllImport("libc", SetLastError = true)]
    private static extern int close(int fd);

    [DllImport("kernel32.dll")]
    private static extern uint GetErrorMode();
}
