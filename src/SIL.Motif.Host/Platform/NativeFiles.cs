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

#pragma warning disable SYSLIB1054 // LibraryImport needs project-wide unsafe code; these calls take only ints and a path.
    [DllImport("libc", EntryPoint = "open", CharSet = CharSet.Ansi)]
    private static extern int Open(string path, int flags);

    [DllImport("libc", EntryPoint = "fsync")]
    private static extern int Sync(int descriptor);

    [DllImport("libc", EntryPoint = "close")]
    private static extern int Close(int descriptor);
#pragma warning restore SYSLIB1054
}
