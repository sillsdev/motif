using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using SIL.Motif.Contract.Settings;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Platform;

namespace SIL.Motif.Host;

/// <summary>One private folder lent to its caller; disposing it deletes the folder.</summary>
/// <remarks>A folder whose process died is deleted by a later lend in the same place.</remarks>
public sealed class ScratchFolder : IDisposable
{
    private readonly string _ownerPath;
    private readonly bool _besideProject;
    private FileStream? _owner;

    internal ScratchFolder(string path, string ownerPath, FileStream owner, bool besideProject)
    {
        Path = path;
        _ownerPath = ownerPath;
        _owner = owner;
        _besideProject = besideProject;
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
        if (_besideProject) ScratchCopies.TryRemoveBesideRoot(System.IO.Path.GetDirectoryName(Path)!);
    }
}

/// <summary>Where a lend may go; tests replace the folders and the clone probe.</summary>
internal sealed record ScratchPlaces(string Temp, bool TempChosen, string? DataRoot,
    Func<string, string, bool>? CanClone, Action<string>? BeforeOwnerFile = null);

public static partial class ScratchCopies
{
    internal const string RootName = "SIL.Motif.Scratch";
    internal const string BesideRootName = ".motif-scratch";
    internal const string OwnerSuffix = ".owner";
    private const string OwnerHeader = "motif-scratch-owner 1";
    private const string OwnerEnd = "end";
    private const string IgnoreEverything = "*\n";
    private const int LendAttempts = 5;
    // Two processes can compute one process's start time slightly differently on Linux.
    private static readonly long StartTimeTolerance = TimeSpan.FromSeconds(2).Ticks;

    /// <summary>
    /// Lends a new private folder, after deleting what dead processes left where it looks. Given
    /// <paramref name="copyOf"/>, the folder is the first of the temp folder, Motif's data folder and a folder beside
    /// the project's folder into which that file can be copied without writing its bytes again, and otherwise in the
    /// temp folder. A temp folder the user configured is always used.
    /// </summary>
    /// <param name="purpose">A short name of what the folder is for, recorded with its owner.</param>
    /// <param name="copyOf">The project file the caller will copy into the folder, if it will copy one.</param>
    /// <param name="dataRoot">Motif's data folder for this call, when not the configured one.</param>
    public static ScratchFolder Lend(string purpose, string? copyOf = null, string? dataRoot = null) =>
        Lend(purpose, copyOf, new ScratchPlaces(MachineScope.TempRoot,
            MotifSettings.NonBlank(MotifSettings.TempRoot) is not null,
            dataRoot ?? MotifDataPaths.ResolveWorkerRoot(),
            HostPlatform.IsLinux ? CanShare : null));

    internal static ScratchFolder Lend(string purpose, string? copyOf, ScratchPlaces places)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(purpose);
        var fallback = LendIn(TempScratchRoot(places.Temp), purpose, besideProject: false, places);
        if (copyOf is null || places.TempChosen || places.CanClone is null) return fallback;
        var source = MachineScope.FullPath(copyOf);
        if (places.CanClone(source, fallback.Path)) return fallback;

        var candidates = new List<(string Root, bool BesideProject)>();
        if (places.DataRoot is { } data && Path.IsPathFullyQualified(data))
            candidates.Add((Path.Combine(data, RootName), false));
        if (Path.GetDirectoryName(Path.GetDirectoryName(source)) is { Length: > 0 } parent)
            candidates.Add((Path.Combine(parent, BesideRootName), true));
        foreach (var (root, besideProject) in candidates)
        {
            ScratchFolder lent;
            try { lent = LendIn(root, purpose, besideProject, places); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { continue; }
            if (places.CanClone(source, lent.Path))
            {
                fallback.Dispose();
                return lent;
            }
            lent.Dispose();
        }
        return fallback;
    }

    // Unix temp folders are shared between users, so the root is named for this one.
    internal static string TempScratchRoot(string temp) => Path.Combine(MachineScope.FullPath(temp),
        HostPlatform.IsWindows ? RootName : RootName + "-" + UnixNative.GetEffectiveUserId());

    private static bool CanShare(string source, string folder)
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

    private static ScratchFolder LendIn(string root, string purpose, bool besideProject, ScratchPlaces places)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { return LendOnce(root, purpose, besideProject, places); }
            // Another lender can remove an empty shared root between its creation here and the first file in it.
            catch (Exception exception) when (attempt < LendAttempts &&
                exception is IOException or UnauthorizedAccessException) { }
        }
    }

    private static ScratchFolder LendOnce(string root, string purpose, bool besideProject, ScratchPlaces places)
    {
        if (HostPlatform.IsWindows) Directory.CreateDirectory(root);
        else MachineScope.SecurePrivateFolder(root, UnixNative.GetEffectiveUserId(), "scratch");
        if (IsLink(root)) throw new IOException($"Motif cannot use the scratch folder '{root}': it is a link.");
        Sweep(root);
        places.BeforeOwnerFile?.Invoke(root);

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
            // A project kept in git must not show the copy.
            var ignore = Path.Combine(root, ".gitignore");
            if (besideProject && !File.Exists(ignore)) File.WriteAllText(ignore, IgnoreEverything);
            Directory.CreateDirectory(folder);
            return new ScratchFolder(folder, ownerPath, owner, besideProject);
        }
        catch
        {
            owner.Dispose();
            TryDeleteFile(ownerPath);
            throw;
        }
    }

    // Deletes a folder only when its own record proves a dead owner on this machine; anything else stays.
    private static void Sweep(string root)
    {
        string[] records;
        try { records = Directory.GetFiles(root, "*" + OwnerSuffix); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return; }
        foreach (var record in records)
        {
            var id = Path.GetFileNameWithoutExtension(record);
            if (!Guid.TryParseExact(id, "N", out _)) continue;
            try
            {
                if (IsLink(record)) continue;
                using (var held = new FileStream(record, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    if (!OwnerIsDead(held)) continue;
                    var folder = Path.Combine(root, id);
                    if (Directory.Exists(folder))
                    {
                        if (IsLink(folder)) continue;
                        Directory.Delete(folder, recursive: true);
                    }
                }
                TryDeleteFile(record);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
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

    // Removed only when nothing but our own ignore file is in it.
    internal static void TryRemoveBesideRoot(string root)
    {
        try
        {
            var ignore = Path.Combine(root, ".gitignore");
            var entries = Directory.GetFileSystemEntries(root);
            if (entries.Length == 1 && entries[0] == ignore && File.ReadAllText(ignore) == IgnoreEverything)
                File.Delete(ignore);
            Directory.Delete(root);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }
}
