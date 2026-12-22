using SIL.Motif.Host.Platform;

namespace SIL.Motif.Host;

/// <summary>Makes Motif's private copies of files, without writing the bytes again where the file system can share them.</summary>
/// <remarks>
/// On Linux a copy shares the original's data blocks when both are on one file system that supports it; everywhere
/// else the bytes are streamed. Either way the copy changes independently of its original and is not flushed to disk.
/// A copy taken while another process writes the file can be incomplete, so a caller that needs a whole document
/// checks the copy.
/// </remarks>
public static partial class ScratchCopies
{
    private const int BufferSize = 32 * 1024;

    /// <summary>
    /// Copies a file that another process may have open, creating or replacing <paramref name="destination"/>. The
    /// source is opened so that others can still write, rename and delete it.
    /// </summary>
    public static void CopyFile(string source, string destination)
    {
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var output = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None);
        if (TryShare(input, output)) return;
        input.CopyTo(output);
    }

    /// <summary>
    /// Copies the file behind a handle the caller has opened and not yet read, so that the copy and anything else read
    /// from that handle describe the same file even if its name has since moved to another one.
    /// </summary>
    public static async Task CopyFileAsync(FileStream source, string destination, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        cancellationToken.ThrowIfCancellationRequested();
        using var output = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None, BufferSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (TryShare(source, output)) return;
        await source.CopyToAsync(output, BufferSize, cancellationToken).ConfigureAwait(false);
        await output.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static bool TryShare(FileStream source, FileStream destination)
    {
        if (!HostPlatform.IsLinux) return false;
        if (NativeFiles.TryShareBlocks(source.SafeFileHandle, destination.SafeFileHandle)) return true;
        // A refused clone can leave part of the file behind.
        destination.SetLength(0);
        return false;
    }
}
