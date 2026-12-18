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
    internal static void Record(string workerRoot, string family, string key, string? ownerStorePath) =>
        Record(workerRoot, family, key, ownerStorePath, ReplaceMarker);

    internal static void Record(string workerRoot, string family, string key, string? ownerStorePath,
        Action<string, string> replaceMarker)
    {
        if (string.IsNullOrWhiteSpace(ownerStorePath)) return;
        ArgumentException.ThrowIfNullOrWhiteSpace(workerRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(family);
        ArgumentNullException.ThrowIfNull(replaceMarker);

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
        if (TryRestoreDisplacedMarker(marker) is { } existingMarker)
        {
            foreach (var owner in ReadOwnerLines(existingMarker))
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
                replaceMarker(temporary, marker);
                break;
            }
            catch (DirectoryNotFoundException) when (attempt == 0)
            {
            }
            finally
            {
                TryDeleteQuietly(temporary);
                CleanupMarkerArtifacts(familyRoot, marker, includeOld: File.Exists(marker));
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
            if (IsReparsePoint(ownersRoot) || IsReparsePoint(familyRoot))
            {
                errorReason = "markerLink";
                return false;
            }
            if (!Directory.Exists(familyRoot)) return true;

            using var lockOwner = MachineScope.Lock(LockKind.EntryOwner, marker);
            Acquire(lockOwner, marker);
            if (IsReparsePoint(ownersRoot) || IsReparsePoint(familyRoot) || IsReparsePoint(marker))
            {
                errorReason = "markerLink";
                return false;
            }
            if (TryRestoreDisplacedMarker(marker) is not { } readableMarker) return true;

            owners = ReadOwnerLines(readableMarker);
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
        if (!TryNormalizeKey(key, out var normalizedKey)) return;
        var root = MachineScope.FullPath(workerRoot);
        var ownersRoot = MotifDataPaths.EntryOwners(root);
        var familyRoot = Path.Combine(ownersRoot, family);
        var marker = MotifDataPaths.EntryOwner(root, family, normalizedKey);
        if (IsReparsePoint(ownersRoot) || IsReparsePoint(familyRoot) || !Directory.Exists(familyRoot)) return;
        if (allowed is not null && !allowed.Contains(marker)) return;
        using (var lockOwner = MachineScope.Lock(LockKind.EntryOwner, marker))
        {
            Acquire(lockOwner, marker);
            if (!IsReparsePoint(ownersRoot) && !IsReparsePoint(familyRoot) && !IsReparsePoint(marker))
            {
                if (File.Exists(marker)) File.Delete(marker);
                CleanupMarkerArtifacts(familyRoot, marker, includeOld: true);
            }
        }
        TryDeleteIfEmpty(familyRoot);
        TryDeleteIfEmpty(ownersRoot);
    }

    /// <summary>
    /// Resolves a file enumerated under an entry-owner family directory to its canonical marker path, skipping
    /// <c>.tmp-*</c> staging files and mapping <c>.old-*</c> displaced markers back to the underlying marker.
    /// </summary>
    internal static bool TryResolveMarkerPath(string file, out string marker)
    {
        var name = Path.GetFileName(file);
        if (name.Contains(".tmp-", StringComparison.Ordinal))
        {
            marker = string.Empty;
            return false;
        }
        var oldIndex = name.IndexOf(".old-", StringComparison.Ordinal);
        if (oldIndex >= 0)
        {
            if (oldIndex == 0)
            {
                marker = string.Empty;
                return false;
            }
            var directory = Path.GetDirectoryName(file);
            marker = string.IsNullOrEmpty(directory) ? name[..oldIndex] : Path.Combine(directory, name[..oldIndex]);
            return true;
        }
        marker = file;
        return true;
    }

    /// <summary>Reads owner lines for <paramref name="marker"/> under <see cref="LockKind.EntryOwner"/>.</summary>
    internal static IReadOnlyList<string> ReadOwnersLocked(string marker)
    {
        marker = MachineScope.FullPath(marker);
        using var lockOwner = MachineScope.Lock(LockKind.EntryOwner, marker);
        Acquire(lockOwner, marker);
        if (IsReparsePoint(marker)) return [];
        return TryRestoreDisplacedMarker(marker) is { } readableMarker ? ReadOwnerLines(readableMarker) : [];
    }

    private static void ReplaceMarker(string temporary, string marker) =>
        ReplaceMarker(temporary, marker,
            static (source, destination, overwrite) => File.Move(source, destination, overwrite),
            HostPlatform.IsWindows);

    internal static void ReplaceMarker(string temporary, string marker,
        Action<string, string, bool> moveFile, bool allowDisplace)
    {
        try
        {
            moveFile(temporary, marker, true);
            return;
        }
        catch (UnauthorizedAccessException) when (allowDisplace)
        {
            // Windows denies overwrite while a FileShare.Delete reader is open; displace aside first.
        }

        string? displaced = null;
        if (File.Exists(marker))
        {
            displaced = marker + ".old-" + Guid.NewGuid().ToString("N");
            moveFile(marker, displaced, false);
        }

        try
        {
            moveFile(temporary, marker, false);
        }
        catch
        {
            if (displaced is not null && !File.Exists(marker) && File.Exists(displaced))
            {
                try { moveFile(displaced, marker, false); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            throw;
        }

        if (displaced is not null) TryDeleteQuietly(displaced);
    }

    private static string? TryRestoreDisplacedMarker(string marker)
    {
        if (File.Exists(marker)) return marker;
        if (FindSurvivingDisplacedMarker(marker) is not { } displaced) return null;
        try
        {
            File.Move(displaced, marker);
            return marker;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return File.Exists(marker) ? marker : displaced;
        }
    }

    private static string? FindSurvivingDisplacedMarker(string marker)
    {
        var familyRoot = Path.GetDirectoryName(marker);
        if (string.IsNullOrEmpty(familyRoot) || !Directory.Exists(familyRoot)) return null;
        var oldPrefix = Path.GetFileName(marker) + ".old-";
        string? best = null;
        var bestWriteUtc = DateTime.MinValue;
        try
        {
            foreach (var candidate in Directory.EnumerateFiles(familyRoot))
            {
                if (!Path.GetFileName(candidate).StartsWith(oldPrefix, HostPaths.Comparison)) continue;
                if (!File.Exists(candidate)) continue;
                DateTime writeUtc;
                try
                {
                    if (IsReparsePoint(candidate)) continue;
                    using var probe = new FileStream(candidate, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    writeUtc = File.GetLastWriteTimeUtc(candidate);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    continue;
                }
                if (best is null || writeUtc > bestWriteUtc)
                {
                    best = candidate;
                    bestWriteUtc = writeUtc;
                }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return best;
    }

    private static void CleanupMarkerArtifacts(string familyRoot, string marker, bool includeOld)
    {
        if (!Directory.Exists(familyRoot)) return;
        var prefix = Path.GetFileName(marker);
        var tmpPrefix = prefix + ".tmp-";
        var oldPrefix = prefix + ".old-";
        try
        {
            foreach (var artifact in Directory.EnumerateFiles(familyRoot))
            {
                var name = Path.GetFileName(artifact);
                if (name.StartsWith(tmpPrefix, HostPaths.Comparison) ||
                    (includeOld && name.StartsWith(oldPrefix, HostPaths.Comparison)))
                {
                    try
                    {
                        if (!IsReparsePoint(artifact)) TryDeleteQuietly(artifact);
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void TryDeleteQuietly(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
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
