using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using SIL.Motif.Host.PanGloss;

namespace SIL.Motif.Host.Platform;

/// <summary>The one place Motif asks which OS it runs on, so no call site tests the platform on its own.</summary>
public static class HostPlatform
{
    /// <summary>Whether this process runs on Windows.</summary>
    [SupportedOSPlatformGuard("windows")]
    public static bool IsWindows => OperatingSystem.IsWindows();

    /// <summary>Whether this process runs on Linux.</summary>
    [SupportedOSPlatformGuard("linux")]
    public static bool IsLinux => OperatingSystem.IsLinux();

    /// <summary>Whether this process runs on macOS.</summary>
    [SupportedOSPlatformGuard("macos")]
    public static bool IsMacOS => OperatingSystem.IsMacOS();

    /// <summary>Whether this process runs on Linux or macOS, the two systems that share the POSIX file and process model.</summary>
    [SupportedOSPlatformGuard("linux")]
    [SupportedOSPlatformGuard("macos")]
    public static bool IsUnix => OperatingSystem.IsLinux() || OperatingSystem.IsMacOS();

    /// <summary>Whether this process ignores SIGHUP, as one started by <c>nohup</c> does; false on Windows.</summary>
    public static bool IsHangUpIgnored()
    {
        if (!IsUnix) return false;
        // Larger than struct sigaction on either system; its first member is the handler, where 1 means ignored.
        var current = Marshal.AllocHGlobal(512);
        try
        {
            return UnixNative.QuerySignalAction(1, IntPtr.Zero, current) == 0 && Marshal.ReadIntPtr(current) == 1;
        }
        finally { Marshal.FreeHGlobal(current); }
    }
}
