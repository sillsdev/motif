using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;

namespace SIL.Motif.Host.Platform;

/// <summary>File operations .NET does not offer, called through the system library on Linux and macOS.</summary>
public static class NativeFiles
{
    /// <summary>Flushes a directory's entries to disk so a rename survives a power cut; Windows has no directory handle to flush.</summary>
    public static void SyncDirectory(string directory)
    {
        if (!HostPlatform.IsUnix) return;
        try
        {
            var descriptor = Open(directory, 0);
            if (descriptor < 0) return;
            try { _ = Sync(descriptor); }
            finally { _ = Close(descriptor); }
        }
        catch (DllNotFoundException) { } // best effort: no libc to call, so no directory flush
    }

    /// <summary>
    /// Tries to give an empty destination, open for writing, the source's data blocks as they stand at one moment
    /// (Linux <c>FICLONE</c>). A refusal can leave part of the file in the destination.
    /// </summary>
    internal static bool TryShareBlocks(SafeFileHandle source, SafeFileHandle destination)
    {
        if (!HostPlatform.IsLinux) return false;
        try { return Ioctl(destination, FiClone, source) == 0; }
        catch (DllNotFoundException) { return false; } // no libc to call, so the caller streams the bytes
        catch (EntryPointNotFoundException) { return false; } // likewise
    }

    private const nuint FiClone = 0x40049409;

#pragma warning disable SYSLIB1054 // LibraryImport needs project-wide unsafe code; these calls take only ints, handles and a path.
    [DllImport("libc", EntryPoint = "open", CharSet = CharSet.Ansi)]
    private static extern int Open(string path, int flags);

    [DllImport("libc", EntryPoint = "fsync")]
    private static extern int Sync(int descriptor);

    [DllImport("libc", EntryPoint = "close")]
    private static extern int Close(int descriptor);

    // ioctl is variadic: this fixed signature is safe only under the Linux guard, never on Apple arm64.
    [DllImport("libc", EntryPoint = "ioctl")]
    private static extern int Ioctl(SafeFileHandle descriptor, nuint request, SafeFileHandle argument);
#pragma warning restore SYSLIB1054
}
