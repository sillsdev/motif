using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Platform;

namespace SIL.Motif.Host;

/// <summary>
/// Reads a file that may have a second hard link. LibLCM opens the project file it loads for itself alone, and that
/// hold is on the file, not on one of its names, so a reader of any other name is refused until the load ends.
/// </summary>
public static class LinkedFiles
{
    private static readonly TimeSpan RetryInterval = TimeSpan.FromMilliseconds(25);

    /// <summary>The longest a reader waits for a load of another name of the same file.</summary>
    internal static readonly TimeSpan WaitBudget = TimeSpan.FromSeconds(60);

    /// <summary>Test seam: runs before each wait for a held file.</summary>
    internal static readonly AsyncLocal<Action?> Waiting = new();

    /// <summary>Waits <paramref name="milliseconds"/> before another attempt at a held file.</summary>
    internal static void Pause(int milliseconds)
    {
        Waiting.Value?.Invoke();
        Thread.Sleep(milliseconds);
    }

    /// <summary>Whether the file has more than one name.</summary>
    internal static bool IsLinked(string path)
    {
        try { return FileIdentity.Read(path) is { LinkCount: > 1 }; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            PlatformNotSupportedException) { return false; }
    }

    /// <summary>
    /// Runs <paramref name="open"/>, which opens <paramref name="path"/>, again while the file is linked and held.
    /// </summary>
    public static T Read<T>(string path, Func<T> open)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        for (var attempt = 1; ; attempt++)
        {
            try { return open(); }
            // One retry comes first: the holder's link can be gone before it is counted.
            catch (IOException exception) when (ProjectFileHeldException.IsSharingViolation(exception) &&
                (attempt == 1 || IsLinked(path)) &&
                System.Diagnostics.Stopwatch.GetElapsedTime(started) < WaitBudget)
            {
                Pause((int)RetryInterval.TotalMilliseconds);
            }
        }
    }

    /// <summary>Copies <paramref name="source"/>, waiting out a load of another of its names.</summary>
    internal static void Copy(string source, string destination, bool overwrite = false) =>
        CostTally.Time("file-copy", () => Read(source, () =>
        {
            File.Copy(source, destination, overwrite);
            return true;
        }));

    /// <summary>Opens <paramref name="path"/> to read, waiting out a load of another of its names.</summary>
    public static FileStream OpenRead(string path, FileShare share = FileShare.Read, int bufferSize = 4096,
        FileOptions options = FileOptions.None) =>
        Read(path, () => new FileStream(path, FileMode.Open, FileAccess.Read, share, bufferSize, options));
}
