using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SIL.Motif.Host;

namespace SIL.Motif.Commands.Queries;

/// <summary>
/// The built after-grammars of Proposals, kept between calls so a second <c>explain --at</c> or <c>--vs</c> of the same
/// Proposal on the same Baseline reads a saved project instead of loading, applying and saving one again.
/// </summary>
/// <remarks>
/// Entries live under the managed root, beside <c>baselines</c>. An entry is a whole project folder built in
/// <c>.building</c> and renamed into place, so a reader sees a complete entry or none. The key names every input of the
/// build (see <see cref="Key"/>), so a stale entry is never found, only left to age out. The cap is hard: after each
/// publish and each release, the least recently used entries beyond <see cref="MaxEntries"/> or <see cref="MaxBytes"/>
/// are deleted, except an entry a live caller holds, which is deleted when its last holder lets go.
/// </remarks>
internal sealed class AfterGrammarCache
{
    /// <summary>Folder under the managed root that holds the entries.</summary>
    internal const string FolderName = MotifDataPaths.AfterGrammarsFolder;

    /// <summary>
    /// The default byte cap: a large grammar (sme, about 106 MB) fits nine times, so the entry cap is what binds there,
    /// and a machine with a 700 GB disk spends a seventh of one percent.
    /// </summary>
    internal const long DefaultMaxBytes = 1L << 30;

    /// <summary>The default entry cap: three grammar lanes with a couple of Proposals under explanation each.</summary>
    internal const int DefaultMaxEntries = 6;

    private const string EntryFile = "entry.json";
    private const string UsersFolder = ".users";
    private const string BuildingFolder = ".building";

    private readonly string _root;
    private readonly TimeProvider _clock;

    internal AfterGrammarCache(string root, long maxBytes, int maxEntries, TimeProvider? clock = null)
    {
        _root = MachineScope.FullPath(root);
        MaxBytes = maxBytes;
        MaxEntries = maxEntries;
        _clock = clock ?? TimeProvider.System;
    }

    internal long MaxBytes { get; }

    internal int MaxEntries { get; }

    /// <summary>The cache a Baseline's managed root holds, or null when the Baseline is not under a <c>baselines</c> folder.</summary>
    internal static AfterGrammarCache? ForBaseline(string baselineRootDirectory, long maxBytes, int maxEntries, TimeProvider? clock)
    {
        for (var directory = new DirectoryInfo(MachineScope.FullPath(baselineRootDirectory)); directory is not null;
             directory = directory.Parent)
            if (directory.Name == MotifDataPaths.BaselinesFolder && directory.Parent is { } managed)
                return new AfterGrammarCache(Path.Combine(managed.FullName, FolderName), maxBytes, maxEntries, clock);
        return null;
    }

    /// <summary>
    /// The key of one build: the Proposal's intent digest (its operations), the digests of its frozen prerequisites in
    /// order, the Baseline's semantic identity and bundle, the parser binary and the Motif build that applies the plan.
    /// </summary>
    internal static string Key(string intentDigest, IEnumerable<string> prerequisiteDigests,
        Contract.Baselines.BaselineToken baseline, string parserIdentity, string buildIdentity)
    {
        var text = string.Join('\n', "after-grammar-v1", intentDigest, string.Join(',', prerequisiteDigests),
            baseline.ProjectIdentity, baseline.SemanticSnapshotDigest, baseline.ProjectionVersion, baseline.BundleDigest,
            parserIdentity, buildIdentity);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    }

    /// <summary>A folder that does not exist yet, on the cache's own volume, to build into and then <see cref="Publish"/>.</summary>
    internal string NewBuildDirectory()
    {
        var building = Path.Combine(_root, BuildingFolder);
        Directory.CreateDirectory(building);
        return Path.Combine(building, HoldName());
    }

    /// <summary>Holds a cached entry open; disposing it lets the entry be evicted.</summary>
    internal sealed class Entry : IDisposable
    {
        private readonly AfterGrammarCache _cache;
        private readonly string _holdFile;

        internal Entry(AfterGrammarCache cache, string directory, string projectFile, string holdFile)
        {
            _cache = cache;
            Directory = directory;
            ProjectFile = projectFile;
            _holdFile = holdFile;
        }

        /// <summary>The entry's folder.</summary>
        internal string Directory { get; }

        /// <summary>The saved project inside it.</summary>
        internal string ProjectFile { get; }

        public void Dispose()
        {
            try { File.Delete(_holdFile); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            _cache.Evict();
        }
    }

    private sealed record EntryInfo(string Key, long Bytes, string ProjectRelative);

    /// <summary>The entry for <paramref name="key"/>, marked most recently used and held open, or null on a miss.</summary>
    internal Entry? TryGet(string key)
    {
        var directory = Path.Combine(_root, key);
        string? hold = null;
        try
        {
            if (!ReadInfo(directory, out var info) || info.Key != key) return null;
            var project = Path.Combine(directory, info.ProjectRelative);
            if (!File.Exists(project)) return null;
            hold = Hold(directory);
            File.SetLastWriteTimeUtc(Path.Combine(directory, EntryFile), _clock.GetUtcNow().UtcDateTime);
            return new Entry(this, directory, project, hold);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            if (hold is not null) DeleteFileQuietly(hold);
            return null;
        }
    }

    /// <summary>
    /// Moves a finished build into the cache under <paramref name="key"/> and returns it held open. When it cannot
    /// (one entry alone would exceed the byte cap, another caller published the key first, or the move failed) it
    /// returns null and leaves the build where it is for the caller to use uncached and delete.
    /// </summary>
    internal Entry? Publish(string key, string buildDirectory, string projectRelative)
    {
        var bytes = SizeOf(buildDirectory);
        if (bytes > MaxBytes || MaxEntries < 1) return null;
        var directory = Path.Combine(_root, key);
        try
        {
            File.WriteAllText(Path.Combine(buildDirectory, EntryFile),
                JsonSerializer.Serialize(new EntryInfo(key, bytes, projectRelative)));
            File.SetLastWriteTimeUtc(Path.Combine(buildDirectory, EntryFile), _clock.GetUtcNow().UtcDateTime);
            Directory.CreateDirectory(Path.Combine(buildDirectory, UsersFolder));
            var holdName = HoldName();
            File.WriteAllBytes(Path.Combine(buildDirectory, UsersFolder, holdName), []);
            if (Directory.Exists(directory) && !ReadInfo(directory, out _)) DeleteQuietly(directory);
            try
            {
                Directory.Move(buildDirectory, directory);
            }
            catch (IOException) when (Directory.Exists(directory))
            {
                if (TryGet(key) is not { } winner) return null;
                DeleteQuietly(buildDirectory);
                return winner;
            }
            Evict();
            return new Entry(this, directory, Path.Combine(directory, projectRelative),
                Path.Combine(directory, UsersFolder, holdName));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Deletes least recently used entries until both caps hold, never one a live caller holds.</summary>
    internal void Evict()
    {
        try
        {
            if (!Directory.Exists(_root)) return;
            SweepOrphans();
            var entries = new List<(string Directory, EntryInfo Info, DateTime Used)>();
            foreach (var directory in Directory.EnumerateDirectories(_root))
            {
                if (Path.GetFileName(directory).StartsWith('.')) continue;
                if (!ReadInfo(directory, out var info)) continue;
                entries.Add((directory, info, File.GetLastWriteTimeUtc(Path.Combine(directory, EntryFile))));
            }
            var count = entries.Count;
            var bytes = entries.Sum(entry => entry.Info.Bytes);
            foreach (var entry in entries.OrderBy(entry => entry.Used).ThenBy(entry => entry.Info.Key, StringComparer.Ordinal))
            {
                if (count <= MaxEntries && bytes <= MaxBytes) break;
                if (!TryRemove(entry.Directory)) continue;
                count--;
                bytes -= entry.Info.Bytes;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A concurrent caller changed the folder; the next publish or release evicts again.
        }
    }

    /// <summary>
    /// Deletes what a killed build or an older binary left: build folders whose owning process is dead, and key
    /// folders with no entry file (an entry is renamed in whole, so one without it is never a publish in progress).
    /// </summary>
    internal void SweepOrphans()
    {
        try
        {
            if (!Directory.Exists(_root)) return;
            var building = Path.Combine(_root, BuildingFolder);
            if (Directory.Exists(building))
                foreach (var directory in Directory.EnumerateDirectories(building))
                    if (!HolderIsAlive(Path.GetFileName(directory))) DeleteQuietly(directory);
            foreach (var directory in Directory.EnumerateDirectories(_root))
                if (!Path.GetFileName(directory).StartsWith('.') && !File.Exists(Path.Combine(directory, EntryFile)))
                    DeleteQuietly(directory);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Another caller is sweeping too.
        }
    }

    private bool TryRemove(string directory)
    {
        if (IsHeld(directory)) return false;
        var parked = Path.Combine(_root, BuildingFolder, HoldName());
        Directory.CreateDirectory(Path.GetDirectoryName(parked)!);
        try { Directory.Move(directory, parked); }
        catch (IOException) { return false; }
        if (IsHeld(parked))
        {
            try { Directory.Move(parked, directory); }
            catch (IOException) { DeleteQuietly(parked); }
            return false;
        }
        DeleteQuietly(parked);
        return true;
    }

    private static string HoldName() => Environment.ProcessId + "-" + Guid.NewGuid().ToString("N");

    /// <summary>Marks the entry in use; creates no folder, so an evicted entry is a miss.</summary>
    private static string Hold(string directory)
    {
        var file = Path.Combine(directory, UsersFolder, HoldName());
        using (new FileStream(file, FileMode.CreateNew, FileAccess.Write)) { }
        return file;
    }

    private static bool IsHeld(string directory)
    {
        var users = Path.Combine(directory, UsersFolder);
        if (!Directory.Exists(users)) return false;
        var held = false;
        foreach (var file in Directory.EnumerateFiles(users))
        {
            if (HolderIsAlive(Path.GetFileName(file))) held = true;
            else DeleteFileQuietly(file);
        }
        return held;
    }

    internal static bool HolderIsAlive(string holdName)
    {
        var dash = holdName.IndexOf('-');
        if (dash <= 0 || !int.TryParse(holdName.AsSpan(0, dash), out var pid)) return false;
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or UnauthorizedAccessException) { return true; }
    }

    private static void DeleteFileQuietly(string file)
    {
        try { File.Delete(file); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static bool ReadInfo(string directory, out EntryInfo info)
    {
        info = null!;
        var file = Path.Combine(directory, EntryFile);
        if (!File.Exists(file)) return false;
        try { info = JsonSerializer.Deserialize<EntryInfo>(File.ReadAllText(file))!; }
        catch (JsonException) { return false; }
        return info is not null;
    }

    private static long SizeOf(string directory) =>
        new DirectoryInfo(directory).EnumerateFiles("*", SearchOption.AllDirectories).Sum(file => file.Length);

    internal static void DeleteQuietly(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
