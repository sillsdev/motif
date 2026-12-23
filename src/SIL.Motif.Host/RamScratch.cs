using SIL.Motif.Contract.Settings;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Platform;

namespace SIL.Motif.Host;

/// <summary>Private folders in memory for files that live only while Motif and the parser exchange them.</summary>
/// <remarks>
/// Linux only, and only while memory is plentiful and the user has not chosen a temp folder; every caller keeps a disk
/// path for when nothing is lent. A dead process's folder is deleted by the next request for one, by a user-data sweep,
/// or by a reboot.
/// </remarks>
internal static class RamScratch
{
    /// <summary>The most a batch's or a snapshot's folder may hold.</summary>
    private const long DefaultCapBytes = 384L * 1024 * 1024;
    private const long SpareMemoryBytes = 2L * 1024 * 1024 * 1024;
    // The most a whole batch has been measured to write, all its files together, is 1,053 B/word.
    private const int BatchBytesPerWord = 4096;
    // A snapshot has been measured at up to 5.2 times its project's bytes.
    private const int SnapshotBytesPerProjectByte = 6;

    // Light facts have been measured at up to 7 times a tiny project's bytes, and under 3 times a mid-size one's.
    private const int FactsBytesPerProjectByte = 7;

    private static readonly AsyncLocal<(string Root, long Cap, bool Shares)?> Override = new();

    /// <summary>Where folders in memory are lent, or null on a platform that has none.</summary>
    internal static string? Root => Override.Value?.Root ??
        (HostPlatform.IsLinux ? "/dev/shm/SIL.Motif.Ram-" + UnixNative.GetEffectiveUserId() : null);

    /// <summary>The most bytes a batch's or a snapshot's folder lent now may hold.</summary>
    internal static long CapBytes => Override.Value?.Cap ?? DefaultCapBytes;

    /// <summary>Makes this async flow lend under <paramref name="root"/> whatever the machine, until disposed.</summary>
    internal static IDisposable Use(string root, long capBytes = DefaultCapBytes, bool diskShares = false)
    {
        var previous = Override.Value;
        Override.Value = (root, capBytes, diskShares);
        return new Restore(previous);
    }

    /// <summary>A new folder in memory for a batch of <paramref name="words"/> words, or null when its files belong on disk.</summary>
    internal static ScratchFolder? TryLendForBatch(int words) =>
        words <= CapBytes / BatchBytesPerWord ? TryLend("discarded-batch") : null;

    /// <summary>
    /// A new folder for a copy of <paramref name="projectPath"/>: on disk when the copy can share the project's blocks there,
    /// which costs neither, else in memory when it has room, else on disk.
    /// </summary>
    internal static ScratchFolder LendForCopy(string purpose, string projectPath)
    {
        var disk = ScratchCopies.Lend(purpose, projectPath);
        if ((Override.Value?.Shares ?? ScratchCopies.CanShare(projectPath, disk.Path)) ||
            TryLendForProject("project-copy", projectPath, 1) is not { } memory)
            return disk;
        disk.Dispose();
        return memory;
    }

    /// <summary>
    /// A new folder in memory for a snapshot of <paramref name="projectPath"/> that its one reader deletes at once, or null
    /// when it belongs on disk. It is lent whenever the snapshot has room, however large the project.
    /// </summary>
    internal static ScratchFolder? TryLendForExport(string projectPath) => TryLendForProject("grammar-export", projectPath,
        // A backup is compressed, to about a tenth of its project file.
        Path.GetExtension(projectPath).Equals(".fwbackup", StringComparison.OrdinalIgnoreCase)
            ? 10 * SnapshotBytesPerProjectByte : SnapshotBytesPerProjectByte);

    /// <summary>
    /// A new folder in memory for the grammar facts of <paramref name="projectPath"/>, or null when they belong on disk.
    /// </summary>
    internal static ScratchFolder? TryLendForFacts(string projectPath) =>
        TryLendForProject("grammar-facts", projectPath, FactsBytesPerProjectByte);

    private static ScratchFolder? TryLendForProject(string purpose, string projectPath, int bytesPerProjectByte)
    {
        var project = new FileInfo(projectPath);
        return project.Exists ? TryLend(purpose, project.Length * bytesPerProjectByte) : null;
    }

    /// <summary>A new folder in memory with room for <paramref name="bytes"/>, or null when the files belong on disk.</summary>
    internal static ScratchFolder? TryLend(string purpose, long bytes = 0)
    {
        try
        {
            if (Root is not { } root) return null;
            // Before the room check: what dead processes left here takes the very room it measures.
            ScratchCopies.SweepDead(root);
            var fits = Override.Value is { } chosen
                ? bytes <= chosen.Cap
                : MotifSettings.NonBlank(MotifSettings.TempRoot) is null && Directory.Exists("/dev/shm") &&
                    HasRoom(bytes, FreeBytes(), AvailableMemoryBytes());
            return fits ? ScratchCopies.LendWithin(root, purpose) : null;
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

    // The file system keeps two batches' room beside the files, and the machine its spare memory.
    internal static bool HasRoom(long bytes, long free, long available) =>
        free >= bytes + 2 * DefaultCapBytes && available >= bytes + SpareMemoryBytes;

    // Files in memory are charged to this process's cgroup and cannot be reclaimed, so its limit counts too.
    private static long AvailableMemoryBytes()
    {
        const string Unified = "0::/";
        var group = File.ReadLines("/proc/self/cgroup").FirstOrDefault(line => line.StartsWith(Unified, StringComparison.Ordinal));
        var room = group is null ? long.MaxValue : CgroupRoom("/sys/fs/cgroup", group[Unified.Length..]);
        return Math.Min(room, MachineMemoryBytes());
    }

    // The least room under any limit from the group up to the mount.
    internal static long CgroupRoom(string mount, string group)
    {
        var room = long.MaxValue;
        for (var folder = Path.Combine(mount, group); folder.Length >= mount.Length; folder = Path.GetDirectoryName(folder)!)
            if (CgroupBytes(folder, "memory.max") is { } limit && CgroupBytes(folder, "memory.current") is { } used)
                room = Math.Min(room, limit - used);
        return room;
    }

    // Null for no limit, which reads "max", and for a group without the file.
    private static long? CgroupBytes(string folder, string name)
    {
        var path = Path.Combine(folder, name);
        return File.Exists(path) && long.TryParse(File.ReadAllText(path).Trim(), out var bytes) ? bytes : null;
    }

    private static long MachineMemoryBytes()
    {
        const string Label = "MemAvailable:";
        foreach (var line in File.ReadLines("/proc/meminfo"))
            if (line.StartsWith(Label, StringComparison.Ordinal) &&
                long.TryParse(line.AsSpan(Label.Length).Trim().TrimEnd("kB").Trim(), out var kilobytes))
                return kilobytes * 1024;
        return 0;
    }

    private sealed class Restore((string Root, long Cap, bool Shares)? previous) : IDisposable
    {
        public void Dispose() => Override.Value = previous;
    }
}
