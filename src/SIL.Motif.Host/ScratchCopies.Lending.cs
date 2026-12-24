using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using SIL.Motif.Contract.Settings;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Platform;

namespace SIL.Motif.Host;

/// <summary>One private folder lent to its caller; disposing it deletes the folder.</summary>
/// <remarks>A folder whose process died is deleted by a later lend in the same place.</remarks>
public sealed class ScratchFolder : IDisposable
{
    private readonly string _ownerPath;
    private readonly RootKind _kind;
    private FileStream? _owner;

    internal ScratchFolder(string path, string ownerPath, FileStream owner, RootKind kind)
    {
        Path = path;
        _ownerPath = ownerPath;
        _owner = owner;
        _kind = kind;
    }

    /// <summary>The folder, which exists and is empty when lent.</summary>
    public string Path { get; }

    /// <summary>Deletes the folder. What cannot be deleted now is left recorded for a later sweep.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _owner, null) is not { } owner) return;
        var deleted = false;
        try
        {
            if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true);
            deleted = true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        finally { owner.Dispose(); }
        // The record outlives a folder that would not go, so a sweep can try again.
        if (!deleted) return;
        ScratchCopies.TryDeleteFile(_ownerPath);
        ScratchCopies.TryRemoveEmptyRoot(System.IO.Path.GetDirectoryName(Path)!, _kind);
    }
}

/// <summary>Whose a scratch root is: a shared one that stays, or one removed when its last folder goes.</summary>
internal enum RootKind
{
    Shared,
    Within,
    BesideProject
}

/// <summary>Where a lend may go; tests replace the folders and the clone probe.</summary>
internal sealed record ScratchPlaces(string Temp, bool TempChosen, string? DataRoot,
    Func<string, string, bool>? CanClone, Func<string, string, bool> SameDevice, Action<string>? BeforeOwnerFile = null);

public static partial class ScratchCopies
{
    internal const string RootName = "SIL.Motif.Scratch";
    internal const string BesideRootName = ".motif-scratch";
    internal const string OwnerSuffix = ".owner";
    private const string OwnerHeader = "motif-scratch-owner 1";
    private const string OwnerEnd = "end";
    // Marks the folder beside a project as ours, explains it to whoever finds it, and hides it from git.
    internal const string Marker =
        "# Temporary project copies made by Motif. Safe to delete when Motif is not running; do not edit them.\n*\n";
    internal const string MarkerName = ".gitignore";
    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const int LendAttempts = 5;
    // Two processes can compute one process's start time slightly differently on Linux.
    private static readonly long StartTimeTolerance = TimeSpan.FromSeconds(2).Ticks;
    private static readonly TimeSpan EmptyRecordGrace = TimeSpan.FromDays(1);

    /// <summary>
    /// Lends a new private folder, after deleting what dead processes left where it looks. Given
    /// <paramref name="copyOf"/>, the folder is the first of the temp folder, Motif's data folder and a folder beside
    /// the project's folder into which that file can be copied without writing its bytes again, and otherwise in the
    /// temp folder. A temp folder the user configured is always used. A folder beside the project that Motif did not
    /// make is left as it is.
    /// </summary>
    /// <param name="purpose">A short name of what the folder is for, recorded with its owner.</param>
    /// <param name="copyOf">The project file the caller will copy into the folder, if it will copy one.</param>
    /// <param name="dataRoot">Motif's data folder for this call, when not the configured one.</param>
    public static ScratchFolder Lend(string purpose, string? copyOf = null, string? dataRoot = null) =>
        Lend(purpose, copyOf, new ScratchPlaces(MachineScope.TempRoot,
            MotifSettings.NonBlank(MotifSettings.TempRoot) is not null,
            dataRoot ?? MotifDataPaths.ResolveWorkerRoot(),
            HostPlatform.IsLinux ? CanShare : null, SameDevice));

    internal static ScratchFolder Lend(string purpose, string? copyOf, ScratchPlaces places)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(purpose);
        var fallback = LendIn(TempScratchRoot(places.Temp), purpose, RootKind.Shared, places.BeforeOwnerFile);
        if (copyOf is null || places.TempChosen || places.CanClone is null) return fallback;
        var source = MachineScope.FullPath(copyOf);
        if (!File.Exists(source) || places.CanClone(source, fallback.Path)) return fallback;
        // A disk that refused a clone once gains nothing from a folder beside the project.
        var sourceDiskRefused = places.SameDevice(source, fallback.Path);

        var candidates = new List<(string Root, bool BesideProject)>();
        var data = places.DataRoot is { } root0 && Path.IsPathFullyQualified(root0) ? MachineScope.FullPath(root0) : null;
        if (data is not null) candidates.Add((Path.Combine(data, RootName), false));
        // Motif's own files get no folder beside them: their folders are swept by name.
        var motifsOwn = data is not null && source.StartsWith(Path.TrimEndingDirectorySeparator(data) +
            Path.DirectorySeparatorChar, HostPaths.Comparison);
        if (!motifsOwn && Path.GetDirectoryName(Path.GetDirectoryName(source)) is { Length: > 0 } parent)
            candidates.Add((Path.Combine(parent, BesideRootName), true));
        foreach (var (root, besideProject) in candidates)
        {
            if (besideProject && sourceDiskRefused) continue;
            ScratchFolder lent;
            var kind = besideProject ? RootKind.BesideProject : RootKind.Shared;
            try { lent = LendIn(root, purpose, kind, places.BeforeOwnerFile); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { continue; }
            if (places.CanClone(source, lent.Path))
            {
                fallback.Dispose();
                return lent;
            }
            sourceDiskRefused |= places.SameDevice(source, lent.Path);
            lent.Dispose();
        }
        return fallback;
    }

    /// <summary>
    /// Lends a new private folder that <paramref name="source"/> can be hard-linked into: in the temp folder, or else in
    /// Motif's data folder when that is on the source's volume and the temp folder is not.
    /// </summary>
    internal static ScratchFolder LendForLink(string purpose, string source)
    {
        var lent = Lend(purpose);
        var full = MachineScope.FullPath(source);
        var data = MotifDataPaths.ResolveWorkerRoot();
        if (SameDevice(full, lent.Path) ||
            !Path.IsPathFullyQualified(data)) return lent;
        var beside = LendIn(Path.Combine(MachineScope.FullPath(data), RootName), purpose, RootKind.Shared, null);
        // Neither shares the volume: the link is refused in the temp folder, which says why.
        var chosen = SameDevice(full, beside.Path) ? beside : lent;
        (ReferenceEquals(chosen, beside) ? lent : beside).Dispose();
        return chosen;
    }

    /// <summary>
    /// Lends an empty private folder inside <paramref name="root"/>, so it can be renamed to a sibling of that root's
    /// folders. The root is removed with its last folder, and a folder a dead process left is deleted first.
    /// </summary>
    public static ScratchFolder LendWithin(string root, string purpose) =>
        LendIn(MachineScope.FullPath(root), purpose, RootKind.Within, null);

    // Unix temp folders are shared between users, so the root is named for this one.
    internal static string TempScratchRoot(string temp) => Path.Combine(MachineScope.FullPath(temp),
        HostPlatform.IsWindows ? RootName : RootName + "-" + UnixNative.GetEffectiveUserId());

    internal static bool CanShare(string source, string folder)
    {
        var probe = Path.Combine(folder, "clone-probe");
        try
        {
            using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var output = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            return TryShare(input, output);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return false; }
        finally { TryDeleteFile(probe); }
    }

    private static ScratchFolder LendIn(string root, string purpose, RootKind kind, Action<string>? beforeOwnerFile)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { return LendOnce(root, purpose, kind, beforeOwnerFile); }
            // Another lender can remove an empty shared root between its creation here and the first file in it.
            catch (Exception exception) when (attempt < LendAttempts &&
                exception is IOException or UnauthorizedAccessException) { }
        }
    }

    // An unreadable identity counts as the same disk, which keeps the project's surroundings untouched.
    private static bool SameDevice(string first, string second)
    {
        try
        {
            return FileIdentity.Read(first) is not { } one || FileIdentity.Read(second) is not { } two ||
                one.Volume == two.Volume;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            PlatformNotSupportedException) { return true; }
    }

    private static ScratchFolder LendOnce(string root, string purpose, RootKind kind, Action<string>? beforeOwnerFile)
    {
        var made = false;
        if (kind != RootKind.BesideProject) PreparePrivateRoot(root);
        else if (!Directory.Exists(root) && !File.Exists(root)) made = true;
        else if (!IsOurBesideRoot(root)) throw new IOException($"Motif did not make '{root}', so it leaves it alone.");

        var wroteMarker = false;
        try
        {
            if (made)
            {
                if (HostPlatform.IsWindows) Directory.CreateDirectory(root);
                else Directory.CreateDirectory(root, OwnerOnly);
                using var marker = new FileStream(Path.Combine(root, MarkerName), FileMode.CreateNew, FileAccess.Write);
                wroteMarker = true;
                marker.Write(Encoding.UTF8.GetBytes(Marker));
            }
            return LendInPrepared(root, purpose, kind, beforeOwnerFile);
        }
        catch
        {
            // A lend that fails takes back the root it made, when nothing else has gone into it.
            if (made) TryRemoveRoot(root, wroteMarker);
            else if (kind == RootKind.Within) TryRemoveRoot(root, ownMarker: false);
            throw;
        }
    }

    private static void PreparePrivateRoot(string root)
    {
        if (HostPlatform.IsWindows) Directory.CreateDirectory(root);
        else MachineScope.SecurePrivateFolder(root, UnixNative.GetEffectiveUserId(), "scratch");
        if (IsLink(root)) throw new IOException($"Motif cannot use the scratch folder '{root}': it is a link.");
    }

    // Read only: nothing here may change a folder that could be someone else's.
    private static bool IsOurBesideRoot(string root)
    {
        if (!Directory.Exists(root) || IsLink(root)) return false;
        if (!HostPlatform.IsWindows && FileIdentity.ReadUnixOwner(root) != UnixNative.GetEffectiveUserId()) return false;
        var marker = Path.Combine(root, MarkerName);
        if (!File.Exists(marker) || IsLink(marker) || File.ReadAllText(marker) != Marker) return false;
        return Directory.EnumerateFileSystemEntries(root).All(entry => entry == marker ||
            Guid.TryParseExact(Path.GetFileName(entry), "N", out _) && Directory.Exists(entry) ||
            Path.GetExtension(entry) == OwnerSuffix && File.Exists(entry) &&
                Guid.TryParseExact(Path.GetFileNameWithoutExtension(entry), "N", out _));
    }

    private static ScratchFolder LendInPrepared(string root, string purpose, RootKind kind,
        Action<string>? beforeOwnerFile)
    {
        Sweep(root);
        beforeOwnerFile?.Invoke(root);

        var folder = Path.Combine(root, Guid.NewGuid().ToString("N"));
        var ownerPath = folder + OwnerSuffix;
        // Locked before the folder exists, so a sweep never sees an unowned folder of a live process.
        var owner = new FileStream(ownerPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (var process = Process.GetCurrentProcess())
            using (var writer = new StreamWriter(owner, leaveOpen: true) { NewLine = "\n" })
            {
                writer.WriteLine(OwnerHeader);
                writer.WriteLine(Environment.MachineName);
                writer.WriteLine(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
                writer.WriteLine(process.StartTime.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture));
                writer.WriteLine(purpose);
                writer.WriteLine(OwnerEnd);
            }
            owner.Flush();
            if (HostPlatform.IsWindows) Directory.CreateDirectory(folder);
            else Directory.CreateDirectory(folder, OwnerOnly);
            return new ScratchFolder(folder, ownerPath, owner, kind);
        }
        catch
        {
            owner.Dispose();
            TryDeleteFile(ownerPath);
            throw;
        }
    }

    /// <summary>
    /// Deletes what dead processes left in every place a lend can go: the temp folder, Motif's data folder, the folders
    /// beside the given projects and the given roots. A dry run only lists; <paramref name="allowed"/> limits an apply
    /// to what a dry run listed. An empty owner record is deleted after a day. A folder without a proof of owner stays.
    /// </summary>
    /// <returns>
    /// Every file and folder removed, or in a dry run that would be, and at most how many bytes that frees.
    /// </returns>
    internal static (IReadOnlyList<string> Paths, long Bytes) SweepLeftovers(string dataRoot, IEnumerable<string> projectFwDataPaths,
        IEnumerable<string> withinRoots, DateTime utcNow, bool dryRun, IReadOnlySet<string>? allowed)
    {
        var roots = new List<(string Root, RootKind Kind)>
        {
            (TempScratchRoot(MachineScope.TempRoot), RootKind.Shared),
            (Path.Combine(MachineScope.FullPath(dataRoot), RootName), RootKind.Shared),
        };
        roots.AddRange(withinRoots.Select(root => (MachineScope.FullPath(root), RootKind.Within)));
        roots.AddRange(projectFwDataPaths
            .Select(path => Path.GetDirectoryName(Path.GetDirectoryName(MachineScope.FullPath(path))))
            .Where(parent => !string.IsNullOrEmpty(parent))
            .Select(parent => (Path.Combine(parent!, BesideRootName), RootKind.BesideProject))
            .Distinct());
        var removed = new List<string>();
        var bytes = 0L;
        foreach (var (root, kind) in roots)
        {
            try
            {
                if (!Directory.Exists(root) || IsLink(root)) continue;
                if (kind == RootKind.BesideProject ? !IsOurBesideRoot(root)
                    : !HostPlatform.IsWindows && FileIdentity.ReadUnixOwner(root) != UnixNative.GetEffectiveUserId())
                    continue;
                bytes += Sweep(root, removed, dryRun, allowed, utcNow - EmptyRecordGrace);
                if (kind == RootKind.Shared || allowed is not null && !allowed.Contains(root)) continue;
                var marker = Path.Combine(root, MarkerName);
                if (!Directory.EnumerateFileSystemEntries(root).All(entry =>
                        kind == RootKind.BesideProject && entry == marker || dryRun && removed.Contains(entry)))
                    continue;
                if (!dryRun) TryRemoveEmptyRoot(root, kind);
                if (dryRun || !Directory.Exists(root)) removed.Add(root);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
        return (removed, bytes);
    }

    // A file with another name stays on disk; whether blocks are shared with a clone is not cheap to know.
    private static long BytesFreed(string folder)
    {
        var everyFileButLinks = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
        };
        var bytes = 0L;
        foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*", everyFileButLinks))
            if (FileIdentity.Read(file.FullName) is not { LinkCount: > 1 }) bytes += file.Length;
        return bytes;
    }

    // Sweeps a root ahead of a lend, and only one this user owns.
    internal static void SweepDead(string root)
    {
        try
        {
            if (!Directory.Exists(root) || IsLink(root) ||
                !HostPlatform.IsWindows && FileIdentity.ReadUnixOwner(root) != UnixNative.GetEffectiveUserId())
                return;
            Sweep(root);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    // Deletes a folder only when its own record proves a dead owner on this machine; anything else stays.
    private static long Sweep(string root, ICollection<string>? removed = null, bool dryRun = false,
        IReadOnlySet<string>? allowed = null, DateTime? emptyBefore = null)
    {
        string[] records;
        try { records = Directory.GetFiles(root, "*" + OwnerSuffix); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return 0; }
        var bytes = 0L;
        foreach (var record in records)
        {
            var id = Path.GetFileNameWithoutExtension(record);
            if (!Guid.TryParseExact(id, "N", out _) || allowed is not null && !allowed.Contains(record)) continue;
            try
            {
                if (IsLink(record)) continue;
                var folder = Path.Combine(root, id);
                var hasFolder = false;
                var freed = 0L;
                using (var held = new FileStream(record, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    // A crash before the record was written leaves it empty, with no folder to protect.
                    var abandonedEmpty = held.Length == 0 && !Directory.Exists(folder) &&
                        File.GetLastWriteTimeUtc(record) < emptyBefore;
                    if (!abandonedEmpty && !OwnerIsDead(held)) continue;
                    if (Directory.Exists(folder))
                    {
                        if (IsLink(folder)) continue;
                        hasFolder = true;
                        // Only a caller that reports what it removed pays for the walk.
                        if (removed is not null) freed = BytesFreed(folder);
                        if (!dryRun) Directory.Delete(folder, recursive: true);
                    }
                }
                if (!dryRun) TryDeleteFile(record);
                if (hasFolder) removed?.Add(folder);
                removed?.Add(record);
                bytes += freed;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
        return bytes;
    }

    private static bool OwnerIsDead(FileStream record)
    {
        using var reader = new StreamReader(record, leaveOpen: true);
        var lines = reader.ReadToEnd().Split('\n');
        if (lines is not [OwnerHeader, var machine, var pid, var start, _, OwnerEnd, ""] ||
            !string.Equals(machine, Environment.MachineName, StringComparison.Ordinal) ||
            !int.TryParse(pid, NumberStyles.None, CultureInfo.InvariantCulture, out var processId) || processId <= 0 ||
            !long.TryParse(start, NumberStyles.None, CultureInfo.InvariantCulture, out var startTicks))
            return false;
        try
        {
            using var process = Process.GetProcessById(processId);
            return process.HasExited ||
                Math.Abs(process.StartTime.ToUniversalTime().Ticks - startTicks) > StartTimeTolerance;
        }
        catch (ArgumentException) { return true; }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception) { return false; }
    }

    private static bool IsLink(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    internal static void TryDeleteFile(string path)
    {
        try { File.Delete(path); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    // Removed only when empty, or when nothing but our own marker is in it.
    internal static void TryRemoveEmptyRoot(string root, RootKind kind)
    {
        if (kind == RootKind.Within) TryRemoveRoot(root, ownMarker: false);
        if (kind != RootKind.BesideProject) return;
        try
        {
            var marker = Path.Combine(root, MarkerName);
            if (File.Exists(marker) && File.ReadAllText(marker) == Marker) TryRemoveRoot(root, ownMarker: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    // The removal is not recursive, so whatever another lender or a user has put in the folder keeps it.
    private static void TryRemoveRoot(string root, bool ownMarker)
    {
        var marker = Path.Combine(root, MarkerName);
        var removedMarker = false;
        try
        {
            var entries = Directory.GetFileSystemEntries(root);
            if (ownMarker && entries.Length == 1 && entries[0] == marker)
            {
                File.Delete(marker);
                removedMarker = true;
            }
            Directory.Delete(root);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            if (!removedMarker) return;
            // Something arrived in between: the folder stays, so it stays marked.
            try { File.WriteAllText(marker, Marker); }
            catch (Exception again) when (again is IOException or UnauthorizedAccessException) { }
        }
    }
}
