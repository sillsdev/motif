using SIL.Motif.Contract.Settings;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Platform;

namespace SIL.Motif.Host;

/// <summary>Private folders in memory for files that live only while Motif and the parser exchange them.</summary>
/// <remarks>
/// Linux only, and only while memory is plentiful and the user has not chosen a temp folder; every caller keeps a disk
/// path for when nothing is lent. A dead process's folder is deleted by the next lend, or by a reboot.
/// </remarks>
internal static class RamScratch
{
    /// <summary>The most one lent folder may come to hold.</summary>
    private const long DefaultCapBytes = 384L * 1024 * 1024;
    private const long SpareMemoryBytes = 2L * 1024 * 1024 * 1024;
    // The most a whole batch has been measured to write, all its files together, is 1,053 B/word.
    private const int BatchBytesPerWord = 4096;
    // A snapshot has been measured at up to 5.2 times its project's bytes.
    private const int SnapshotBytesPerProjectByte = 6;

    private static readonly AsyncLocal<(string Root, long Cap)?> Override = new();

    /// <summary>The most bytes a folder lent now may hold.</summary>
    internal static long CapBytes => Override.Value?.Cap ?? DefaultCapBytes;

    /// <summary>Makes this async flow lend under <paramref name="root"/> whatever the machine, until disposed.</summary>
    internal static IDisposable Use(string root, long capBytes = DefaultCapBytes)
    {
        var previous = Override.Value;
        Override.Value = (root, capBytes);
        return new Restore(previous);
    }

    /// <summary>A new folder in memory for a batch of <paramref name="words"/> words, or null when its files belong on disk.</summary>
    internal static ScratchFolder? TryLendForBatch(int words) =>
        words <= CapBytes / BatchBytesPerWord ? TryLend("discarded-batch") : null;

    /// <summary>A new folder in memory, or null when the files belong on disk.</summary>
    internal static ScratchFolder? TryLend(string purpose)
    {
        try
        {
            if (Override.Value is { } chosen) return ScratchCopies.LendWithin(chosen.Root, purpose);
            if (!HostPlatform.IsLinux || MotifSettings.NonBlank(MotifSettings.TempRoot) is not null ||
                !Directory.Exists("/dev/shm") || FreeBytes() < 2 * DefaultCapBytes ||
                AvailableMemoryBytes() < SpareMemoryBytes)
                return null;
            return ScratchCopies.LendWithin("/dev/shm/SIL.Motif.Ram-" + UnixNative.GetEffectiveUserId(), purpose);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Where a parser snapshot of <paramref name="projectPath"/> goes: memory when it fits, else <paramref name="diskPath"/>.</summary>
    internal static Snapshot ForSnapshot(string projectPath, string diskPath)
    {
        var project = new FileInfo(projectPath);
        var fits = project.Exists && project.Length <= CapBytes / SnapshotBytesPerProjectByte;
        var folder = fits ? TryLend("grammar-snapshot") : null;
        return new Snapshot(folder is null ? diskPath : Path.Combine(folder.Path, "grammar-snapshot.json"), folder);
    }

    /// <summary>A snapshot's path; disposing releases its folder in memory, and leaves a disk path to its owner.</summary>
    internal sealed record Snapshot(string FilePath, ScratchFolder? Folder) : IDisposable
    {
        public void Dispose() => Folder?.Dispose();
    }

    private static long FreeBytes()
    {
        try { return new DriveInfo("/dev/shm").AvailableFreeSpace; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return 0;
        }
    }

    private static long AvailableMemoryBytes()
    {
        const string Label = "MemAvailable:";
        foreach (var line in File.ReadLines("/proc/meminfo"))
            if (line.StartsWith(Label, StringComparison.Ordinal) &&
                long.TryParse(line.AsSpan(Label.Length).Trim().TrimEnd("kB").Trim(), out var kilobytes))
                return kilobytes * 1024;
        return 0;
    }

    private sealed class Restore((string Root, long Cap)? previous) : IDisposable
    {
        public void Dispose() => Override.Value = previous;
    }
}
