using System.Diagnostics;
using SIL.Motif.Host;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Platform;

namespace SIL.Motif.Worker.Store;

/// <summary>
/// Tracks which project stores own shared worker-root entries (<c>baselines/</c>, <c>assessment-sources/</c>)
/// under <see cref="MotifDataPaths.EntryOwners(string)"/>, so one missing or unreadable project store blocks
/// cleanup only for the entries it owns.
/// </summary>
internal static class EntryOwners
{
    private static readonly TimeSpan LockWaitTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Records <paramref name="ownerStorePath"/> as an owner of <paramref name="family"/>/<paramref name="key"/>.</summary>
    internal static void Record(string workerRoot, string family, string key, string? ownerStorePath)
    {
        if (string.IsNullOrWhiteSpace(ownerStorePath)) return;
        ArgumentException.ThrowIfNullOrWhiteSpace(workerRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(family);

        var root = MachineScope.FullPath(workerRoot);
        var fullStore = MachineScope.FullPath(ownerStorePath);
        var normalizedKey = NormalizeKey(key);
        var ownersRoot = MotifDataPaths.EntryOwners(root);
        var familyRoot = Path.Combine(ownersRoot, family);
        var marker = MotifDataPaths.EntryOwner(root, family, normalizedKey);

        if (HasOwnerFast(ownersRoot, familyRoot, marker, fullStore)) return;

        EnsureNotLink(ownersRoot);
        Directory.CreateDirectory(familyRoot);
        EnsureNotLink(familyRoot);

        using var lockOwner = MachineScope.Lock(LockKind.EntryOwner, marker);
        Acquire(lockOwner, marker);
        EnsureNotLink(ownersRoot);
        Directory.CreateDirectory(familyRoot);
        EnsureNotLink(familyRoot);
        EnsureNotLink(marker);

        var owners = new List<string>();
        if (File.Exists(marker))
        {
            foreach (var owner in ReadOwnerLines(marker))
                if (!owners.Contains(owner, HostPaths.Comparer))
                    owners.Add(owner);
        }
        if (owners.Contains(fullStore, HostPaths.Comparer)) return;
        owners.Add(fullStore);

        for (var attempt = 0; ; attempt++)
        {
            Directory.CreateDirectory(familyRoot);
            var temporary = marker + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                File.WriteAllLines(temporary, owners);
                File.Move(temporary, marker, overwrite: true);
                break;
            }
            catch (DirectoryNotFoundException) when (attempt == 0)
            {
            }
            finally
            {
                try { if (File.Exists(temporary)) File.Delete(temporary); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    /// <summary>
    /// Reads the owner store paths recorded for <paramref name="family"/>/<paramref name="key"/>.
    /// Returns <see langword="false"/> with <paramref name="errorReason"/> (<c>markerLink</c> or <c>markerUnreadable</c>)
    /// when the marker exists (or passes through a link) and cannot be trusted.
    /// </summary>
    internal static bool TryReadOwners(string workerRoot, string family, string key,
        out IReadOnlyList<string> owners, out string? errorReason)
    {
        owners = [];
        errorReason = null;
        if (string.IsNullOrWhiteSpace(workerRoot) || string.IsNullOrWhiteSpace(family) || !TryNormalizeKey(key, out var normalizedKey))
            return true;

        var root = MachineScope.FullPath(workerRoot);
        var ownersRoot = MotifDataPaths.EntryOwners(root);
        var familyRoot = Path.Combine(ownersRoot, family);
        var marker = MotifDataPaths.EntryOwner(root, family, normalizedKey);

        try
        {
            if (IsReparsePoint(ownersRoot) || IsReparsePoint(familyRoot) || IsReparsePoint(marker))
            {
                errorReason = "markerLink";
                return false;
            }
            if (!File.Exists(marker)) return true;

            owners = ReadOwnerLines(marker);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            errorReason = "markerUnreadable";
            return false;
        }
    }

    /// <summary>Returns the existing non-link marker path for <paramref name="family"/>/<paramref name="key"/>, or null.</summary>
    internal static string? MarkerPathIfPresent(string workerRoot, string family, string key)
    {
        if (!TryNormalizeKey(key, out var normalizedKey)) return null;
        var root = MachineScope.FullPath(workerRoot);
        var ownersRoot = MotifDataPaths.EntryOwners(root);
        var familyRoot = Path.Combine(ownersRoot, family);
        var marker = MotifDataPaths.EntryOwner(root, family, normalizedKey);
        if (IsReparsePoint(ownersRoot) || IsReparsePoint(familyRoot) || IsReparsePoint(marker)) return null;
        return File.Exists(marker) ? marker : null;
    }

    /// <summary>Removes the marker for <paramref name="family"/>/<paramref name="key"/> if present and permitted.</summary>
    internal static void Remove(string workerRoot, string family, string key, IReadOnlySet<string>? allowed = null)
    {
        if (MarkerPathIfPresent(workerRoot, family, key) is not { } marker) return;
        if (allowed is not null && !allowed.Contains(marker)) return;
        File.Delete(marker);
        var root = MachineScope.FullPath(workerRoot);
        var ownersRoot = MotifDataPaths.EntryOwners(root);
        var familyRoot = Path.Combine(ownersRoot, family);
        TryDeleteIfEmpty(familyRoot);
        TryDeleteIfEmpty(ownersRoot);
    }

    private static void TryDeleteIfEmpty(string directory)
    {
        try
        {
            if (Directory.Exists(directory) && !IsReparsePoint(directory))
                Directory.Delete(directory, recursive: false);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>Reads trimmed non-empty lines from <paramref name="marker"/> allowing concurrent reads, writes, and deletes.</summary>
    internal static IReadOnlyList<string> ReadOwnerLines(string marker)
    {
        try
        {
            using var stream = new FileStream(marker, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            var owners = new List<string>();
            while (reader.ReadLine() is { } line)
            {
                var trimmed = line.Trim();
                if (trimmed.Length > 0) owners.Add(trimmed);
            }
            return owners;
        }
        catch (FileNotFoundException)
        {
            return [];
        }
    }

    private static bool HasOwnerFast(string ownersRoot, string familyRoot, string marker, string fullStore)
    {
        try
        {
            if (IsReparsePoint(ownersRoot) || IsReparsePoint(familyRoot) || IsReparsePoint(marker) || !File.Exists(marker))
                return false;
            return ReadOwnerLines(marker).Any(owner => HostPaths.Comparer.Equals(owner, fullStore));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void Acquire(WorkerMutexOwner lockOwner, string marker)
    {
        var elapsed = Stopwatch.StartNew();
        while (!lockOwner.TryAcquire())
        {
            if (elapsed.Elapsed >= LockWaitTimeout)
                throw new IOException($"Timed out waiting to update entry owner marker '{marker}'.");
            Thread.Sleep(10);
        }
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }

    private static void EnsureNotLink(string path)
    {
        if (IsReparsePoint(path))
            throw new IOException($"A link at '{path}' is refused.");
    }

    private static string NormalizeKey(string key)
    {
        if (!TryNormalizeKey(key, out var normalized))
            throw new ArgumentException("An entry owner key must be a single safe path segment.", nameof(key));
        return normalized;
    }

    private static bool TryNormalizeKey(string key, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(key)) return false;
        var stripped = key.StartsWith("sha256:", StringComparison.Ordinal) ? key["sha256:".Length..] : key;
        if (stripped.Length == 0 || stripped is "." or ".." ||
            stripped.IndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar, '/', '\\', '\0']) >= 0)
            return false;
        normalized = stripped;
        return true;
    }
}
